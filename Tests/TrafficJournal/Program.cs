using LensData;
using UdpPortWatch;

[assembly: System.Runtime.Versioning.SupportedOSPlatform("windows10.0.20348")]

internal static class Program
{
    private static readonly DateTime At = new(2026, 4, 2, 23, 59, 57, DateTimeKind.Utc);
    private static readonly string Root = Path.Combine(AppContext.BaseDirectory, "isolated", Guid.NewGuid().ToString("N"));
    private static string Folder(string name) => Directory.CreateDirectory(Path.Combine(Root, name)).FullName;
    private static long Born(int offset) => At.AddSeconds(offset).ToFileTimeUtc();
    private static void Check(bool state, string name)
    {
        if (!state) throw new InvalidDataException(name);
        Console.WriteLine("PASS " + name);
    }

    private static RouteSample Route(int seconds, int quic = 120) => new()
    {
        At = At.AddSeconds(seconds).AddMilliseconds(189),
        HasPath = true, Core = 123, Router = new Reading(1), Domestic = new Reading(8),
        Server = new Reading(153), Quic = new Reading(quic), Proxy = new Reading(2317)
    };

    private static TrafficSlice Frame(int second, params Flow[] flows) => new(At.AddSeconds(second), flows, true);

    public static void Main()
    {
        TriggerAndObserve();
        LongAndBounded();
        Isolation();
        Failure();
    }

    private static void TriggerAndObserve()
    {
        var dir = Folder("short");
        var journal = new TrafficJournal(dir);
        var timeline = new NetTimeline(dir, true, journal);
        var start = Route(0, 1051);
        for (int i = -200; i <= -3; i++)
        {
            if (i == -121) journal.Push([Frame(i, new Flow(19, Born(-300), "excluded.exe", TrafficRole.App, 20000000, 10))]);
            else if (i == -120) journal.Push([Frame(i,
                new Flow(100, Born(-500), "writer.exe", TrafficRole.App, 10000000, 20),
                new Flow(101, Born(-400), "WRITER.exe", TrafficRole.App, 2500000, 70),
                new Flow(103, Born(-400), "relay.exe", TrafficRole.Relay, 12500000, 90),
                new Flow(4, 0, "System", TrafficRole.System, 130, 3),
                new Flow(300, 0, "未归属", TrafficRole.Unknown, 1300, 300))]);
            else if (i == -10) journal.Push([Frame(i,
                new Flow(100, Born(-20), "writer.exe", TrafficRole.App, 10000000, 20))]);
            else if (i == -8) journal.Push([Frame(i,
                new Flow(102, Born(-40), "video.exe", TrafficRole.App, 300, 8200000))]);
            else journal.Push([Frame(i)]);
        }
        Check(journal.Buffered == 150 && !Directory.Exists(Path.Combine(dir, "traffic-v1")), "normal ring bounded without disk writes");
        timeline.Observe(start);
        TrafficReport Read() => TrafficStore.Read(dir, 1, start.At, true) ?? throw new Exception("missing report " + journal.Health);
        Check(timeline.Open && Read().Start == start.At && Read().Missing == 0 && Read().Note.Contains("等待结算 3 秒"), "pending seconds are not loss");
        Check(TrafficStore.Read(dir, 1, start.At) == null && TrafficStore.Read(dir, 1, start.At.AddSeconds(1), true) == null,
            "simulation and timestamp mismatch rejected");
        for (int t = -2; t <= 33; t++)
        {
            journal.Push([Frame(t)]);
            if (t >= 3 && (t + 2) % 5 == 0) timeline.Observe(Route(t + 2));
        }
        Check(!timeline.Open && Read().Missing == 0 && Read().Note.Contains("等待结算 2 秒"), "30-second recovery held open until confirmation");
        journal.Push([Frame(34), Frame(35, new Flow(21, Born(9), "tail.exe", TrafficRole.App, 10, 4000)), Frame(36)]);
        var report = Read();
        Check(report.From == At.AddSeconds(-120) && report.Until == At.AddSeconds(36) &&
            report.Seconds == 156 && report.Missing == 0, "late ETW tail across midnight and exact pre-event cutoff");
        Check(report.Software.All(x => x.Image != "excluded.exe"), "old peak excluded");
        var writer = report.Software.Single(x => x.Image == "writer.exe");
        Check(writer.UpPeak == 12500000 && writer.UpAt == At.AddSeconds(-120) && writer.Processes.Length == 3,
            "100 Mbps simultaneous process peak plus PID reuse");
        Check(writer.Up == 22500000 && writer.Down == 110 && writer.Processes.Count(x => x.Pid == 100) == 2,
            "80 Mbps later peak not added to first, case-independent identity");
        Check(report.AppUp == 22500310 && report.AppDown == 8204110 &&
            report.Software.Count(x => x.Role != TrafficRole.App) == 3, "relay, system and unknown excluded from app denominators");
        var apps = report.Software.Where(x => x.Role == TrafficRole.App);
        Check(apps.MaxBy(x => x.Up).Image == "writer.exe" && apps.MaxBy(x => x.Down).Image == "video.exe",
            "upload and download leaders independent");
        Check(report.Software.Single(x => x.Image == "tail.exe").DownAt == At.AddSeconds(35), "recovery peak retained");
    }

