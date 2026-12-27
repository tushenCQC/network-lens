using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using NetworkLens;

internal static class WindowTest
{
    static MainWindow win = null!;
    static Dashboard dash = null!;
    static bool Has(string arg) => Environment.GetCommandLineArgs().Contains(arg);
    static void Require(bool value, string label) { if (!value) throw new InvalidOperationException(label); }
    static T Get<T>(object obj, string name) => (T)obj.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(obj)!;
    static object? Call(object obj, string name, params object[] args) => obj.GetType().GetMethod(name, BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance)!.Invoke(obj, args);
    static T Find<T>(string name) where T : FrameworkElement => (T)(win.FindName(name) ?? dash.FindName(name));
    static void Click(string name)
    {
        var button = Find<ButtonBase>(name);
        Require(button.IsVisible && button.IsEnabled, name+" unavailable");
        if (button is RadioButton radio) radio.IsChecked = true;
        button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent,button));
    }
    static async Task Settle()
    {
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        win.UpdateLayout();
    }
    [STAThread]
    public static int Main()
    {
        if (!Has("--demo") || !Has("--background-check")) throw new InvalidOperationException("Use --demo --background-check");
        var app = new App { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.InitializeComponent();
        app.Startup += (_,_) => app.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle,
            new Action(async () => {
                try
                {
                    win = (MainWindow)app.MainWindow;
                    dash = (Dashboard)win.FindName("Monitor");
                    await Get<Task>(dash,"InitialLoad");
                    await Settle();
                    await Charts();
                    Console.WriteLine("PASS");
                    win.Close();
                    app.Shutdown(0);
                }
                catch (Exception e) { Console.Error.WriteLine(e); app.Shutdown(1); }
            }));
        return app.Run();
    }
    static async Task Charts()
    {
        var plot = Find<TrendChart>("Plot");
        var a = Get<DateTime>(plot, "Start");
        var b = Get<DateTime>(plot, "End");
        Require((b - a).TotalMinutes == 60,"default duration");
        Snap("overview.png");
        Call(plot,"PointAt",plot.ActualWidth * .67);
        await Settle();
        Require(Get<string>(plot, "HoverReading")?.Contains("QUIC") == true,"hover values");
        Snap("hover.png");
        Call(plot,"Zoom",plot.ActualWidth * .5, .55d);
        await Settle();
        Require(Get<DateTime>(plot,"Start") > a && Get<DateTime>(plot,"End") < b,"zoom");
        Call(plot,"Pick",100d,380d);
        await Settle();
        Require((Get<DateTime>(plot,"End") - Get<DateTime>(plot,"Start")).TotalSeconds < 1400,"drag");
        var legend=(ToggleButton)Find<WrapPanel>("Legend").Children[0];
        var toggle = (IToggleProvider)new ToggleButtonAutomationPeer(legend).GetPattern(PatternInterface.Toggle);
        toggle.Toggle();
        Require(legend.IsChecked == false,"hide curve");
        toggle.Toggle();
        Call(plot,"PointAt",-1d);
        Call(dash,"ResetPlot",dash,new RoutedEventArgs());
        await Settle();
        double eventX = 68 + (plot.ActualWidth - 83) * (2020.0/3600);
        Call(plot,"Pick",eventX,eventX);
        await Settle();
        Require(Find<ListBox>("EventList").IsVisible && Find<ListBox>("EventList").Items.Count == 1,"chart selection");
        Snap("timeline.png");
        var panel = Find<TrafficPanel>("Bandwidth");
        T Part<T>(string name) where T : FrameworkElement => (T)panel.FindName(name);
        Require(Part<TextBlock>("UploadName").Text.Contains("CloudSync") && Part<TextBlock>("DownloadName").Text.Contains("Browser"), "direction leaders");
        Require(Part<TextBlock>("UploadRate").Text.Contains("100 Mbps"),"pre-incident peak");
        Part<ToggleButton>("Expand").IsChecked = true;
        var board = Part<ItemsControl>("Rankings");
        await Settle();
        Require(board.Items.Count == 3 && Get<string>(board.Items[0],"Percent").Contains("83.3"), "proxy excluded");
        Require(Get<string>(board.Items[0],"Details").Contains("2048"),"second process");
        Snap("ranking.png");
        var firstRow = (ContentPresenter)board.ItemContainerGenerator.ContainerFromIndex(0);
        var details = (ToggleButton)firstRow.ContentTemplate.FindName("OpenProcess", firstRow);
        details.IsChecked = true;
        await Settle();
        Require(Get<bool>(board.Items[0], "Expanded"), "process expansion failed");
        Snap("processes.png");
        details.IsChecked = false;
        var downTab = Part<RadioButton>("DownTab");
        downTab.IsChecked = true;
        downTab.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent,downTab));
        await Settle();
        Require(Get<string>(board.Items[0],"Name") == "Browser.exe", "download order");
        Snap("downloads.png");
        win.Width = win.MinWidth;
        await Settle();
        Snap("narrow-ranking.png");
        win.Width = 1050;
        await Settle();
        Find<TextBox>("DayFilter").Text = "2000-01-01";
        Require(Find<ListBox>("EventList").Items.Count == 0,"date filter");
        Call(dash,"ClearFilters",dash,new RoutedEventArgs()); Click("Locate"); await Settle();
        Require(!Find<Border>("Summary").IsVisible,"replay stats");
        foreach (var range in Find<StackPanel>("Ranges").Children.OfType<RadioButton>().Where(b => b.Tag != null))
        {
            range.IsChecked=true;
            range.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent,range));
            var delta=(Get<DateTime>(plot,"End") - Get<DateTime>(plot,"Start")).TotalMinutes;
            Require(Math.Abs(delta - int.Parse((string)range.Tag)) < .001, "range " + range.Tag);
        }
        Click("Hour");
        win.Width=win.MinWidth;
        win.Height=win.MinHeight;
        await Settle();
        Snap("compact.png");
        Require(Find<ScrollViewer>("Home").ScrollableHeight > 0,"compact scroll");
        Click("SitesTab"); await Settle();
        Require(!Find<Button>("VerifyButton").IsEnabled && !Find<Button>("RefreshButton").IsEnabled, "live actions in demo");
        Click("CompareTab"); await Settle();
        var comparison = Find<CompareView>("Compare");
        Require(comparison.IsVisible && !((Button)comparison.FindName("RunCompare")).IsEnabled &&
            ((ItemsControl)comparison.FindName("HistoryRows")).Items.Count == 0, "demo comparison must be offline and empty");
        Snap("comparison.png");
        Console.WriteLine("CHART controls, all presets, event selection, date filter, replay and minimum size checked");
    }
    private static void Snap(string name)
    {
        var content = (FrameworkElement)win.Content;
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(content.ActualWidth), (int)Math.Ceiling(content.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(content);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var output = File.Create(Path.Combine(AppContext.BaseDirectory, name));
        encoder.Save(output);
    }
}
