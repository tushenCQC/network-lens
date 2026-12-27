using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using LensData;

namespace NetworkLens;

internal sealed record Metric(string Name, string Color, int Band, Func<Sample, double> Value, bool Default = true)
{
    public Brush Brush { get; } = TrendChart.ColorBrush(Color);
    public string Read(Sample s) => Band switch
    {
        0 => Measurement.Timing((int)Value(s)),
        1 => Measurement.Speed((long)Value(s)),
        _ => Value(s) < 0 ? "未测" : $"{Value(s):0} 个"
    };
}

public sealed class TrendChart : FrameworkElement
{
    internal static readonly Metric[] Lines =
    [
        new("网关", "#7FAFF8", 0, s => s.Gateway), new("国内", "#CC9CF7", 0, s => s.Domestic),
        new("VPS Ping", "#9BAABA", 0, s => s.Ping, false), new("QUIC", "#F0B95F", 0, s => s.Quic),
        new("代理", "#6AE6AE", 0, s => s.Proxy), new("备用", "#E69ACC", 0, s => s.Backup, false),
        new("首字节", "#77D4BD", 0, s => s.FirstByte, false),
        new("下载", "#55C5F2", 1, s => s.Down), new("上传", "#AC93F5", 1, s => s.Up),
        new("UDP 端口", "#E39D73", 2, s => s.Ports)
    ];
    internal readonly HashSet<Metric> Enabled = Lines.Where(m => m.Default).ToHashSet();
    internal event Action<DateTime, DateTime>? RangeChanged;
    internal event Action<Incident>? IncidentPicked;
    internal DateTime Start { get; private set; }
    internal DateTime End { get; private set; }
    internal IReadOnlyList<Sample> Source { get; private set; } = [];
    internal IReadOnlyList<Incident> Markers { get; private set; } = [];
    private readonly Typeface typeface = new("Segoe UI, Microsoft YaHei UI");
    private readonly Brush text = ColorBrush("#AAB4BD"), pale = ColorBrush("#E8EDF0");
    private readonly Brush bad = ColorBrush("#F37D80"), good = ColorBrush("#69DAAA");
    private readonly Pen grid = new(ColorBrush("#34393F"), 1);
    private readonly Pen guide = new(ColorBrush("#80939E"), 1) { DashStyle = DashStyles.Dash };
    private readonly Brush peak = ColorBrush("#12E6B760"), outage = ColorBrush("#29F16D78");
    private readonly Brush recovery = ColorBrush("#186AE6AE"), tooltip = ColorBrush("#FA262D33");
    private readonly Brush selected = ColorBrush("#356AE6AE");
    private const double Left = 68;
    private double WidthOfPlot => Math.Max(1, ActualWidth - Left - 15);
    private double Span => Math.Max(1, (End - Start).TotalSeconds);
    private double? cursor, anchor;
    private DrawingGroup? plot;
    private (double Top, double Height)[] bands = [];
    private double[] scales = [];
    private int begin, end;
    private bool portsOnly;
    internal string EmptyMessage { get; set; } = "所选时段没有连续采样";
    internal string? HoverReading { get; private set; }

    public TrendChart()
    {
        Cursor = Cursors.Cross;
        ClipToBounds = true;
        Focusable = true;
    }

    internal static SolidColorBrush ColorBrush(string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }

    internal void Set(IReadOnlyList<Sample> data, IReadOnlyList<Incident> markers, DateTime from, DateTime until)
    {
        Source = data;
        Markers = markers;
        portsOnly = markers.Count == 1 && markers[0].IsUdp && ReferenceEquals(data, markers[0].Points);
        Start = from;
        End = until;
        begin = Lower(from);
        end = Lower(until);
        Redraw();
    }

