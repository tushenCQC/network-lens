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
    private CancellationTokenSource? activeTest;
    private bool refreshing;
    private Task environmentRefresh = Task.CompletedTask;
    private int testNumber;
    private ProbeResult[]? lastReadings;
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
        if (App.Demo)
        {
            RefreshButton.IsEnabled = VerifyButton.IsEnabled = false;
            StatusText.Text = "离线演示 · 退出演示模式后可检测本机网络。";
        }
        StateChanged += (_, _) =>
        {
            var action = WindowState == WindowState.Maximized ? "还原" : "最大化";
            ZoomButton.ToolTip = action;
            AutomationProperties.SetName(ZoomButton, action);
        };

        Monitor.ShowEvents += () => { EventsTab.IsChecked = true; OpenPage("Events"); };
        Monitor.ShowHome += () => { HomeTab.IsChecked = true; OpenPage("Home"); };
        Closed += (_, _) =>
        {
            lifetime.Cancel();
            Monitor.Stop();
            Compare.Cancel();
        };
    }

    private void Navigate(object sender, RoutedEventArgs e) =>
        OpenPage((string)((System.Windows.Controls.RadioButton)sender).Tag);

    private void OpenPage(string page)
    {
        Monitor.Visibility = page is "Home" or "Events" ? Visibility.Visible : Visibility.Collapsed;
        if (Monitor.IsVisible) Monitor.SelectEvents(page == "Events");
        Compare.Visibility = page == "Compare" ? Visibility.Visible : Visibility.Collapsed;
        ManualPage.Visibility = page == "Sites" ? Visibility.Visible : Visibility.Collapsed;
        if (!App.Demo && page == "Sites" && activeTest is null && !refreshing && testNumber == 0)
            environmentRefresh = UpdateEnvironment(showStatus: true);
    }

    internal void SelectSitesForPreview()
    {
        SitesTab.IsChecked = true;
        Monitor.Visibility = Visibility.Collapsed;
        ManualPage.Visibility = Visibility.Visible;
    }

    private async void RefreshClick(object sender, RoutedEventArgs e) => await Execute(false);
    private async void VerifyClick(object sender, RoutedEventArgs e)
    {
        if (activeTest is null)
        {
            await RunTest();
            return;
        }
        VerifyButton.IsEnabled = false;
        StatusText.Text = "正在停止测试…";
        activeTest.Cancel();
    }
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
        if (activeTest is not null || lifetime.IsCancellationRequested) return;
        if (!testSites)
        {
            environmentRefresh = UpdateEnvironment(showStatus: true);
            await environmentRefresh;
            return;
        }

        using var lease = ManualGate.TryEnter();
        if (lease is null)
        {
            StatusText.Text = "线路对照运行中，请先停止";
            return;
        }
        using var test = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        activeTest = test;
        testNumber++;
        if (!refreshing) environmentRefresh = UpdateEnvironment(showStatus: false);
        RefreshButton.IsEnabled = false;
        SetTestButton(running: true);
        var previousLatency = LatencyText.Text;
        LatencyText.Text = "— ms";
        DetailsToggle.IsChecked = false;
        RunProgress.Value = 0;
        RunProgress.Visibility = Visibility.Visible;
        foreach (var row in rows.Values) row.SetPending("待测");
        StatusText.Text = "正在刷新网络环境…";
        try
        {
            await environmentRefresh.WaitAsync(test.Token);
            test.Token.ThrowIfCancellationRequested();
            var completed = 0;
            var connected = 0;
            double sum = 0;
            var readings = await NetworkChecks.ProbeSites(test.Token,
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
                    StatusText.Text = $"正在测试　已完成 {completed}/{rows.Count}";
                    if (result.ConnectionMs is double elapsed)
                    {
                        connected++;
                        sum += elapsed;
                        LatencyText.Text = $"{sum / connected:N0} ms";
                    }
                });

            test.Token.ThrowIfCancellationRequested();
            VerifyButton.IsEnabled = false;
            lastReadings = readings;
            lastTestAt = DateTime.Now;
            StatusText.Text = $"测试完成　已建连 {connected}/{rows.Count}　　{lastTestAt:HH:mm:ss}";
            if (saveHistory && !await SaveLastTest(readings))
                StatusText.Text = $"测试完成　已建连 {connected}/{rows.Count}　记录未保存";
        }
        catch (OperationCanceledException) when (test.IsCancellationRequested)
        {
            RestoreResults("测试已停止");
        }
        catch (Exception error)
        {
            RestoreResults($"检测未完成　{error.GetBaseException().Message}");
        }
        finally
        {
            activeTest = null;
            RunProgress.Visibility = Visibility.Collapsed;
            RefreshButton.IsEnabled = !refreshing;
            VerifyButton.IsEnabled = true;
            SetTestButton(running: false);
        }

        void RestoreResults(string message)
        {
            if (lifetime.IsCancellationRequested) return;
            LatencyText.Text = previousLatency;
            if (lastReadings is not null)
                foreach (var previous in lastReadings) rows[previous.Host].Complete(previous);
            else
                foreach (var row in rows.Values) row.SetPending("待测");
            StatusText.Text = lastTestAt is null ? message : $"{message}　显示上次测试 {lastTestAt:HH:mm:ss}";
        }
    }

    private void SetTestButton(bool running)
    {
        TestLabel.Text = running ? "停止测试" : "网络测试";
        AutomationProperties.SetName(VerifyButton, TestLabel.Text);
        PlayIcon.Visibility = running ? Visibility.Collapsed : Visibility.Visible;
        StopIcon.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task UpdateEnvironment(bool showStatus)
    {
        if (refreshing) return;
        refreshing = true;
        RefreshButton.IsEnabled = false;
        RefreshLabel.Text = "刷新中…";
        var initialTest = testNumber;
        if (showStatus) StatusText.Text = "正在刷新网络环境…";
        try
        {
            await RefreshEnvironment(lifetime.Token);
            // A slow startup IP lookup must never overwrite a newer test's status.
            if (showStatus && initialTest == testNumber)
                StatusText.Text = lastTestAt is DateTime previous
                    ? $"环境已刷新　上次测试 {previous:HH:mm:ss}"
                    : $"环境已刷新　{DateTime.Now:HH:mm:ss}";
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception error)
        {
            RegionText.Text = "查询失败";
            if (DnsText.Text == "读取中…") DnsText.Text = "读取失败";
            if (showStatus && initialTest == testNumber)
                StatusText.Text = $"刷新未完成　{error.GetBaseException().Message}";
        }
        finally
        {
            refreshing = false;
            RefreshButton.IsEnabled = activeTest is null;
            RefreshLabel.Text = "刷新环境";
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
        var locationTask = Task.Run(() => NetworkChecks.Location(token), token);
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

    private static async Task<bool> SaveLastTest(ProbeResult[] readings)
    {
        var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NetworkLens");
        try
        {
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, "last-test.json");
            var temp = Path.Combine(directory, Path.GetRandomFileName());
            try
            {
                await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(readings, new JsonSerializerOptions { WriteIndented = true }));
                File.Move(temp, path, overwrite: true);
                return true;
            }
            finally { File.Delete(temp); }
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }
}
