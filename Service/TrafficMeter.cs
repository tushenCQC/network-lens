using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using LensData;

namespace UdpPortWatch;

// The ETW callback only adds byte counts. Process metadata is read by the existing
// one-second sampler thread, never by the trace consumer or for each packet.
internal sealed class TrafficMeter
{
    internal const int Lag = 8;
    private const int Slots = 24, MaxFlows = 128;
    private const long Second = TimeSpan.TicksPerSecond;
    private static readonly uint Self = (uint)Environment.ProcessId;
    private readonly object gate = new();
    private readonly Func<uint, Owner> resolve;
    private readonly Bucket[] buckets = new Bucket[Slots];
    private readonly Dictionary<uint, Owner> owners = new(MaxFlows);
    private readonly HashSet<uint> wanted = new(MaxFlows);
    private readonly BirthSnapshot fallback;
    private long next, start, current, firstEvent = long.MaxValue;
    private long reordered, expired, future, malformed, lossReports;
    private const string Cooldown = "系统丢失事件后暂停流量跟踪";
    private int proxyPort;
    private bool enabled;
    private string reason = "进程流量跟踪未启用";

    private struct Counter
    {
        internal long First, Last, Up, Down, LocalUp, LocalDown;
    }

    private sealed class Bucket
    {
        internal long At;
        internal bool Overrun;
        internal string Fault;
        internal long Reordered;
        internal readonly Dictionary<uint, Counter> Totals = new();
        internal readonly Dictionary<uint, Owner> Verified = new();
        internal void Clear(long at)
        {
            At = at;
            Overrun = false;
            Fault = null;
            Reordered = 0;
            Totals.Clear();
            Verified.Clear();
        }
    }

    internal TrafficMeter(Func<uint, Owner> lookup = null)
    {
        resolve = lookup ?? Owner.Resolve;
        if (lookup == null) fallback = new BirthSnapshot();
        for (int i = 0; i < Slots; i++) buckets[i] = new Bucket();
    }

    internal void Configure(int port) => Volatile.Write(ref proxyPort, port is > 0 and <= 65535 ? port : 0);

    internal string Health
    {
        get
        {
            lock (gate)
            {
                if (!enabled) return reason;
                if (firstEvent == long.MaxValue) return "进程流量等待首个事件";
                return "进程流量跟踪已启用";
            }
        }
    }

    // Only publish counters at the normal heartbeat, never as a trigger for a write.
    internal string Diagnostics
    {
        get
        {
            lock (gate)
                return $"流量事件累计  延迟归位 {reordered}，超过 {Lag} 秒窗口 {expired}，时间超前 {future}，格式异常 {malformed}，系统报告丢失 {lossReports} 次";
        }
    }

    internal void Started(DateTime now, uint error)
    {
        lock (gate)
        {
            long at = now.ToFileTimeUtc() / Second;
            if (!enabled && reason == Cooldown && at >= next && at < next + Slots)
            {
                // Keep unsealed seconds from the disabled period so that a
                // provider restart cannot turn a known outage into a blank gap.
                for (long t = next; t < at; t++) GetBucket(t).Fault ??= Cooldown;
                start = at;
                firstEvent = long.MaxValue;
            }
            else Reset(at);
            enabled = error == 0;
            reason = error == 5 ? "进程流量跟踪权限不足" : "进程流量跟踪不可用";
        }
    }

    private void Reset(long at)
    {
        foreach (var bucket in buckets) bucket.Clear(0);
        firstEvent = long.MaxValue;
        next = start = current = at;
        owners.Clear();
    }

    internal void Lost()
    {
        lock (gate)
        {
            lossReports++;
            // A real ETW buffer loss has no per-event timestamp. Only the
            // unsealed interval up to the loss notification is uncertain.
            for (long t = next; t <= current && t < next + Slots; t++)
                GetBucket(t).Fault = "系统报告事件丢失";
        }
    }

