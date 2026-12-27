using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NetworkLens;

internal sealed record ComparisonOptions(bool Proxy, bool Reuse, int Lanes, int Megabytes, string Label)
{
    [JsonIgnore]
    public string Summary => $"{(Proxy ? "系统代理" : "直连")} · {(Reuse ? "复用" : "冷连接")} · {Lanes} 路 · {(Megabytes == 0 ? "小请求" : Megabytes + " MB")}";
}

internal sealed record ComparisonResult(DateTimeOffset At, ComparisonOptions Options, double IdleMs, double? LoadedMs,
    double? OneMs, double? EightMs, double RoundMs, int? ReusedLanes)
{
    [JsonIgnore] public string Title => $"{At.ToLocalTime():MM-dd HH:mm:ss}   {Options.Summary}   {Options.Label}";
    [JsonIgnore] public string Latency => $"空闲 {IdleMs:N0} ms   ·   负载 {(LoadedMs is double t ? $"{t:N0} ms" : "—")}";
    [JsonIgnore] public string Timing => Options.Megabytes == 0
        ? $"小请求 {RoundMs:N0} ms"
        : $"首 1 MB {OneMs:N0} ms" + (EightMs is double t ? $"   ·   8 MB {t:N0} ms" : "") +
          $"   ·   {Options.Megabytes * 8000d / RoundMs:N1} Mbps";
    [JsonIgnore] public string Reuse => ReusedLanes is int count ? $"复用成功 {count}/{Options.Lanes}" : "独立新连接";
}

// Only the user-initiated comparison can run this code. There is no background transfer.
internal static class ManualComparison
{
    internal const int Megabyte = 1_000_000;
    internal const int TimeoutSeconds = 45;
    private const string Host = "speed.cloudflare.com";
    private static readonly Uri Target = new($"https://{Host}/__down");

