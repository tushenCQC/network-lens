using LensData;

namespace NetworkLens;

internal static class DemoData
{
    // Only used by the explicit --demo entry point. Never written to the service store.
    public static Overview Create(DateTime now)
    {
        var samples = new List<Sample>();
        var start = now.AddMinutes(-60);
        var random = new Random(93);
        for (int t = 0; t < 3600;)
        {
            if (t >= 780 && t < 900) { t += 30; continue; }
            bool failed = t >= 2020 && t < 2060;
            bool recovery = t >= 2060 && t < 2100;
            int span = t is >= 1980 and < 2130 ? 5 : 30;
            int load = (int)(30 + 15 * Math.Sin(t * .009) + random.Next(0, 28));
            int bump = (int)(320 * Math.Exp(-Math.Pow((t - 1560) / 72d, 2)));
            int proxy = failed ? Code.Timeout : 90 + load + random.Next(0, 48) + bump;
            samples.Add(new Sample {
                At = start.AddSeconds(t), Interval = span, Link = true, Listener = 1, Gateway = random.Next(1, 5),
                Ping = failed ? Code.NoReply : 53 + load, Quic = failed ? Code.Timeout : 55 + load + random.Next(0, 35) + bump / 2,
                Domestic = random.Next(12, 29), Proxy = proxy, Backup = failed ? Code.Timeout : 0,
                FirstByte = failed ? 0 : proxy - 14, Ports = random.Next(28, 50) + bump / 3,
                Up = 5900 * load + random.Next(0, 50000), Down = 40500 * load + bump * 26000L + random.Next(0, 920000),
                State = failed ? Condition.Down : recovery ? Condition.Recovering : Condition.Good
            });
            t += span;
        }
        var events = Evidence.Build(samples);
        var at = events[0].Start;
        var birth = start.AddMinutes(-20).ToFileTimeUtc();
        var traffic = new TrafficReport(at, at.AddSeconds(-120), at.AddSeconds(70), 190, 0, 1_140_000_000, 665_000_000,
        [
            new("CloudSync.exe", TrafficRole.App, 950_000_000, 57_000_000, 12_500_000, at.AddSeconds(-8), 2_000_000, at,
                [new(1024, birth, 760_000_000, 45_000_000), new(2048, birth + 20000000, 190_000_000, 12_000_000)]),
            new("Browser.exe", TrafficRole.App, 152_000_000, 570_000_000, 4_000_000, at, 8_000_000, at.AddSeconds(6),
                [new(3040, birth, 152_000_000, 570_000_000)]),
            new("Chat.exe", TrafficRole.App, 38_000_000, 38_000_000, 1_000_000, at, 1_000_000, at,
                [new(4120, birth, 38_000_000, 38_000_000)]),
            new("mihomo.exe", TrafficRole.Relay, 1_150_000_000, 670_000_000, 15_000_000, at.AddSeconds(-8), 9_000_000, at,
                [new(5200, birth, 1_150_000_000, 670_000_000)])
        ], "", true);
        events[0] = events[0] with { Traffic = traffic };
        return new(start, samples[^1], samples, events, "演示数据", "离线演示 · 所有曲线与事件均为模拟", true, false, true);
    }
}
