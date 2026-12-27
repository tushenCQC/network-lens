using System.ComponentModel;

namespace NetworkLens;

internal sealed record StageTiming(string Name, string Reading, double Share, bool HasTiming, string Hint);

internal sealed class SiteReading(Site site, string group) : INotifyPropertyChanged
{
    private string pending = "待测";
    private ProbeResult? result;
    public event PropertyChangedEventHandler? PropertyChanged;

    public string Name => site.Name;
    public string Host => site.Host;
    public string Group => group;
    public bool HasResult => result is not null;
    public bool IsRunning => result is null && pending == "测试中";
    public string AccessibleName => result?.ConnectionMs is not null ? $"{Name}，{State}，{ListReading}" : $"{Name}，{State}";
    public string State => result?.State switch
    {
        "已连接 · 访问受限" => "访问受限",
        "连接延迟较高" => "高延迟",
        "已建连 · HTTP 失败" => "HTTP 失败",
        "连接不稳定" => "不稳定",
        "连接正常" => "已连接",
        { } other => other,
        _ => pending
    };
    public string ListReading => result switch
    {
        null => pending,
        { ConnectionMs: double ms } => WithUnit(ms),
        _ => result.Error.Contains("超时", StringComparison.Ordinal) ? "超时" : "失败"
    };
    public string DotColor => result?.Color ?? (IsRunning ? "#69E8B5" : "#727980");
    public string Total => WithUnit(result?.TotalMs);
    public string HttpStatus => result?.HttpStatus?.ToString() ?? "—";
    public string Samples => result?.Samples ?? "—";
    public string Route => result?.Route ?? "—";
    public string FirstByte => WithUnit(result?.FirstByteMs);
    public string AddressSupport => $"本机协议栈　IPv4 {(System.Net.Sockets.Socket.OSSupportsIPv4 ? "支持" : "不可用")} · IPv6 {(System.Net.Sockets.Socket.OSSupportsIPv6 ? "支持" : "不可用")}";
    public string Error => result?.Error ?? "";
    public bool HasError => Error.Length > 0;
    public string Resolution => result switch
    {
        { ViaProxy: true } => "代理端解析",
        { ResolvedAddresses.Length: > 0 } direct => string.Join("    ", direct.ResolvedAddresses),
        _ => "—"
    };

    public StageTiming[] Stages =>
    [
        result?.ViaProxy == true
            ? Stage("DNS", null, $"目标域名由代理解析。本机解析代理地址用时 {WithUnit(result.DnsMs)}。", "代理解析")
            : Stage("DNS", result?.DnsMs, "本机解析站点域名的时间（含系统缓存）。"),
        Stage("TCP", result?.TcpMs, "建立到目标或系统代理的 TCP 连接。"),
        Stage("CONNECT", result?.TunnelMs, "HTTP 代理建立目标隧道的时间。"),
        Stage("TLS", result?.TlsMs, "与目标站点进行 TLS 握手的时间。"),
        Stage("首字节", result?.FirstByteMs, "发起请求到收到第一个响应字节，已包含在 HTTP 耗时内。"),
        Stage("HTTP", result?.HttpMs, "从发起请求到响应头完成（包括等待首字节）。")
    ];

    private StageTiming Stage(string name, double? value, string hint, string? text = null)
    {
        var share = value.HasValue && result?.TotalMs is > 0
            ? Math.Clamp(value.Value / result.TotalMs.Value, 0, 1)
            : 0;
        return new(name, text ?? WithUnit(value), share, value.HasValue, hint);
    }

    private static string WithUnit(double? value) => value switch
    {
        null => "—",
        > 0 and < 0.1 => "<0.1 ms",
        < 10 => value.Value.ToString("0.#") + " ms",
        _ => value.Value.ToString("N0") + " ms"
    };

    public void SetPending(string state)
    {
        pending = state;
        result = null;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
    }

    public void Complete(ProbeResult measured)
    {
        result = measured;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
    }
}
