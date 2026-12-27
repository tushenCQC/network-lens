using System.Diagnostics;
using LensData;
using UdpPortWatch;

[assembly:System.Runtime.Versioning.SupportedOSPlatform("windows10.0.20348")]

internal static class Program
{
    private static readonly DateTime Start = new(2026, 2, 8, 23, 59, 40, DateTimeKind.Utc);
    private static readonly string Root = Path.Combine(AppContext.BaseDirectory, "isolated", Guid.NewGuid().ToString("N"));

    static string Folder(string name) => Directory.CreateDirectory(Path.Combine(Root, name)).FullName;
    static void Check(bool valid, string description)
    {
        if (!valid) throw new InvalidDataException(description);
        Console.WriteLine("PASS " + description);
    }

    static RouteSample Good(DateTime at) => new()
    {
        At = at, HasPath = true, Router = new Reading(1), Domestic = new Reading(6),
        Quic = new Reading(122), Server = new Reading(110), Proxy = new Reading(243),
        FirstByteMs = 218, Ports = 72, Core = 15
    };

    static void Main(string[] args)
    {
        if (args.Length == 1 && args[0] == "--simulate-resource")
        {
            Simulate();
            return;
        }
        Archive();
        Signals();
        Policy();
        Schedule();
    }

    static void Simulate()
    {
        // Time the same collector, incident writer and UDP sample frame pipeline.
        // No sockets, ETW session, service run loop, device or live target is used.
        string root = Folder("resource");
        var timeline = new NetTimeline(root, true);
        var history = new ContinuousHistory(root);
        var journal = new Journal(root, true);
        var policy = new SamplingPolicy(root);
        var clock = Stopwatch.StartNew();
        var proc = Process.GetCurrentProcess();
        var cpu = proc.TotalProcessorTime;
        Console.WriteLine("SIM pid=" + Environment.ProcessId);
        int next = 0;
        for (int tick = 0; tick <= 90; tick++)
        {
            long wait = tick * 1000L - clock.ElapsedMilliseconds;
            if (wait > 0) Thread.Sleep((int)wait);
            var at = DateTime.UtcNow;
            var frame = new Frame { Utc = at, Owners = 1, V4 = 5, V6 = 3 };
            frame.Top.Add(new Count { V4 = 5, V6 = 3, App = new Owner { Pid = 44, Image = "Simulated" } });
            journal.Observe(frame);
            journal.Flush(at, false);
            if (tick % 10 == 0) policy.Reload();
            if (tick < next) continue;
            var sample = Good(at);
            if (tick >= 30 && tick < 55)
                sample.Quic = sample.Proxy = sample.Alternate = new Reading("超时");
            timeline.Observe(sample);
            history.Observe(ContinuousHistory.Convert(sample, timeline.Interval, timeline.Open, false));
            next = tick + timeline.Interval;
        }
        history.Marker(DateTime.UtcNow, Condition.Stopped);
        long files = Directory.GetFiles(root, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length);
        Console.WriteLine($"SIM seconds={clock.Elapsed.TotalSeconds:0.0} cpu-ms={(proc.TotalProcessorTime - cpu).TotalMilliseconds:0.0} cpu-machine={(proc.TotalProcessorTime-cpu).TotalSeconds/clock.Elapsed.TotalSeconds/Environment.ProcessorCount*100:0.0000}% logical={Environment.ProcessorCount} stored-bytes={files} net-bytes=0");
        Check(!timeline.Open && history.Error.Length == 0, "simulated incident recovery and flush");
    }

