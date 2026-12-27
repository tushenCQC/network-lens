using System.Globalization;
using NetworkLens;
using LensData;

var start = new DateTime(2025, 1, 1, 15, 59, 50, DateTimeKind.Utc);
Sample Point(int offset, Condition state = Condition.Good) => new()
{
    At = start.AddSeconds(offset), Interval = 5, State = state, Link = true, Listener = 1, Gateway = 2,
    Domestic = 19, Ping = 91, Quic = 110, Proxy = state == Condition.Down ? Code.Timeout : 215,
    Backup = state == Condition.Down ? Code.Timeout : 0, Ports = 100
};
void Check(bool ok, string what)
{
    if (!ok) throw new InvalidOperationException(what);
    Console.WriteLine("PASS " + what);
}

var warm = Point(-5);
var failed = Point(0, Condition.Down);
var normal = Enumerable.Range(1, 12).Select(i => Point(i * 5)).ToArray();
Check(Evidence.Build([warm, .. normal]).Count == 0, "normal");
Check(Evidence.Build([warm, warm with { Ping = Code.NoReply }, .. normal]).Count == 0, "ICMP alone not downtime");
Check(Evidence.Build([failed, Point(5), Point(10)]).Single().Recovery == null, "provisional recovery");
Check(Evidence.Build([failed, .. normal]).Single() is { Recovery: not null, Kind: "代理" } one && one.Recovery == start.AddSeconds(5), "QUIC successful and proxy failed");
Check(Evidence.Build([failed with { Quic = Code.Timeout }, .. normal]).Single().Title.Contains("均超时"), "both paths time out");
Check(Evidence.Build([failed with { State = Condition.Unknown, Proxy = Code.WrongExit, Backup = 0 }, .. normal]).Single().Kind == "出口", "wrong exit");
Check(Evidence.Build([failed with { State = Condition.Partial, Backup = 200 }, .. normal]).Single().Title.Contains("备用站可用"), "backup succeeds");
Check(Evidence.Build([failed with { Proxy = 0, Listener = 0, Backup = 0 }, .. normal]).Single().Kind == "核心", "missing core");
Check(Evidence.Build([failed with { State = Condition.Unknown, Proxy = Code.HttpError }, .. normal])
    .Single().Title.Contains("异常状态"), "HTTP status is not a transport outage");
Check(Evidence.Build([new Sample { At = start, Listener = 1, State = Condition.Unknown }, .. normal])
    .Single().Kind == "网卡", "missing interface is visible, not counted as downtime");
Check(Evidence.Build([failed, Point(5), Point(10, Condition.Down), .. normal.Skip(2)]).Single().Detail.Contains("反复"), "flapping grouped");
Check(Evidence.Build([failed, Point(5), Point(10, Condition.Paused), Point(15, Condition.Down), .. normal.Skip(3)]).Count == 2, "pause splits incidents");
Check(Evidence.Build([failed, Point(100), Point(105, Condition.Down)]).All(x => x.Recovery == null), "gap is not recovery");
Check(Evidence.Build(Enumerable.Range(0, 10000).Select(i => Point(i*5, Condition.Down)).ToArray()).Single().Detail.Contains("持续"), "long anomaly");
var folder = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "readonly-fixtures")).FullName;
var net = Directory.CreateDirectory(Path.Combine(folder, "network")).FullName;
var udp = Directory.CreateDirectory(Path.Combine(folder, "incidents")).FullName;
string Stamp(int seconds) => new DateTimeOffset(start.AddSeconds(seconds)).ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd HH:mm:ss.fff zzz", CultureInfo.InvariantCulture);
string Route(int i, bool failed = false) => $"{Stamp(i)}  网关 1ms  国内 11ms  VPS Ping 未回包  UDP443/QUIC 92ms  Clash PID 1600  代理 {(failed ? "超时  备用 超时" : "200ms")}  UDP 临时端口 86（占用最多 hidden [6]，16）  无";
string Journal(int seconds, bool done) => $"""
网络监控 · 故障时间线
{(done ? "已恢复，完成后续观察" : "服务停止时保存，恢复情况未确认")}
首次异常  {Stamp(seconds)}  最近记录  {Stamp(seconds+35)}
最近首次恢复  {Stamp(seconds+5)}  观测间隔 5 秒
{Route(seconds-60)}
{Route(seconds,true)}
{Route(seconds,true)}
{Route(seconds+5)}
{Route(seconds+35)}
""";
var empty = Directory.CreateDirectory(Path.Combine(folder, "empty")).FullName;
Check(Evidence.Read(empty).Snapshot == null && Evidence.Read(empty).Incidents.Count == 0, "empty data");
File.WriteAllText(Path.Combine(folder, "运行状态.txt"), $"""
UDP 端口与网络监控  v1.1  ·  开机服务
启动  {Stamp(-10)}  PID 1
最近心跳  {Stamp(0)}  已采样 1 次
网络检测  正常  共 1 轮，当前间隔 30 秒。
{Route(0)}
""");
File.WriteAllText(Path.Combine(net,"NET-01.txt"), Journal(0, true));
File.WriteAllText(Path.Combine(net,"NET-02.txt"), Journal(0, true));
File.WriteAllText(Path.Combine(net,"NET-03.txt"), Journal(45, false));
File.WriteAllText(Path.Combine(net,"NET-04.txt"), Journal(100, true).Replace("网络监控 · 故障时间线", "【模拟测试】不属于真实故障"));
File.WriteAllText(Path.Combine(udp,"UDP-01.txt"), $"""
UDP 端口监控  ·  本机异常现场
已完成  |  开始记录 {Stamp(0)}
{Stamp(0)}  系统 Tcpip 4266，事件记录号 9
{Stamp(1)}  ETW 1519 UDP 自动分配失败，申请进程 test.exe [2000] @01-01 08:00:00  NTSTATUS 0xC0000209  进程序列号 123456
{Stamp(1)}  ETW 1394 UDP 绑定失败，事件上下文 System [4]（启动时间未核实）  NTSTATUS 0xC0000209
   123   {Stamp(2)}   other.exe [2000] @01-01 08:31:12
{Stamp(0)}   80   60  |  test.exe [2000] 41/6
{Stamp(1)}   0   7  读取错误 5/0
""");
var test = Evidence.Read(folder);
Check(test.Snapshot?.At == start && test.Snapshot.Ping == Code.NoReply && test.Snapshot.Proxy == 200 && test.Status == "心跳过期", "UTC offset, missing Ping, stale status");
Check(test.Incidents.Count == 3, "dedupe same starts; keep separate overlapping context and separate UDP");
var network = test.Incidents.Where(x => !x.IsUdp).OrderBy(x=>x.Start).ToArray();
Check(network.Length == 2 && network[0].Points.Count == 4 && network[0].Recovery == start.AddSeconds(5) && network[1].Recovery is null, "partial observation and repeated samples");
Check(network.All(x => !x.Detail.Contains("hidden")), "private fields omitted");
var up = test.Incidents.Single(x => x.IsUdp);
Check(up.LocalDetail.Contains("123456") && up.LocalDetail.Contains("other.exe") && up.LocalDetail.Contains("申请程序未知") && up.Detail.Contains("复用") &&
    !up.Detail.Contains("test.exe") && !up.Detail.Contains("123456") && up.Points[0].Ports == 140 && up.Points[1].Ports == -1, "UDP attribution, PID reuse, restricted read, redaction");
