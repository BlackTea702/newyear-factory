using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using NewYearLauncher.Core;

namespace NewYearLauncher;

public partial class MainWindow : Window
{
    private sealed class Config
    {
        public string Nick { get; set; } = "Player";
        public int RamGb { get; set; } = 8;
        // "zgc" (recommended by Distant Horizons) or "g1" as a fallback
        public string Gc { get; set; } = "zgc";
        // one-time flag: winter resource packs were written into game/options.txt before a launch
        public bool PacksInitialized { get; set; } = false;
    }

    private sealed class Snowflake
    {
        public required TextBlock El;
        public double X, Y, Speed, Phase;
    }

    private static readonly Regex NickRegex = new("^[A-Za-z0-9_]{3,16}$");
    private static readonly SolidColorBrush BrushGold = new(Color.FromRgb(0xF7, 0xC9, 0x48));
    private static readonly SolidColorBrush BrushGreen = new(Color.FromRgb(0x35, 0xC2, 0x6B));
    private static readonly SolidColorBrush BrushRed = new(Color.FromRgb(0xE5, 0x53, 0x4B));
    private static readonly SolidColorBrush BrushMuted = new(Color.FromRgb(0x8F, 0xB0, 0xC4));
    private static readonly SolidColorBrush BrushCyan = new(Color.FromRgb(0x57, 0xD1, 0xC9));

    private readonly Config _cfg;
    private readonly string _configPath;
    private GameHandle? _game;
    private volatile bool _hosting;
    private CancellationTokenSource? _watchCts;
    private CancellationTokenSource? _tunnelCts;
    private Tunn3lClient? _tunnel;
    private long _logPos;
    private int? _activeLanPort;
    private string? _code;
    private bool _closing;
    private readonly Random _rng = new();
    private readonly List<Snowflake> _flakes = new();
    private DispatcherTimer? _snowTimer;

    public MainWindow()
    {
        InitializeComponent();
        _configPath = Path.Combine(LauncherCore.Root, "launcher-config.json");
        _cfg = LoadConfig();
        NickBox.Text = _cfg.Nick;
        foreach (var rb in RamPanel.Children.OfType<RadioButton>())
            if (rb.Tag?.ToString() == _cfg.RamGb.ToString()) rb.IsChecked = true;
        SourceInitialized += (_, _) => ApplyWindowAttributes();
        Loaded += MainWindow_Loaded;
        Closing += MainWindow_Closing;
        SizeChanged += (_, _) => UpdateSnowBounds();
    }

