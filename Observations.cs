using System.ComponentModel;
using System.IO;
using System.ServiceProcess;
using LensData;

namespace NetworkLens;

internal sealed record Overview(DateTime? First, Sample? Latest, List<Sample> History, List<Incident> Events,
    string Service, string Note, bool Live, bool Legacy, bool Demo = false);

internal static class Observations
{
    private static readonly string Root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "UdpPortWatch");
    private static readonly DailyHistory History = new();

    internal static Overview Read(DateTime now)
    {
        if (App.Demo) return DemoData.Create(now);
        var (service, running) = ServiceState();
        try
        {
            var evidence = Evidence.Read(Root);
            var (first, points, dropped, warning) = History.Read(Root, now);
            bool legacy = evidence.Version.StartsWith("1.", StringComparison.Ordinal) || evidence.Version.StartsWith("v1.");
            bool supported = legacy || evidence.Version.TrimStart('v') is "2.0" or "2.0.0" or "2.1" or "2.1.0";
            var snapshot = evidence.Snapshot;
            var recent = points.LastOrDefault();
            if (legacy || recent == null) recent = snapshot;
            if (evidence.Status == "联网采样已暂停" && recent?.State != Condition.Paused)
                recent = new Sample { At = evidence.Heartbeat ?? now, State = Condition.Paused };
            var events = Evidence.Merge(evidence.Incidents, Evidence.Build(points));
            bool fresh = recent != null && recent.At <= now &&
                now - recent.At < TimeSpan.FromSeconds(legacy ? 380 : Math.Max(100, recent.Interval * 2 + 25));
            string note = !running ? service : !supported ? (string.IsNullOrEmpty(evidence.Version) ? evidence.Status : "服务版本不兼容") :
                legacy ? "1.x 仅保存异常窗口，正常时段没有连续样本" :
                first == null ? "等待首批连续采样" : "连续监控";
            if (running && evidence.Status is not ("已读取监控状态" or "旧版快照 · 无连续历史"))
                note = evidence.Status;
            if (recent?.State == Condition.Paused && running) note = "联网采样已暂停 · UDP 监控继续运行";
            if (dropped > 0) note += $" · 已跳过 {dropped} 个不完整记录";
            if (warning.Length > 0) note += " · " + warning;
            if (running && evidence.TrafficStatus.Length > 0) note += " · " + evidence.TrafficStatus;
            if (running && supported && !fresh && recent != null && recent.State != Condition.Paused) note += " · 数据过期";
            if (evidence.Status is "仅 UDP 监控可用" or "心跳过期" or "心跳时间异常" or "心跳格式无法识别") fresh = false;
            return new(first, recent, points, events, service + (supported ? "  v" + evidence.Version.TrimStart('v') : ""),
                note, running && supported && fresh, legacy);
        }
        catch (UnauthorizedAccessException) { return Empty(service, "监控目录读取权限不足"); }
        catch (InvalidDataException) { return Empty(service, "记录格式不兼容或文件损坏"); }
        catch (IOException) { return Empty(service, "监控数据暂时无法读取"); }
        catch (System.Security.SecurityException) { return Empty(service, "监控目录读取权限不足"); }
    }

    internal static Overview Empty(string service, string note) => new(null, null, [], [], service, note, false, false);

    private static (string Label, bool Running) ServiceState()
    {
        try
        {
            using var controller = new ServiceController("UdpPortWatch");
            return controller.Status switch
            {
                ServiceControllerStatus.Running => ("服务运行中", true),
                ServiceControllerStatus.Paused => ("服务已暂停", false),
                ServiceControllerStatus.Stopped => ("服务已停止", false),
                _ => ("服务正在切换状态", false)
            };
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or UnauthorizedAccessException)
        {
            return (ex.GetBaseException() as Win32Exception)?.NativeErrorCode switch
            {
                1060 => ("未安装监控服务", false),
                5 => ("查询服务权限不足", false),
                _ => ("无法确认服务状态", false)
            };
        }
    }
}