    public static async Task<ComparisonResult> Run(ComparisonOptions options, IProgress<int> progress, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(TimeoutSeconds));
        Uri? proxy = null;
        if (options.Proxy)
        {
            proxy = await Task.Run(() => NetworkChecks.SystemProxy().GetProxy(Target), limit.Token).WaitAsync(limit.Token);
            if (proxy is null || proxy == Target || proxy.Scheme != "http" || !proxy.IsLoopback || proxy.UserInfo.Length != 0)
                throw new InvalidOperationException("需要启用本机 HTTP 系统代理，且测速站点不能被绕过。");
        }
        return await Measure(options, () => new Lane(proxy), progress, limit.Token);
    }

    internal static async Task<ComparisonResult> Measure(ComparisonOptions options, Func<Lane> connect,
        IProgress<int> progress, CancellationToken token)
    {
        if (options.Lanes is not (1 or 4) || options.Megabytes is not (0 or 1 or 8))
            throw new ArgumentOutOfRangeException(nameof(options));

        // Baseline and load use the same dedicated, warmed-up one-byte request path.
        using var control = connect();
        await control.Probe(token);
        var idle = new double[3];
        for (int i = 0; i < idle.Length; i++) idle[i] = await control.Probe(token);
        Array.Sort(idle);

        using var group = CancellationTokenSource.CreateLinkedTokenSource(token);
        var lanes = Enumerable.Range(0, options.Lanes).Select(_ => connect()).ToArray();
        try
        {
            if (options.Reuse)
                await Task.WhenAll(lanes.Select(lane => lane.Probe(group.Token)));
            int[] initialConnections = lanes.Select(lane => lane.Connections).ToArray();
            var size = options.Megabytes * Megabyte;
            var timer = Stopwatch.StartNew();
            var meter = new TransferMeter(timer, progress);
            async Task Transfer(Lane lane)
            {
                try { await lane.Download(size == 0 ? 1 : size / lanes.Length, meter.Add, group.Token); }
                catch { group.Cancel(); throw; }
            }

            var transfer = Task.WhenAll(lanes.Select(Transfer));
            var load = size == 0 ? null : MonitorLoad(control, meter, transfer, group.Token);
            try
            {
                await transfer;
                timer.Stop();
            }
            finally
            {
                group.Cancel();
                if (load is not null) await load;
            }
            token.ThrowIfCancellationRequested();
            var expected = size == 0 ? lanes.Length : size;
            if (meter.Bytes != expected) throw new InvalidDataException("响应字节数与预期不符。");
            int? reused = options.Reuse ? lanes.Where((lane, i) => lane.Connections == initialConnections[i]).Count() : null;
            return new(DateTimeOffset.UtcNow, options, idle[1], load is null ? null : await load,
                meter.OneMs, meter.EightMs, Math.Max(0.001, timer.Elapsed.TotalMilliseconds), reused);
        }
        finally
        {
            foreach (var lane in lanes) lane.Dispose();
        }
    }

    private static async Task<double?> MonitorLoad(Lane control, TransferMeter meter, Task transfer, CancellationToken token)
    {
        var readings = new List<double>();
        try
        {
            await meter.Started.Task.WaitAsync(token);
            while (!transfer.IsCompleted && readings.Count < 24)
            {
                var latency = await control.Probe(token);
                if (!transfer.IsCompleted) readings.Add(latency);
                await Task.Delay(350, token);
            }
        }
        catch (Exception e) when (e is OperationCanceledException or IOException or HttpRequestException)
        {
            // A short transfer or a failed control request is missing data, never zero latency.
        }
        if (readings.Count == 0) return null;
        readings.Sort();
        return readings[readings.Count / 2];
    }

    private sealed class TransferMeter(Stopwatch timer, IProgress<int> progress)
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Bytes { get; private set; }
        public double? OneMs { get; private set; }
        public double? EightMs { get; private set; }
        private readonly Lock sync = new();
        public void Add(int count)
        {
            lock (sync)
            {
                var previous = Bytes;
                Bytes += count;
                if (previous == 0) Started.TrySetResult();
                if (Bytes >= Megabyte) OneMs ??= timer.Elapsed.TotalMilliseconds;
                if (Bytes >= 8 * Megabyte) EightMs ??= timer.Elapsed.TotalMilliseconds;
                if (Bytes / 100_000 != previous / 100_000) progress.Report(Bytes);
            }
        }
    }

    // The direct path resolves once and connects to the vetted address itself.
    internal static bool PublicDestination(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        var bytes = address.GetAddressBytes();
        if (bytes.Length == 16)
        {
            if ((bytes[0] & 0xe0) != 0x20) return false;
            if (bytes[0] == 0x20 && bytes[1] == 0x02) return false; // 6to4
            if (bytes[0] == 0x20 && bytes[1] == 0x01 &&
                (bytes[2] < 2 || (bytes[2] == 0x0d && bytes[3] == 0xb8))) return false;
            if (bytes[0] == 0x3f && bytes[1] == 0xff && bytes[2] < 0x10) return false; // documentation
            return true;
        }
        return bytes switch
        {
            [0 or 10 or 127 or >= 224, ..] => false,
            [100, >= 64 and <= 127, ..] or [169, 254, ..] or [172, >= 16 and <= 31, ..] => false,
            [192, 0, 0 or 2, _] or [192, 168, ..] or [192, 88, 99, _] => false,
            [198, 18 or 19, ..] or [198, 51, 100, _] or [203, 0, 113, _] => false,
            _ => true
        };
    }

    internal sealed class Lane : IDisposable
    {
        private readonly HttpClient client;
        private int connections;
        public int Connections => Volatile.Read(ref connections);

        internal Lane(Uri? proxy)
        {
            var handler = new SocketsHttpHandler
            {
                UseCookies = false, AllowAutoRedirect = false, UseProxy = proxy is not null,
                Proxy = proxy is null ? null : new WebProxy(proxy), MaxConnectionsPerServer = 1,
                ConnectTimeout = TimeSpan.FromSeconds(6), MaxResponseHeadersLength = 16,
                MaxResponseDrainSize = 0, AutomaticDecompression = DecompressionMethods.None,
                ConnectCallback = async (context, ct) =>
                {
                    var end = context.DnsEndPoint;
                    if (proxy is null && (end.Host != Host || end.Port != 443) ||
                        proxy is not null && (end.Port != proxy.Port || !string.Equals(end.Host, proxy.DnsSafeHost, StringComparison.OrdinalIgnoreCase)))
                        throw new InvalidOperationException("测速目标不符合预期。");
                    var resolved = await Dns.GetHostAddressesAsync(end.Host, ct);
                    var allowed = resolved.Where(ip => proxy is null ? PublicDestination(ip) : IPAddress.IsLoopback(ip)).ToArray();
                    if (allowed.Length == 0)
                        throw new InvalidOperationException("没有可用的公网目标地址，或本机代理地址不可用。请检查 TUN 和 DNS。");
                    var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                    try
                    {
                        await socket.ConnectAsync(allowed, end.Port, ct);
                        Interlocked.Increment(ref connections);
                        return new NetworkStream(socket, ownsSocket: true);
                    }
                    catch { socket.Dispose(); throw; }
                }
            };
            client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        }

        internal Lane(HttpMessageHandler fake) => client = new HttpClient(fake);

        internal async Task<double> Probe(CancellationToken token)
        {
            var start = Stopwatch.GetTimestamp();
            await Download(1, null, token);
            return Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }

        public async Task Download(int size, Action<int>? received, CancellationToken token)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"{Target}?bytes={size}");
            request.Headers.CacheControl = new() { NoCache = true, NoStore = true };
            request.Headers.AcceptEncoding.ParseAdd("identity");
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            if (response.StatusCode != HttpStatusCode.OK)
                throw new InvalidDataException($"测速站返回 HTTP {(int)response.StatusCode}。");
            if (response.Content.Headers.ContentLength is long length && length != size)
                throw new InvalidDataException("测速站返回的内容长度不符合预期。");
            await using var stream = await response.Content.ReadAsStreamAsync(token);
            var buffer = new byte[Math.Min(32768, size)];
            int remaining = size;
            while (remaining > 0)
            {
                int read = await stream.ReadAsync(buffer.AsMemory(0, Math.Min(remaining, buffer.Length)), token);
                if (read == 0) throw new InvalidDataException("测速站提前结束了传输。");
                remaining -= read;
                received?.Invoke(read);
            }
        }

        public void Dispose() => client.Dispose();
    }
}

internal static class ComparisonHistory
{
    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NetworkLens", "comparisons-v2.json");

    internal static List<ComparisonResult> Read(string? path = null)
    {
        var file = new FileInfo(path ?? FilePath);
        if (!file.Exists) return [];
        if (file.Length > 128 * 1024) throw new InvalidDataException("对照历史文件过大。");
        var items = JsonSerializer.Deserialize<List<ComparisonResult>>(File.ReadAllBytes(file.FullName));
        if (items is null || items.Count > 60 || items.Any(item => item?.Options?.Label is null))
            throw new InvalidDataException("对照历史格式异常。");
        return items;
    }

    internal static void Write(List<ComparisonResult> items, string? path = null)
    {
        path ??= FilePath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        var data = JsonSerializer.SerializeToUtf8Bytes(items.Take(60));
        File.WriteAllBytes(temp, data);
        File.Move(temp, path, true);
    }
}
