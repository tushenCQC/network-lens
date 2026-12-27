using Microsoft.Win32;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Text.Json;

namespace NetworkLens;
internal static class NetworkChecks
{
 internal const string Green = "#64DF89", Yellow = "#F1C45E", Red = "#FA737D";
 internal static HttpClient CreateClient() => new(new HttpClientHandler { UseProxy = true, Proxy = SystemProxy(), AllowAutoRedirect = true, AutomaticDecompression = DecompressionMethods.All }) { Timeout = TimeSpan.FromSeconds(12) };
 internal static (string State, string Detail) Tun()
 {
  var matches = NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up &&
   new[] { "wintun", "singbox", "sing-box", "v2ray", "nekoray", "clash", "mihomo", "tun" }.Any(word => (n.Name + " " + n.Description).Contains(word, StringComparison.OrdinalIgnoreCase))).ToArray();
  return matches.Length > 0 ? ("开启", string.Join(" · ", matches.Select(n => n.Name))) : ("未检测到", "未发现活动 Tun 网卡");
 }
 internal static (string State, string Detail) Proxy()
 {
  using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Internet Settings");
  var enabled = Convert.ToInt32(key?.GetValue("ProxyEnable", 0)) == 1;
  var pac = key?.GetValue("AutoConfigURL") as string;
  return (enabled || !string.IsNullOrWhiteSpace(pac)) ? ("开", enabled ? "手动系统代理已启用" : "PAC 自动代理已配置") : ("关", "未启用手动代理或 PAC");
 }
 internal static async Task<(string Region, string Ip)> Location(CancellationToken token)
 {
  using var client = CreateClient();
  foreach (var url in new[] { "https://ipwho.is/", "https://ipapi.co/json/" })
  {
   try
   {
    using var response = await client.GetAsync(url, token); response.EnsureSuccessStatusCode();
    using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token)); var root = json.RootElement;
    if (root.TryGetProperty("success", out var ok) && ok.ValueKind == JsonValueKind.False) continue;
    string Read(string name) => root.TryGetProperty(name, out var v) ? v.ToString() : "";
    var ip = Read("ip"); if (!IPAddress.TryParse(ip, out _)) continue;
    var code = Read("country_code");
    var country = code switch { "HK" => "香港", "TW" => "台湾", "MO" => "澳门", "CN" => "中国", "US" => "美国", "JP" => "日本", "SG" => "新加坡", "KR" => "韩国", "GB" => "英国", "DE" => "德国", _ => Read("country_name") is { Length: > 0 } name ? name : Read("country") };
    return (string.IsNullOrEmpty(country) ? "地区未知" : country, ip);
   }
   catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
   catch { }
  }
  return ("查询失败", "IP 服务未响应，可继续验证网站");
 }
 internal static Task<ProbeResult> Probe(string host, CancellationToken token) => Task.Run(() => ConnectionProbe.Measure(host, token), token);

 internal static Task<ProbeResult[]> ProbeSites(CancellationToken token,
     Action<Site>? started = null, Action<ProbeResult>? finished = null) =>
     ProbeInOrder(Probe, token, started, finished);

 internal static async Task<ProbeResult[]> ProbeInOrder(Func<string, CancellationToken, Task<ProbeResult>> measure,
     CancellationToken token, Action<Site>? started, Action<ProbeResult>? finished)
 {
     var results = new ProbeResult[SiteCatalog.All.Length];
     for (var index = 0; index < results.Length; index++)
     {
         token.ThrowIfCancellationRequested();
         var site = SiteCatalog.All[index];
         started?.Invoke(site);
         results[index] = await measure(site.Host, token);
         token.ThrowIfCancellationRequested();
         finished?.Invoke(results[index]);
     }
     return results;
 }
#pragma warning disable SYSLIB0014
 internal static IWebProxy SystemProxy() => WebRequest.GetSystemWebProxy();
#pragma warning restore SYSLIB0014
}
