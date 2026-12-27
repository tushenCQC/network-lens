using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Xml.Linq;
using NetworkLens;

static void Require(bool ok, string label)
{
    if (!ok) throw new Exception(label);
}

var queued = new List<string>();
int active = 0;
async Task<ProbeResult> SimulateSite(string host, CancellationToken token)
{
    Require(Interlocked.Increment(ref active) == 1, "parallel sites");
    await Task.Delay(2, token);
    Interlocked.Decrement(ref active);
    return new("测试", "", NetworkChecks.Green) { Host = host };
}
await NetworkChecks.ProbeInOrder(SimulateSite, CancellationToken.None,
    site => queued.Add("start " + site.Name), r => queued.Add("done " + SiteCatalog.All.Single(s => s.Host == r.Host).Name));
string[] names = ["OpenAI", "Gemini", "Claude", "DeepSeek", "Google", "Gmail", "X", "YouTube"];
Require(queued.SequenceEqual(names.SelectMany(n => new[] { "start " + n, "done " + n })), "interleaved manual probes");
using (var stop = new CancellationTokenSource())
{
    int starts = 0;
    try
    {
        await NetworkChecks.ProbeInOrder(SimulateSite, stop.Token, _ => starts++, _ => stop.Cancel());
        throw new Exception("manual cancellation ignored");
    }
    catch (OperationCanceledException) when (stop.IsCancellationRequested) { Require(starts == 1, "next site ran after cancel"); }
}
using (var lease = ManualGate.TryEnter())
    Require(lease != null && ManualGate.TryEnter() == null, "manual tests started concurrently");
using (var again = ManualGate.TryEnter()) Require(again != null, "gate reset");

foreach (var ip in new[] {"10.0.0.1","::1","192.168.0.1","198.18.0.1","::ffff:127.0.0.1","169.254.1.1","fc00::1","172.16.1.1","::","100.64.0.1"})
    Require(!ManualComparison.PublicDestination(IPAddress.Parse(ip)), "private address accepted");
Require(ManualComparison.PublicDestination(IPAddress.Parse("1.1.1.1")), "public address rejected");
Require(ManualComparison.PublicDestination(IPAddress.Parse("2606:4700:4700::1111")), "public IPv6 rejected");

var header = new MemoryStream(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nX-Test: yes\r\n\r\nextra"));
int notifications = 0;
await ConnectionProbe.ReadHeader(header, CancellationToken.None, () => {
    Require(header.Position == 1, "first byte callback happened late");
    notifications++;
});
Require(notifications == 1 && header.Length - header.Position == 5, "header reader");
const string restricted = "HTTP/1.1 403 Forbidden\r\nServer: cloudflare\r\n";
var challenge = restricted + "Cf-Mitigated: challenge\r\n\r\n";
var verdict = ConnectionProbe.ClassifyResponse(403, challenge, false);
var claude = new SiteReading(SiteCatalog.All.Single(s => s.Name == "Claude"), "AI 服务");
claude.Complete(new(verdict.State, "", verdict.Color) { ConnectionMs = 124, HttpStatus = 403 });
Require(claude.State == "网络正常，触发人机验证" && claude.DotColor == NetworkChecks.Yellow &&
    claude.HttpStatus == "403" && claude.ListReading == "124 ms", "Claude challenge display");
Require(ConnectionProbe.ClassifyResponse(403, restricted + "CF-MITIGATED:\tCHALLENGE  \r\n\r\n", false) == verdict,
    "case insensitive challenge header");
foreach (var field in new[] { "", "X-Note: cf-mitigated: challenge", "cf-mitigated: other", "cf-mitigated: challenge-test", "\r\ncf-mitigated: challenge" })
{
    var denied = ConnectionProbe.ClassifyResponse(403, restricted + field + "\r\n\r\n", false);
    claude.Complete(new(denied.State, "", denied.Color) { ConnectionMs = 124, HttpStatus = 403 });
    Require(claude.State == "访问受限", "unmarked 403 must remain restricted");
}
Require(ConnectionProbe.ClassifyResponse(403, challenge, true).State == "连接延迟较高，触发人机验证", "slow challenge");
Require(ConnectionProbe.ClassifyResponse(200, "HTTP/1.1 200 OK\r\n\r\n", false) == ("连接正常", NetworkChecks.Green), "ordinary success");
Console.WriteLine("PASS challenge, ordinary 403, unrelated fields, slow response, normal 200, HTTP code and latency");
var reading = new SiteReading(SiteCatalog.All[0], "AI 服务");
reading.Complete(new("连接正常", "", NetworkChecks.Green) { HttpMs = 41, FirstByteMs = 33, TotalMs = 145, ViaProxy = true });
Require(reading.FirstByte == "33 ms" && reading.Stages.Last().Reading == "41 ms", "first byte is distinct");
var options = new ComparisonOptions(true, true, 4, 8, "回环模拟");
long requested = 0;
ManualComparison.Lane Simulate() => new(new Stub((size, _) =>
{
    Interlocked.Add(ref requested, size);
    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[size]) });
}));
var progress = new Progress<int>();
var result = await ManualComparison.Measure(options, Simulate, progress, CancellationToken.None);
Require(result.OneMs is not null && result.EightMs >= result.OneMs && requested >= 8_000_000 && requested < 8_000_040, "8 MB combined multi-lane cap");
var tiny = await ManualComparison.Measure(options with { Megabytes = 0, Reuse = false, Lanes = 1 }, Simulate, progress, CancellationToken.None);
Require(tiny.OneMs is null && tiny.LoadedMs is null && tiny.ReusedLanes is null, "small request");
var one = await ManualComparison.Measure(options with { Megabytes = 1, Reuse = false, Lanes = 1 }, Simulate, progress, CancellationToken.None);
Require(one.OneMs is not null && one.EightMs is null, "1 MB cap");
ManualComparison.Lane SlowerBody() => new(new Stub((size, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
    { Content = size == 1 ? new ByteArrayContent(new byte[1]) : new StreamContent(new DelayedMemory(new byte[size])) })));
