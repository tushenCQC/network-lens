#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using LensData;

namespace UdpPortWatch;

// Called on the existing service loop. Healthy seconds stay in RAM; only the NET
// journal's checkpoints cause a write. Both timestamps denote UTC, [From, Until).
internal sealed class TrafficJournal(string root, DateTime startedUtc = default)
{
    private const int PreSeconds = 120, Capacity = 150;
    private readonly Queue<TrafficSlice> recent = new(Capacity);
    private Window? active;
    private readonly List<Window> settling = new(2);
    private DateTime available = startedUtc == default ? default : WholeSecond(startedUtc).AddSeconds(1);
    private DateTime latest, notBefore;
    private bool paused;
    internal string Health { get; private set; } = "";
    internal int Buffered => recent.Count;

    internal void Push(List<TrafficSlice> slices)
    {
        if (paused) return;
        foreach (var slice in slices)
        {
            // Drain delivers immutable complete UTC seconds in chronological order.
            if (slice.At.Kind != DateTimeKind.Utc || slice.At < notBefore || slice.At <= latest) continue;
            latest = slice.At;
            while (recent.Count >= Capacity ||
                   recent.Count > 0 && (latest - recent.Peek().At).TotalSeconds >= Capacity)
                recent.Dequeue();
            recent.Enqueue(slice);
        }
        // The last couple of seconds may still be in the live ETW buffer when
        // the NET event closes. Commit a final revision once those seconds arrive.
        for (int i = settling.Count - 1; i >= 0; i--)
        {
            var tail = settling[i];
            if (latest >= tail.Until.AddSeconds(-1) && latest >= tail.RetryAt && Finish(tail))
                settling.RemoveAt(i);
        }
    }

    internal void Pause(bool value, DateTime at)
    {
        Break();
        paused = value;
        notBefore = WholeSecond(at).AddSeconds(1);
        if (!value) available = notBefore;
    }

    private static DateTime WholeSecond(DateTime at) =>
        new(at.Ticks - at.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Utc);

    internal void Begin(int slot, DateTime start, bool simulation)
    {
        settling.RemoveAll(window => window.Slot == slot);
        active = new Window(slot, start, simulation, available);
    }

    internal void Break()
    {
        foreach (var window in settling) Save(window, true);
        settling.Clear();
        active = null;
        recent.Clear();
        latest = default;
        notBefore = default;
    }

    internal void Checkpoint(DateTime at, bool final)
    {
        if (active is not { } window) return;
        var until = WholeSecond(at).AddSeconds(1);
        if (until < window.Until) return;
        window.Until = until;
        if (!final) { Save(window); return; }
        active = null;
        if (latest >= until.AddSeconds(-1))
        {
            if (Finish(window)) return;
        }
        else Save(window);
        if (settling.Count >= 3)
        {
            Save(settling[0], true);
            settling.RemoveAt(0);
        }
        settling.Add(window);
    }

    private bool Finish(Window window)
    {
        if (Save(window) || window.Retries >= 2) return true;
        window.RetryAt = latest.AddSeconds(++window.Retries * 5);
        return false;
    }

    // False only for transient I/O. Retrying the same full snapshot is idempotent.
    private bool Save(Window window, bool interrupted = false)
    {
        try
        {
            foreach (var slice in recent)
                if (slice.At >= window.From && slice.At < window.Until)
                    window.Add(slice);
            if (Watch.ServiceMode) Watch.CheckData(true);
            TrafficStore.Write(root, window.Slot, window.Report(interrupted));
            Health = "";
            return true;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // A full disk or a locked sidecar must not prevent the NET log from closing.
            Health = "软件流量记录失败 " + error.GetType().Name;
            return error is not IOException;
        }
    }

    private sealed class Window(int slot, DateTime start, bool simulation, DateTime available)
    {
        private const int MaxSoftware = 512, MaxIdentities = 2048;
        private readonly Dictionary<string, Software>[] groups =
            [new(StringComparer.OrdinalIgnoreCase), new(StringComparer.OrdinalIgnoreCase),
             new(StringComparer.OrdinalIgnoreCase), new(StringComparer.OrdinalIgnoreCase)];
        private DateTime last;
        private int seconds, applications, identities;
        private long up, down;
        private bool truncated;
        private readonly Dictionary<string, int> gaps = new();
        private long reordered;
        public int Slot => slot;
        public DateTime From { get; } = new(Math.Clamp(available.Ticks,
            WholeSecond(start).AddSeconds(-PreSeconds).Ticks, WholeSecond(start).AddSeconds(1).Ticks), DateTimeKind.Utc);
        public DateTime Until { get; set; } = WholeSecond(start);
        public DateTime RetryAt;
        public int Retries;

