using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using LensData;

namespace NetworkLens;

internal sealed record EvidenceSet(Sample? Snapshot, List<Incident> Incidents, string Status,
    DateTime? Heartbeat = null, DateTime? Started = null, string Version = "", string TrafficStatus = "");

internal sealed record Incident(DateTime Start, DateTime? Recovery, DateTime Last, string Kind,
    string Title, string Detail, IReadOnlyList<Sample> Points, bool IsUdp = false)
{
    // This field is for local display only. It is deliberately excluded from summaries.
    [System.Text.Json.Serialization.JsonIgnore]
    public string LocalDetail { get; init; } = "";
    [System.Text.Json.Serialization.JsonIgnore]
    public TrafficReport? Traffic { get; init; }
    public string TrafficWarning { get; init; } = "";
}

internal static class Evidence
{
    private const string TimeFormat = "yyyy-MM-dd HH:mm:ss.fff zzz";
    private const int TimeLength = 30;
    private static readonly Regex Route = Pattern(
        @"^  网关 (\S+)  国内 (\S+)  VPS Ping (\S+)  UDP443/QUIC (\S+)  Clash (PID \d+|未监听|进程不符|未知)  代理 (\S+)(?:  备用 (\S+))?  UDP 临时端口 (-?\d+)");
    private static readonly Regex PortCounts = Pattern(@"^\s+(\d+)\s+(\d+)(?:\s+|$)");
    private static readonly Regex Identity = Pattern(@"(?:PID 已复用|[^\[\]\\/:*?""<>|]{1,100}) \[([0-9]{1,10})\](?: @(\d\d-\d\d \d\d:\d\d:\d\d))?");
    private static readonly Regex RequestId = Pattern(@"进程序列号 (\d{1,20})");
    private static readonly Regex Top = Pattern(@"^\s*(\d+)   .{30}   (.+)$");
    private static readonly Regex VersionNumber = Pattern(@"^UDP 端口与网络监控\s+v(\d+\.\d+(?:\.\d+)?)\s+");
    private static readonly Regex Interval = Pattern(@"当前间隔 (\d+) 秒");
    private static Regex Pattern(string expression) =>
        new(expression, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    // Legacy logs always include a numeric UTC offset; do not apply today's time zone.
    private static DateTime? Time(string text, string prefix = "")
    {
        if (!text.StartsWith(prefix, StringComparison.Ordinal) || text.Length < prefix.Length + TimeLength) return null;
        return DateTimeOffset.TryParseExact(text.AsSpan(prefix.Length, TimeLength), TimeFormat,
            CultureInfo.InvariantCulture, DateTimeStyles.None, out var stamp) ? stamp.UtcDateTime : null;
    }

    public static EvidenceSet Read(string root)
    {
        var logged = new List<Incident>();
        string? warning = null;
        string[] Lines(string path)
        {
            try
            {
                // Only the 64 fixed journal slots and status file are part of this interface.
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return [];
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                if (stream.Length > 1024 * 1024) throw new InvalidDataException();
                using var reader = new StreamReader(stream, Encoding.UTF8, true);
                var contents = reader.ReadToEnd();
                if (contents.Contains("【模拟测试】") || contents.Contains("【隔离测试")) return [];
                return contents.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
            }
            catch (FileNotFoundException) { return []; }
            catch (DirectoryNotFoundException) { return []; }
            catch (UnauthorizedAccessException) { warning = "读取权限不足"; }
            catch (Exception ex) when (ex is IOException or InvalidDataException) { warning ??= "部分监控记录无法读取"; }
            return [];
        }

        try
        {
            if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0) return new(null, [], "监控目录不可用");
        }
        catch (DirectoryNotFoundException) { return new(null, [], "未找到监控数据"); }
        catch (FileNotFoundException) { return new(null, [], "未找到监控数据"); }
        catch (UnauthorizedAccessException) { return new(null, [], "读取权限不足"); }
        catch (IOException) { return new(null, [], "监控目录暂时不可用"); }

        foreach (bool udp in new[] { false, true })
        {
            string directory = Path.Combine(root, udp ? "incidents" : "network");
            try
            {
                if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) continue;
                var names = Directory.EnumerateFiles(directory, udp ? "UDP-??.txt" : "NET-??.txt")
                    .Select(Path.GetFileName).ToHashSet(StringComparer.OrdinalIgnoreCase);
                for (int i = 1; i <= 32; i++)
                {
                    string name = (udp ? "UDP-" : "NET-") + i.ToString("00", CultureInfo.InvariantCulture) + ".txt";
                    if (!names.Contains(name)) continue;
                    var lines = Lines(Path.Combine(directory, name));
                    if (lines.Length == 0) continue;
                    try
                    {
                        var incident = udp ? ReadUdp(lines) : ReadNetwork(lines);
                        if (incident != null && !udp)
                        {
                            try { incident = incident with { Traffic = TrafficStore.Read(root, i, incident.Start) }; }
                            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
                            {
                                incident = incident with { TrafficWarning = "流量记录不可读" };
                            }
                        }
                        if (incident is not null) logged.Add(incident);
                        else warning ??= "部分记录格式不兼容";
                    }
                    catch (RegexMatchTimeoutException) { warning ??= "部分记录无法解析"; }
                }
            }
            catch (DirectoryNotFoundException) { }
            catch (FileNotFoundException) { }
            catch (UnauthorizedAccessException) { warning = "读取权限不足"; }
            catch (IOException) { warning ??= "部分监控记录无法读取"; }
        }

