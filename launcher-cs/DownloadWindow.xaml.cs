using System.Windows;
using System.Windows.Input;
using NewYearLauncher.Core;

namespace NewYearLauncher;

public partial class DownloadWindow : Window
{
    private readonly IProgress<PackProgress> _progress;
    private CancellationTokenSource? _cts;
    private bool _finished;

    public DownloadWindow()
    {
        InitializeComponent();
        _progress = new Progress<PackProgress>(OnProgress);
        Loaded += async (_, _) => await RunAsync();
        Closing += (_, _) =>
        {
            if (!_finished) _cts?.Cancel();
        };
    }

    private async Task RunAsync()
    {
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        _finished = false;
        RetryButton.Visibility = Visibility.Collapsed;
        CloseButton.Visibility = Visibility.Collapsed;
        CancelButton.Visibility = Visibility.Visible;
        CancelButton.IsEnabled = true;
        Bar.IsIndeterminate = true;
        Bar.Value = 0;
        PercentText.Text = "";
        StatusText.Text = "Получаю список файлов с GitHub…";
        DetailText.Text = "Загрузка идёт с GitHub Releases. Если связь прервётся, файлы докачаются с места остановки.";
        try
        {
            await PackInstaller.InstallAsync(LauncherCore.Root, _progress, _cts.Token);
            _finished = true;
            DialogResult = true;
            Close();
        }
        catch (OperationCanceledException)
        {
            _finished = true;
            DialogResult = false;
            Close();
        }
        catch (Exception ex)
        {
            _finished = false;
            Bar.IsIndeterminate = false;
            StatusText.Text = "Не удалось скачать сборку";
            DetailText.Text = ex.Message + "\n\nПроверь подключение к GitHub. Кнопка «Повторить» продолжит загрузку с места остановки.";
            PercentText.Text = "";
            CancelButton.Visibility = Visibility.Collapsed;
            RetryButton.Visibility = Visibility.Visible;
            CloseButton.Visibility = Visibility.Visible;
        }
    }

    private void OnProgress(PackProgress p)
    {
        StatusText.Text = p.Status;
        if (p.Indeterminate)
        {
            Bar.IsIndeterminate = true;
            PercentText.Text = "";
        }
        else
        {
            Bar.IsIndeterminate = false;
            Bar.Value = Math.Clamp(p.Fraction * 100.0, 0, 100);
            PercentText.Text = $"{Bar.Value:0}%";
        }
    }

    private async void RetryButton_Click(object sender, RoutedEventArgs e) => await RunAsync();

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        CancelButton.IsEnabled = false;
        StatusText.Text = "Отмена загрузки…";
        _cts?.Cancel();
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        _finished = true;
        DialogResult = false;
        Close();
    }

    private void TitleBar_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left)
        {
            try { DragMove(); } catch { }
        }
    }
}