    internal void SuspendAfterLoss()
    {
        lock (gate)
        {
            enabled = false;
            reason = Cooldown;
        }
    }

    private Bucket GetBucket(long at)
    {
        var bucket = buckets[at % Slots];
        if (bucket.At != at) bucket.Clear(at);
        return bucket;
    }

    internal void Invalid(long fileTime)
    {
        lock (gate)
        {
            malformed++;
            long at = fileTime / Second;
            if (enabled && at >= next && at < next + Slots)
                GetBucket(at).Fault = "事件格式异常";
        }
    }

    private static bool Loopback(IntPtr data, int offset, bool ipv6)
    {
        if (!ipv6) return Marshal.ReadByte(data, offset) == 127;
        if (Marshal.ReadInt64(data, offset) != 0) return false;
        int prefix = Marshal.ReadInt32(data, offset + 8);
        return prefix == 0 && Marshal.ReadInt32(data, offset + 12) == 0x01000000 ||
               prefix == unchecked((int)0xffff0000) && Marshal.ReadByte(data, offset + 12) == 127;
    }

    private static int Port(IntPtr data, int offset) =>
        (Marshal.ReadByte(data, offset) << 8) | Marshal.ReadByte(data, offset + 1);

    // Kernel-Network v0: PID, byte size, destination/source addresses, big-endian ports.
    // EVENT_HEADER.ProcessId is often the interrupt context, not the socket owner.
    internal void Ingest(ushort id, long fileTime, IntPtr data, int size)
    {
        if (id is not (10 or 11 or 26 or 27 or 42 or 43 or 58 or 59)) return;
        bool ipv6 = (id & 16) != 0;
        bool upload = (id & 1) == 0;
        int portOffset = ipv6 ? 40 : 16;
        if (size < portOffset + 4 || data == IntPtr.Zero || fileTime <= 0) { Invalid(fileTime); return; }
        uint bytes = unchecked((uint)Marshal.ReadInt32(data, 4));
        if (bytes == 0) return;
        uint pid = unchecked((uint)Marshal.ReadInt32(data));
        bool loop = Loopback(data, 8, ipv6) || Loopback(data, ipv6 ? 24 : 12, ipv6);
        if (loop)
        {
            // An application connected to the configured local proxy is counted
            // on its client side only. Ignore IPC and the relay's matching read/write.
            int port = Volatile.Read(ref proxyPort);
            if (port == 0 || Port(data, portOffset + (upload ? 0 : 2)) != port) return;
        }
        long at = fileTime / Second;
        lock (gate)
        {
            if (!enabled) return;
            if (at < next)
            {
                // A sealed second may belong to a different, already closed
                // event. Count these only in the process-wide diagnostics.
                if (at >= start && pid != Self) expired++;
                return;
            }
            if (at >= next + Slots) { future++; return; }
            firstEvent = Math.Min(firstEvent, at);
            if (pid == Self) return; // The feed is live, but our probes are not user traffic.
            var bucket = GetBucket(at);
            if (at < current - 2) { reordered++; bucket.Reordered++; }
            if (!bucket.Totals.TryGetValue(pid, out var sum))
            {
                if (bucket.Totals.Count >= MaxFlows) { bucket.Overrun = true; return; }
                sum.First = fileTime;
            }
            sum.First = Math.Min(sum.First, fileTime);
            sum.Last = Math.Max(sum.Last, fileTime);
            if (loop)
            {
                if (upload) sum.LocalUp += bytes;
                else sum.LocalDown += bytes;
            }
            else if (upload) sum.Up += bytes;
            else sum.Down += bytes;
            bucket.Totals[pid] = sum;
        }
    }

