using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;

namespace NetworkLens;

public partial class CompareView : UserControl
{
    private readonly List<ComparisonResult> history = [];
    private CancellationTokenSource? active;
    private ComparisonOptions? confirmation;
    private bool historyReady;
    private bool canSave = true;
    public bool IsRunning => active is not null;

    public CompareView()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            if (historyReady) return;
            historyReady = true;
            UpdateEstimate();
            if (Environment.GetCommandLineArgs().Contains("--demo"))
            {
                RunCompare.IsEnabled = false;
                HistoryNote.Text = "离线演示 · 退出演示模式后可测试线路并查看本地记录。";
                return;
            }
            try
            {
                history.AddRange(ComparisonHistory.Read());
                DisplayHistory();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
            {
                canSave = false;
                HistoryNote.Text = "无法读取旧记录，新结果仅在本次窗口中显示。";
            }
        };
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible && confirmation is not null) ResetConfirmation();
        };
    }

    public void Cancel() => active?.Cancel();

    private ComparisonOptions Selection() => new(ViaProxy.IsChecked == true, Warm.IsChecked == true,
        Multi.IsChecked == true ? 4 : 1, One.IsChecked == true ? 1 : Eight.IsChecked == true ? 8 : 0, RunLabel.Text.Trim());

    private void ChoiceChanged(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || IsRunning) return;
        ResetConfirmation();
        UpdateEstimate();
    }

    private void ResetConfirmation()
    {
        confirmation = null;
        ConfirmDownload.Visibility = Visibility.Collapsed;
        Feedback.Text = "";
        RunCompare.Content = "开始对照";
    }

    private void UpdateEstimate()
    {
        var selected = Selection();
        string path = selected.Proxy ? "仅用本机 HTTP 系统代理" : "跳过系统代理，仍可能经 TUN";
        string amount = selected.Megabytes == 0 ? "仅传输小请求" : $"合计下载 {selected.Megabytes} MB，另有小请求";
        Budget.Text = $"{path}。{amount}及协议开销，最长 {ManualComparison.TimeoutSeconds} 秒，可随时停止。";
    }

    private async void RunClick(object sender, RoutedEventArgs e)
    {
        if (active is not null)
        {
            RunCompare.IsEnabled = false;
            Feedback.Text = "正在停止…";
            Cancel();
            return;
        }
        if (confirmation is not null)
        {
            ResetConfirmation();
            return;
        }
        var options = Selection();
        if (options.Megabytes > 0)
        {
            confirmation = options;
            Feedback.Text = $"将下载 {options.Megabytes} MB，可能影响视频播放。";
            ConfirmDownload.Visibility = Visibility.Visible;
            RunCompare.Content = "取消";
            return;
        }
        await Execute(options);
    }

    private async void ConfirmClick(object sender, RoutedEventArgs e)
    {
        if (confirmation is null || confirmation != Selection() || IsRunning) return;
        await Execute(confirmation);
    }

    private async Task Execute(ComparisonOptions options)
    {
        ResetConfirmation();
        using var lease = ManualGate.TryEnter();
        if (lease is null)
        {
            Feedback.Text = "网站测试正在进行，请先停止或等它结束。";
            return;
        }
        using var cancellation = new CancellationTokenSource();
        active = cancellation;
        Options.IsEnabled = false;
        RunCompare.Content = "停止对照";
        Feedback.Text = "正在测量空闲延迟…";
        TransferProgress.Maximum = Math.Max(1, options.Megabytes * ManualComparison.Megabyte);
        TransferProgress.Value = 0;
        TransferProgress.Visibility = options.Megabytes == 0 ? Visibility.Collapsed : Visibility.Visible;
        var progress = new Progress<int>(count =>
        {
            if (active != cancellation || cancellation.IsCancellationRequested) return;
            TransferProgress.Value = count;
            Feedback.Text = $"已下载 {count / (double)ManualComparison.Megabyte:0.0} / {options.Megabytes} MB";
        });
        try
        {
            var result = await Task.Run(() => ManualComparison.Run(options, progress, cancellation.Token));
            cancellation.Token.ThrowIfCancellationRequested();
            history.Insert(0, result);
            if (history.Count > 60) history.RemoveAt(60);
            DisplayHistory();
            Feedback.Text = "对照完成";
            if (canSave)
            {
                try { ComparisonHistory.Write(history); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Feedback.Text = "对照完成，历史保存失败。";
                }
            }
        }
        catch (OperationCanceledException)
        {
            Feedback.Text = cancellation.IsCancellationRequested ? "对照已停止" : "对照超时，已结束。";
        }
        catch (Exception ex)
        {
            Feedback.Text = cancellation.IsCancellationRequested ? "对照已停止" : ex.GetBaseException() switch
            {
                InvalidDataException or InvalidOperationException => ex.GetBaseException().Message,
                HttpRequestException => "HTTPS 请求失败，请检查网络和代理设置。",
                _ => "对照未完成，请检查网络、代理和测速站可达性。"
            };
        }
        finally
        {
            active = null;
            Options.IsEnabled = RunCompare.IsEnabled = true;
            TransferProgress.Visibility = Visibility.Collapsed;
            RunCompare.Content = "开始对照";
        }
    }

    private void DisplayHistory()
    {
        HistoryRows.ItemsSource = history.ToArray();
        HistoryNote.Visibility = history.Count == 0 || !canSave ? Visibility.Visible : Visibility.Collapsed;
    }
}
