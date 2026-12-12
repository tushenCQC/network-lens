using System.IO;
using System.Windows;

namespace NetworkLens;
public partial class App : Application
{
 protected override async void OnStartup(StartupEventArgs e)
 {
  base.OnStartup(e);
  DispatcherUnhandledException += (_, error) =>
  {
   var message = error.Exception.ToString();
   try
   {
    var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NetworkLens");
    Directory.CreateDirectory(directory);
    File.WriteAllText(Path.Combine(directory, "startup-error.log"), $"{DateTime.Now:O}\n{message}");
    message = error.Exception.Message + "\n\n详细日志：" + Path.Combine(directory, "startup-error.log");
   }
   catch { }
   MessageBox.Show(message, "Network Lens 启动或运行错误", MessageBoxButton.OK, MessageBoxImage.Error);
   error.Handled = true;
  };
  if (e.Args.Contains("--network-test"))
  {
   try
   {
    var tun = NetworkChecks.Tun().State;
    var proxy = NetworkChecks.Proxy().State;
    var dns = DnsConfiguration.Read();
    var locationTask = Task.Run(() => NetworkChecks.Location(CancellationToken.None));
    var results = await NetworkChecks.ProbeSites(CancellationToken.None);
    var location = await locationTask;
    var checks = SiteCatalog.Groups.SelectMany(group => group.Sites.Select(site =>
        new { Group = group.Name, site.Name, site.Host, Result = results.Single(result => result.Host == site.Host) })).ToArray();
    foreach (var check in checks)
    {
     var result = check.Result;
     if (result.ConnectionMs is double connection)
     {
      var sum = (result.DnsMs ?? 0) + (result.TcpMs ?? 0) + (result.TunnelMs ?? 0) + (result.TlsMs ?? 0);
      if (Math.Abs(sum - connection) > 0.01 || result.TotalMs < connection) throw new InvalidOperationException("分阶段耗时校验失败");
      if (result.HttpMs.HasValue && Math.Abs(connection + result.HttpMs.Value - result.TotalMs!.Value) > 0.01) throw new InvalidOperationException("总耗时校验失败");
     }
    }
    File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "network-test.json"), System.Text.Json.JsonSerializer.Serialize(new { Tun = tun, Proxy = proxy, Dns = dns, LocationAvailable = System.Net.IPAddress.TryParse(location.Ip, out _), Checks = checks }, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
    Shutdown(0);
   }
   catch (Exception ex) { File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "network-test.json"), ex.ToString()); Shutdown(1); }
   return;
  }
  var window = new MainWindow();
  MainWindow = window;
  if (e.Args.Contains("--smoke-test") || e.Args.Contains("--preview-test"))
  {
   window.ShowActivated = false;
   window.ShowInTaskbar = false;
   window.Show();
   if (e.Args.Contains("--preview-test")) await window.RunTest(saveHistory: false);
   window.UpdateLayout();
   var content = (FrameworkElement)window.Content;
   var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap((int)Math.Ceiling(content.ActualWidth), (int)Math.Ceiling(content.ActualHeight), 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
   bitmap.Render(content);
   var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
   encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
   using (var stream = File.Create(Path.Combine(AppContext.BaseDirectory, "preview.png"))) encoder.Save(stream);
   Shutdown(0);
   return;
  }
  window.Show();
 }
}
