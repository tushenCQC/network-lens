using LensData;
using System.Windows;
using System.Windows.Controls;

namespace NetworkLens;

public partial class TrafficPanel : UserControl
{
    private TrafficReport? report;
    private DateTime? selected;
    private sealed record Row(string Name, string Color, string Mean, string Peak, string Time,
        double Share, string Details)
    {
        public bool Expanded { get; set; }
        public string Percent => Share is > 0 and < .001 ? "<0.1%" : $"{Share:0.#%}";
    }

    public TrafficPanel() => InitializeComponent();

    internal static string Rate(double bytesPerSecond)
    {
        double bits = bytesPerSecond * 8;
        return bits switch
        {
            >= 1_000_000 => $"{bits / 1_000_000:0.##} Mbps",
            >= 1_000 => $"{bits / 1_000:0.#} Kbps",
            _ => $"{bits:0.#} bps"
        };
    }
    private static string Size(long bytes) => bytes switch
    {
        >= 1_000_000_000 => $"{bytes / 1_000_000_000d:0.##} GB",
        >= 1_000_000 => $"{bytes / 1_000_000d:0.##} MB",
        >= 1_000 => $"{bytes / 1_000d:0.##} KB",
        _ => $"{bytes} B"
    };
    private static long Amount(SoftwareUsage s, bool up) => up ? s.Up : s.Down;
    private static long Peak(SoftwareUsage s, bool up) => up ? s.UpPeak : s.DownPeak;

    internal void Present(Incident? incident)
    {
        Visibility = incident == null || incident.IsUdp ? Visibility.Collapsed : Visibility.Visible;
        if (selected != incident?.Start)
        {
            Expand.IsChecked = false;
            ByVolume.IsChecked = UpTab.IsChecked = true;
            Rankings.ItemsSource = null;
            selected = incident?.Start;
        }
        report = incident?.Traffic;
        bool usable = report?.Seconds > 0;
        Heading.Text = report?.Simulation == true ? "软件带宽 · 模拟数据" : "软件带宽";
        Expand.Visibility = Leaders.Visibility = usable ? Visibility.Visible : Visibility.Collapsed;
        if (!usable)
        {
            Notice.Text = !string.IsNullOrEmpty(incident?.TrafficWarning) ? incident.TrafficWarning :
                report == null || string.IsNullOrWhiteSpace(report.Note) ? "当时未采集" : report.Note;
            Rankings.ItemsSource = null;
            Expand.IsChecked = false;
            return;
        }
        var r = report!;
        string span = r.From.ToLocalTime().Date == r.Until.ToLocalTime().Date ? "HH:mm:ss" : "MM-dd HH:mm:ss";
        Notice.Text = $"{r.From.ToLocalTime().ToString(span)} – {r.Until.ToLocalTime().ToString(span)}   ·   有效 {r.Seconds} 秒" +
            (r.Missing > 0 ? $"   ·   缺测 {r.Missing} 秒" : "") + "   ·   按已识别应用的平均速率";
        Leader(r, true, UploadName, UploadRate);
        Leader(r, false, DownloadName, DownloadRate);
        RenderRows();
    }

    private static void Leader(TrafficReport r, bool up, TextBlock name, TextBlock speed)
    {
        var top = r.Software.Where(s => s.Role == TrafficRole.App && Amount(s, up) > 0).MaxBy(s => Amount(s, up));
        string prefix = up ? "↑ 上传   " : "↓ 下载   ";
        if (top == null)
        {
            var fallback = r.Software.Where(s => Amount(s, up) > 0).MaxBy(s => Amount(s, up));
            name.Text = prefix + (fallback == null ? "未观察到流量" :
                fallback.Role == TrafficRole.Unknown ? "未归属" : "仅能定位代理/系统");
            speed.Text = fallback == null ? "—" : $"{Rate((double)Amount(fallback, up) / r.Seconds)}  ·  峰值 {Rate(Peak(fallback, up))}";
            return;
        }
        name.Text = prefix + top.Image;
        speed.Text = $"{Rate((double)Amount(top, up) / r.Seconds)}  ·  峰值 {Rate(Peak(top, up))}";
    }

    private void Change(object sender, RoutedEventArgs args) => RenderRows();

    private static string ProcessText(SoftwareUsage s, bool up)
    {
        var parts = s.Processes.OrderByDescending(p => up ? p.Up : p.Down).Select(p =>
        {
            string birth = p.Birth > 0 ? DateTime.FromFileTimeUtc(p.Birth).ToLocalTime().ToString("MM-dd HH:mm:ss.fff") : "未核实";
            return $"PID {p.Pid}   启动 {birth}   ↑ {Size(p.Up)}   ↓ {Size(p.Down)}";
        });
        return string.Join(Environment.NewLine, parts.DefaultIfEmpty("进程身份未记录"));
    }

    private void RenderRows()
    {
        if (report is not { Seconds: > 0 } r) return;
        bool up = UpTab.IsChecked == true;
        var total = up ? r.AppUp : r.AppDown;
        var direction = up ? "上传" : "下载";
        Basis.Text = $"占比按窗口内已识别应用的{direction}总量（{Size(total)}）计算。峰值为 1 秒速率。";
        var open = Rankings.Items.OfType<Row>().Where(x => x.Expanded).Select(x => x.Name).ToHashSet();
        var apps = r.Software.Where(s => s.Role == TrafficRole.App && Amount(s, up) > 0)
            .OrderByDescending(s => ByPeak.IsChecked == true ? Peak(s, up) : Amount(s, up))
            .ThenBy(s => s.Image, StringComparer.OrdinalIgnoreCase);
        Rankings.ItemsSource = apps.Select(s => new Row(s.Image, up ? "#B7A5FF" : "#63C9F4",
            Rate((double)Amount(s, up) / r.Seconds), Rate(Peak(s, up)),
            (up ? s.UpAt : s.DownAt).ToLocalTime().ToString("HH:mm:ss"),
            total > 0 ? (double)Amount(s, up) / total : 0, ProcessText(s, up)) { Expanded = open.Contains(s.Image) }).ToArray();
        var notes = new List<string>();
        foreach (var s in r.Software.Where(s => s.Role != TrafficRole.App && Amount(s, up) > 0)
                     .OrderByDescending(s => Amount(s, up)))
        {
            string role = s.Role switch { TrafficRole.Relay => "代理转发", TrafficRole.System => "系统", _ => "未归属" };
            var display = s.Role == TrafficRole.Unknown ? "" : " " + s.Image;
            notes.Add($"{role}{display}   ·   平均 {Rate((double)Amount(s, up) / r.Seconds)}   ·   峰值 {Rate(Peak(s, up))}  {(up ? s.UpAt : s.DownAt).ToLocalTime():HH:mm:ss}");
        }
        if (notes.Count > 0) notes.Insert(0, "以下流量单列，排除在应用占比之外");
        if (r.Note.Length > 0) notes.Add(r.Note);
        notes.Add("仅反映同期收发量，无法单凭排名确定故障原因。");
        Other.Text = string.Join(Environment.NewLine, notes);
    }
}