        public void Add(TrafficSlice slice)
        {
            if (slice.At <= last) return;
            var expected = last == default ? From : last.AddSeconds(1);
            if (slice.At > expected) gaps["采样间断"] = gaps.GetValueOrDefault("采样间断") + (int)(slice.At - expected).TotalSeconds;
            last = slice.At;
            if (!slice.Complete || slice.Flows.Length > 128)
            {
                var reason = slice.Note is "进程流量跟踪权限不足" or "进程流量跟踪不可用" or "进程流量跟踪未启用"
                    or "尚未收到流量事件" or "系统报告事件丢失" or "事件格式异常" or "进程数量超限" or "启动秒采样不完整" or "系统丢失事件后暂停流量跟踪"
                    ? slice.Note : "采样不完整";
                gaps[reason] = gaps.GetValueOrDefault(reason) + 1;
                return;
            }
            reordered += slice.Reordered;
            seconds++;
            foreach (var f in slice.Flows)
            {
                if (f.Up == 0 && f.Down == 0) continue;
                if (f.Role == TrafficRole.App) { up += f.Up; down += f.Down; }
                var map = groups[(int)f.Role];
                if (!map.TryGetValue(f.Image, out var software))
                {
                    if (applications >= MaxSoftware) { truncated = true; continue; }
                    software = new Software(f.Image, f.Role);
                    map.Add(f.Image, software);
                    applications++;
                }
                software.Add(f, slice.At);
                var key = (f.Pid, f.Birth);
                if (!software.Processes.TryGetValue(key, out var owner))
                {
                    if (identities >= MaxIdentities || software.Processes.Count >= 64)
                    {
                        truncated = true;
                        continue;
                    }
                    owner = new Totals();
                    software.Processes.Add(key, owner);
                    identities++;
                }
                owner.Up += f.Up;
                owner.Down += f.Down;
            }
        }

        public TrafficReport Report(bool interrupted)
        {
            // Preserve the highest one-second peaks as well as byte leaders.
            // Reserve entries for the other roles without adding them to the denominator.
            var selected = new HashSet<Software>();
            foreach (var group in groups)
            {
                int n = group == groups[(int)TrafficRole.App] ? 5 : 1;
                selected.UnionWith(group.Values.OrderByDescending(s => s.UpPeak).Take(n));
                selected.UnionWith(group.Values.OrderByDescending(s => s.DownPeak).Take(n));
                selected.UnionWith(group.Values.OrderByDescending(s => s.Up).Take(n));
                selected.UnionWith(group.Values.OrderByDescending(s => s.Down).Take(n));
            }
            foreach (var item in groups.SelectMany(group => group.Values)
                         .OrderByDescending(s => Math.Max(s.Up, s.Down)))
            {
                if (selected.Count >= 32) break;
                selected.Add(item);
            }
            var rows = selected.Select(s => s.Report()).ToArray();
            var notes = new List<string>();
            var settled = last == default ? From : last.AddSeconds(1);
            int duration = (int)Math.Min(int.MaxValue, (settled - From).TotalSeconds);
            int warmup = (int)(From - WholeSecond(start).AddSeconds(-PreSeconds)).TotalSeconds;
            if (warmup > 0) notes.Add($"启动或恢复前 {warmup} 秒未纳入");
            if (settled < Until) notes.Add($"{(interrupted ? "采集结束时未结算" : "等待结算")} {(int)(Until - settled).TotalSeconds} 秒");
            if (seconds == 0) notes.Add("当时未采集到有效流量");
            else if (duration > seconds) notes.Add("缺测秒已排除");
            foreach (var gap in gaps) notes.Add($"{gap.Key} {gap.Value} 秒");
            if (reordered > 0) notes.Add($"迟到归位 {reordered} 条");
            if (truncated || applications > rows.Length || selected.Any(s => s.Processes.Count > 12))
                notes.Add("仅列部分软件或进程，占比按全部已识别应用流量计算");
            return new(start, From, settled, seconds, duration - seconds, up, down, rows,
                string.Join(" · ", notes), simulation);
        }
    }

    private class Totals
    {
        public long Up, Down;
    }

    private sealed class Software(string image, TrafficRole role) : Totals
    {
        public readonly Dictionary<(uint Pid, long Birth), Totals> Processes = new();
        public long UpPeak, DownPeak;
        private DateTime upAt, downAt, second;
        private long currentUp, currentDown;

        public void Add(Flow flow, DateTime at)
        {
            if (at != second)
            {
                second = at;
                currentUp = currentDown = 0;
            }
            Up += flow.Up;
            Down += flow.Down;
            currentUp += flow.Up;
            currentDown += flow.Down;
            if (currentUp > UpPeak) { UpPeak = currentUp; upAt = at; }
            if (currentDown > DownPeak) { DownPeak = currentDown; downAt = at; }
        }

        public SoftwareUsage Report()
        {
            var rows = Processes.OrderByDescending(p => Math.Max(p.Value.Up, p.Value.Down)).Take(12)
                .Select(p => new ProcessUsage(p.Key.Pid, p.Key.Birth, p.Value.Up, p.Value.Down)).ToArray();
            return new(image, role, Up, Down, UpPeak, upAt, DownPeak, downAt, rows);
        }
    }
}