    private static void LongAndBounded()
    {
        var dir = Folder("long");
        var journal = new TrafficJournal(dir);
        var timeline = new NetTimeline(dir, true, journal);
        for (int t = -120; t <= 7200; t++)
        {
            var flows = Enumerable.Range(1, 50).Select(i =>
                new Flow((uint)i, Born(-250), $"tool-{i}.exe", TrafficRole.App, i*100, 5100-i*100)).ToList();
            if (t == -48) flows.Add(new Flow(60, Born(-250), "burst.exe", TrafficRole.App, 300000, 0));
            if (t == 3000) flows.Add(new Flow(61, Born(-250), "during.exe", TrafficRole.App, 0, 400000));
            journal.Push([Frame(t, flows.ToArray())]);
            if (t < 0 || t % 30 != 0) continue;
            var sample = Route(t);
            sample.Proxy = sample.Alternate = sample.Quic = new Reading("超时");
            if (t == 60) sample = Route(t);
            timeline.Observe(sample);
        }
        var report = TrafficStore.Read(dir, 1, Route(0).At, true);
        Check(report.Seconds == 7321 && report.Missing == 0 && journal.Buffered <= 150, "two-hour running event, no duplicate slice totals");
        Check(report.Software.Length == 32 && report.Note.Contains("部分") &&
            report.Software.Any(s => s.Image == "burst.exe") && report.Software.Any(s => s.Image == "during.exe"),
            "limited list keeps early and late short peaks, not only cumulative totals");
        Check(report.AppUp == (long)7321 * 127500 + 300000 &&
            Directory.GetFiles(Path.Combine(dir,"traffic-v1")).Length == 1, "denominator includes omitted apps, recurrence uses same slot");
        timeline.Break(At.AddSeconds(7200));
        Check(!timeline.Open && journal.Buffered == 0, "suspend clears prehistory");
    }

    private static void Isolation()
    {
        var dir = Folder("gap");
        var journal = new TrafficJournal(dir);
        journal.Push([Frame(-1)]);
        journal.Pause(true, At);
        journal.Push([Frame(1)]);
        journal.Pause(false, At.AddSeconds(10));
        journal.Push([Frame(9), Frame(12), Frame(12), Frame(13) with { Complete = false }, Frame(14)]);
        journal.Begin(2, At.AddSeconds(14), true);
        journal.Checkpoint(At.AddSeconds(14), true);
        var r = TrafficStore.Read(dir, 2, At.AddSeconds(14), true);
        Check(r.Seconds == 2 && r.Missing == 2 && r.Note.Contains("采样间断 1 秒") && r.Note.Contains("采样不完整 1 秒"), "paused time excluded, actual gap and incomplete second counted");
        var restarted = new TrafficJournal(dir);
        restarted.Begin(2, At.AddSeconds(20), true);
        restarted.Checkpoint(At.AddSeconds(20), true);
        var empty = TrafficStore.Read(dir, 2, At.AddSeconds(20), true);
        Check(empty.Seconds == 0 && empty.Software.Length == 0 && empty.Note.Contains("未采集") &&
            TrafficStore.Read(dir, 2, At.AddSeconds(14), true) == null, "restart, no data and wrapped slot");
    }

    private static void Failure()
    {
        var dir = Folder("failure");
        File.WriteAllText(Path.Combine(dir, "traffic-v1"), "occupied");
        var journal = new TrafficJournal(dir);
        var timeline = new NetTimeline(dir, true, journal);
        timeline.Observe(Route(0,1020));
        Check(journal.Health.Contains("失败") && File.Exists(Path.Combine(dir, "network", "NET-01.txt")),
            "sidecar write failure does not lose network event");
        dir = Folder("retry");
        journal = new TrafficJournal(dir);
        journal.Push([Frame(0, new Flow(32, Born(-5), "upload.exe", TrafficRole.App, 3000, 0))]);
        journal.Begin(1, At, true);
        journal.Checkpoint(At, false);
        var file = Path.Combine(dir, "traffic-v1", "NET-01.json");
        // Lock the staging file, so this is a sharing violation rather than a
        // potential access-denied failure replacing an open Windows destination.
        using (var hold = File.Open(file + ".new", FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            journal.Push([Frame(1, new Flow(32, Born(-5), "upload.exe", TrafficRole.App, 2000, 0))]);
            journal.Checkpoint(At.AddSeconds(1), true);
            Check(journal.Health.Contains("失败"), "locked final snapshot reported");
        }
        journal.Push([Frame(2)]);
        Check(TrafficStore.Read(dir, 1, At, true).AppUp == 3000, "previous snapshot preserved during retry delay");
        journal.Push([Frame(6)]);
        Check(journal.Health == "" && TrafficStore.Read(dir, 1, At, true).AppUp == 5000, "final write retried with no duplicate totals");
    }
}

namespace UdpPortWatch
{
    internal static class Watch
    {
        public static bool ServiceMode => false;
        public static bool ShuttingDown => false;
        public static bool Sleeping => false;
        public static long SuspendedAt = 0;
        public static void CheckData(bool path = false) => throw new InvalidOperationException("Unexpected live service access");
    }
}