    private static bool Relay(string image) =>
        image.Equals("mihomo.exe", StringComparison.OrdinalIgnoreCase) ||
        image.Equals("verge-mihomo.exe", StringComparison.OrdinalIgnoreCase) ||
        image.Equals("verge-mihomo-alpha.exe", StringComparison.OrdinalIgnoreCase) ||
        image.Equals("clash.exe", StringComparison.OrdinalIgnoreCase) ||
        image.Equals("clash-meta.exe", StringComparison.OrdinalIgnoreCase) ||
        image.Equals("sing-box.exe", StringComparison.OrdinalIgnoreCase) ||
        image.Equals("xray.exe", StringComparison.OrdinalIgnoreCase) ||
        image.Equals("v2ray.exe", StringComparison.OrdinalIgnoreCase);

    private static Flow Identify(uint pid, Counter sum, Owner owner)
    {
        bool known = owner != null && owner.Pid == pid && owner.Birth > 0 && owner.Birth <= sum.First &&
            !string.IsNullOrWhiteSpace(owner.Image) && owner.Image.Length <= 128 &&
            owner.Image is not ("未知" or "受限或已退出") && owner.Image.IndexOfAny(Forbidden) < 0;
        string image = known ? owner.Image : pid == 4 ? "System" : "未归属";
        var role = pid == 4 ? TrafficRole.System : !known || pid <= 4 ? TrafficRole.Unknown :
            Relay(image) ? TrafficRole.Relay : TrafficRole.App;
        bool includeLocal = role is TrafficRole.App or TrafficRole.Unknown;
        long up = sum.Up + (includeLocal ? sum.LocalUp : 0);
        long down = sum.Down + (includeLocal ? sum.LocalDown : 0);
        return up + down == 0 ? null : new Flow(pid, known ? owner.Birth : 0, image, role, up, down);
    }
    private static readonly char[] Forbidden = { '\\', '/', ':', '\r', '\n', '\t', '\0' };

    // Cache only identifications made *after* this PID's events. If a PID is
    // reused within a second, the overlapping bucket stays unassigned.
    private void RefreshOwners()
    {
        wanted.Clear();
        owners.Clear();
        lock (gate)
        {
            foreach (var bucket in buckets)
            {
                if (bucket.At < next) continue;
                foreach (var item in bucket.Totals)
                {
                    if (item.Key <= 4 || wanted.Count == MaxFlows) continue;
                    if (!bucket.Verified.TryGetValue(item.Key, out var prior) ||
                        prior.Checked.ToFileTimeUtc() < item.Value.Last) wanted.Add(item.Key);
                }
            }
        }
        foreach (uint pid in wanted)
        {
            try
            {
                var owner = resolve(pid);
                if (owner != null && owner.Checked != default && owner.Birth > 0) owners[pid] = owner;
            }
            catch (Exception) { /* A restricted or exited PID has no reliable identity yet. */ }
        }
        if (fallback != null && owners.Count < wanted.Count) fallback.Fill(wanted, owners);
        lock (gate)
        {
            foreach (var bucket in buckets)
            {
                if (bucket.At < next) continue;
                foreach (var item in bucket.Totals)
                {
                    if (bucket.Verified.TryGetValue(item.Key, out var old) &&
                        old.Checked.ToFileTimeUtc() >= item.Value.Last) continue;
                    if (owners.TryGetValue(item.Key, out var owner) && owner.Checked.ToFileTimeUtc() >= item.Value.Last &&
                        owner.Birth <= item.Value.First) bucket.Verified[item.Key] = owner;
                }
            }
        }
    }