    static void Archive()
    {
        var dir = Folder("history");
        var sample = ContinuousHistory.Convert(Good(Start), 30, false, false);
        Check(HistoryStore.Read(dir, Start, Start.AddHours(1)).Count == 0 && HistoryStore.FirstUtc(dir) == null, "no history");
        var second = sample with { At = Start.AddSeconds(30), UdpAlarm = true, Up = 100, Down = 0 };
        HistoryStore.Append(dir, [sample, second]);
        Check(HistoryStore.FirstUtc(dir) == Start && HistoryStore.Read(dir, Start, second.At).SequenceEqual([sample]), "UTC rollover and exclusive end");
        HistoryStore.Append(dir, [second]);
        Check(HistoryStore.Read(dir, Start, Start.AddHours(1)).SequenceEqual([sample, second]), "retry dedup");
        var path = Directory.GetFiles(Path.Combine(dir, "history-v2"), "slot-*.nlh").Single(f => new FileInfo(f).Length == 168);
        using (var f = new FileStream(path, FileMode.Open, FileAccess.Write))
        {
            f.Position = 40;
            f.WriteByte(128);
            f.Position = f.Length;
            f.WriteByte(12);
        }
        var good = HistoryStore.Read(dir, Start, Start.AddHours(1), out var lost);
        Check(good.Count == 2 && lost == 2, "corrupt record and half-written tail do not become samples");
        HistoryStore.Append(dir, [second with { At = Start.AddMinutes(1) }]);
        Check(HistoryStore.Read(dir, Start, Start.AddHours(1), out lost).Count == 3 && lost == 1, "repair torn tail after restart");
        for (int i = 2; i <= 44; i++) HistoryStore.Append(dir, [sample with { At = Start.AddDays(i) }]);
        Check(HistoryStore.FirstUtc(dir) == Start && HistoryStore.Read(dir, Start, Start.AddDays(45)).Count == 32 &&
              Directory.GetFiles(Path.Combine(dir, "history-v2"), "slot-*.nlh").Length == 32, "32 days bounded and original start preserved");
        try { HistoryStore.Append(dir, [sample]); throw new Exception("clock rollback"); }
        catch (InvalidDataException) { Check(true, "clock rollback does not overwrite newer day"); }

        var stress = Folder("stress");
        var count = HistoryStore.Limit;
        var batch = Enumerable.Range(0, count).Select(i => sample with { At = Start.Date.AddSeconds(i * 4) }).ToArray();
        var sw = Stopwatch.StartNew();
        HistoryStore.Append(stress, batch);
        long writeMs = sw.ElapsedMilliseconds;
        sw.Restart();
        Check(HistoryStore.Read(stress, Start.Date, Start.AddDays(1)).SequenceEqual(batch), "daily cap round-trip");
        Console.WriteLine($"STRESS count={count} append-ms={writeMs} read-ms={sw.ElapsedMilliseconds}");
        try { HistoryStore.Append(stress, [sample]); throw new Exception("cap"); }
        catch (IOException) { Check(true, "daily cap blocks additional writes"); }

        var failed = Folder("failure");
        File.WriteAllText(Path.Combine(failed, "history-v2"), "occupied");
        var backlog = new ContinuousHistory(failed);
        for (int i = 0; i < 60; i++) backlog.Observe(sample with { At = Start.AddSeconds(i * 5) });
        Check(backlog.Pending <= 16 && backlog.Dropped == 44 && backlog.Error.Length > 0, "bounded write failure");
    }

    static void Signals()
    {
        var sample = Good(Start);
        sample.Server = new Reading("未回包");
        var ping = ContinuousHistory.Convert(sample, 30, false, false);
        Check(ping.State == Condition.Good && ping.Ping == Code.NoReply && ping.FirstByte == 218, "ICMP missing alone remains reachable");
        sample.Proxy = new Reading("出口不同");
        Check(ContinuousHistory.Classify(sample, false) == Condition.Unknown, "exit mismatch not counted down");
        sample.Proxy = new Reading("超时");
        sample.Alternate = new Reading(80);
        sample.BackupFirstByteMs = 71;
        var alternate = ContinuousHistory.Convert(sample, 5, false, true);
        Check(alternate.State == Condition.Partial && alternate.BackupFirstByte == 71 && alternate.Business == 80 && alternate.UdpAlarm, "backup success and alarm");
        sample.Alternate = new Reading("超时");
        Check(ContinuousHistory.Classify(sample, false) == Condition.Down, "primary plus backup fail");
        sample.Core = -1;
        Check(ContinuousHistory.Classify(sample, false) == Condition.Unknown, "unknown listener");
        sample.Core = 0;
        Check(ContinuousHistory.Classify(sample, false) == Condition.Down, "missing local listener");
        var rates = new LinkRates();
        sample = Good(Start);
        rates.Update(sample, 1000, 1200);
        Check(sample.Up == -1 && sample.Down == -1, "first speed unknown");
        sample = Good(Start.AddSeconds(5));
        rates.Update(sample, 1500, 1200);
        Check(sample.Up == 100 && sample.Down == 0, "zero rate is real");
        sample = Good(Start.AddSeconds(10));
        rates.Update(sample, 5, 1200);
        Check(sample.Up == -1 && sample.Down == -1, "counter regression unknown");
        using var req = new HttpRequestMessage();
        var timing = new FirstByte(req);
        using var stream = new FirstByte.TimedStream(new MemoryStream([1, 2, 3]), timing);
        Check(stream.Read(Array.Empty<byte>(), 0, 0) == 0 && timing.Milliseconds == 0, "zero length not first byte");
        var bytes = new byte[1];
        stream.ReadAsync(bytes.AsMemory()).AsTask().GetAwaiter().GetResult();
        var first = timing.Milliseconds;
        Thread.Sleep(10);
        stream.ReadExactly(bytes, 0, 1);
        Check(first > 0 && timing.Milliseconds == first, "stamp first decrypted nonempty response only");
    }

