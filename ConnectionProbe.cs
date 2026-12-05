using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;

namespace NetworkLens;

internal record ProbeResult(string State, string Detail, string Color, long? LatencyMs = null)
{
 public string Host { get; init; } = "";
 public string Route { get; init; } = "";
 public double? DnsMs { get; init; }
 public double? TcpMs { get; init; }
 public double? TunnelMs { get; init; }
 public double? TlsMs { get; init; }
 public double? HttpMs { get; init; }
 public double? TotalMs { get; init; }
 public double? ConnectionMs { get; init; }
 public int? HttpStatus { get; init; }
 public bool ViaProxy { get; init; }
 public string[] ResolvedAddresses { get; init; } = [];
 public string Error { get; init; } = "";
 public string Samples { get; init; } = "";
}

internal static class ConnectionProbe
{
 internal static async Task<ProbeResult> Measure(string host, CancellationToken token)
 {
  // Select one coherent median sample: never combine independently selected phase minima.
  var samples = new List<ProbeResult>();
  for (var i = 0; i < 3; i++)
  {
   token.ThrowIfCancellationRequested();
   samples.Add(await Single(host, token));
  }
  var connected = samples.Where(s => s.ConnectionMs.HasValue).OrderBy(s => s.ConnectionMs).ToArray();
  var selected = connected.Length > 0 ? connected[connected.Length / 2] : samples[^1];
  return selected with {
   Samples = $"{connected.Length}/3 次建连成功 · 中位样本",
   State = connected.Length is > 0 and < 3 ? "连接不稳定" : selected.State,
   Color = connected.Length is > 0 and < 3 ? NetworkChecks.Yellow : selected.Color
  };
 }

 internal static async Task<ProbeResult> Single(string host, CancellationToken token)
 {
  var uri = new Uri("https://" + host + "/");
  double? dns = null, tcp = null, tunnel = null, tlsTime = null, http = null, connection = null;
  int? status = null; var route = "正在解析代理"; var phase = "代理配置"; bool viaProxy = false;
  IPAddress[] resolvedAddresses = [];
  Stopwatch? clock = null; double edge = 0;
  double Mark() { var now = clock!.Elapsed.TotalMilliseconds; var span = now - edge; edge = now; return span; }
  using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token); timeout.CancelAfter(TimeSpan.FromSeconds(12));
  var ct = timeout.Token;
  try
  {
   // Fresh system proxy resolution on every test: do not reuse HttpClient.DefaultProxy's cached configuration.
   var systemProxy = NetworkChecks.SystemProxy();
   var proxy = await Task.Run(() => systemProxy.GetProxy(uri), ct).WaitAsync(ct);
   viaProxy = proxy is not null && proxy != uri;
   if (viaProxy && proxy!.Scheme != "http") throw new NotSupportedException("当前分阶段检测仅支持 HTTP CONNECT 代理或直连。");
   var endpoint = viaProxy ? proxy!.Host : host;
   var port = viaProxy ? proxy!.Port : 443;
   route = viaProxy ? $"HTTP 代理 {endpoint}:{port} · 目标 DNS 由代理处理" : "系统直连 / TUN 路由";
   clock = Stopwatch.StartNew();
   phase = "DNS";
   var addresses = IPAddress.TryParse(endpoint, out var ip) ? new[] { ip } : await Dns.GetHostAddressesAsync(endpoint, ct);
   dns = Mark();
   if (!viaProxy) resolvedAddresses = addresses;
   phase = "TCP";
   using var client = new TcpClient(); client.NoDelay = true;
   await client.ConnectAsync(addresses, port, ct); tcp = Mark();
   using var stream = client.GetStream();
   if (viaProxy)
   {
    phase = "CONNECT";
    await stream.WriteAsync(Encoding.ASCII.GetBytes($"CONNECT {host}:443 HTTP/1.1\r\nHost: {host}:443\r\n\r\n"), ct);
    var header = await ReadHeader(stream, ct);
    if (Status(header) != 200) throw new IOException($"代理 CONNECT 返回 HTTP {Status(header)}");
    tunnel = Mark();
   }
   phase = "TLS";
   using var secure = new SslStream(stream, leaveInnerStreamOpen: true);
   await secure.AuthenticateAsClientAsync(new SslClientAuthenticationOptions {
    TargetHost = host, EnabledSslProtocols = SslProtocols.None,
    ApplicationProtocols = new() { SslApplicationProtocol.Http11 }
   }, ct);
   tlsTime = Mark(); connection = edge;
   // A separate HEAD exchange reveals server-response overhead, without downloading a page or following redirects.
   phase = "HTTP";
   await secure.WriteAsync(Encoding.ASCII.GetBytes($"HEAD / HTTP/1.1\r\nHost: {host}\r\nUser-Agent: NetworkLens/1.3\r\nConnection: close\r\n\r\n"), ct);
   string response;
   do { response = await ReadHeader(secure, ct); status = Status(response); } while (status >= 100 && status < 200);
   http = Mark();
   var slow = connection > 1200;
   var restricted = status >= 400;
   return Result(restricted ? "已连接 · 访问受限" : slow ? "连接延迟较高" : "连接正常", restricted || slow ? NetworkChecks.Yellow : NetworkChecks.Green, "");
  }
  catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
  catch (Exception ex)
  {
   if (clock is not null)
   {
    var elapsed = Mark();
    switch (phase) { case "DNS": dns = elapsed; break; case "TCP": tcp = elapsed; break; case "CONNECT": tunnel = elapsed; break; case "TLS": tlsTime = elapsed; break; case "HTTP": http = elapsed; break; }
   }
   var message = ex is OperationCanceledException ? $"{phase} 阶段超时（12 秒）" : $"{phase}：{ex.Message}";
   return Result(connection.HasValue ? "已建连 · HTTP 失败" : "连接失败", connection.HasValue ? NetworkChecks.Yellow : NetworkChecks.Red, message);
  }

  ProbeResult Result(string state, string color, string error) => new(state,
   connection.HasValue ? $"{connection.Value:N0} ms" : "—", color,
   connection.HasValue ? (long)Math.Round(connection.Value) : null)
  {
   Host = host, Route = route, DnsMs = dns, TcpMs = tcp, TunnelMs = tunnel,
   TlsMs = tlsTime, HttpMs = http, ConnectionMs = connection, TotalMs = edge > 0 ? edge : null,
   HttpStatus = status, ViaProxy = viaProxy, Error = error,
   ResolvedAddresses = resolvedAddresses.Select(address => address.ToString()).ToArray()
  };
 }

 private static int Status(string header)
 {
  var parts = header.Split('\n')[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
  if (parts.Length < 2 || !parts[0].StartsWith("HTTP/") || !int.TryParse(parts[1], out var status)) throw new IOException("无效的 HTTP 响应头");
  return status;
 }

 private static async Task<string> ReadHeader(Stream stream, CancellationToken token)
 {
  // Read exactly through CRLFCRLF: do not consume bytes belonging to the TLS tunnel.
  var bytes = new List<byte>(); var single = new byte[1];
  while (bytes.Count < 32768)
  {
   if (await stream.ReadAsync(single, token) == 0) throw new IOException("连接在响应头完成前关闭");
   bytes.Add(single[0]);
   if (bytes.Count >= 4 && bytes[^4] == 13 && bytes[^3] == 10 && bytes[^2] == 13 && bytes[^1] == 10)
    return Encoding.ASCII.GetString(bytes.ToArray());
  }
  throw new IOException("响应头超过 32 KB 限制");
 }
}