var underLoad = await ManualComparison.Measure(options with { Megabytes = 1, Lanes = 1 }, SlowerBody, progress, CancellationToken.None);
Require(underLoad.LoadedMs > 0, "no overlapping control sample");
try
{
    await ManualComparison.Measure(options with { Megabytes = 32 }, Simulate, progress, CancellationToken.None);
    throw new Exception("invalid request accepted");
}
catch (ArgumentOutOfRangeException) { }
using (var cancel = new CancellationTokenSource())
{
    ManualComparison.Lane Slow() => new(new Stub(async (size, ct) =>
    {
        if (size > 1)
        {
            cancel.CancelAfter(25);
            await Task.Delay(5000, ct);
        }
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[size]) };
    }));
    try
    {
        await ManualComparison.Measure(options, Slow, progress, cancel.Token);
        throw new Exception("ignored cancellation");
    }
    catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
}
foreach (var code in new[] { HttpStatusCode.Redirect, HttpStatusCode.OK })
{
    using var lane = new ManualComparison.Lane(new Stub((_, _) => Task.FromResult(new HttpResponseMessage(code)
        { Content = new ByteArrayContent(new byte[4]) })));
    try { await lane.Probe(CancellationToken.None); throw new Exception("bad response accepted"); }
    catch (InvalidDataException) { }
}
var file = Path.Combine(AppContext.BaseDirectory, "manual-test-history.json");
ComparisonHistory.Write(Enumerable.Repeat(result, 66).ToList(), file);
Require(ComparisonHistory.Read(file).Count == 60 && ComparisonHistory.Read(file)[0].Options == options, "history cap and roundtrip");
Exception? uiError = null;
var thread = new Thread(() =>
{
    try
    {
        var app = new Application();
        var xml = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Styles.xml"));
        var dictionary = xml.Descendants().First(e => e.Name.LocalName == "ResourceDictionary");
        dictionary.Elements().First(e => e.Name.LocalName == "ResourceDictionary.MergedDictionaries").Remove();
        dictionary.SetAttributeValue(XNamespace.Xmlns + "x", "http://schemas.microsoft.com/winfx/2006/xaml");
        app.Resources = (ResourceDictionary)XamlReader.Parse(dictionary.ToString());
        var view = new CompareView();
        view.Measure(new Size(730, 440));
        view.Arrange(new Rect(0, 0, 730, 440));
        view.UpdateLayout();
        var button = (Button)view.FindName("RunCompare");
        var eight = (RadioButton)view.FindName("Eight");
        Require(((RadioButton)view.FindName("Tiny")).IsChecked == true, "default large download");
        using var block = ManualGate.TryEnter();
        eight.IsChecked = true;
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var confirm = (Button)view.FindName("ConfirmDownload");
        Require(!view.IsRunning && confirm.Visibility == Visibility.Visible && button.Content.ToString() == "取消", "no download confirmation");
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Require(!view.IsRunning && confirm.Visibility == Visibility.Collapsed, "double click confirmed a transfer");
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        confirm.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Require(!view.IsRunning && ((TextBlock)view.FindName("Feedback")).Text.Contains("网站测试"), "busy test not respected");
        app.Shutdown();
    }
    catch (Exception e) { uiError = e; }
});
thread.SetApartmentState(ApartmentState.STA);
thread.Start();
thread.Join();
if (uiError != null) throw uiError;
Console.WriteLine("PASS WPF confirmation / serial and cancel / manual gate / IPv4+IPv6 target policy / first byte / 1 and 8 MB in-memory / load / redirects / history");

sealed class DelayedMemory(byte[] data) : MemoryStream(data)
{
    public override async ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken token = default)
    {
        await Task.Delay(3, token);
        return await base.ReadAsync(destination, token);
    }
}

sealed class Stub(Func<int, CancellationToken, Task<HttpResponseMessage>> reply) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        if (request.RequestUri?.Host != "speed.cloudflare.com") throw new Exception("unexpected endpoint");
        var size = int.Parse(request.RequestUri.Query.Split('=')[1]);
        return reply(size, token);
    }
}