Check(Evidence.Merge(test.Incidents,Evidence.Build([failed, .. normal])).Count == 3, "legacy and sampled overlaps");
var partial = Evidence.Build([failed]).Single();
var precise = Evidence.Build([failed with { At = start.AddTicks(1600), Up = 17 }]);
var combined = Evidence.Merge([partial], precise).Single();
Check(combined.Points.Count == 1 && combined.Points[0].Up == 17, "different timestamp resolutions deduplicated");
Check(network[0].Detail.Contains("UDP 告警"), "UDP linkage retained separately");
var traffic = new TrafficReport(start.AddTicks(1000), start.AddSeconds(-120), start.AddSeconds(36), 156, 0,
    141000, 9000, [new("PrivateApp.exe", TrafficRole.App, 141000, 9000, 120000, start.AddSeconds(-4), 4000, start,
        [new(3102, start.AddDays(-1).ToFileTimeUtc(), 141000, 9000)])], "");
TrafficStore.Write(folder, 1, traffic);
var reloaded = Evidence.Merge(Evidence.Read(folder).Incidents, precise).Single(x => x.Start == start && !x.IsUdp);
Check(reloaded.Traffic?.Software.Single().UpPeak == 120000 && !reloaded.Detail.Contains("PrivateApp") &&
    !System.Text.Json.JsonSerializer.Serialize(reloaded).Contains("PrivateApp"), "precise attribution, merge, local-only application names");
TrafficStore.Write(folder, 1, traffic with { Simulation = true });
Check(Evidence.Read(folder).Incidents.All(i => i.Traffic == null), "ignore simulated measurements");
TrafficStore.Write(folder, 1, traffic with { Start = start.AddDays(-1), From = traffic.From.AddDays(-1), Until = traffic.Until.AddDays(-1) });
Check(Evidence.Read(folder).Incidents.All(i => i.Traffic == null), "slot rollover cannot misattribute");
File.WriteAllText(Path.Combine(folder, "traffic-v1", "NET-01.json"), "{");
Check(Evidence.Read(folder).Incidents.Any(i => i.TrafficWarning.Length > 0 && i.Traffic == null), "torn traffic file cannot hide NET evidence");
TrafficStore.Write(folder, 1, traffic with { Simulation = true });
var fresh = Path.Combine(folder, "v2");
Directory.CreateDirectory(fresh);
File.WriteAllText(Path.Combine(fresh, "运行状态.txt"), "UDP 端口与网络监控  v1.19  ·  开机服务");
Check(Evidence.Read(fresh).Status.Contains("不兼容"), "reject unsupported schema");
File.WriteAllText(Path.Combine(fresh, "运行状态.txt"), $"UDP 端口与网络监控  v2.0  ·  开机服务\n连续历史  历史写入失败\n{Route(1).Replace("端口 86", "端口 -1")}");
var status = Evidence.Read(fresh);
Check(status.Version == "2.0" && status.Snapshot?.Ports == -1 && status.Status.Contains("失败"), "v2 incomplete UDP sample and write warning");
File.WriteAllText(Path.Combine(fresh, "运行状态.txt"), $"UDP 端口与网络监控  v2.1  ·  开机服务\n{Route(1)}");
Check(Evidence.Read(fresh).Version == "2.1" && Evidence.Read(fresh).Snapshot?.Proxy == 200, "v2.1 status");
File.AppendAllText(Path.Combine(fresh, "运行状态.txt"), "\n应用流量  进程流量跟踪权限不足");
Check(Evidence.Read(fresh).TrafficStatus.Contains("权限不足"), "provider permission failure visible");