    internal List<TrafficSlice> Drain(DateTime utcNow)
    {
        long now = utcNow.ToFileTimeUtc() / Second;
        var result = new List<TrafficSlice>(1);
        lock (gate)
        {
            if (next == 0 || now < current || now - current >= Slots - Lag) Reset(now);
            current = now;
        }
        RefreshOwners();
        lock (gate)
        {
            while (next < now - Lag)
            {
                long at = next++;
                var bucket = buckets[at % Slots];
                var time = DateTime.FromFileTimeUtc(at * Second);
                string note = bucket.At == at && bucket.Fault != null ? bucket.Fault :
                    !enabled ? reason : at == start ? "启动秒采样不完整" : at < firstEvent ? "尚未收到流量事件" :
                    bucket.At == at && bucket.Overrun ? "进程数量超限" : "";
                var flows = new List<Flow>(bucket.At == at ? bucket.Totals.Count : 0);
                long settledLate = bucket.At == at ? bucket.Reordered : 0;
                if (bucket.At == at)
                {
                    foreach (var item in bucket.Totals)
                    {
                        if (!bucket.Verified.TryGetValue(item.Key, out var owner) || owner.Checked.ToFileTimeUtc() < item.Value.Last)
                            owner = null;
                        var flow = Identify(item.Key, item.Value, owner);
                        if (flow != null) flows.Add(flow);
                    }
                    bucket.Clear(0);
                }
                result.Add(new TrafficSlice(time, flows.ToArray(), note.Length == 0, note) { Reordered = settledLate });
            }
        }
        return result;
    }
}

// LocalService cannot always open another user's process. Request a single
// system snapshot for all such PIDs, without querying command lines or paths.
// The Win64 layout's creation time occupies a reserved region in winternl.h;
// validate it against our own documented GetProcessTimes value on every read.
internal sealed class BirthSnapshot
{
    [DllImport("ntdll.dll")]
    private static extern int NtQuerySystemInformation(int infoClass, IntPtr buffer, int capacity, out int used);

    private const int Limit = 4 * 1024 * 1024;
    private readonly uint self = (uint)Environment.ProcessId;
    private long selfBirth;
    private int capacity = 512 * 1024;
    private DateTime retry;

    internal void Fill(HashSet<uint> wanted, Dictionary<uint, Owner> found)
    {
        var now = DateTime.UtcNow;
        if (now < retry || !Environment.Is64BitProcess) return;
        retry = now.AddMilliseconds(900);
        IntPtr memory = IntPtr.Zero;
        try
        {
            if (selfBirth == 0) selfBirth = Owner.Resolve(self).Birth;
            if (selfBirth <= 0) return;
            memory = Marshal.AllocHGlobal(capacity);
            int status = NtQuerySystemInformation(5, memory, capacity, out int used);
            if (status == unchecked((int)0xC0000004) && used > capacity && used <= Limit)
            {
                capacity = Math.Min(Limit, used + 65536);
                memory = Marshal.ReAllocHGlobal(memory, capacity);
                status = NtQuerySystemInformation(5, memory, capacity, out used);
            }
            if (status != 0 || used < 88 || used > capacity) { retry = now.AddSeconds(30); return; }
            var pending = new List<Owner>();
            bool calibrated = false;
            int offset = 0;
            while (true)
            {
                if (offset > used - 88) return;
                var row = IntPtr.Add(memory, offset);
                int stride = Marshal.ReadInt32(row);
                uint pid = unchecked((uint)Marshal.ReadInt32(row, 80));
                if (pid == self && Marshal.ReadInt64(row, 32) == selfBirth) calibrated = true;
                if (wanted.Contains(pid) && !found.ContainsKey(pid))
                {
                    long birth = Marshal.ReadInt64(row, 32);
                    int bytes = unchecked((ushort)Marshal.ReadInt16(row, 56));
                    var name = Marshal.ReadIntPtr(row, 64);
                    long index = name.ToInt64() - memory.ToInt64();
                    if (birth > 0 && birth <= now.ToFileTimeUtc() && index >= 0 && bytes is >= 2 and <= 256 &&
                        bytes % 2 == 0 && index <= used - bytes)
                        pending.Add(new Owner {Pid=pid, Birth=birth, Checked=now, Image=Marshal.PtrToStringUni(name, bytes/2)});
                }
                if (stride == 0) break;
                if (stride < 88 || stride > used - offset) return;
                offset += stride;
            }
            if (calibrated) foreach (var owner in pending) found[owner.Pid] = owner;
        }
        catch (Exception) { retry = now.AddSeconds(30); }
        finally { if (memory != IntPtr.Zero) Marshal.FreeHGlobal(memory); }
    }
}
