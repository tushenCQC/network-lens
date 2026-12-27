using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using LensData;
using Condition = LensData.Condition;
using Microsoft.Win32;
using static NetworkLens.Measurement;

namespace NetworkLens;

public partial class Dashboard : UserControl
{
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(15) };
    private readonly TaskCompletionSource loaded = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Overview data = Observations.Empty("读取中", "");
    private bool busy, stopped, eventPage, firstView = true, changing;
    private DateTime now;
    private DateTime lastRead;
    private int minutes = 60;
    private Incident? replay;
    private string kind = "";
    private DateTime? zoomFrom, zoomUntil;
    private (DateTime From, DateTime Until)? customPeriod;
    private const string InputFormat = "yyyy-MM-dd HH:mm:ss";
    internal Task InitialLoad => loaded.Task;
    internal event Action? ShowEvents;
    internal event Action? ShowHome;
    private sealed record Fact(string Name, string Value, string Sub, string Color, string Hint);
    private sealed record EventRow(Incident Entry)
    {
        public string Stamp => $"{Entry.Start.ToLocalTime():MM-dd HH:mm:ss}   ·   {Entry.Kind}";
        public string Length => Entry.IsUdp ? "UDP 告警" : Entry.Recovery is DateTime at
            ? $"约 {Duration((at - Entry.Start).TotalSeconds)}   ·   已恢复" : "恢复未确认";
    }
    public Dashboard()
    {
        InitializeComponent();
        foreach (var metric in TrendChart.Lines)
        {
            var button = new ToggleButton
            {
                Content = "━  " + metric.Name, Foreground = metric.Brush, IsChecked = metric.Default,
                Style = (Style)FindResource("Disclosure"), FontSize = 12, Padding = new Thickness(7,3,7,3),
                Margin = new Thickness(0,0,3,3), Opacity = metric.Default ? 1 : .62,
                ToolTip = metric.Name + " · 单击显示或隐藏"
            };
            button.Click += (_, _) =>
            {
                if (button.IsChecked == true) Plot.Enabled.Add(metric); else Plot.Enabled.Remove(metric);
                button.Opacity = button.IsChecked == true ? 1 : .62;
                Plot.Redraw();
            };
            Legend.Children.Add(button);
        }
        Plot.RangeChanged += (from, until) =>
        {
            var limits = BaseRange();
            zoomFrom = from < limits.From ? limits.From : from;
            zoomUntil = until > limits.Until ? limits.Until : until;
            if (zoomUntil <= zoomFrom) zoomFrom = zoomUntil = null;
            RenderPeriod();
        };
        Plot.IncidentPicked += OpenIncident;
        Mini.Enabled.RemoveWhere(m => m.Band == 1);
        Mini.RangeChanged += (from, until) =>
        {
            if (EventList.SelectedItem is EventRow row)
                Mini.Set(row.Entry.Points, [row.Entry], from, until);
        };
        timer.Tick += async (_, _) =>
        {
            if (IsVisible && Window.GetWindow(this)?.WindowState != WindowState.Minimized) await RefreshData();
        };
        IsVisibleChanged += async (_, _) =>
        {
            if (IsVisible && loaded.Task.IsCompleted && DateTime.UtcNow - lastRead > timer.Interval)
                await RefreshData();
        };
        Loaded += async (_, _) =>
        {
            if (loaded.Task.IsCompleted) return;
            await RefreshData();
            loaded.TrySetResult();
            if (!stopped) timer.Start();
        };
    }

    internal void Stop() { stopped = true; timer.Stop(); }
    private void ResizeHome(object sender, SizeChangedEventArgs e)
    {
        HomeBody.Height = Math.Max(HomeBody.MinHeight, Home.ActualHeight - 24);
    }

    private async void RefreshNow(object sender, RoutedEventArgs e) => await RefreshData();
    internal async Task RefreshData()
    {
        if (busy || stopped) return;
        busy = true;
        Reload.IsEnabled = false;
        try
        {
            lastRead = DateTime.UtcNow;
            var stamp = App.Demo && now != default ? now : lastRead;
            var read = await Task.Run(() => Observations.Read(stamp));
            if (stopped) return;
            Present(read, stamp);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Foot.Text = "记录读取失败 · " + ex.GetType().Name;
            Headline.Text = "暂时无法更新";
            Signal.Fill = TrendChart.ColorBrush("#F0B95F");
        }
        finally { busy = false; Reload.IsEnabled = true; }
    }

    internal void Present(Overview current, DateTime stamp)
    {
        now = stamp;
        data = current;
        var s = data.Latest;
        bool stale = !data.Live;
        var last = data.Events.FirstOrDefault();
        string title = stale ? (s == null ? "暂无当前样本" : "等待最新样本") : s == null ? "暂无当前样本" : State(s);
        if (s?.State is Condition.Paused or Condition.Sleep or Condition.Stopped or Condition.Shutdown)
            title = "上次记录 · " + State(s);
        Headline.Text = (data.Demo ? "演示 · " : data.Legacy && !stale ? "上次采样 · " : "") + title;
        Signal.Fill = TrendChart.ColorBrush(stale || s == null ? "#89959C" : s.State == Condition.Down ? "#F77C82" :
            s.State == Condition.Good && s.Gateway > 0 && s.Ping > 0 ? "#6AE6AE" : "#F5BE61");
        Service.Text = data.Service;
        Foot.Text = data.Note;
        Fresh.Text = (data.First.HasValue ? $"首采 {data.First.Value.ToLocalTime():yyyy-MM-dd HH:mm}    " : "") +
            (s == null ? "暂无采样" : $"最近 {s.At.ToLocalTime():MM-dd HH:mm:ss}  ·  {Age(now - s.At)}");
        string core = s?.Listener switch { > 0 => "已监听", 0 => "未监听", -2 => "进程不符", _ => "未知" };
        string ports = s?.Ports >= 0 ? $"{s.Ports}" : "—";
        string exit = s?.Proxy > 0 ? "出口一致" : s?.Proxy == Code.WrongExit ? "出口不符" : "出口未确认";
        string link = s?.LinkMissing == true ? "未就绪" : s?.Link == true ? "就绪" : "未知";
        NowLine.Text = $"物理链路 {link}    ·    Clash {core}    ·    {exit}    ·    UDP 端口 {ports}" +
            (s?.UdpAlarm == true ? "（告警）" : "") + (s?.Observed == true ? $"    ·    采样间隔 {s.Interval} 秒" : "") +
            (stale && s != null ? "    ·    以下为上次记录" : "");
        const string neutral = "#E3E8EB";
        Fact Card(string label, int? ms, string sub, string hint) =>
            new(label, ms == null ? "—" : Timing(ms.Value), sub, !stale && ms < 0 ? "#F4AA73" : neutral, hint);
        var speed = s == null ? "—" : Speed(s.Down);
        Layers.ItemsSource = new Fact[]
        {
            Card("家庭网关", s?.Gateway, "本地 Ping", "单次 Ping 无回应不代表断网"),
            Card("国内直连", s?.Domestic, "直连 TCP 443", "绑定监控网卡 IPv4 的 TCP 建连"),
            Card("VPS 握手", s?.Quic, "Ping  " + Timing(s?.Ping ?? 0), "UDP 443 · 物理 IPv4 · 校验证书指纹"),
            Card("代理主站", s?.Proxy, "首字节  " + Timing(s?.FirstByte ?? 0), "经本地代理请求 HTTPS 并核对出口。展示整次请求与首次响应"),
            Card("代理备用", s?.Backup, s?.Backup is null or 0 ? "按需复查" : "首字节  " + Timing(s.BackupFirstByte), "仅主站失败时验证备用网站，成功不等于确认出口"),
            new("下载 / 上传", "↓ " + speed, "↑ " + Speed(s?.Up ?? -1), neutral, "监控网卡相邻两轮流量差除以时间，包含其他应用")
        };
        LastEvent.IsEnabled = last != null;
        LastEvent.Content = last == null ? "暂无可回放的事件" : $"最近事件　{last.Start.ToLocalTime():MM-dd HH:mm:ss}　　{last.Title}　　{new EventRow(last).Length}　　›";
        Replay.IsEnabled = data.Events.Any(i => i.Points.Count > 0);
        if (firstView && data.History.Count == 0 && Replay.IsEnabled)
        {
            replay = data.Events.First(i => i.Points.Count > 0);
            Replay.IsChecked = true;
        }
        firstView = false;
        if (replay != null)
        {
            replay = data.Events.FirstOrDefault(i => i.Start == replay.Start && i.IsUdp == replay.IsUdp && i.Points.Count > 0);
            if (replay == null)
            {
                Hour.IsChecked = true;
                minutes = 60;
                customPeriod = null;
                zoomFrom = zoomUntil = null;
            }
        }
        RenderPeriod();
        if (eventPage) FilterEvents();
        else if (EventList.Items.Count > 0) EventList.ItemsSource = null;
    }

    private static string Age(TimeSpan age) => age.TotalSeconds < -1 ? "时间异常" : age.TotalSeconds < 60
        ? $"{Math.Max(0,(int)age.TotalSeconds)} 秒前" : age.TotalHours < 1 ? $"{(int)age.TotalMinutes} 分钟前" : $"{(int)age.TotalHours} 小时前";

    private (DateTime From, DateTime Until) BaseRange()
    {
        if (replay != null && replay.Points.Count > 0)
            return (replay.Points[0].At.AddSeconds(-3), replay.Points[^1].At.AddSeconds(3));
        return customPeriod ?? (now.AddMinutes(-minutes), now);
    }

    private void RenderPeriod()
    {
        if (now == default) return;
        var bounds = BaseRange();
        var from = zoomFrom ?? bounds.From;
        var until = zoomUntil ?? bounds.Until;
        var source = replay?.Points ?? data.History;
        IReadOnlyList<Incident> marks = replay != null ? [replay] : data.Events;
        Plot.EmptyMessage = data.Legacy && replay == null ? "旧版服务只保留事件，可切换到「事件回放」" : "所选时段没有连续采样";
        Plot.Set(source, marks, from, until);
        var times = $"{from.ToLocalTime():MM-dd HH:mm:ss} – {until.ToLocalTime():MM-dd HH:mm:ss}";
        ChartTitle.Text = replay == null ? "网络走势" : "异常回放";
        Summary.Visibility = replay == null ? Visibility.Visible : Visibility.Collapsed;
        Export.IsEnabled = source.Any(s => s.At >= from && s.At < until);
        if (replay != null)
        {
            RangeInfo.Text = $"{times}　·　{replay.Title}　·　仅事件窗口，未统计全天可用率";
            return;
        }
        var stats = PeriodStats.Calculate(source, from, until);
        int count = data.Events.Count(e => !e.IsUdp && e.Start >= from && e.Start < until);
        int udp = data.Events.Count(e => e.IsUdp && e.Start >= from && e.Start < until);
        RangeInfo.Text = $"{times}　·　网络事件 {count} 次　·　UDP 告警 {udp} 次" + (stats.Availability.HasValue ? "" : "　·　有效时长不足");
        Availability.Text = stats.Availability?.ToString("0.00%") ?? "—";
        Coverage.Text = source.Count == 0 ? "未采集" : stats.Coverage.ToString("0.0%");
        Quantile.Text = stats.Median == null ? "—" : $"{stats.Median} / {stats.P95}";
        Jitter.Text = stats.Jitter.HasValue ? $"{stats.Jitter} ms" : "—";
        Missed.Text = Export.IsEnabled ? $"{stats.Timeouts} / {stats.MissingPings}" : "—";
        Outages.Text = stats.Availability.HasValue ? $"{stats.Episodes} 次 · {Duration(stats.Downtime)}" : "—";
    }

    private void RangeClick(object sender, RoutedEventArgs e)
    {
        minutes = int.Parse((string)((RadioButton)sender).Tag, CultureInfo.InvariantCulture);
        replay = null;
        customPeriod = null;
        Period.Visibility = Visibility.Collapsed;
        ResetPlot(sender, e);
    }
    private void ReplayClick(object sender, RoutedEventArgs e)
    {
        replay = data.Events.FirstOrDefault(i => i.Points.Count > 0);
        Period.Visibility = Visibility.Collapsed;
        ResetPlot(sender, e);
    }
    private void CustomClick(object sender, RoutedEventArgs e)
    {
        Period.Visibility = Visibility.Visible;
        FromTime.Text = Plot.Start.ToLocalTime().ToString(InputFormat);
        ToTime.Text = Plot.End.ToLocalTime().ToString(InputFormat);
    }
    private void UsePeriod(object sender, RoutedEventArgs e)
    {
        if (!TryLocal(FromTime.Text, out var start) || !TryLocal(ToTime.Text, out var end) ||
            end <= start || end - start > TimeSpan.FromDays(30) || end > DateTime.UtcNow.AddSeconds(1))
        {
            PeriodHint.Text = "请填有效时间，最晚为现在，最长 30 天";
            return;
        }
        PeriodHint.Text = "本机时间 · 最长 30 天";
        customPeriod = (start, end);
        replay = null;
        ResetPlot(sender, e);
    }
    private static bool TryLocal(string value, out DateTime utc)
    {
        utc = default;
        if (!DateTime.TryParseExact(value.Trim(), [InputFormat,"yyyy-MM-dd HH:mm"], CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var local) || TimeZoneInfo.Local.IsInvalidTime(local)) return false;
        utc = local.ToUniversalTime();
        return utc.Year >= 2000 && utc.Year < 2100;
    }
    private void ResetPlot(object sender, RoutedEventArgs e) { zoomFrom = zoomUntil = null; RenderPeriod(); }

    internal void SelectEvents(bool show)
    {
        eventPage = show;
        Home.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
        Timeline.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (show) FilterEvents();
    }
    private void OpenLatest(object sender, RoutedEventArgs e)
    {
        if (data.Events.Count > 0) OpenIncident(data.Events[0]);
    }
    private void OpenIncident(Incident item)
    {
        ClearFilters(this, new RoutedEventArgs());
        ShowEvents?.Invoke();
        FilterEvents(item);
        if (EventList.SelectedItem != null) EventList.ScrollIntoView(EventList.SelectedItem);
    }
    private void ClearFilters(object sender, RoutedEventArgs e)
    {
        kind = "";
        TypeChoice.Content = "全部类型 ▾";
        DayFilter.Text = "";
        FilterEvents();
    }
    private void FilterChange(object sender, TextChangedEventArgs e)
    {
        if (IsLoaded) FilterEvents();
    }
    private void TypeClick(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = TypeChoice, Placement = PlacementMode.Bottom };
        foreach (var label in data.Events.Select(x => x.Kind).Distinct().Order().Prepend("全部类型"))
        {
            var option = new MenuItem { Header = label };
            option.Click += (_, _) =>
            {
                kind = label == "全部类型" ? "" : label;
                TypeChoice.Content = label + " ▾";
                FilterEvents();
            };
            menu.Items.Add(option);
        }
        menu.IsOpen = true;
    }
    private void FilterEvents(Incident? select = null)
    {
        var old = select ?? (EventList.SelectedItem as EventRow)?.Entry;
        string query = DayFilter.Text.Trim();
        bool valid = DateTime.TryParseExact(query, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day);
        var filtered = data.Events.Where(i => (kind == "" || i.Kind == kind) &&
            (query == "" || valid && i.Start.ToLocalTime().Date <= day && i.Last.ToLocalTime().Date >= day))
            .Select(i => new EventRow(i)).ToArray();
        EventCount.Text = $"事件时间线  ·  {filtered.Length}";
        changing = true;
        int topIndex = EventList.SelectedIndex;
        EventList.ItemsSource = filtered;
        EventList.SelectedItem = filtered.FirstOrDefault(r => r.Entry.Start == old?.Start && r.Entry.IsUdp == old.IsUdp) ?? filtered.FirstOrDefault();
        changing = false;
        if (EventList.SelectedIndex >= 0 && topIndex > 0) EventList.ScrollIntoView(EventList.SelectedItem);
        DisplayEvent();
        if (query.Length > 0 && !valid) EventName.Text = "日期格式为 yyyy-MM-dd";
    }
    private void IncidentChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!changing && IsLoaded) { EventScroll.ScrollToTop(); DisplayEvent(); }
    }
    private void DisplayEvent()
    {
        var item = (EventList.SelectedItem as EventRow)?.Entry;
        EventName.Text = item?.Title ?? "没有符合条件的事件";
        EventWhen.Text = item == null ? "" : $"{item.Start.ToLocalTime():yyyy-MM-dd HH:mm:ss}　至　{item.Last.ToLocalTime():yyyy-MM-dd HH:mm:ss}（记录结束）";
        EventDetails.Text = item?.Detail ?? "";
        LocalInfo.Text = item?.LocalDetail ?? "";
        Bandwidth.Present(item);
        CopyStatus.Text = "";
        Copy.IsEnabled = item != null;
        bool hasSamples = item?.Points.Count > 0;
        Locate.IsEnabled = hasSamples;
        MiniKey.Visibility = Mini.Visibility = hasSamples ? Visibility.Visible : Visibility.Collapsed;
        if (hasSamples)
        {
            var ev = item!;
            bool same = Mini.Markers.Count == 1 && Mini.Markers[0].Start == ev.Start && Mini.Markers[0].IsUdp == ev.IsUdp;
            var from = same ? Mini.Start : ev.Points[0].At.AddSeconds(-3);
            var to = same && Mini.End < Mini.Markers[0].Last ? Mini.End : ev.Points[^1].At.AddSeconds(3);
            Mini.Set(ev.Points, [ev], from, to);
        }
    }
    private void LocateClick(object sender, RoutedEventArgs e)
    {
        if (EventList.SelectedItem is not EventRow row) return;
        replay = row.Entry;
        Period.Visibility = Visibility.Collapsed;
        Replay.IsChecked = true;
        ShowHome?.Invoke();
        ResetPlot(sender, e);
    }
    internal static string SummaryOf(Incident ev) => $"{ev.Start.ToLocalTime():yyyy-MM-dd HH:mm:ss}  {ev.Title}\n{ev.Detail}";
    private void CopyClick(object sender, RoutedEventArgs e)
    {
        if (EventList.SelectedItem is not EventRow row) return;
        try
        {
            Clipboard.SetText((data.Demo ? "【模拟数据】\n" : "") + SummaryOf(row.Entry));
            CopyStatus.Text = "已复制";
        }
        catch (System.Runtime.InteropServices.ExternalException) { CopyStatus.Text = "剪贴板忙，请重试"; }
    }
    private async void ExportClick(object sender, RoutedEventArgs e)
    {
        var picker = new SaveFileDialog { FileName = $"NetworkLens-{DateTime.Now:yyyyMMdd-HHmmss}.csv", Filter = "CSV 文件|*.csv", OverwritePrompt = true };
        if (picker.ShowDialog(Window.GetWindow(this)) != true) return;
        var source = Plot.Source;
        var from = Plot.Start;
        var end = Plot.End;
        string category = data.Demo ? "模拟" : replay == null ? "连续" : "事件";
        try
        {
            await Task.Run(() => ExportFile(picker.FileName, source, from, end, category));
            Foot.Text = "已导出当前图表时段 · 仅含采样时间、状态及指标";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Foot.Text = "无法写入，请检查文件是否被占用或目录权限"; }
    }
    internal static void ExportFile(string path, IReadOnlyList<Sample> source, DateTime from, DateTime end, string category)
    {
        using var file = new StreamWriter(path, false, new UTF8Encoding(true));
        file.WriteLine("来源,本地采样时间,状态,采样间隔秒,网关ms,国内ms,VPS_Ping_ms,QUIC_ms,代理ms,备用ms,主站首字节ms,备用首字节ms,上传B每秒,下载B每秒,UDP端口数,UDP告警");
        static string Ms(int n) => n > 0 ? n.ToString(CultureInfo.InvariantCulture) : Timing(n);
        static string Number(long n) => n < 0 ? "" : n.ToString(CultureInfo.InvariantCulture);
        foreach (var s in source)
        {
            if (s.At < from || s.At >= end) continue;
            file.WriteLine(string.Join(",", category, s.At.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss.fff zzz", CultureInfo.InvariantCulture),
                State(s), s.Interval, Ms(s.Gateway), Ms(s.Domestic), Ms(s.Ping), Ms(s.Quic), Ms(s.Proxy), Ms(s.Backup),
                Ms(s.FirstByte), Ms(s.BackupFirstByte), Number(s.Up), Number(s.Down), Number(s.Ports), s.UdpAlarm ? "是" : "否"));
        }
    }
    private void HelpClick(object sender, RoutedEventArgs e)
    {
        MessageBox.Show(Window.GetWindow(this),
            "后台由 UdpPortWatch 单独采集。1.1 只有约 5 分钟一次的快照和事件窗口，升级采集端后才有连续历史。\n\n" +
            "默认每 30 秒检测一轮，异常时提高采样频率，长异常逐步降频。原始点按 UTC 日轮换，32 槽最多约 44 MiB。关闭窗口不影响服务。\n\n" +
            "可用率只计算已观测的代理业务时长，按每轮到下一轮的间隔估计，断采只保留一个采样周期。抖动取相邻同站耗时差的加权中位数。Ping 未回包单列。\n\n" +
            "管理员可在服务数据目录的 sampling.txt 选填 15、30、60 秒或 pause。暂停只停止联网轮询，UDP 仍记录。写回数字恢复。此窗口只读。",
            "采样与统计", MessageBoxButton.OK, MessageBoxImage.Information);
    }
}
