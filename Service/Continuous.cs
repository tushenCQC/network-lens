using System;
using System.Collections.Generic;
using System.IO;
using System.Net.NetworkInformation;
using LensData;

namespace UdpPortWatch;

internal sealed class LinkRates
{
    private DateTime previous;
    private long sent, received;

    internal void Reset() => previous = default;

    internal void Measure(NetworkInterface adapter, RouteSample sample)
    {
        try
        {
            var counters = adapter.GetIPStatistics();
            Update(sample, counters.BytesSent, counters.BytesReceived);
        }
        catch (Exception ex) when (ex is NetworkInformationException or NotSupportedException or UnauthorizedAccessException)
        {
            Reset(); // A missing physical counter must not disable the route probes.
        }
    }

    internal void Update(RouteSample sample, long bytesSent, long bytesReceived)
    {
        double seconds = (sample.At - previous).TotalSeconds;
        if (previous != default && seconds is > 0 and <= 75 &&
            bytesSent >= sent && bytesReceived >= received)
        {
            sample.Up = (long)Math.Round((bytesSent - sent) / seconds);
            sample.Down = (long)Math.Round((bytesReceived - received) / seconds);
        }
        sent = bytesSent;
        received = bytesReceived;
        previous = sample.At;
    }
}

internal sealed class SamplingPolicy(string root)
{
    private readonly string path = Path.Combine(root, "sampling.txt");
    internal int Seconds { get; private set; } = NetTimeline.Normal;
    internal bool Paused { get; private set; }
    internal string Error { get; private set; } = "";

    // In the protected service directory only administrators can change this file.
    // On a transient or malformed edit keep the previous policy, including a pause.
    internal void Reload()
    {
        try
        {
            if (Watch.ServiceMode) Watch.CheckData(true);
            string choice;
            try
            {
                var file = new FileInfo(path);
                if ((file.Attributes & FileAttributes.ReparsePoint) != 0 && file.Exists)
                    throw new InvalidDataException();
                using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                if (input.Length > 64) throw new InvalidDataException();
                using var reader = new StreamReader(input);
                choice = reader.ReadToEnd().Trim();
            }
            catch (FileNotFoundException) { choice = ""; }
            switch (choice)
            {
                case "pause": Paused = true; break;
                case "": case "30": Seconds = 30; Paused = false; break;
                case "15": Seconds = 15; Paused = false; break;
                case "60": Seconds = 60; Paused = false; break;
                default: throw new InvalidDataException();
            }
            Error = "";
        }
        catch (Exception ex)
        {
            Error = "采样设置无法读取，沿用上次有效设置 " + ex.GetType().Name;
        }
    }
}

internal sealed class ContinuousHistory(string root)
{
    private readonly List<Sample> batch = new(16);
    private Condition? previous;
    private DateTime retry;
    private int dropped;
    internal string Error { get; private set; } = "";
    internal int Pending => batch.Count;
    internal int Dropped => dropped;

    private static int CodeOf(Reading reading) => reading.Reason switch
    {
        null => reading.Ms,
        "超时" or "socket-TimedOut" or "QUIC-ConnectionTimeout" => Code.Timeout,
        "未回包" => Code.NoReply,
        "出口不同" => Code.WrongExit,
        "证书指纹不符" or "证书或TLS失败" => Code.Certificate,
        "系统不支持" => Code.Unsupported,
        var reason when reason.StartsWith("HTTP-", StringComparison.Ordinal) => Code.HttpError,
        _ => Code.Failed
    };

    internal static Condition Classify(RouteSample sample, bool recovering)
    {
        if (sample.Skipped) return Condition.Waiting;
        if (sample.InternalError || sample.Core < 0 || !sample.HasPath || sample.Proxy.Reason == "出口不同")
            return Condition.Unknown;
        if (sample.Core == 0) return Condition.Down;
        if (!sample.ProxyWorks)
        {
            // Missing corroboration, or a web service that responded with a
            // status error, is not enough to call a transport outage.
            if (sample.Alternate.Reason == null || CodeOf(sample.Proxy) == Code.HttpError ||
                CodeOf(sample.Alternate) == Code.HttpError) return Condition.Unknown;
            return Condition.Down;
        }
        if (sample.Secondary || !sample.Domestic.Ok || !sample.Quic.Ok) return Condition.Partial;
        return recovering ? Condition.Recovering : Condition.Good;
    }

    internal static Sample Convert(RouteSample s, int interval, bool recovering, bool alarm) => new()
    {
        At = s.At, State = Classify(s, recovering), Interval = interval,
        Gateway = CodeOf(s.Router), Domestic = CodeOf(s.Domestic), Ping = CodeOf(s.Server),
        Quic = CodeOf(s.Quic), Proxy = CodeOf(s.Proxy), Backup = CodeOf(s.Alternate),
        FirstByte = s.FirstByteMs, BackupFirstByte = s.BackupFirstByteMs,
        Listener = s.Core, Link = s.HasPath, UdpAlarm = alarm, Ports = s.Ports,
        Up = s.Up, Down = s.Down
    };

    internal void Observe(Sample sample)
    {
        // Keep retries bounded if the disk is unavailable. Lost samples remain gaps.
        if (batch.Count == 16)
        {
            batch.RemoveAt(0);
            dropped++;
        }
        batch.Add(sample);
        bool changed = previous != sample.State;
        previous = sample.State;
        double age = (sample.At - batch[0].At).TotalSeconds;
        if (changed || age + sample.Interval > 30 || age < 0 || batch.Count >= 6 || sample.Interval >= 30)
            Flush(sample.At, false);
    }

    internal void Marker(DateTime at, Condition state)
    {
        Observe(new Sample { At = at, State = state });
        if (batch.Count > 0) Flush(at, true);
    }

    private void Flush(DateTime now, bool force)
    {
        if (!force && now < retry && retry - now <= TimeSpan.FromSeconds(30)) return;
        try
        {
            if (Watch.ServiceMode) Watch.CheckData(true);
            HistoryStore.Append(root, batch);
            batch.Clear();
            retry = default;
            Error = dropped > 0 ? $"历史写入中断，累计缺失 {dropped} 点" : "";
        }
        catch (Exception ex)
        {
            retry = now.AddSeconds(30);
            Error = "历史写入失败 " + ex.GetType().Name + "，累计缺失 " + dropped + " 点";
        }
    }
}