        var events = Merge(logged, []);
        var status = Lines(Path.Combine(root, "运行状态.txt"));
        var first = status.FirstOrDefault() ?? "";
        if (first.StartsWith("已正常停止")) return new(null, events, "服务已停止");
        if (first.StartsWith("后台服务异常") || first.StartsWith("启动或运行失败"))
            return new(null, events, "服务发生异常");
        if (status.Length == 0) return new(null, events, warning ?? "暂无状态文件");
        var version = VersionNumber.Match(first).Groups[1].Value;
        if (!Version.TryParse(version, out var parsed) || (parsed.Major, parsed.Minor) is not ((1, 1) or (2, 0) or (2, 1)))
            return new(null, events, "状态格式或服务版本不兼容");
        var started = Time(status.FirstOrDefault(x => x.StartsWith("启动  ")) ?? "", "启动  ");
        var beat = Time(status.FirstOrDefault(x => x.StartsWith("最近心跳  ")) ?? "", "最近心跳  ");
        var net = status.FirstOrDefault(x => x.StartsWith("网络检测  ")) ?? "";
        int interval = int.TryParse(Interval.Match(net).Groups[1].Value, out int seconds)
            ? Math.Clamp(seconds, 1, 300) : 30;
        var snapshot = status.Select(line => ParseRoute(line, interval)).FirstOrDefault(x => x != null);
        if (snapshot != null && net.Contains("恢复观察")) snapshot = snapshot with { State = Condition.Recovering };
        var label = status.Any(x => x.Contains("历史写入失败") || x.Contains("历史写入中断")) ? "历史写入失败，可能缺少采样"
            : status.Any(x => x.Contains("采样设置无法读取")) ? "采样设置读取失败"
            : net.Contains("已暂停联网检测") ? "联网采样已暂停"
            : beat is null ? "心跳格式无法识别"
            : beat > DateTime.UtcNow.AddSeconds(30) ? "心跳时间异常"
            : beat < DateTime.UtcNow.AddMinutes(-6) ? "心跳过期"
            : status.Any(line => line.Contains("网络监控未就绪") || line.Contains("网络检测异常")) ? "仅 UDP 监控可用"
            : snapshot is null ? "等待网络采样"
            : version.StartsWith("1.") ? "旧版快照 · 无连续历史" : "已读取监控状态";
        string traffic = status.FirstOrDefault(line => line.StartsWith("应用流量  ")) ?? "";
        string trafficStatus = (parsed.Major, parsed.Minor) switch
        {
            (2, 0) => "软件排行需采集端 2.1",
            (2, 1) when traffic.Contains("软件流量记录失败") => "软件排行写入失败",
            (2, 1) when traffic.Contains("流量统计异常") => "软件流量统计异常",
            (2, 1) when traffic.Contains("权限不足") => "软件流量采集权限不足",
            (2, 1) when traffic.Contains("等待首个事件") => "软件流量等待首个事件",
            (2, 1) when traffic.Contains("有缺样") => "软件流量有缺样",
            (2, 1) when !traffic.Contains("跟踪已启用") => "软件流量采集不可用",
            _ => ""
        };
        return new(snapshot, events, warning ?? label, beat, started, version, trafficStatus);
    }

    private static int Reading(string value) => value switch
    {
        "" or "未测" => 0,
        "超时" or "socket-TimedOut" or "QUIC-ConnectionTimeout" => Code.Timeout,
        "未回包" => Code.NoReply,
        "出口不同" => Code.WrongExit,
        "证书或TLS失败" or "证书指纹不符" => Code.Certificate,
        "系统不支持" => Code.Unsupported,
        _ when value.StartsWith("HTTP-") => Code.HttpError,
        _ when value.EndsWith("ms") && int.TryParse(value.AsSpan(0, value.Length - 2), out int ms) && ms > 0 => ms,
        _ => Code.Failed
    };

    private static Sample? ParseRoute(string line, int interval)
    {
        if (Time(line) is not DateTime at) return null;
        var match = Route.Match(line[TimeLength..]);
        if (!match.Success) return null;
        string Field(int index) => match.Groups[index].Value;
        var core = Field(5) switch { "未监听" => 0, "进程不符" => -2, "未知" => -1, _ => 1 };
        var point = new Sample
        {
            At = at, Interval = interval, Gateway = Reading(Field(1)), Domestic = Reading(Field(2)),
            Ping = Reading(Field(3)), Quic = Reading(Field(4)), Proxy = Reading(Field(6)), Backup = Reading(Field(7)),
            Listener = core, Link = !line.EndsWith("未就绪，或没有 IPv4 地址或网关") && !line.EndsWith("本轮采样异常"),
            Ports = int.TryParse(Field(8), out var count) ? count : -1
        };
        var state = point switch
        {
            _ when line.EndsWith("开机等待 Clash") => Condition.Waiting,
            _ when line.EndsWith("本轮采样异常") => Condition.Unknown,
            { Link: false } => Condition.Unknown,
            { Listener: < 0 } or { Proxy: Code.WrongExit } => Condition.Unknown,
            { Listener: 0 } => Condition.Down,
            { Proxy: 0 } => Condition.Unknown,
            { Business: <= 0, Backup: 0 or Code.HttpError } or { Business: <= 0, Proxy: Code.HttpError } => Condition.Unknown,
            { Business: <= 0 } => Condition.Down,
            { Quic: <= 0 or >= 1000 } or { Domestic: <= 0 } or { Proxy: <= 0 or >= 2500 } => Condition.Partial,
            _ => Condition.Good
        };
        return point with { State = state };
    }

    private static Incident? ReadNetwork(string[] lines)
    {
        if (lines.Length < 3 || lines[0] != "网络监控 · 故障时间线" ||
            Time(lines[2], "首次异常  ") is not DateTime first) return null;
        var delimiter = lines[2].IndexOf("最近记录  ", StringComparison.Ordinal);
        if (delimiter < 0 || Time(lines[2][delimiter..], "最近记录  ") is not DateTime last || last < first) return null;
        var recovery = lines[1].StartsWith("已恢复，完成后续观察")
            ? Time(lines.ElementAtOrDefault(3) ?? "", "最近首次恢复  ") : null;
        if (recovery < first || recovery > last) recovery = null;
        var points = lines.Select(line => ParseRoute(line, 30))
            .OfType<Sample>().Where(x => x.At <= last && (first - x.At).TotalSeconds <= 122)
            .DistinctBy(x => x.At).OrderBy(x => x.At).ToArray();
        var markers = lines.Any(x => x.StartsWith("中间省略 ")) ? "中段有省略，无法还原全部变化。" : "";
        if (lines[1].Contains("服务停止")) markers += "记录因服务停止而结束。";
        if (lines.Any(x => x.Contains("同期出现本机 UDP 告警"))) markers += "同期出现 UDP 告警，时间相近无法证明因果。";
        return Describe(first, recovery, last, points, markers);
    }
    private static bool Anomaly(Sample p) =>
        p.State is Condition.Partial or Condition.Down ||
        p.State == Condition.Unknown && (p.Proxy < 0 || p.Listener == -2 || p.Link && p.Listener == -1 && p.Domestic != 0 ||
            !p.Link && p.Listener >= 0);

    private static bool Gap(Sample before, Sample current) =>
        !current.Follows(before);

    // A new fault within the recovery watch belongs to the same episode.
    // A service gap ends the evidence chain, never implying a successful recovery.
    public static List<Incident> Build(IReadOnlyList<Sample> samples)
    {
        var events = new List<Incident>();
        int start = -1, firstOk = -1, previous = -1, context = 0;
        void Close(int through, bool confirmed)
        {
            if (start < 0) return;
            var points = new Sample[through - context + 1];
            for (int n = context; n <= through; n++) points[n - context] = samples[n];
            var note = !confirmed && firstOk >= 0 ? "已见恢复样本，仍待观察。" : "";
            events.Add(Describe(samples[start].At, confirmed ? samples[firstOk].At : null, samples[through].At, points, note));
            start = firstOk = -1;
        }
        for (int i = 0; i < samples.Count; i++)
        {
            var p = samples[i];
            bool bad = Anomaly(p);
            if (previous >= 0 && (p.At < samples[previous].At || Gap(samples[previous], p) || !p.Observed && !bad))
            {
                Close(previous, false);
                context = i;
                previous = -1;
            }
            if (!p.Observed && !bad) { context = i + 1; continue; }
            if (bad)
            {
                if (start < 0)
                {
                    start = i;
                    while (context < i && (p.At - samples[context].At).TotalSeconds > 121) context++;
                }
                firstOk = -1;
            }
            else if (start >= 0)
            {
                if (firstOk < 0) firstOk = i;
                else if ((p.At - samples[firstOk].At).TotalSeconds >= 30) Close(i, true);
            }
            previous = i;
        }
        if (start >= 0) Close(previous, false);
        return events;
    }

    private sealed record Diagnosis(string Kind, string Title, string Check);
    private static Diagnosis Diagnose(Sample p)
    {
        if (p.Proxy == Code.WrongExit) return new("出口", "代理出口与预期不符", "核对当前节点和代理规则，切换节点会改变出口。");
        if (p.Listener == -2) return new("核心", "代理端口由其他进程监听", "核对 Clash 监听端口与进程归属。");
        if (p.Business <= 0 && (p.Proxy == Code.HttpError || p.Backup == Code.HttpError))
            return new("代理", "检测站返回异常状态", "服务器已回包，需对照站点策略，不能单凭 HTTP 状态判断断网。");
        if (p.State == Condition.Unknown && p.Proxy < 0 && p.Backup == 0)
            return new("代理", "主站失败，备用站未测", "缺少备用对照，请核对其他站点。");
        if (!p.Link && p.Listener >= 0 && p.Domestic == 0 && p.Quic == 0 && p.Proxy == 0)
            return new("网卡", "本机链路或 IPv4 网关未就绪", "检查物理网卡、网络连接和默认网关。");
        if (p.State == Condition.Unknown) return new("其他", "探测条件不足", "核对监听读取权限与采样状态。");
        if (p.Listener == 0 && p.Proxy == 0) return new("核心", "Clash 端口未监听", "检查核心运行状态、启动顺序和本地端口。");
        if (p.Quic == Code.Certificate) return new("QUIC", "QUIC 证书校验未通过", "与节点配置核对证书。此项不代表整条线路中断。");
        if (p.Business <= 0 && p.Domestic < 0 && p.Quic < 0)
            return p.Gateway < 0
                ? new("网关", "网关未响应，多路探测失败", "从本机链路和路由器开始排查，再对照其他设备。")
                : new("线路", "国内与海外探测同时异常", "检查本机网络负载，使用其他设备核对上游可达性。");
        if (p.Quic == Code.Timeout && p.Proxy == Code.Timeout && p.Backup == Code.Timeout)
            return new("线路", "QUIC 与主备代理均超时", "核对同一时段的线路和节点记录，无法仅凭本机定位故障端。");
        if (p.Business <= 0 && p.Quic > 0)
            return new("代理", "QUIC 正常，代理访问失败", "检查代理规则、会话和出口，握手成功不代表业务可用。");
        if (p.Business <= 0 && p.Quic < 0)
            return new("线路", "QUIC 和代理请求均异常", "对照国内直连、其他线路和服务端日志。");
        if (p.Proxy < 0 && p.Backup > 0) return new("代理", "主站异常，备用站可用", "复测主站和站点策略。备用站未核对出口。");
        if (p.Quic < 0) return new("QUIC", "独立握手异常，代理仍可用", "检查 UDP 443 可达性及系统 QUIC 支持。");
        if (p.Domestic < 0) return new("国内", "国内直连对照失败", "对照其他国内 TCP 站点，单一对照失败不能定位运营商。");
        if (p.Quic >= 1000 || p.Proxy >= 2500) return new("慢响应", "握手或代理响应偏慢", "对照同时段的带宽、网关和其他站点。");
        if (p.Business > 0 && (p.Gateway < 0 || p.Ping < 0)) return new("Ping", "Ping 缺样，业务仍通", "核对后续 TCP 和代理结果，未回包不能判定掉线。");
        return new("其他", "监控发现异常", "核对前后样本和采集状态。");
    }

    private static string Metric(int value) => value switch
    {
        > 0 => $"{value} ms", 0 => "未测", Code.NoReply => "未回包", Code.Timeout => "超时",
        Code.WrongExit => "出口不符", Code.Certificate => "证书异常", Code.Unsupported => "不支持",
        Code.HttpError => "HTTP 异常", _ => "失败"
    };

    private static string Show(Sample s) =>
        $"{s.At.ToLocalTime():HH:mm:ss}  网关 {Metric(s.Gateway)} · 国内 {Metric(s.Domestic)} · VPS Ping {Metric(s.Ping)} · QUIC {Metric(s.Quic)} · 代理 {Metric(s.Proxy)}" +
        (s.Backup == 0 ? "" : $" · 备用 {Metric(s.Backup)}") + (s.Ports < 0 ? "" : $" · UDP {s.Ports}");

    private static Incident Describe(DateTime start, DateTime? recovery, DateTime last,
        IReadOnlyList<Sample> points, string note = "")
    {
        var relevant = points.Where(x => x.At >= start && x.At <= (recovery ?? last)).ToArray();
        var impaired = relevant.Where(Anomaly).ToArray();
        var main = impaired.FirstOrDefault(x => x.State == Condition.Down)
            ?? impaired.FirstOrDefault() ?? relevant.FirstOrDefault();
        var diagnosis = main is null ? new Diagnosis("其他", "缺少异常明细", "核对服务日志和采样时间。") : Diagnose(main);
        var detail = new StringBuilder();
        var span = (recovery ?? last) - start;
        int episodes = 0;
        bool inBad = false;
        foreach (var p in relevant)
        {
            if (Anomaly(p) && !inBad) episodes++;
            inBad = Anomaly(p);
        }
        string character = episodes > 1 ? "反复波动" : impaired.Length == 1 ? "单轮异常"
            : span.TotalMinutes >= 3 ? "持续异常" : "异常观察";
        string conclusion = recovery is null ? "恢复未确认" : $"首次恢复 {recovery.Value.ToLocalTime():MM-dd HH:mm:ss} · 已完成观察";
        detail.AppendLine($"{character} · {conclusion}");
        if (recovery.HasValue) detail.AppendLine($"首个异常至恢复约 {span.TotalSeconds:N0} 秒，含可能的短暂恢复。");
        if (note.Length > 0) detail.AppendLine(note);
        if (points.LastOrDefault(s => s.At < start) is { } pre) detail.AppendLine("事前  " + Show(pre));
        if (main != null) detail.AppendLine("现场  " + Show(main));
        if (points.LastOrDefault() is { } after && after.At > start && main?.At != after.At)
            detail.AppendLine("后续  " + Show(after));
        (int Ms, string Metric, DateTime At) slow = (0, "", default);
        foreach (var point in relevant)
        {
            void Consider(int ms, string label)
            {
                if (ms > slow.Ms) slow = (ms, label, point.At);
            }
            Consider(point.Gateway, "网关"); Consider(point.Domestic, "国内"); Consider(point.Ping, "VPS Ping");
            Consider(point.Quic, "QUIC"); Consider(point.Proxy, "代理"); Consider(point.Backup, "备用");
        }
        if (slow.Ms != 0) detail.AppendLine($"记录内最长单项  {slow.At.ToLocalTime():HH:mm:ss} · {slow.Metric} {slow.Ms} ms（仅含成功值）");
        if (impaired.Length > 0)
        {
            var types = impaired.Select(x => Diagnose(x).Title).Distinct().Take(4).ToArray();
            detail.AppendLine("实测  " + string.Join(" / ", types));
        }
        if (!note.Contains("同期出现 UDP 告警") && relevant.Any(x => x.UdpAlarm))
            detail.AppendLine("同期出现 UDP 告警，时间相近无法证明因果。");
        detail.AppendLine("现象可信度  " + (impaired.Length >= 2 ? "较高，多轮复现。" : "有限，样本较少。"));
        detail.Append("下一步  ").Append(diagnosis.Check).Append(" 服务端资源及重启原因未知。");
        return new(start, recovery, last, diagnosis.Kind, diagnosis.Title, detail.ToString(), points);
    }
    private static Incident? ReadUdp(string[] lines)
    {
        if (lines.Length < 2 || lines[0] != "UDP 端口监控  ·  本机异常现场") return null;
        int index = lines[1].IndexOf("开始记录 ", StringComparison.Ordinal);
        if (index < 0 || Time(lines[1][index..], "开始记录 ") is not DateTime opened) return null;

        DateTime? first = null;
        var points = new List<Sample>();
        var roles = new List<string>();
        var owners = new List<string>();
        bool system = false, request = false, binding = false, incomplete = false, reused = false;
        var identities = new Dictionary<string, string>();
        string LocalIdentity(string text)
        {
            var match = Identity.Match(text);
            if (!match.Success) return "身份未核实";
            var pid = match.Groups[1].Value;
            if (pid is "0" or "4") return "系统上下文，申请程序未知";
            string birth = match.Groups[2].Value;
            if (match.Value.Contains("PID 已复用") || birth != "" && identities.TryGetValue(pid, out var seen) && seen != birth)
                reused = true;
            if (birth != "") identities[pid] = birth;
            var sequence = RequestId.Match(text).Groups[1].Value;
            return match.Value + (birth == "" ? "（启动未核实）" : "") + (sequence == "" ? "" : " · 序列 " + sequence);
        }
        foreach (string line in lines.Skip(2))
        {
            if (Time(line) is DateTime at)
            {
                var value = line[TimeLength..];
                if (value.StartsWith("  系统 Tcpip 4266") || value.StartsWith("  ETW ") || value.StartsWith("  占用预警"))
                {
                    first ??= at;
                    system |= value.StartsWith("  系统 Tcpip 4266");
                    bool failed = value.StartsWith("  ETW 1519");
                    bool context = value.StartsWith("  ETW 1394");
                    request |= failed;
                    binding |= context;
                    if (failed || context)
                    {
                        string marker = failed ? "申请进程 " : "事件上下文 ";
                        int offset = value.IndexOf(marker, StringComparison.Ordinal);
                        var who = offset < 0 ? "身份未核实" : LocalIdentity(value[(offset + marker.Length)..]);
                        if (roles.Count < 8) roles.Add($"{at.ToLocalTime():HH:mm:ss}  {marker}{who}");
                    }
                    continue;
                }
                var counts = PortCounts.Match(value);
                if (!counts.Success || !int.TryParse(counts.Groups[1].Value, out int v4) ||
                    !int.TryParse(counts.Groups[2].Value, out int v6) || v4 > 16384 || v6 > 16384) continue;
                var invalid = value.Contains("读取错误");
                incomplete |= invalid;
                points.Add(new Sample { At = at, Interval = 1, Ports = invalid ? -1 : v4 + v6 });
            }
            else if (owners.Count < 8 && Top.Match(line) is { Success: true } peak)
                owners.Add($"峰值 {peak.Groups[1].Value}  " + LocalIdentity(peak.Groups[2].Value));
        }
        if (!first.HasValue) return null;
        var start = first.Value;
        var last = points.Count == 0 ? opened : points.Max(p => p.At);
        if (last < start) last = start;
        var peakPorts = points.Where(p => p.Ports >= 0).MaxBy(p => p.Ports);
        bool nearby = points.Any(p => p.Ports >= 0 && Math.Abs((p.At - start).TotalSeconds) <= 5);
        var detail = new StringBuilder();
        if (system) detail.AppendLine("系统 Tcpip 4266 不提供责任进程。");
        if (request) detail.AppendLine("ETW 1519 记录到 UDP 端口申请失败。");
        if (binding) detail.AppendLine("ETW 1394 记录的是绑定失败时的执行上下文。");
        if (peakPorts != null) detail.AppendLine($"观察窗口临时端口峰值 {peakPorts.Ports} · {peakPorts.At.ToLocalTime():HH:mm:ss}，IPv4 和 IPv6 分开去重。");
        if (incomplete) detail.AppendLine("部分采样不完整，已忽略缺失读数。");
        if (reused) detail.AppendLine("存在 PID 复用，不得合并身份。");
        detail.AppendLine(nearby ? "占用排行仅供对照，申请失败者可能不同。" : "事发附近没有完整采样，占用者未知。");
        detail.AppendLine("原因可信度有限，记录结束不代表已恢复。");
        detail.Append("下一步  对照申请失败事件、进程启动时间和序列，检查是否持续大量申请。");
        var title = request ? "UDP 端口申请失败" : binding ? "UDP 端口绑定失败" : system ? "UDP 系统告警" : "UDP 端口占用预警";
        return new(start, null, last, "UDP", title, detail.ToString(), points.OrderBy(x => x.At).ToArray(), true)
        {
            LocalDetail = string.Join(Environment.NewLine, roles.Concat(owners))
        };
    }

    // Only the event interval can establish identity. Two minutes of overlapping
    // pre-event context in separate files are not evidence of one shared outage.
    public static List<Incident> Merge(IEnumerable<Incident> logged, IEnumerable<Incident> derived)
    {
        var result = new List<Incident>();
        foreach (var group in logged.Concat(derived).GroupBy(x => x.IsUdp))
        {
            Incident? current = null;
            foreach (var next in group.OrderBy(x => x.Start).ThenByDescending(x => x.Last))
            {
                // Journal stamps have millisecond precision; history records retain ticks.
                if (current is null || (next.Start.Ticks / TimeSpan.TicksPerMillisecond != current.Start.Ticks / TimeSpan.TicksPerMillisecond &&
                    (next.IsUdp || next.Start >= (current.Recovery ?? current.Last))))
                {
                    if (current != null) result.Add(current);
                    current = next;
                    continue;
                }
                if (next.IsUdp || next.Traffic == null && next.TrafficWarning.Length == 0 && current.Last == next.Last && current.Recovery == next.Recovery &&
                    current.Points.SequenceEqual(next.Points)) continue;
                var points = current.Points.Concat(next.Points)
                    .OrderByDescending(x => x.Up >= 0 || x.FirstByte != 0 || x.At.Ticks % TimeSpan.TicksPerMillisecond != 0)
                    .DistinctBy(x => x.At.Ticks / TimeSpan.TicksPerMillisecond).OrderBy(x => x.At).ToArray();
                var latest = current.Last >= next.Last ? current : next;
                var confirmed = current.Recovery is DateTime earlier && next.Recovery is DateTime later
                    ? (earlier > later ? earlier : later)
                    : current.Recovery ?? next.Recovery;
                if (confirmed.HasValue && points.Any(p => p.At > confirmed && Anomaly(p)))
                    confirmed = null;
                var attached = current.Traffic ?? next.Traffic;
                current = Describe(current.Start, confirmed, latest.Last, points) with
                {
                    Traffic = attached,
                    TrafficWarning = current.TrafficWarning.Length > 0 ? current.TrafficWarning : next.TrafficWarning
                };
            }
            if (current != null) result.Add(current);
        }
        var udp = result.Where(x => x.IsUdp).ToArray();
        for (int i = 0; i < result.Count && udp.Length > 0; i++)
        {
            var e = result[i];
            if (e.IsUdp || e.Detail.Contains("UDP 告警")) continue;
            if (udp.Any(alert => (alert.Start - e.Start).TotalSeconds >= -30 && (alert.Start - e.Last).TotalSeconds <= 30))
                result[i] = e with { Detail = e.Detail + "\n前后 30 秒内有 UDP 告警，时间相近无法证明因果。" };
        }
        return result.OrderByDescending(x => x.Start).ToList();
    }
}