    private int Lower(DateTime at)
    {
        int lo = 0, hi = Source.Count;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (Source[mid].At < at) lo = mid + 1;
            else hi = mid;
        }
        return lo;
    }

    internal void Redraw() { plot = null; InvalidateVisual(); }

    private double X(DateTime t) => Left + WidthOfPlot * ((t - Start).TotalSeconds / Span);
    private DateTime TimeAt(double x) => Start.AddSeconds(Span * Math.Clamp((x - Left) / WidthOfPlot, 0, 1));

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        plot = null;
    }

    protected override void OnRender(DrawingContext dc)
    {
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
        if (ActualWidth < 140 || ActualHeight < 105 || End <= Start) return;
        if (plot == null)
        {
            plot = new DrawingGroup();
            using (var context = plot.Open()) DrawPlot(context);
            plot.Freeze();
        }
        dc.DrawDrawing(plot);
        HoverReading = null;
        if (cursor is double x && x >= Left && x <= Left + WidthOfPlot) DrawCursor(dc, x);
    }

    private void Label(DrawingContext dc, string value, double x, double y, Brush brush, double size = 11, double align = 0)
    {
        var formatted = new FormattedText(value, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, typeface, size,
            brush, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        dc.DrawText(formatted, new Point(x - align * formatted.Width, y));
    }

    private static double Nice(double value)
    {
        if (value <= 1) return 1;
        double step = Math.Pow(10, Math.Floor(Math.Log10(value)));
        return Math.Ceiling(value / step) * step;
    }

    private void Shade(DrawingContext dc, DateTime a, DateTime b, Brush brush, double height)
    {
        if (b < Start || a >= End) return;
        double left = Math.Max(Left, X(a));
        dc.DrawRectangle(brush, null, new Rect(left, 11, Math.Max(2, Math.Min(Left + WidthOfPlot, X(b)) - left), height));
    }

    private void DrawPlot(DrawingContext dc)
    {
        double h = ActualHeight - 38;
        bool transfer = Enabled.Any(m => m.Band == 1) && InRange(s => s.Up >= 0 || s.Down >= 0);
        bool ports = Enabled.Any(m => m.Band == 2) && InRange(s => s.Ports >= 0);
        double ratesHeight = transfer ? h * .24 : 0, udpHeight = ports ? h * .16 : 0;
        if (portsOnly && ports) udpHeight = h;
        double main = portsOnly && ports ? 0 : h - ratesHeight - udpHeight - (transfer ? 15 : 0) - (ports ? 15 : 0);
        bands = [(11, main), (11 + main + 15, ratesHeight), (11 + h - udpHeight, udpHeight)];
        scales = [1, 1, 1];
        for (var day = Start.ToLocalTime().Date; day <= End.ToLocalTime().Date; day = day.AddDays(1))
            Shade(dc, day.AddHours(19).ToUniversalTime(), day.AddHours(23).ToUniversalTime(), peak, h);
        foreach (var e in Markers)
        {
            if (e.Start >= End || e.Last < Start) continue;
            Shade(dc, e.Start, e.Recovery ?? e.Last, outage, h);
            if (e.Recovery is DateTime healed)
            {
                Shade(dc, healed, e.Last, recovery, h);
                if (healed >= Start && healed < End) dc.DrawEllipse(good, null, new Point(X(healed), 7), 3, 3);
            }
            if (e.Start >= Start) dc.DrawRectangle(bad, null, new Rect(X(e.Start) - 1.5, 3, 3, 8));
        }
        foreach (var m in Enabled)
        {
            double max = 0;
            for (int i = begin; i < end; i++) max = Math.Max(max, m.Value(Source[i]));
            scales[m.Band] = Math.Max(scales[m.Band], Nice(max));
        }
        for (int i = 0; i < bands.Length; i++)
        {
            var (top, height) = bands[i];
            if (height <= 0) continue;
            int divisions = i == 0 && height > 90 ? 3 : 1;
            for (int j = 0; j <= divisions; j++)
            {
                var y = top + height * j / divisions;
                dc.DrawLine(grid, new Point(Left, y), new Point(Left + WidthOfPlot, y));
                double level = scales[i] * (1 - (double)j / divisions);
                if (j == divisions && height < 30) continue;
                string label = j == divisions ? "0" : i switch
                {
                    0 => $"{level:0.#} ms", 1 => Measurement.Speed((long)level), _ => $"{level:0} UDP"
                };
                Label(dc, label, Left - 9, y - 8, text, 10.5, 1);
            }
        }
        int ticks = Math.Clamp((int)(WidthOfPlot / 118), 2, 8);
        string format = Span < 600 ? "HH:mm:ss" : Span <= 43200 ? "HH:mm" : Span <= 259200 ? "MM/dd HH:mm" : "MM/dd";
        for (int i = 0; i <= ticks; i++)
        {
            double x = Left + WidthOfPlot * i / ticks;
            Label(dc, TimeAt(x).ToLocalTime().ToString(format), x, h + 15, text, 11, i == 0 ? 0 : i == ticks ? 1 : .5);
        }
        if (begin == end || Enabled.Count == 0)
        {
            Label(dc, begin == end ? EmptyMessage : "请选一条曲线", Left + WidthOfPlot / 2, 10 + main / 2 - 9, pale, 13, .5);
            return;
        }
        foreach (var metric in Lines.Where(Enabled.Contains)) DrawSeries(dc, metric);
        // Gaps and failed checks have no ordinate. Keep a marker at the top, never substitute zero.
        int lastMark = -5;
        for (int i = begin; i < end; i++)
        {
            var s = Source[i];
            int x = (int)X(s.At);
            if (x <= lastMark + 2) continue;
            if (portsOnly ? s.Ports < 0 : !s.Observed)
            {
                dc.DrawLine(guide, new Point(x, 11), new Point(x, 11 + h));
                lastMark = x;
            }
            else if (Enabled.Any(m => m.Band == 0 && m.Value(s) < 0))
            {
                dc.DrawLine(new Pen(bad, 1.3), new Point(x - 2, 14), new Point(x + 2, 18));
                dc.DrawLine(new Pen(bad, 1.3), new Point(x - 2, 18), new Point(x + 2, 14));
                lastMark = x;
            }
        }
    }

    private bool InRange(Func<Sample, bool> predicate)
    {
        for (int i = begin; i < end; ++i) if (predicate(Source[i])) return true;
        return false;
    }

    private void DrawSeries(DrawingContext dc, Metric m)
    {
        var (top, height) = bands[m.Band];
        if (height <= 0) return;
        var pen = new Pen(m.Brush, 1.55) { LineJoin = PenLineJoin.Round };
        var path = new StreamGeometry();
        using (var geometry = path.Open())
        {
            int previous = -2, column = -100, count = 0;
            double minY = 0, maxY = 0, lastY = 0;
            Point last = default;
            void Flush()
            {
                if (column < 0) return;
                if (maxY > minY)
                {
                    geometry.LineTo(new Point(column, minY), true, false);
                    geometry.LineTo(new Point(column, maxY), true, false);
                    geometry.LineTo(new Point(column, lastY), true, false);
                }
            }
            for (int i = begin; i < end; i++)
            {
                var s = Source[i];
                double value = m.Value(s);
                if (value < 0 || m.Band == 0 && value == 0) continue;
                int pixel = (int)X(s.At);
                bool join = previous == i - 1 && previous >= 0 && Measurement.Contiguous(Source[previous], s);
                double y = top + height * (1 - value / scales[m.Band]);
                if (join && column == pixel)
                {
                    minY = Math.Min(minY, y);
                    maxY = Math.Max(maxY, y);
                    lastY = y;
                }
                else
                {
                    Flush();
                    if (!join && count == 1) dc.DrawEllipse(m.Brush, null, last, 2.1, 2.1);
                    last = new Point(X(s.At), y);
                    if (join) geometry.LineTo(last, true, false);
                    else { geometry.BeginFigure(last, false, false); count = 0; }
                    column = pixel;
                    minY = maxY = lastY = y;
                    if (end - begin <= 50) dc.DrawEllipse(m.Brush, null, last, 2.1, 2.1);
                }
                count++;
                previous = i;
            }
            Flush();
            if (count == 1) dc.DrawEllipse(m.Brush, null, last, 2.1, 2.1);
        }
        path.Freeze();
        dc.DrawGeometry(null, pen, path);
    }

    private void DrawCursor(DrawingContext dc, double x)
    {
        dc.DrawLine(guide, new Point(x, 6), new Point(x, ActualHeight - 25));
        if (anchor is double a)
            dc.DrawRectangle(selected, null, new Rect(Math.Min(a,x), 8, Math.Abs(x - a), ActualHeight - 33));
        var at = TimeAt(x);
        int index = Lower(at);
        if (index > begin && (index >= end || at - Source[index-1].At <= Source[index].At - at)) index--;
        Sample? s = index >= begin && index < end ? Source[index] : null;
        if (s != null && Math.Abs((s.At - at).TotalSeconds) > s.Interval + 3) s = null;
        var items = Lines.Where(m => Enabled.Contains(m) && (!portsOnly || m.Band == 2)).ToArray();
        string heading = (s?.At ?? at).ToLocalTime().ToString("MM-dd HH:mm:ss") + "   " + (s == null ? "未采集" : portsOnly ? "UDP 端口" : Measurement.State(s));
        HoverReading = heading;
        double height = s == null ? 34 : 35 + Math.Ceiling(items.Length / 2d) * 20;
        double w = Math.Min(310, ActualWidth - 12);
        double left = x + w + 14 > ActualWidth ? Math.Max(4, x - w - 12) : x + 12;
        dc.DrawRoundedRectangle(tooltip, grid, new Rect(left, 7, w, height), 7, 7);
        Label(dc, heading, left + 10, 13, pale, 12);
        if (s == null) return;
        for (int j = 0; j < items.Length; j++)
        {
            var item = items[j];
            var value = item.Read(s);
            Label(dc, item.Name + "  " + value, left + 10 + j % 2 * 148, 35 + j / 2 * 20, item.Brush, 11.5);
            HoverReading += $"  {item.Name} {value}";
        }
    }

    protected override void OnMouseMove(MouseEventArgs e) { base.OnMouseMove(e); PointAt(e.GetPosition(this).X); }
    internal void PointAt(double x) { cursor = x; InvalidateVisual(); }
    protected override void OnMouseLeave(MouseEventArgs e) { base.OnMouseLeave(e); if (anchor == null) { cursor = null; InvalidateVisual(); } }
    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        Zoom(e.GetPosition(this).X, e.Delta > 0 ? .55 : 1.8);
        e.Handled = true;
    }

    internal void Zoom(double x, double factor)
    {
        if (End <= Start) return;
        var center = TimeAt(x);
        double seconds = Math.Clamp(Span * factor, 30, 30 * 86400);
        var from = center.AddSeconds(-seconds * (center - Start).TotalSeconds / Span);
        RangeChanged?.Invoke(from, from.AddSeconds(seconds));
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        anchor = Math.Clamp(e.GetPosition(this).X, Left, Left + WidthOfPlot);
        CaptureMouse();
    }

    protected override void OnLostMouseCapture(MouseEventArgs e) { base.OnLostMouseCapture(e); anchor = null; InvalidateVisual(); }
    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (!anchor.HasValue) return;
        var a = anchor.Value;
        var b = e.GetPosition(this).X;
        ReleaseMouseCapture();
        Pick(a,b);
    }
    internal void Pick(double a, double b)
    {
        if (Math.Abs(a - b) >= 7)
        {
            var from = TimeAt(Math.Min(a, b));
            var until = TimeAt(Math.Max(a, b));
            if ((until - from).TotalSeconds >= 10) RangeChanged?.Invoke(from, until);
            return;
        }
        var ev = Markers.Where(e => X(e.Start) <= a + 5 && X(e.Last) >= a - 5).MinBy(e => Math.Abs(X(e.Start) - a));
        if (ev != null) IncidentPicked?.Invoke(ev);
    }
}