    // ------------------------------------------------------------------ window attrs
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    private void ApplyWindowAttributes()
    {
        try
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            int dark = 1;
            DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int)); // immersive dark mode
            int round = 2;
            DwmSetWindowAttribute(hwnd, 33, ref round, sizeof(int)); // prefer rounded corners (Win 11)
        }
        catch { }
    }

    // ------------------------------------------------------------------ config
    private Config LoadConfig()
    {
        try
        {
            if (File.Exists(_configPath))
            {
                var c = JsonSerializer.Deserialize<Config>(File.ReadAllText(_configPath, Encoding.UTF8));
                if (c != null)
                {
                    if (string.IsNullOrWhiteSpace(c.Nick)) c.Nick = "Player";
                    if (c.RamGb < 4 || c.RamGb > 32) c.RamGb = 8;
                    if (!string.Equals(c.Gc, "g1", StringComparison.OrdinalIgnoreCase)) c.Gc = "zgc";
                    return c;
                }
            }
        }
        catch { }
        return new Config();
    }

    private int RamGb
    {
        get
        {
            foreach (var rb in RamPanel.Children.OfType<RadioButton>())
                if (rb.IsChecked == true && int.TryParse(rb.Tag?.ToString(), out int gb)) return gb;
            return 8;
        }
    }

    private void SaveConfig()
    {
        try
        {
            _cfg.Nick = NickBox.Text.Trim();
            _cfg.RamGb = RamGb;
            File.WriteAllText(_configPath, JsonSerializer.Serialize(_cfg, new JsonSerializerOptions { WriteIndented = true }), Encoding.UTF8);
        }
        catch { }
    }

    // ------------------------------------------------------------------ startup
    private void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        InitSnow();
        if (!PackInstaller.IsInstalled(LauncherCore.Root))
        {
            // The installer only places this small launcher into the selected folder.
            // game/ and runtime/ are downloaded from GitHub Releases on first run.
            Hide();
            var download = new DownloadWindow();
            bool ok = download.ShowDialog() == true;
            if (!ok)
            {
                Close();
                return;
            }
            Show();
            Activate();
        }
        RefreshStatus();
    }

    private void RefreshStatus()
    {
        var java = LauncherCore.FindJava();
        if (java != null)
        {
            JavaStatusText.Text = "Java 21 готова";
            JavaDot.Fill = BrushGreen;
        }
        else
        {
            JavaStatusText.Text = "Java 21 не найдена";
            JavaDot.Fill = BrushRed;
        }
        int mods = LauncherCore.ModCount();
        ModCountText.Text = mods.ToString();
        ModChip.Text = $"{mods} модов";
        FooterRight.Text = $"C# WPF · Java 21 · tunn3l.sh · {mods} модов";
        AppendLog("Лаунчер готов. " + (java ?? "Java 21 не найдена"));
        AppendLog("Папка игры: " + LauncherCore.GameDir);
        AppendLog($"Модов: {mods}. Мир: «{LauncherCore.WorldName}».");
        AppendLog("Карта: Xaero's Minimap + World Map · зум: Z (Just Zoom) · загрузка: «Рождественская ночь на заводе».");
        AppendLog(_cfg.Gc == "g1"
            ? "Сборщик мусора: G1GC (переключается полем \"Gc\": \"g1\"/\"zgc\" в launcher-config.json)."
            : "Сборщик мусора: ZGC + ZGenerational (рекомендация Distant Horizons; G1 включается полем \"Gc\": \"g1\" в launcher-config.json).");
        AppendLog("Подсказка: «Создать мир для друзей» → в игре Esc → «Открыть для сети» → «Начать» — код появится сам.");
    }

    private void MainWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        _closing = true;
        _hosting = false;
        try { _watchCts?.Cancel(); } catch { }
        try { _snowTimer?.Stop(); } catch { }
        StopTunnelInternal(false);
        SaveConfig();
    }

    // ------------------------------------------------------------------ log / status
    private void AppendLog(string text)
    {
        try
        {
            string line = $"[{DateTime.Now:HH:mm:ss}] {text}{Environment.NewLine}";
            if (LogBox.Text.Length > 20000) LogBox.Text = LogBox.Text[^10000..];
            LogBox.AppendText(line);
            LogBox.ScrollToEnd();
        }
        catch { }
    }

    private void SetHostStatus(string text, SolidColorBrush color)
    {
        HostStatusText.Text = text;
        HostStatusText.Foreground = color;
        HostStatusText.ToolTip = text;
        HostDot.Fill = color;
    }

    private void SetCode(string? code)
    {
        _code = string.IsNullOrWhiteSpace(code) ? null : code;
        CodeBox.Text = _code ?? "";
        CodePlaceholder.Visibility = _code == null ? Visibility.Visible : Visibility.Collapsed;
        CopyBtn.IsEnabled = _code != null;
    }

    // ------------------------------------------------------------------ buttons
    private void MinBtn_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void MaxBtn_Click(object sender, RoutedEventArgs e) => ToggleMaximize();

    private void CloseBtn_Click(object sender, RoutedEventArgs e) => Close();

    private void ToggleMaximize()
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        MaxBtn.Content = WindowState == WindowState.Maximized ? "❐" : "▢";
    }

    private void TitleBar_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        if (e.ClickCount == 2) { ToggleMaximize(); return; }
        try { DragMove(); } catch { }
    }

    private bool IsGameRunning()
    {
        try { return _game != null && !_game.Process.HasExited; }
        catch { return false; }
    }

    private bool ValidateNick()
    {
        if (NickRegex.IsMatch(NickBox.Text.Trim())) return true;
        MessageBox.Show(this, "Ник: 3–16 символов, только латиница, цифры и «_».\nНапример: Player_2027.", "Ник",
            MessageBoxButton.OK, MessageBoxImage.Warning);
        NickBox.Focus();
        return false;
    }

    private async void PlayBtn_Click(object sender, RoutedEventArgs e)
    {
        if (IsGameRunning())
        {
            MessageBox.Show(this, "Клиент Minecraft уже запущен. Переключись на его окно.", "Игра уже запущена",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (!ValidateNick()) return;
        SaveConfig();
        _hosting = false;
        _activeLanPort = null;
        try { _watchCts?.Cancel(); } catch { }
        StopTunnelInternal(true);
        SetHostStatus("Хостинг не запущен", BrushMuted);
        StartLaunch(null, null, false);
    }

    private void HostBtn_Click(object sender, RoutedEventArgs e)
    {
        if (IsGameRunning())
        {
            MessageBox.Show(this, "Клиент уже запущен. Если это твой мир — просто открой его для сети (Esc → «Открыть для сети»), и код появится в журнале.",
                "Игра уже запущена", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (!ValidateNick()) return;
        SaveConfig();
        _hosting = true;
        _activeLanPort = null;
        try { _watchCts?.Cancel(); } catch { }
        StopTunnelInternal(true);
        try
        {
            string lp = Path.Combine(LauncherCore.LogsDir, "latest.log");
            _logPos = File.Exists(lp) ? new FileInfo(lp).Length : 0;
        }
        catch { _logPos = 0; }
        bool hasWorld = Directory.Exists(Path.Combine(LauncherCore.GameDir, "saves", LauncherCore.WorldName));
        SetHostStatus("Запускаю мир «New Year 2027»…", BrushGold);
        AppendLog("Хостинг: запускаю клиент в мир «New Year 2027»…");
        if (!hasWorld) AppendLog("Сохранение «New Year 2027» не найдено — выбери мир в меню и открой его для сети.");
        if (!StartLaunch(hasWorld ? "singleplayer" : null, hasWorld ? LauncherCore.WorldName : null, true))
        {
            _hosting = false;
            SetHostStatus("Хостинг не запущен", BrushMuted);
            return;
        }
        _watchCts = new CancellationTokenSource();
        _ = WatchLanAsync(_watchCts.Token);
    }

    private async void JoinBtn_Click(object sender, RoutedEventArgs e)
    {
        if (IsGameRunning())
        {
            MessageBox.Show(this, "Клиент уже работает. Подключись через меню «Сетевая игра» или закрой игру и попробуй снова.",
                "Игра уже запущена", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (!ValidateNick()) return;
        string host; int port;
        try
        {
            (host, port) = LauncherCore.ParseEndpoint(JoinBox.Text);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message + "\n\nПример: tunn3l.sh:16010", "Код приглашения",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            JoinBox.Focus();
            return;
        }
        SaveConfig();
        AppendLog($"Проверяю доступность {host}:{port}…");
        bool ok = await LauncherCore.PingAsync(host, port, 4000);
        if (!ok)
        {
            var r = MessageBox.Show(this,
                $"Не удалось подключиться к {host}:{port}.\n\nХост уже открыл мир для сети и прислал свежий код? Всё равно запустить игру и попробовать?",
                "Сервер не отвечает", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (r != MessageBoxResult.Yes) return;
        }
        _hosting = false;
        _activeLanPort = null;
        try { _watchCts?.Cancel(); } catch { }
        StopTunnelInternal(true);
        SetHostStatus("Хостинг не запущен", BrushMuted);
        AppendLog($"Подключаюсь к {host}:{port}…");
        StartLaunch("multiplayer", $"{host}:{port}", false);
    }

    private void CopyBtn_Click(object sender, RoutedEventArgs e) => CopyCode();

    private void CopyCode()
    {
        if (_code == null) return;
        try
        {
            Clipboard.SetText(_code);
            AppendLog("Код скопирован в буфер обмена.");
        }
        catch (Exception ex) { AppendLog("Не удалось скопировать: " + ex.Message); }
    }

    private void JoinBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        JoinPlaceholder.Visibility = string.IsNullOrEmpty(JoinBox.Text) ? Visibility.Visible : Visibility.Collapsed;
    }

    // ------------------------------------------------------------------ launch / monitor
    private bool StartLaunch(string? qpKind, string? qpValue, bool hosting)
    {
        try
        {
            if (!_cfg.PacksInitialized)
            {
                try
                {
                    LauncherCore.EnsureResourcePacks(new[]
                    {
                        "file/no-snow-grass.zip", "file/christmas-gui.zip",
                    });
                    _cfg.PacksInitialized = true;
                    SaveConfig();
                    AppendLog("Ресурспаки включены: No Snowy Grass, Christmas GUI.");
                }
                catch (Exception ex) { AppendLog("Не удалось включить ресурспаки: " + ex.Message); }
            }
            var handle = LauncherCore.Launch(NickBox.Text.Trim(), RamGb * 1024, qpKind, qpValue, _cfg.Gc);
            _game = handle;
            AppendLog($"Клиент запущен (PID {handle.Process.Id}), память {RamGb} ГБ.");
            if (hosting)
                SetHostStatus("Мир загружается… В игре нажми Esc → «Открыть для сети» → «Начать».", BrushGold);
            _ = MonitorGameAsync(handle, hosting);
            return true;
        }
        catch (Exception ex)
        {
            AppendLog("ОШИБКА запуска: " + ex.Message);
            MessageBox.Show(this, ex.Message, "Не удалось запустить игру", MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }
    }

    private async Task MonitorGameAsync(GameHandle handle, bool hosting)
    {
        int exitCode = -1;
        try { await handle.Process.WaitForExitAsync(); exitCode = handle.Process.ExitCode; } catch { }
        if (_closing) return;
        Dispatcher.Invoke(() =>
        {
            AppendLog($"Клиент завершился (код {exitCode}).");
            if (hosting && _hosting)
            {
                _hosting = false;
                try { _watchCts?.Cancel(); } catch { }
                StopTunnelInternal(true);
                SetHostStatus("Игра закрыта — хостинг завершён.", BrushMuted);
                _activeLanPort = null;
            }
        });
    }

    // ------------------------------------------------------------------ LAN watcher
    private async Task WatchLanAsync(CancellationToken ct)
    {
        string logPath = Path.Combine(LauncherCore.LogsDir, "latest.log");
        var portRegex = new Regex(@"(?:Started serving on|Local game hosted on port)\s+(\d+)");
        while (!ct.IsCancellationRequested && _hosting)
        {
            try
            {
                if (File.Exists(logPath))
                {
                    long size = new FileInfo(logPath).Length;
                    if (size < _logPos) _logPos = 0;
                    if (size > _logPos)
                    {
                        string chunk;
                        using (var fs = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                        using (var sr = new StreamReader(fs, Encoding.UTF8, true, 4096, true))
                        {
                            fs.Seek(_logPos, SeekOrigin.Begin);
                            chunk = await sr.ReadToEndAsync(ct);
                            _logPos = fs.Position;
                        }
                        foreach (Match m in portRegex.Matches(chunk))
                        {
                            if (int.TryParse(m.Groups[1].Value, out int port) && port != _activeLanPort)
                            {
                                _activeLanPort = port;
                                Dispatcher.Invoke(() =>
                                {
                                    AppendLog($"Мир открыт для сети на порту {port}. Поднимаю туннель…");
                                    try
                                    {
                                        var ips = System.Net.Dns.GetHostAddresses(System.Net.Dns.GetHostName())
                                            .Where(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork &&
                                                        !System.Net.IPAddress.IsLoopback(a))
                                            .Select(a => a.ToString()).Distinct().ToList();
                                        if (ips.Count > 0)
                                            AppendLog("Запасной вариант — по локальной сети (тот же Wi-Fi): " +
                                                      string.Join(", ", ips.Select(ip => $"{ip}:{port}")));
                                    }
                                    catch { }
                                    SetHostStatus("Поднимаю туннель tunn3l.sh…", BrushGold);
                                });
                                _ = StartTunnelAsync(port);
                            }
                        }
                        if (chunk.Contains("Stopping server") && _activeLanPort != null)
                        {
                            _activeLanPort = null;
                            Dispatcher.Invoke(() =>
                            {
                                AppendLog("Сервер мира остановлен — закрываю туннель.");
                                StopTunnelInternal(true);
                                SetHostStatus("Мир закрыт. Открой его для сети ещё раз, чтобы пригласить друзей.", BrushMuted);
                            });
                        }
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Dispatcher.Invoke(() => AppendLog("Наблюдение за логом: " + ex.Message));
            }
            try { await Task.Delay(400, ct); } catch (OperationCanceledException) { break; }
        }
    }

    private async Task StartTunnelAsync(int port)
    {
        try { _tunnelCts?.Cancel(); } catch { }
        var cts = new CancellationTokenSource();
        _tunnelCts = cts;
        var old = _tunnel;
        _tunnel = null;
        if (old != null) _ = old.DisposeAsync().AsTask();
        Tunn3lClient? client = null;
        try
        {
            client = new Tunn3lClient(port, msg => Dispatcher.Invoke(() => AppendLog("туннель: " + msg)));
            _tunnel = client;
            string endpoint = await client.StartAsync(cts.Token);
            if (cts.IsCancellationRequested || !_hosting)
            {
                await client.DisposeAsync();
                return;
            }
            Dispatcher.Invoke(() =>
            {
                SetCode(endpoint);
                SetHostStatus($"Хостинг работает. Код для друзей: {endpoint}", BrushGreen);
                AppendLog($"Туннель поднят: {endpoint} → 127.0.0.1:{port}");
                AppendLog("Код скопирован в буфер обмена — отправь его друзьям.");
                CopyCode();
            });
        }
        catch (Exception ex)
        {
            if (!cts.IsCancellationRequested)
            {
                Dispatcher.Invoke(() =>
                {
                    SetHostStatus("Не удалось поднять туннель: " + ex.Message, BrushRed);
                    AppendLog("Ошибка туннеля: " + ex.Message);
                    AppendLog("Проверь интернет и попробуй ещё раз: закрой мир и снова открой его для сети.");
                });
            }
        }
    }

    private void StopTunnelInternal(bool clear)
    {
        try { _tunnelCts?.Cancel(); } catch { }
        _tunnelCts = null;
        var t = _tunnel;
        _tunnel = null;
        if (t != null) _ = t.DisposeAsync().AsTask();
        if (clear) SetCode(null);
    }

    // ------------------------------------------------------------------ snow
    private void InitSnow()
    {
        if (_snowTimer != null) return;
        for (int i = 0; i < 46; i++)
        {
            var tb = new TextBlock
            {
                Text = "❄",
                FontFamily = new FontFamily("Segoe UI Symbol"),
                FontSize = 8 + _rng.NextDouble() * 11,
                Foreground = new SolidColorBrush(Color.FromRgb(255, 255, 255)),
                Opacity = 0.10 + _rng.NextDouble() * 0.32,
                IsHitTestVisible = false,
            };
            SnowCanvas.Children.Add(tb);
            _flakes.Add(new Snowflake
            {
                El = tb,
                X = _rng.NextDouble() * 1100,
                Y = _rng.NextDouble() * 850,
                Speed = 0.35 + _rng.NextDouble() * 0.9,
                Phase = _rng.NextDouble() * Math.PI * 2,
            });
        }
        _snowTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
        _snowTimer.Tick += (_, _) => UpdateSnow();
        _snowTimer.Start();
        UpdateSnowBounds();
    }

    private void UpdateSnowBounds()
    {
        double w = SnowCanvas.ActualWidth > 10 ? SnowCanvas.ActualWidth : 1100;
        double h = SnowCanvas.ActualHeight > 10 ? SnowCanvas.ActualHeight : 850;
        SnowCanvas.Width = w;
        SnowCanvas.Height = h;
        foreach (var f in _flakes)
        {
            if (double.IsNaN(Canvas.GetLeft(f.El))) { Canvas.SetLeft(f.El, f.X % w); Canvas.SetTop(f.El, f.Y % h); }
        }
    }

    private void UpdateSnow()
    {
        double w = SnowCanvas.ActualWidth > 10 ? SnowCanvas.ActualWidth : 1100;
        double h = SnowCanvas.ActualHeight > 10 ? SnowCanvas.ActualHeight : 850;
        foreach (var f in _flakes)
        {
            f.Y += f.Speed;
            f.Phase += 0.025;
            f.X += Math.Sin(f.Phase) * 0.35;
            if (f.Y > h + 12) { f.Y = -12; f.X = _rng.NextDouble() * w; }
            if (f.X < -12) f.X = w + 10;
            if (f.X > w + 12) f.X = -10;
            Canvas.SetLeft(f.El, f.X);
            Canvas.SetTop(f.El, f.Y);
        }
    }
}
