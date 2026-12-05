using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Security;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Data;

namespace NetworkLens;

public partial class MainWindow : Window
{
    private readonly CancellationTokenSource lifetime = new();
    private readonly Dictionary<string, SiteReading> rows;
    private bool busy;
    private DateTime? lastTestAt;

    public MainWindow()
    {
        InitializeComponent();
        var workArea = SystemParameters.WorkArea;
        Width = Math.Min(Width, Math.Max(MinWidth, workArea.Width - 16));
        Height = Math.Min(Height, Math.Max(MinHeight, workArea.Height - 16));
        var ordered = SiteCatalog.Groups.SelectMany(group =>
            group.Sites.Select(site => new SiteReading(site, group.Name))).ToArray();
        rows = ordered.ToDictionary(row => row.Host);
        var sites = new ListCollectionView(ordered);
        sites.GroupDescriptions.Add(new PropertyGroupDescription(nameof(SiteReading.Group)));
        SiteList.ItemsSource = sites;
        SiteList.SelectedIndex = 0;
        SiteList.SelectionChanged += (_, _) =>
        {
            DetailsToggle.IsChecked = false;
            DetailsScroll.ScrollToTop();
        };
        RunProgress.Maximum = ordered.Length;
        StatusText.Text = $"{rows.Count} 个站点待测";
        StateChanged += (_, _) =>
        {
            var action = WindowState == WindowState.Maximized ? "还原" : "最大化";
            ZoomButton.ToolTip = action;
            AutomationProperties.SetName(ZoomButton, action);
        };

        Loaded += async (_, _) =>
        {
            var isPreview = Environment.GetCommandLineArgs().Any(arg => arg is "--smoke-test" or "--preview-test");
            if (!isPreview) await Execute(false);
        };
        Closed += (_, _) => lifetime.Cancel();
    }

    private async void RefreshClick(object sender, RoutedEventArgs e) => await Execute(false);
    private async void VerifyClick(object sender, RoutedEventArgs e) => await RunTest();
    internal Task RunTest(bool saveHistory = true) => Execute(true, saveHistory);
    private void MinimizeClick(object sender, RoutedEventArgs e) => SystemCommands.MinimizeWindow(this);
    private void CloseClick(object sender, RoutedEventArgs e) => SystemCommands.CloseWindow(this);
    private void ZoomClick(object sender, RoutedEventArgs e)
    {
        if (WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(this);
        else SystemCommands.MaximizeWindow(this);
    }

    private async Task Execute(bool testSites, bool saveHistory = true)
    {
        if (busy) return;
        busy = true;
        RefreshButton.IsEnabled = VerifyButton.IsEnabled = false;
        RefreshLabel.Text = "刷新中…";
        TestLabel.Text = testSites ? "测试中…" : "网络测试";
        StatusText.Text = "正在刷新网络环境…";
        if (testSites)
        {
            LatencyText.Text = "— ms";
            DetailsToggle.IsChecked = false;
            RunProgress.Value = 0;
            foreach (var row in rows.Values) row.SetPending("待测");
        }

        try
        {
            await RefreshEnvironment(lifetime.Token);
            lifetime.Token.ThrowIfCancellationRequested();
            RefreshLabel.Text = "刷新环境";
            if (!testSites)
            {
                StatusText.Text = lastTestAt is DateTime previous
                    ? $"环境已刷新　上次测试 {previous:HH:mm:ss}"
                    : $"环境已刷新　{DateTime.Now:HH:mm:ss}";
                return;
            }

            var completed = 0;
            var connected = 0;
            double sum = 0;
            RunProgress.Visibility = Visibility.Visible;
            var readings = await NetworkChecks.ProbeSites(lifetime.Token,
                site =>
                {
                    var row = rows[site.Host];
                    row.SetPending("测试中");
                    SiteList.ScrollIntoView(row);
                    StatusText.Text = $"正在测试 {completed + 1}/{rows.Count}　{site.Name}";
                },
                result =>
                {
                    rows[result.Host].Complete(result);
                    RunProgress.Value = ++completed;
                    if (result.ConnectionMs is double elapsed)
                    {
                        connected++;
                        sum += elapsed;
                        LatencyText.Text = $"{sum / connected:N0} ms";
                    }
                });

            lastTestAt = DateTime.Now;
            StatusText.Text = $"测试完成　已建连 {connected}/{rows.Count}　　{lastTestAt:HH:mm:ss}";
            if (saveHistory) await SaveLastTest(readings);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception error)
        {
            StatusText.Text = $"检测未完成　{error.GetBaseException().Message}";
        }
        finally
        {
            busy = false;
            RunProgress.Visibility = Visibility.Collapsed;
            RefreshButton.IsEnabled = VerifyButton.IsEnabled = true;
            RefreshLabel.Text = "刷新环境";
            TestLabel.Text = "网络测试";
        }
    }

    private async Task RefreshEnvironment(CancellationToken token)
    {
        RegionText.Text = "查询中…";
        IpText.Text = "";
        DnsText.Text = "读取中…";
        DnsCount.Visibility = Visibility.Collapsed;
        DnsAdapters.ItemsSource = null;
        DnsNote.Visibility = Visibility.Collapsed;
        var locationTask = NetworkChecks.Location(token);
        var local = await Task.Run(() =>
            (Tun: ReadState(NetworkChecks.Tun), Proxy: ReadState(NetworkChecks.Proxy), Dns: DnsConfiguration.Read()), token);
        token.ThrowIfCancellationRequested();
        TunText.Text = local.Tun.State;
        TunText.ToolTip = local.Tun.Detail;
        ProxyText.Text = local.Proxy.State switch { "开" => "开启", "关" => "关闭", var state => state };
        ProxyText.ToolTip = local.Proxy.Detail;
        var servers = local.Dns.Servers;
        DnsText.Text = servers.FirstOrDefault() ?? local.Dns.Summary;
        DnsText.ToolTip = string.Join(Environment.NewLine, servers);
        if (servers.Length > 1)
        {
            DnsCount.Text = $"+{servers.Length - 1}";
            DnsCount.Visibility = Visibility.Visible;
        }
        DnsAdapters.ItemsSource = local.Dns.Adapters;
        if (local.Dns.Incomplete || local.Dns.Adapters.Length == 0)
        {
            DnsNote.Text = local.Dns.Incomplete ? "部分网卡信息无法读取" : "活动网卡没有可显示的 DNS 地址";
            DnsNote.Visibility = Visibility.Visible;
        }

        var location = await locationTask;
        token.ThrowIfCancellationRequested();
        RegionText.Text = location.Region;
        IpText.Text = IPAddress.TryParse(location.Ip, out _) ? location.Ip : "";
        RegionText.ToolTip = location.Region;
    }

    private static (string State, string Detail) ReadState(Func<(string State, string Detail)> read)
    {
        try { return read(); }
        catch (Exception error) when (error is NetworkInformationException or UnauthorizedAccessException or SecurityException)
        {
            return ("未知", error.Message);
        }
    }

    private static async Task SaveLastTest(ProbeResult[] readings)
    {
        var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NetworkLens");
        try
        {
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, "last-test.json");
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(readings, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