// Keep immutable past days in memory. Check metadata on refresh; only decode slots that changed.
internal sealed class DailyHistory
{
    private sealed record Day(long Length, DateTime Stamp, List<Sample> Rows, int Dropped);
    private readonly Dictionary<DateTime, Day> cache = [];
    private string? previousRoot;
    public (DateTime? First, List<Sample> Rows, int Dropped, string Warning) Read(string root, DateTime now)
    {
        if (previousRoot != root) { cache.Clear(); previousRoot = root; }
        var start = now.Date.AddDays(1 - HistoryStore.Days);
        var points = new List<Sample>();
        int dropped = 0;
        string warning = "";
        DateTime? first = null;
        var folder = Path.Combine(root, "history-v2");
        try
        {
            first = HistoryStore.FirstUtc(root);
        }
        catch (InvalidDataException) { warning = "首采标记或历史格式异常"; }
        if (!Directory.Exists(folder)) { cache.Clear(); return (first, points, 0, warning); }
        if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0 ||
            (File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0)
            return (first, points, 0, "监控目录异常");
        foreach (var old in cache.Keys.Where(d => d < start || d > now.Date).ToArray()) cache.Remove(old);
        for (var date = start; date <= now.Date; date = date.AddDays(1))
        {
            int slot = (int)(date.Ticks / TimeSpan.TicksPerDay % HistoryStore.Days);
            var file = new FileInfo(Path.Combine(folder, $"slot-{slot:00}.nlh"));
            if (!file.Exists) { cache.Remove(date); continue; }
            try
            {
                if ((file.Attributes & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException();
                using var access = file.Open(FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (!cache.TryGetValue(date, out var day) || day.Length != file.Length || day.Stamp != file.LastWriteTimeUtc || day.Dropped > 0)
                {
                    var rows = HistoryStore.Read(root, date, date.AddDays(1), out int invalid);
                    cache[date] = day = new Day(file.Length, file.LastWriteTimeUtc, rows, invalid);
                }
                dropped += day.Dropped;
                if (day.Rows.Count > 0 && day.Rows[^1].At > now) points.AddRange(day.Rows.TakeWhile(s => s.At <= now));
                else points.AddRange(day.Rows);
            }
            catch (InvalidDataException) { cache.Remove(date); warning = "部分历史格式不兼容或损坏"; }
            catch (UnauthorizedAccessException) { cache.Remove(date); warning = "部分历史读取权限不足"; }
            catch (IOException) { cache.Remove(date); warning = "部分历史暂不可读"; }
        }
        return (first, points, dropped, warning);
    }
}

internal static class Measurement
{
    public static string Timing(int ms) => ms switch
    {
        > 0 => $"{ms:N0} ms", Code.Timeout => "超时", Code.NoReply => "未回包", Code.WrongExit => "出口不符",
        Code.Certificate => "证书异常", Code.Unsupported => "不支持", Code.HttpError => "HTTP 受限", 0 => "未测", _ => "失败"
    };
    public static string Speed(long value) => value switch
    {
        < 0 => "—", >= 1048576 => $"{value / 1048576d:0.#} MiB/s", >= 1024 => $"{value / 1024d:0.#} KiB/s", _ => $"{value} B/s"
    };
    public static string Duration(double seconds) => seconds switch
    {
        >= 3600 => $"{(int)(seconds / 3600)} 小时 {(int)(seconds % 3600 / 60)} 分",
        >= 60 => $"{(int)(seconds / 60)} 分 {(int)(seconds % 60)} 秒",
        _ => $"{seconds:0} 秒"
    };
    public static string State(Sample s) => s.State switch
    {
        Condition.Paused => "联网采样已暂停", Condition.Stopped => "监控停止", Condition.Waiting => "等待代理启动",
        Condition.Sleep => "系统休眠", Condition.Shutdown => "系统关机", Condition.Recovering => "恢复观察中",
        _ when s.Proxy == Code.WrongExit => "出口不符",
        _ when s.LinkMissing => "物理链路未就绪",
        _ when s.Listener == 0 => "代理未监听",
        _ when s.Listener == -2 => "监听进程不符",
        Condition.Unknown => "状态未知",
        _ when s.State == Condition.Down && s.Quic > 0 => "代理请求失败",
        Condition.Down => "业务探测异常",
        _ when s.Proxy <= 0 && s.Backup > 0 => "备用站可用",
        Condition.Partial => "部分探测异常",
        _ when s.Ping < 0 || s.Gateway < 0 => "业务可用 · Ping 缺样",
        _ => "业务可用"
    };
    public static bool Contiguous(Sample a, Sample b) => b.Follows(a);
}

internal sealed record PeriodStats(double Coverage, double? Availability, double Downtime, int? Median, int? P95,
    int? Jitter, int Timeouts, int MissingPings, int Episodes)
{
    // Left-held intervals, clipped at both ends of the selected range. Missing time is excluded.
    internal static PeriodStats Calculate(IReadOnlyList<Sample> rows, DateTime from, DateTime until)
    {
        double covered = 0, down = 0;
        var delays = new List<(int Value, double Weight)>();
        var changes = new List<(int Value, double Weight)>();
        int timeouts = 0, noReply = 0, episodes = 0;
        Sample? preceding = null;
        DateTime? recovered = null;
        bool inEpisode = false;
        foreach (var s in rows)
        {
            if (s.At >= until) break;
            if (s.At >= from)
            {
                if (s.Proxy == Code.Timeout || s.Backup == Code.Timeout) timeouts++;
                if (s.Gateway == Code.NoReply || s.Ping == Code.NoReply) noReply++;
            }
            if (preceding != null && !Measurement.Contiguous(preceding, s)) { inEpisode = false; recovered = null; }
            if (!s.Observed || s.Proxy == Code.WrongExit || s.State != Condition.Down && s.Business <= 0)
            {
                preceding = null;
                inEpisode = false;
                recovered = null;
                continue;
            }
            if (s.State == Condition.Down)
            {
                if (!inEpisode && s.At >= from) episodes++;
                inEpisode = true;
                recovered = null;
            }
            else if (inEpisode)
            {
                recovered ??= s.At;
                if (s.At - recovered >= TimeSpan.FromSeconds(30)) { inEpisode = false; recovered = null; }
            }
            preceding = s;
        }
        for (int i = 0; i < rows.Count; i++)
        {
            var s = rows[i];
            if (s.At >= until) break;
            if (!s.Observed || s.Proxy == Code.WrongExit || s.State != Condition.Down && s.Business <= 0) continue;
            var end = s.At.AddSeconds(s.Interval);
            if (i + 1 < rows.Count)
            {
                var next = rows[i + 1];
                if (next.At < end || Measurement.Contiguous(s, next)) end = next.At;
            }
            var begin = s.At > from ? s.At : from;
            var seconds = ((end < until ? end : until) - begin).TotalSeconds;
            if (seconds <= 0) continue;
            covered += seconds;
            if (s.State == Condition.Down) { down += seconds; continue; }
            delays.Add((s.Business, seconds));
            if (i > 0 && rows[i - 1] is { Observed: true, Business: > 0 } before && before.At >= from
                && Measurement.Contiguous(before, s) && (before.Proxy > 0) == (s.Proxy > 0))
                changes.Add((Math.Abs(before.Business - s.Business), seconds));
        }
        delays.Sort();
        changes.Sort();
        return new(covered / Math.Max(1, (until - from).TotalSeconds), covered > 0 ? 1 - down / covered : null,
            down, Quantile(delays, .5), Quantile(delays, .95), Quantile(changes, .5), timeouts, noReply, episodes);
    }

    private static int? Quantile(List<(int Value, double Weight)> values, double q)
    {
        if (values.Count == 0) return null;
        var target = q * values.Sum(x => x.Weight);
        foreach (var (value, weight) in values)
        {
            target -= weight;
            if (target <= 0) return value;
        }
        return values[^1].Value;
    }
}