    static void Policy()
    {
        var dir = Folder("policy");
        var settings = new SamplingPolicy(dir);
        var path = Path.Combine(dir, "sampling.txt");
        settings.Reload();
        Check(!settings.Paused && settings.Seconds == 30 && settings.Error == "", "default schedule");
        File.WriteAllText(path, "pause");
        settings.Reload();
        File.WriteAllText(path, "invalid");
        settings.Reload();
        Check(settings.Paused && settings.Error != "", "malformed edit preserves pause");
        File.WriteAllText(path, "15");
        settings.Reload();
        Check(!settings.Paused && settings.Seconds == 15 && settings.Error == "", "resume");
    }

    static void Schedule()
    {
        Check(NetMonitor.PlannedInterval(5, 8500) == 10 && NetMonitor.PlannedInterval(30, 370) == 30 &&
              NetMonitor.PlannedInterval(5, 900_000) == 12, "slow rounds account for non-overlap without covering long gaps");
        var dir = Folder("timeline");
        var history = new ContinuousHistory(dir);
        var line = new NetTimeline(dir, true) { Baseline = 60 };
        line.Observe(Good(Start));
        Check(line.Interval == 60, "custom baseline");
        for (int i = 0; i <= 200; i += 5)
        {
            var point = Good(Start.AddSeconds(60+i));
            point.Proxy = point.Alternate = point.Quic = new Reading("超时");
            line.Observe(point);
            history.Observe(ContinuousHistory.Convert(point, line.Interval, line.Open, false));
            if (line.Interval != (i < 60 ? 5 : i < 180 ? 10 : 30)) throw new Exception("adaptive");
        }
        Check(line.Open, "long incident 5/10/30");
        for (int i = 0; i <= 30; i += 5)
        {
            var point = Good(Start.AddSeconds(290+i));
            line.Observe(point);
            history.Observe(ContinuousHistory.Convert(point, line.Interval, line.Open, false));
            if (i < 30 && !line.Open) throw new Exception("early recovery");
        }
        Check(!line.Open && line.Interval == 60 && File.ReadAllText(Path.Combine(dir, "network", line.Last)).StartsWith("【模拟测试】"), "confirmed recovery after 30 seconds");
        history.Marker(Start.AddSeconds(330), Condition.Paused);
        history.Marker(Start.AddSeconds(350), Condition.Sleep);
        history.Marker(Start.AddSeconds(360), Condition.Shutdown);
        history = new ContinuousHistory(dir);
        history.Observe(ContinuousHistory.Convert(Good(Start.AddSeconds(380)), 60, false, false));
        var stages = HistoryStore.Read(dir, Start, Start.AddHours(1)).Select(s => s.State).ToList();
        Check(stages.Contains(Condition.Paused) && stages.Contains(Condition.Recovering) && stages.Contains(Condition.Sleep)
              && stages.Contains(Condition.Shutdown) && stages.Last() == Condition.Good, "history restart, power and pause markers");
    }
}
