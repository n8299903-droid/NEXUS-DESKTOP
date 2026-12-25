using Microsoft.Win32;
using System.Diagnostics;
using System.IO;
using System.Media;
using System.Speech.Synthesis;
using System.Management;
using System.Net.NetworkInformation;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using System.Windows.Media.Imaging;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Ellipse = System.Windows.Shapes.Ellipse;
using Button = System.Windows.Controls.Button;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using MessageBox = System.Windows.MessageBox;
using OpenFileDialog = Microsoft.Win32.OpenFileDialog;
using Point = System.Windows.Point;

namespace NexusDesktop;

public partial class MainWindow : Window
{
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly string _dataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NexusDesktop");
    private readonly string _notesFile;
    private readonly string _remoteAppsFile;
    private readonly string _settingsFile;
    private readonly DispatcherTimer _effectsTimer = new() { Interval = TimeSpan.FromMilliseconds(33) };
    private readonly List<VisualParticle> _particles = new();
    private readonly List<PreviewParticle> _previewParticles = new();
    private string _wallpaperPath = "";
    private string _activeAnimatedScene = "aurora";
    private string _lastAppliedVideoWallpaper = "";
    private readonly Random _random = new();
    private string _spideTarget = "";
    private readonly PerformanceCounter? _cpu;
    private List<ProcessInfo> _processes = new();
    private readonly Dictionary<string, string> _startupLaunchTargets = new(StringComparer.OrdinalIgnoreCase);
    private RemoteControlServer? _remote;
    private VoiceAssistantService? _voiceAssistant;
    private SpeechSynthesizer? _voiceSpeaker;
    private System.Windows.Forms.NotifyIcon? _trayIcon;
    private bool _allowExit;

    public MainWindow()
    {
        InitializeComponent();
        Directory.CreateDirectory(_dataDir);
        _notesFile = Path.Combine(_dataDir, "notes.txt");
        _remoteAppsFile = Path.Combine(_dataDir, "remote-apps.json");
        _settingsFile = Path.Combine(_dataDir, "appearance.json");
        try { _cpu = new PerformanceCounter("Processor", "% Processor Time", "_Total"); _cpu.NextValue(); } catch { }
        _timer.Tick += (_, _) => RefreshSystem();
        _effectsTimer.Tick += (_, _) => AnimateParticles();
        _timer.Start();
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        EnsureDesktopShortcut();
        RefreshSystem();
        LoadRemoteApps();
        DisableAutoStart();

        InitializeParticles();
        BuildEffectPreviews();
        LoadAppearance();

        try
        {
            _remote = new RemoteControlServer(_remoteAppsFile,
                Path.Combine(_dataDir, "remote-token.dpapi"),
                message => Dispatcher.Invoke(() => RemoteStatus.Text = message));

            // PIN всегда показывается, даже если сеть/порт требуют внимания.
            RemotePin.Text = _remote.PairingCode;
            _remote.Start();

            string ip = _remote.LocalAddress;
            RemoteAddress.Text = ip == "IP не найден"
                ? "IP не найден — подключи ПК к Wi-Fi/Ethernet"
                : "http://" + ip + ":" + _remote.Port;

            if (ip != "IP не найден")
                ShowQr_Click(this, new RoutedEventArgs());

            RemoteStatus.Text = ip == "IP не найден"
                ? "Сервер запущен на порту " + _remote.Port + ", но IP не найден. Проверь подключение ПК к локальной сети."
                : "Пульт готов. QR уже создан. Подключи телефон к той же Wi-Fi сети.";
        }
        catch (Exception ex)
        {
            if (_remote != null) RemotePin.Text = _remote.PairingCode;
            RemoteAddress.Text = "Адрес пока не определён";
            RemoteStatus.Text = "Не удалось запустить сервер: " + ex.Message;
        }

        LoadAvailableVoices();
        await StartVoiceAssistantAsync();
    }
    protected override void OnClosed(EventArgs e)
    {
        _voiceAssistant?.Dispose();
        _voiceSpeaker?.Dispose();
        _remote?.Dispose();
        _effectsTimer.Stop();
        base.OnClosed(e);
    }

    private void DisableAutoStart()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", writable: true);
            key?.DeleteValue("NEXUS DESKTOP", throwOnMissingValue: false);
        }
        catch (Exception ex)
        {
            StatusText.Text = "Не удалось отключить старую запись автозапуска NEXUS: " + ex.Message;
        }
    }

    private void InitializeTrayIcon()
    {
        if (_trayIcon != null) return;
        _trayIcon = new System.Windows.Forms.NotifyIcon
        {
            Text = "NEXUS DESKTOP",
            Icon = System.Drawing.SystemIcons.Application,
            Visible = true
        };
        var menu = new System.Windows.Forms.ContextMenuStrip();
        menu.Items.Add("Открыть NEXUS", null, (_, _) => RestoreFromTray());
        menu.Items.Add("Выход", null, (_, _) => { _allowExit = true; Close(); });
        _trayIcon.ContextMenuStrip = menu;
        _trayIcon.DoubleClick += (_, _) => RestoreFromTray();
    }

    private void RestoreFromTray()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        e.Cancel = false;
    }
    private void Refresh_Click(object sender, RoutedEventArgs e) { RefreshSystem(); StatusText.Text = "Данные обновлены"; }
    private void RefreshSystem()
    {
        try
        {
            double cpu = Math.Clamp(_cpu?.NextValue() ?? 0, 0, 100);
            var mem = GetMemory();
            double ram = mem.Total > 0 ? (double)(mem.Total - mem.Free) / mem.Total * 100 : 0;
            var drive = new DriveInfo(Path.GetPathRoot(Environment.SystemDirectory)!);
            double used = drive.TotalSize > 0 ? (double)(drive.TotalSize - drive.AvailableFreeSpace) / drive.TotalSize * 100 : 0;
            var up = TimeSpan.FromMilliseconds(Environment.TickCount64);
            CpuText.Text = $"{cpu:0}%"; RamText.Text = $"{ram:0}%"; RamSubText.Text = $"{FormatBytes(mem.Total - mem.Free)} из {FormatBytes(mem.Total)}";
            DiskText.Text = $"{used:0}%"; DiskSubText.Text = $"{FormatBytes(drive.AvailableFreeSpace)} свободно";
            UptimeText.Text = $"{(int)up.TotalHours}ч {up.Minutes}м";
            CpuBar.Value = cpu; RamBar.Value = ram; DiskBar.Value = used;
            MonitorDetails.Text = $"CPU: {cpu:0.0}%   ·   RAM: {FormatBytes(mem.Total - mem.Free)} / {FormatBytes(mem.Total)}   ·   Диск: {FormatBytes(drive.AvailableFreeSpace)} свободно";
            ClockText.Text = DateTime.Now.ToString("ddd, dd MMMM  ·  HH:mm");
            HealthText.Text = $"Процессор загружен на {cpu:0}%. Используется {ram:0}% оперативной памяти. На системном диске свободно {FormatBytes(drive.AvailableFreeSpace)}.";
        }
        catch (Exception ex) { StatusText.Text = "Часть показателей недоступна"; HealthText.Text = ex.Message; }
    }

    private static (ulong Total, ulong Free) GetMemory()
    {
        try
        {
            using var searcher = new ManagementObjectSearcher("SELECT TotalVisibleMemorySize, FreePhysicalMemory FROM Win32_OperatingSystem");
            foreach (ManagementObject item in searcher.Get())
                return ((ulong)Convert.ToUInt64(item["TotalVisibleMemorySize"]) * 1024, (ulong)Convert.ToUInt64(item["FreePhysicalMemory"]) * 1024);
        }
        catch { }
        return (0, 0);
    }
    private static string FormatBytes(double bytes)
    {
        string[] units = ["Б", "КБ", "МБ", "ГБ", "ТБ"]; int i = 0;
        while (bytes >= 1024 && i < units.Length - 1) { bytes /= 1024; i++; }
        return $"{bytes:0.0} {units[i]}";
    }

    private void ShowPage(string title, string subtitle, StackPanel page)
    {
        OverviewPage.Visibility = MonitorPage.Visibility = MaintenancePage.Visibility = SecurityPage.Visibility = StartupPage.Visibility = ProcessesPage.Visibility = NotesPage.Visibility = MusicPage.Visibility = RemotePage.Visibility = VoicePage.Visibility = SettingsPage.Visibility = NetworkPage.Visibility = DiagnosticsPage.Visibility = QuickActionsPage.Visibility = Visibility.Collapsed;
        page.Opacity = 0;
        page.Visibility = Visibility.Visible;
        PageTitle.Text = title;
        PageSubtitle.Text = subtitle;
        var active = page == OverviewPage ? NavOverviewButton :
                     page == MonitorPage ? NavMonitorButton :
                     page == MaintenancePage ? NavMaintenanceButton :
                     page == SecurityPage ? NavSecurityButton :
                     page == StartupPage ? NavStartupButton :
                     page == ProcessesPage ? NavProcessesButton :
                     page == NetworkPage ? NavNetworkButton :
                     page == DiagnosticsPage ? NavDiagnosticsButton :
                     page == QuickActionsPage ? NavQuickActionsButton :
                     page == NotesPage ? NavNotesButton :
                     page == MusicPage ? NavMusicButton : page == VoicePage ? NavVoiceButton : page == SettingsPage ? NavSettingsButton : NavRemoteButton;
        foreach (var button in new[] { NavOverviewButton, NavMonitorButton, NavMaintenanceButton, NavSecurityButton, NavStartupButton, NavProcessesButton, NavNetworkButton, NavDiagnosticsButton, NavQuickActionsButton, NavNotesButton, NavMusicButton, NavRemoteButton, NavVoiceButton, NavSettingsButton })
        {
            button.Background = button == active ? new SolidColorBrush(Color.FromRgb(58, 43, 82)) : Brushes.Transparent;
            button.Foreground = button == active ? Brushes.White : new SolidColorBrush(Color.FromRgb(205, 197, 220));
        }
        page.BeginAnimation(OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220)));
    }
    private void NavOverview(object s, RoutedEventArgs e) => ShowPage("Добро пожаловать домой", "Всё важное о твоём компьютере — в одном месте.", OverviewPage);
    private void NavMonitor(object s, RoutedEventArgs e) => ShowPage("Мониторинг системы", "Наблюдай за нагрузкой в реальном времени.", MonitorPage);
    private void NavMaintenance(object s, RoutedEventArgs e) => ShowPage("Обслуживание Windows", "Аккуратная очистка без опасных твиков.", MaintenancePage);
    private void NavSecurity(object s, RoutedEventArgs e)
    {
        ShowPage("NEXUS Security", "Состояние Microsoft Defender, брандмауэра и системная защита.", SecurityPage);
        _ = RefreshSecurityAsync();
    }
    private void NavStartup(object s, RoutedEventArgs e) { ShowPage("Автозагрузка", "Контролируй приложения, запускающиеся вместе с Windows.", StartupPage); LoadStartup(); }
    private void NavProcesses(object s, RoutedEventArgs e) { ShowPage("Процессы", "Смотри, что сейчас работает на компьютере.", ProcessesPage); LoadProcesses(); }
    private void NavNetwork(object s, RoutedEventArgs e) { ShowPage("Сетевой центр", "Подключения, IP-адреса и задержка сети.", NetworkPage); _ = RefreshNetworkCenterAsync(); }
    private void NavDiagnostics(object s, RoutedEventArgs e) { ShowPage("Диагностика ПК", "Сводка оборудования и состояния Windows.", DiagnosticsPage); RunDiagnostics_Click(this, new RoutedEventArgs()); }
    private void NavQuickActions(object s, RoutedEventArgs e) => ShowPage("Быстрые действия", "Системные переключатели и настройки Windows.", QuickActionsPage);
    private void OpenWifi_Click(object s, RoutedEventArgs e) => OpenSystemTarget("ms-settings:network-wifi", "Настройки Wi-Fi");
    private void OpenProxy_Click(object s, RoutedEventArgs e) => OpenSystemTarget("ms-settings:network-proxy", "Настройки прокси");
    private void OpenBluetooth_Click(object s, RoutedEventArgs e) => OpenSystemTarget("ms-settings:bluetooth", "Bluetooth");
    private void OpenSound_Click(object s, RoutedEventArgs e) => OpenSystemTarget("ms-settings:sound", "Звук");
    private void OpenDisplay_Click(object s, RoutedEventArgs e) => OpenSystemTarget("ms-settings:display", "Экран");
    private void OpenPower_Click(object s, RoutedEventArgs e) => OpenSystemTarget("ms-settings:powersleep", "Питание");
    private void OpenNotifications_Click(object s, RoutedEventArgs e) => OpenSystemTarget("ms-settings:notifications", "Уведомления");

    private async void NetworkCenterRefresh_Click(object s, RoutedEventArgs e) => await RefreshNetworkCenterAsync();
    private async Task RefreshNetworkCenterAsync()
    {
        NetworkInfoText.Text = "Собираю данные сетевых адаптеров…";
        NetworkPingText.Text = "Проверяю задержку…";
        try
        {
            var details = await Task.Run(() =>
            {
                var lines = new List<string>();
                foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces().Where(a => a.OperationalStatus == OperationalStatus.Up && a.NetworkInterfaceType != NetworkInterfaceType.Loopback))
                {
                    var props = adapter.GetIPProperties();
                    var addresses = props.UnicastAddresses.Where(a => a.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork || a.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6).Select(a => a.Address.ToString()).ToArray();
                    lines.Add($"{adapter.Name} · {adapter.NetworkInterfaceType}\n{string.Join(" · ", addresses)}");
                }
                return lines.Count == 0 ? "Активные сетевые адаптеры не найдены." : string.Join("\n\n", lines);
            });
            NetworkInfoText.Text = details;
            using var ping = new Ping();
            var reply = await ping.SendPingAsync("1.1.1.1", 2500);
            NetworkPingText.Text = reply.Status == IPStatus.Success ? $"Задержка до 1.1.1.1: {reply.RoundtripTime} мс." : "Ping не прошёл: " + reply.Status;
        }
        catch (Exception ex) { NetworkInfoText.Text = "Не удалось получить сетевые данные: " + ex.Message; NetworkPingText.Text = "Проверка завершилась ошибкой."; }
    }

    private void RunDiagnostics_Click(object s, RoutedEventArgs e)
    {
        try
        {
            var drive = new DriveInfo(Path.GetPathRoot(Environment.SystemDirectory)!);
            var ram = new Microsoft.VisualBasic.Devices.ComputerInfo();
            string cpu = Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER") ?? "Не определён";
            DiagnosticText.Text = $"Windows: {Environment.OSVersion}\nКомпьютер: {Environment.MachineName}\nПроцессор: {cpu}\nОЗУ: {FormatBytes((long)ram.TotalPhysicalMemory)}\nСистемный диск: {FormatBytes(drive.AvailableFreeSpace)} свободно из {FormatBytes(drive.TotalSize)}\n64-разрядная система: {Environment.Is64BitOperatingSystem}";
        }
        catch (Exception ex) { DiagnosticText.Text = "Диагностика не завершена: " + ex.Message; }
    }

    private void NavNotes(object s, RoutedEventArgs e) => ShowPage("Заметки и задачи", "Твои записи хранятся локально.", NotesPage);
    private void NavMusic(object s, RoutedEventArgs e) => ShowPage("Spide", "Поиск и управление установленным приложением Spide.", MusicPage);
    private void NavSettings(object s, RoutedEventArgs e) => ShowPage("Обои Windows", "Выбери своё изображение — оно станет фоном рабочего стола.", SettingsPage);
    private void NavVoice(object s, RoutedEventArgs e) => ShowPage("Голосовой помощник", "Локальное распознавание русской речи без облачных сервисов.", VoicePage);
    private void NavRemote(object s, RoutedEventArgs e) { ShowPage("Панель администратора", "Настрой приложения и подключи телефон через QR-код.", RemotePage); LoadRemoteApps(); }


    private async void VoiceStart_Click(object sender, RoutedEventArgs e) => await StartVoiceAssistantAsync();

    private async Task StartVoiceAssistantAsync()
    {
        VoiceStartButton.IsEnabled = false;
        VoiceProgressBar.Visibility = Visibility.Visible;
        VoiceProgressBar.Value = 0;
        VoiceProgressText.Text = "Проверка русской модели…";
        try
        {
            if (!VoiceAssistantService.IsModelInstalled)
            {
                VoiceStatus.Text = "Загружаю русскую модель распознавания. Это нужно сделать один раз.";
                var progress = new Progress<int>(value =>
                {
                    VoiceProgressBar.Value = value;
                    VoiceProgressText.Text = $"Загрузка модели: {value}%";
                });
                await VoiceAssistantService.EnsureModelAsync(progress);
            }

            _voiceAssistant?.Dispose();
            _voiceAssistant = new VoiceAssistantService();
            _voiceAssistant.StatusChanged += message => Dispatcher.InvokeAsync(() => VoiceStatus.Text = message);
            _voiceAssistant.TranscriptReceived += phrase => Dispatcher.InvokeAsync(() => VoiceTranscript.Text = phrase);
            _voiceAssistant.WakeWordDetected += () => Dispatcher.InvokeAsync(() =>
            {
                SystemSounds.Asterisk.Play();
                VoiceStatus.Text = "Джарвис активирован. Говори команду.";
                SpeakVoiceResponse("Слушаю команду", "");
            });
            _voiceAssistant.CommandReceived += command => Dispatcher.InvokeAsync(() => ExecuteVoiceCommand(command));
            _voiceAssistant.Start();
            VoiceStopButton.IsEnabled = true;
            VoiceStatus.Text = "Слушаю русскую речь. Скажи «Джарвис», затем команду.";
            VoiceProgressText.Text = "Русская модель готова. Распознавание выполняется локально.";
        }
        catch (Exception ex)
        {
            _voiceAssistant?.Dispose();
            _voiceAssistant = null;
            VoiceStatus.Text = "Не удалось включить голосовой режим: " + ex.Message;
            VoiceStartButton.IsEnabled = true;
            VoiceStopButton.IsEnabled = false;
        }
        finally
        {
            VoiceProgressBar.Visibility = Visibility.Collapsed;
        }
    }

    private void VoiceStop_Click(object sender, RoutedEventArgs e)
    {
        _voiceAssistant?.Stop();
        VoiceStartButton.IsEnabled = true;
        VoiceStopButton.IsEnabled = false;
        VoiceStatus.Text = "Голосовой режим выключен. Микрофон не используется.";
    }

    private void ExecuteVoiceCommand(string command)
    {
        string requested = command.Trim().Trim('.', ',', '!', '?', ':', ';');
        requested = System.Text.RegularExpressions.Regex.Replace(requested,
            @"^(jarvis|джарвис|джарвес|жарвис|джарвиз|жарвиз)[\s,.:;!-]*", "",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase).Trim();

        string appQuery = requested;
        foreach (string prefix in new[] { "запусти приложение ", "открой приложение ", "запусти ", "открой ", "включи ", "стартуй ", "запуск ", "open app ", "open ", "launch ", "start ", "run " })
        {
            if (requested.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                appQuery = requested[prefix.Length..].Trim();
                break;
            }
        }

        string appName = NormalizeVoiceName(appQuery);
        if (appName is "nexus" or "nexusdesktop")
        {
            Show();
            WindowState = WindowState.Normal;
            Activate();
            VoiceStatus.Text = "Окно NEXUS DESKTOP открыто.";
            SpeakVoiceResponse("Окно NEXUS DESKTOP открыто.", "");
            return;
        }
        if (appName.Contains("диспетчерзадач") || appName == "taskmanager")
        {
            try { Process.Start(new ProcessStartInfo("taskmgr.exe") { UseShellExecute = true }); }
            catch (Exception ex) { VoiceStatus.Text = "Не удалось открыть Диспетчер задач: " + ex.Message; SpeakVoiceResponse("Не удалось открыть Диспетчер задач", "Could not open Task Manager"); return; }
            VoiceStatus.Text = "Открываю Диспетчер задач.";
            SpeakVoiceResponse("Открываю Диспетчер задач", "Opening Task Manager");
            return;
        }
        if (appName is "проводник" or "explorer" or "файлы" or "fileexplorer")
        {
            try { Process.Start(new ProcessStartInfo("explorer.exe") { UseShellExecute = true }); }
            catch (Exception ex) { VoiceStatus.Text = "Не удалось открыть Проводник: " + ex.Message; SpeakVoiceResponse("Не удалось открыть Проводник", "Could not open File Explorer"); return; }
            VoiceStatus.Text = "Открываю Проводник.";
            SpeakVoiceResponse("Открываю Проводник", "Opening File Explorer");
            return;
        }

        if (string.IsNullOrWhiteSpace(appQuery))
        {
            VoiceStatus.Text = "Не расслышал название приложения. Повтори команду.";
            SpeakVoiceResponse("Не расслышал название приложения", "I did not catch the app name");
            return;
        }

        string? target = FindVoiceLaunchTarget(appQuery);
        if (target == null)
        {
            VoiceStatus.Text = $"Не нашёл «{appQuery}». Проверь ярлык в меню Пуск или добавь его в Панель администратора NEXUS.";
            SpeakVoiceResponse($"Не нашёл приложение {appQuery}", $"I could not find {appQuery}");
            return;
        }

        try
        {
            LaunchWindowsTarget(target);
            string displayName = Path.GetFileNameWithoutExtension(target);
            if (string.IsNullOrWhiteSpace(displayName)) displayName = appQuery;
            VoiceStatus.Text = $"Запускаю «{displayName}».";
            SpeakVoiceResponse($"Запускаю {displayName}", $"Opening {displayName}");
        }
        catch (Exception ex)
        {
            VoiceStatus.Text = $"Не удалось запустить «{appQuery}»: {ex.Message}";
            SpeakVoiceResponse($"Не удалось запустить {appQuery}", $"Could not launch {appQuery}");
        }
    }

    private void LoadAvailableVoices()
    {
        try
        {
            _voiceSpeaker ??= new SpeechSynthesizer();
            VoiceVoiceCombo.Items.Clear();
            var voices = _voiceSpeaker.GetInstalledVoices()
                .Where(v => v.Enabled && v.VoiceInfo.Culture.Name.StartsWith("ru", StringComparison.OrdinalIgnoreCase))
                .Select(v => v.VoiceInfo)
                .OrderBy(v => v.Name)
                .ToList();

            foreach (var voice in voices)
                VoiceVoiceCombo.Items.Add(new ComboBoxItem { Content = voice.Name + " · русский", Tag = voice.Name });

            if (VoiceVoiceCombo.Items.Count > 0) VoiceVoiceCombo.SelectedIndex = 0;
            else VoiceStatus.Text = "В Windows нет установленного русского голоса. Английский голос вместо русского включаться не будет.";
        }
        catch (Exception ex) { VoiceStatus.Text = "Не удалось загрузить список русских голосов: " + ex.Message; }
    }

    private void VoiceTest_Click(object sender, RoutedEventArgs e) =>
        SpeakVoiceResponse("Привет. Я Джарвис. Готов к работе.", "");

    private void SpeakVoiceResponse(string russianText, string englishText)
    {
        try
        {
            _voiceSpeaker ??= new SpeechSynthesizer();
            var selected = VoiceVoiceCombo?.SelectedItem as ComboBoxItem;
            string? selectedName = selected?.Tag as string;
            var russianVoices = _voiceSpeaker.GetInstalledVoices()
                .Where(v => v.Enabled && v.VoiceInfo.Culture.Name.StartsWith("ru", StringComparison.OrdinalIgnoreCase))
                .Select(v => v.VoiceInfo)
                .ToList();

            if (russianVoices.Count == 0)
            {
                VoiceStatus.Text += " Русский голос Windows не установлен; английская озвучка отключена.";
                return;
            }

            string voiceName = russianVoices.FirstOrDefault(v => v.Name == selectedName)?.Name ?? russianVoices[0].Name;
            _voiceSpeaker.SpeakAsyncCancelAll();
            _voiceSpeaker.SelectVoice(voiceName);
            _voiceSpeaker.Volume = 100;
            _voiceSpeaker.Rate = 0;
            _voiceSpeaker.SpeakAsync(russianText);
        }
        catch (Exception ex) { VoiceStatus.Text += " Не удалось озвучить ответ: " + ex.Message; }
    }

    private string? FindVoiceLaunchTarget(string query)
    {
        string wanted = NormalizeVoiceName(query);
        if (wanted.Length == 0) return null;

        if (wanted is "nexus" or "nexusdesktop")
            return Environment.ProcessPath is string ownPath && File.Exists(ownPath) ? ownPath : null;

        if (wanted == "steam")
        {
            string[] steamPaths =
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Steam", "steam.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Steam", "steam.exe")
            };
            string? steamExe = steamPaths.FirstOrDefault(File.Exists);
            if (steamExe != null) return steamExe;
        }

        if (wanted == "spide" && !string.IsNullOrWhiteSpace(_spideTarget) &&
            (File.Exists(_spideTarget) || _spideTarget.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)))
            return _spideTarget;

        var remoteApps = GetRemoteApps();
        var remoteExact = remoteApps.FirstOrDefault(app => NormalizeVoiceName(app.Name) == wanted);
        if (remoteExact != null && (File.Exists(remoteExact.Path) || remoteExact.Path.StartsWith("shell:AppsFolder\\", StringComparison.OrdinalIgnoreCase)))
            return remoteExact.Path;

        // UWP / Microsoft Store apps (including Roblox and MAX) don't always have an EXE shortcut.
        string? startAppTarget = FindStartAppTarget(wanted);
        if (startAppTarget != null) return startAppTarget;

        var folders = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.StartMenu),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu),
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory)
        }.Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase);

        var matches = new List<(string Path, int Score)>();
        foreach (string folder in folders)
        {
            try
            {
                foreach (string path in Directory.EnumerateFiles(folder, "*.lnk", SearchOption.AllDirectories))
                {
                    string name = NormalizeVoiceName(Path.GetFileNameWithoutExtension(path));
                    if (name.Length == 0) continue;
                    if (name == wanted) matches.Add((path, 100));
                    else if (name.StartsWith(wanted, StringComparison.Ordinal)) matches.Add((path, 80));
                    else if (wanted.StartsWith(name, StringComparison.Ordinal) && name.Length >= 4) matches.Add((path, 60));
                }
            }
            catch { }
        }
        return matches.OrderByDescending(match => match.Score).Select(match => match.Path).FirstOrDefault();
    }

    private static string? FindStartAppTarget(string wanted)
    {
        try
        {
            var start = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            start.ArgumentList.Add("-NoProfile");
            start.ArgumentList.Add("-NonInteractive");
            start.ArgumentList.Add("-Command");
            start.ArgumentList.Add("Get-StartApps | ConvertTo-Json -Compress");

            using var process = Process.Start(start);
            if (process == null) return null;
            if (!process.WaitForExit(4500))
            {
                try { process.Kill(true); } catch { }
                return null;
            }

            string json = process.StandardOutput.ReadToEnd();
            if (string.IsNullOrWhiteSpace(json)) return null;

            using var document = System.Text.Json.JsonDocument.Parse(json);
            var items = document.RootElement.ValueKind == System.Text.Json.JsonValueKind.Array
                ? document.RootElement.EnumerateArray().ToArray()
                : new[] { document.RootElement };

            var match = items
                .Select(item => new
                {
                    Name = item.TryGetProperty("Name", out var name) ? name.GetString() ?? "" : "",
                    AppId = item.TryGetProperty("AppID", out var id) ? id.GetString() ?? "" : ""
                })
                .Where(item => !string.IsNullOrWhiteSpace(item.Name) && !string.IsNullOrWhiteSpace(item.AppId))
                .Select(item => new { item.AppId, Score = NormalizeVoiceName(item.Name) == wanted ? 100 :
                    NormalizeVoiceName(item.Name).StartsWith(wanted, StringComparison.Ordinal) ? 80 :
                    wanted.StartsWith(NormalizeVoiceName(item.Name), StringComparison.Ordinal) ? 60 : 0 })
                .Where(item => item.Score > 0)
                .OrderByDescending(item => item.Score)
                .FirstOrDefault();

            return match == null ? null : "shell:AppsFolder\\" + match.AppId;
        }
        catch { return null; }
    }

    private static string NormalizeVoiceName(string value)
    {
        string text = value.ToLowerInvariant()
            .Replace("открой приложение", "")
            .Replace("запусти приложение", "")
            .Replace("с тим", "steam")
            .Replace("дискорд", "discord")
            .Replace("телеграм", "telegram")
            .Replace("макс", "max")
            .Replace("спайди", "spide")
            .Replace("спай", "spide")
            .Replace("spy", "spide")
            .Replace("нексус десктоп", "nexusdesktop")
            .Replace("nexus desktop", "nexusdesktop")
            .Replace("джарвис", "")
            .Replace("джарвес", "")
            .Replace("жарвис", "")
            .Replace("jarvis", "");
        text = System.Text.RegularExpressions.Regex.Replace(text, @"(?<![\p{L}])стим(а|у|е|ом)?(?![\p{L}])", "steam");
        text = System.Text.RegularExpressions.Regex.Replace(text, @"(?<![\p{L}])роблокс(а|у|ом)?(?![\p{L}])", "roblox");
        text = System.Text.RegularExpressions.Regex.Replace(text, @"(?<![\p{L}])макс(а|у|ом)?(?![\p{L}])", "max");
        text = System.Text.RegularExpressions.Regex.Replace(text, @"(?<![\p{L}])джарвиз(?![\p{L}])", "");
        return new string(text.Where(char.IsLetterOrDigit).ToArray());
    }

    private List<RemoteApp> GetRemoteApps()
    {
        try { return File.Exists(_remoteAppsFile) ? System.Text.Json.JsonSerializer.Deserialize<List<RemoteApp>>(File.ReadAllText(_remoteAppsFile)) ?? new() : new(); }
        catch { return new(); }
    }
    private void SaveRemoteApps(List<RemoteApp> apps) => File.WriteAllText(_remoteAppsFile, System.Text.Json.JsonSerializer.Serialize(apps, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
    private void LoadRemoteApps()
    {
        if (RemoteAppsList == null) return;
        RemoteAppsList.ItemsSource = null;
        RemoteAppsList.ItemsSource = GetRemoteApps();
    }
    private void AutoDetectRemoteApps_Click(object sender, RoutedEventArgs e)
    {
        var apps = GetRemoteApps();
        var known = new HashSet<string>(apps.Select(a => a.Path), StringComparer.OrdinalIgnoreCase);
        int added = 0;
        var folders = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.StartMenu),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu)
        }.Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (var folder in folders)
        {
            try
            {
                foreach (var shortcut in Directory.EnumerateFiles(folder, "*.lnk", SearchOption.AllDirectories))
                {
                    if (!File.Exists(shortcut) || !known.Add(shortcut)) continue;
                    string name = Path.GetFileNameWithoutExtension(shortcut);
                    // Preserve the original shortcut, including app identity, arguments and working directory.
                    apps.Add(new RemoteApp(Guid.NewGuid().ToString("N"), name, shortcut));
                    added++;
                }
            }
            catch { }
        }
        SaveRemoteApps(apps);
        LoadRemoteApps();
        RemoteStatus.Text = added > 0
            ? $"Автопоиск завершён: добавлено приложений — {added}. Проверь список перед запуском с телефона."
            : "Новых приложений не найдено. Можно добавить EXE вручную.";
    }

    private void AddRemoteShortcut_Click(object sender, RoutedEventArgs e)
    {
        string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        var dialog = new OpenFileDialog
        {
            Title = "Выбери ярлык Windows с рабочего стола",
            Filter = "Ярлыки Windows (*.lnk)|*.lnk",
            InitialDirectory = Directory.Exists(desktop) ? desktop : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            CheckFileExists = true
        };
        if (dialog.ShowDialog(this) != true) return;

        string suggested = Path.GetFileNameWithoutExtension(dialog.FileName);
        string? name = Microsoft.VisualBasic.Interaction.InputBox("Как назвать кнопку на телефоне?", "Добавить ярлык", suggested);
        if (string.IsNullOrWhiteSpace(name)) return;

        var apps = GetRemoteApps();
        if (apps.Any(a => string.Equals(a.Path, dialog.FileName, StringComparison.OrdinalIgnoreCase)))
        {
            MessageBox.Show(this, "Этот ярлык уже добавлен в NEXUS.", "NEXUS", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        apps.Add(new RemoteApp(Guid.NewGuid().ToString("N"), name.Trim(), dialog.FileName));
        SaveRemoteApps(apps);
        LoadRemoteApps();
        RemoteStatus.Text = $"Ярлык «{name.Trim()}» добавлен. Обнови список на телефоне.";
    }

    private void AddRemoteApp_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "Выбери EXE или ярлык приложения", Filter = "Программы и ярлыки (*.exe;*.lnk)|*.exe;*.lnk|Программы (*.exe)|*.exe|Ярлыки (*.lnk)|*.lnk", CheckFileExists = true };
        if (dialog.ShowDialog(this) != true) return;
        string[] names = { "Discord", "Roblox", "MAX", "Telegram", "VPN Happ" };
        string suggested = names.FirstOrDefault(n => Path.GetFileName(dialog.FileName).Contains(n, StringComparison.OrdinalIgnoreCase)) ?? Path.GetFileNameWithoutExtension(dialog.FileName);
        string? name = Microsoft.VisualBasic.Interaction.InputBox("Название приложения:", "Добавить приложение", suggested);
        if (string.IsNullOrWhiteSpace(name)) return;
        var apps = GetRemoteApps();
        apps.Add(new RemoteApp(Guid.NewGuid().ToString("N"), name.Trim(), dialog.FileName));
        SaveRemoteApps(apps); LoadRemoteApps();
    }
    private void EditRemoteApp_Click(object sender, RoutedEventArgs e)
    {
        if (RemoteAppsList.SelectedItem is not RemoteApp selected) { MessageBox.Show("Сначала выбери приложение."); return; }
        var dialog = new OpenFileDialog { Title = "Выбери EXE или ярлык", Filter = "Программы и ярлыки (*.exe;*.lnk)|*.exe;*.lnk", CheckFileExists = true, FileName = selected.Path };
        string path = selected.Path;
        if (dialog.ShowDialog(this) == true) path = dialog.FileName;
        string? name = Microsoft.VisualBasic.Interaction.InputBox("Название приложения:", "Изменить приложение", selected.Name);
        if (string.IsNullOrWhiteSpace(name)) return;
        var apps = GetRemoteApps(); int index = apps.FindIndex(a => a.Id == selected.Id);
        if (index < 0) return;
        apps[index] = selected with { Name = name.Trim(), Path = path };
        SaveRemoteApps(apps); LoadRemoteApps();
    }
    private void DeleteRemoteApp_Click(object sender, RoutedEventArgs e)
    {
        if (RemoteAppsList.SelectedItem is not RemoteApp selected) { MessageBox.Show("Сначала выбери приложение."); return; }
        if (MessageBox.Show($"Удалить {selected.Name} из панели удалённого доступа?", "Подтверждение", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        var apps = GetRemoteApps(); apps.RemoveAll(a => a.Id == selected.Id); SaveRemoteApps(apps); LoadRemoteApps();
    }
    private void RevokeRemotePairing_Click(object sender, RoutedEventArgs e)
    {
        if (_remote == null) return;
        if (MessageBox.Show(this, "Удалить старую привязку и выпустить новый одноразовый PIN?", "NEXUS REMOTE",
            MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;

        _remote.RevokePairing();
        RemotePin.Text = _remote.PairingCode;
        RemoteAddress.Text = _remote.LocalAddress == "IP не найден"
            ? "IP не найден — проверь Wi-Fi/Ethernet"
            : "http://" + _remote.LocalAddress + ":" + _remote.Port;
        RemoteQrImage.Visibility = Visibility.Collapsed;
        if (_remote.LocalAddress != "IP не найден")
            ShowQr_Click(this, new RoutedEventArgs());
    }

    private void CopyRemotePin_Click(object sender, RoutedEventArgs e)
    {
        if (_remote == null) return;
        System.Windows.Clipboard.SetText(_remote.PairingCode);
        RemoteStatus.Text = "Одноразовый PIN скопирован.";
    }

    private void CopyRemoteAddress_Click(object sender, RoutedEventArgs e)
    {
        if (_remote == null || _remote.LocalAddress == "IP не найден") return;
        System.Windows.Clipboard.SetText("http://" + _remote.LocalAddress + ":" + _remote.Port);
        RemoteStatus.Text = "Адрес подключения скопирован.";
    }

    private void EnsureDesktopShortcut()
    {
        try
        {
            string? exe = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe)) return;
            string shortcutPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "NEXUS DESKTOP.lnk");
            if (File.Exists(shortcutPath)) return;
            Type? shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType == null) return;
            dynamic shell = Activator.CreateInstance(shellType)!;
            dynamic shortcut = shell.CreateShortcut(shortcutPath);
            shortcut.TargetPath = exe;
            shortcut.WorkingDirectory = Path.GetDirectoryName(exe);
            shortcut.IconLocation = exe + ",0";
            shortcut.Description = "NEXUS DESKTOP";
            shortcut.Save();
        }
        catch { }
    }

    private void ShowQr_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_remote == null || _remote.LocalAddress == "IP не найден")
            {
                RemoteStatus.Text = "Не найден IP-адрес локальной сети. Подключи ПК к Wi-Fi или Ethernet и повтори.";
                return;
            }
            string url = "http://" + _remote.LocalAddress + ":" + _remote.Port;
            string payload = System.Text.Json.JsonSerializer.Serialize(new { type = "nexus-remote", version = 1, url });
            using var generator = new QRCoder.QRCodeGenerator();
            using var data = generator.CreateQrCode(payload, QRCoder.QRCodeGenerator.ECCLevel.Q);
            var qr = new QRCoder.PngByteQRCode(data);
            byte[] png = qr.GetGraphic(10);
            var bitmap = new BitmapImage();
            using var memory = new MemoryStream(png);
            bitmap.BeginInit(); bitmap.CacheOption = BitmapCacheOption.OnLoad; bitmap.StreamSource = memory; bitmap.EndInit(); bitmap.Freeze();
            RemoteQrImage.Source = bitmap; RemoteQrImage.Visibility = Visibility.Visible;
            RemoteStatus.Text = "QR готов. Отсканируй его камерой телефона и введи код подключения.";
        }
        catch (Exception ex) { RemoteStatus.Text = "Не удалось создать QR: " + ex.Message; }
    }

    private void LoadStartup(object? sender = null, RoutedEventArgs? e = null)
    {
        if (StartupList == null) return;
        StartupList.Items.Clear();
        _startupLaunchTargets.Clear();

        var startFolders = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.StartMenu),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu)
        }.Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

        // Быстрые ярлыки ищутся отдельно: они не обязательно входят в автозагрузку Windows.
        var shortcuts = new List<string>();
        foreach (var folder in startFolders)
        {
            try { shortcuts.AddRange(Directory.EnumerateFiles(folder, "*.lnk", SearchOption.AllDirectories)); }
            catch { }
        }

        var favourites = new (string Label, string[] Terms)[]
        {
            ("Roblox (Microsoft Store)", new[] { "roblox" }),
            ("Discord", new[] { "discord" }),
            ("Telegram", new[] { "telegram" }),
            ("MAX", new[] { "max", "макс" })
        };
        var usedShortcuts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var favourite in favourites)
        {
            var match = shortcuts
                .Where(path => favourite.Terms.Any(term => Path.GetFileNameWithoutExtension(path).Contains(term, StringComparison.OrdinalIgnoreCase)))
                .OrderBy(path => path.Contains("WindowsApps", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                .ThenBy(path => path, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();
            if (match == null) continue;
            usedShortcuts.Add(match);
            AddStartupItem($"★  {favourite.Label}  |  БЫСТРЫЙ ЗАПУСК", match);
        }

        var entries = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var folder in new[] { Environment.GetFolderPath(Environment.SpecialFolder.Startup), Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup) })
        {
            if (!Directory.Exists(folder)) continue;
            try
            {
                foreach (var file in Directory.EnumerateFiles(folder))
                {
                    string target = ResolveStartupTarget(file);
                    string launchTarget = file.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) ? file : target;
                    string label = target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                        ? Path.GetFileNameWithoutExtension(target) : Path.GetFileName(file);
                    entries[launchTarget] = $"АВТОЗАГРУЗКА  |  {label}\n{target}";
                }
            }
            catch { }
        }

        foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
        foreach (var keyPath in new[] { @"Software\Microsoft\Windows\CurrentVersion\Run", @"Software\Microsoft\Windows\CurrentVersion\RunOnce", @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Run" })
        {
            try
            {
                using var key = hive.OpenSubKey(keyPath);
                if (key == null) continue;
                foreach (var name in key.GetValueNames())
                {
                    string command = Convert.ToString(key.GetValue(name)) ?? "";
                    string target = ExtractExecutable(command);
                    if (target.Length > 0)
                        entries[target] = $"РЕЕСТР  |  {name}\n{target}";
                    else if (command.Length > 0)
                        entries[$"{hive.Name}\\{keyPath}\\{name}"] = $"РЕЕСТР  |  {name}\n{command}";
                }
            }
            catch { }
        }

        foreach (var entry in entries.OrderBy(kv => kv.Value, StringComparer.CurrentCultureIgnoreCase))
            AddStartupItem(entry.Value, entry.Key);

        if (StartupList.Items.Count == 0) StartupList.Items.Add("Программы не найдены. Нажми «Найти программы автозагрузки».");
    }

    private void AddStartupItem(string display, string launchTarget)
    {
        _startupLaunchTargets[display] = launchTarget;
        StartupList.Items.Add(display);
    }

    private void LaunchStartup_Click(object sender, RoutedEventArgs e)
    {
        if (StartupList.SelectedItem is not string selected || !_startupLaunchTargets.TryGetValue(selected, out var target))
        { MessageBox.Show(this, "Сначала выбери приложение в списке.", "NEXUS DESKTOP", MessageBoxButton.OK, MessageBoxImage.Information); return; }
        try { LaunchWindowsTarget(target); StatusText.Text = $"Команда запуска отправлена: {selected.Split('|')[0].Trim()}"; }
        catch (Exception ex) { MessageBox.Show(this, $"Не удалось запустить приложение.\nПуть: {target}\nПричина: {ex.Message}", "Ошибка запуска", MessageBoxButton.OK, MessageBoxImage.Error); StatusText.Text = "Не удалось запустить выбранное приложение"; }
    }
    private static void LaunchWindowsTarget(string target)
    {
        if (target.StartsWith("shell:AppsFolder\\", StringComparison.OrdinalIgnoreCase))
        { var app = new ProcessStartInfo("explorer.exe") { UseShellExecute = true }; app.ArgumentList.Add(target); Process.Start(app); return; }
        if (!File.Exists(target)) throw new FileNotFoundException("Windows не нашла файл или ярлык. Обнови список приложений.", target);
        if (target.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
        {
            var shortcut = new ProcessStartInfo("explorer.exe") { UseShellExecute = true };
            shortcut.ArgumentList.Add(target);
            Process.Start(shortcut);
            return;
        }
        var start = new ProcessStartInfo(target) { UseShellExecute = true };
        if (target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) start.WorkingDirectory = Path.GetDirectoryName(target) ?? Environment.CurrentDirectory;
        var process = Process.Start(start);
        if (process == null && !target.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Windows не подтвердила запуск приложения.");
    }

    private void StartupList_MouseDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (StartupList.SelectedItem != null) LaunchStartup_Click(sender, new RoutedEventArgs());
    }

    private void OpenStartupLocation_Click(object sender, RoutedEventArgs e)
    {
        if (StartupList.SelectedItem is not string selected || !_startupLaunchTargets.TryGetValue(selected, out var target))
        {
            MessageBox.Show(this, "Сначала выбери приложение в списке.", "NEXUS DESKTOP", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        try
        {
            string path = target.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) || File.Exists(target) ? target : "";
            if (path.Length == 0) throw new FileNotFoundException("Файл не найден.", target);
            var explorer = new ProcessStartInfo("explorer.exe") { UseShellExecute = true };
            explorer.ArgumentList.Add("/select," + path);
            Process.Start(explorer);
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Не удалось открыть расположение", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private static string ResolveStartupTarget(string file)
    {
        if (file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return file;
        if (!file.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)) return file;
        try
        {
            var shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType == null) return file;
            dynamic shell = Activator.CreateInstance(shellType)!;
            dynamic shortcut = shell.CreateShortcut(file);
            string target = Convert.ToString(shortcut.TargetPath) ?? file;
            try { System.Runtime.InteropServices.Marshal.FinalReleaseComObject(shortcut); } catch { }
            try { System.Runtime.InteropServices.Marshal.FinalReleaseComObject(shell); } catch { }
            return Environment.ExpandEnvironmentVariables(target);
        }
        catch { return file; }
    }

    private static string ExtractExecutable(string command)
    {
        string expanded = Environment.ExpandEnvironmentVariables(command.Trim());
        if (expanded.StartsWith("\"")) {
            int end = expanded.IndexOf("\"", 1);
            if (end > 1) return expanded[1..end];
        }
        int exe = expanded.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        if (exe >= 0) return expanded[..(exe + 4)].Trim().Trim('"');
        return "";
    }

    private void LoadProcesses()
    {
        _processes = Process.GetProcesses().Select(p =>
        {
            try { return new ProcessInfo(p.Id, p.ProcessName, p.WorkingSet64, p.MainWindowTitle ?? "Фоновый процесс"); }
            catch { return null; }
            finally { p.Dispose(); }
        }).Where(p => p != null).Cast<ProcessInfo>()
          .GroupBy(p => p.Id).Select(g => g.First())
          .OrderByDescending(p => p.Memory).ToList();
        DisplayProcesses();
    }

    private static List<(int ProcessId, string Title)> GetVisibleWindows()
    {
        var result = new List<(int, string)>();
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd)) return true;
            int length = GetWindowTextLength(hwnd);
            if (length <= 0) return true;
            var buffer = new System.Text.StringBuilder(length + 1);
            GetWindowText(hwnd, buffer, buffer.Capacity);
            string title = buffer.ToString().Trim();
            if (title.Length < 2) return true;
            GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid > 0 && pid != Environment.ProcessId) result.Add(((int)pid, title));
            return true;
        }, IntPtr.Zero);
        return result;
    }

    private void DisplayProcesses()
    {
        if (ProcessSearch == null || ProcessList == null) return;
        var q = ProcessSearch.Text.Trim();
        ProcessList.ItemsSource = _processes
            .Where(p => p.Name.Contains(q, StringComparison.OrdinalIgnoreCase) || p.WindowTitle.Contains(q, StringComparison.OrdinalIgnoreCase))
            .Select(p => $"{(string.IsNullOrWhiteSpace(p.WindowTitle) ? "Фоновая задача" : p.WindowTitle)}   ·   {p.Name}.exe   ·   PID {p.Id}   ·   RAM {FormatBytes(p.Memory)}").ToList();
    }

    private void RefreshProcesses_Click(object sender, RoutedEventArgs e) => LoadProcesses();

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);
    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, System.Text.StringBuilder text, int maxCount);
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern int GetWindowTextLength(IntPtr hWnd);
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
    private void ProcessSearch_Changed(object s, TextChangedEventArgs e) { if (ProcessList != null) DisplayProcesses(); }
    private void KillProcess_Click(object s, RoutedEventArgs e)
    {
        if (ProcessList.SelectedItem is not string selected) return;
        var parts = selected.Split("   ·", StringSplitOptions.TrimEntries);
        var pidPart = parts.FirstOrDefault(p => p.StartsWith("PID ", StringComparison.OrdinalIgnoreCase));
        if (pidPart == null || !int.TryParse(pidPart[4..], out int selectedPid)) return;
        var item = _processes.FirstOrDefault(p => p.Id == selectedPid);
        if (item == null) return;
        if (MessageBox.Show($"Завершить процесс {item.Name} (PID {item.Id})? Несохранённые данные приложения могут быть потеряны.", "Подтверждение", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        try
        {
            string[] protectedNames = { "system", "registry", "smss", "csrss", "wininit", "services", "lsass", "winlogon", "svchost", "dwm", "explorer", "fontdrvhost", "sihost" };
            if (item.Id <= 4 || item.Id == Environment.ProcessId || protectedNames.Contains(item.Name, StringComparer.OrdinalIgnoreCase))
            { MessageBox.Show(this, "Этот системный процесс защищён от завершения через NEXUS.", "Защита процесса", MessageBoxButton.OK, MessageBoxImage.Information); return; }
            using var process = Process.GetProcessById(item.Id);
            process.Kill();
            LoadProcesses();
        }
        catch (Exception ex) { MessageBox.Show($"Не удалось завершить процесс: {ex.Message}"); }
    }

    private void OpenTaskManager_Click(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo("taskmgr.exe") { UseShellExecute = true }); }
        catch (Exception ex) { MessageBox.Show(this, "Не удалось открыть Диспетчер задач: " + ex.Message, "NEXUS", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private void Cleanup_Click(object s, RoutedEventArgs e) => RunCleanup();
    private void QuickCleanup(object s, RoutedEventArgs e) { ShowPage("Обслуживание Windows", "Аккуратная очистка без опасных твиков.", MaintenancePage); RunCleanup(); }
    private void RunCleanup()
    {
        string temp = Path.GetTempPath(); long before = 0, after = 0; int removed = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(temp)) try { before += new FileInfo(file).Length; } catch { }
            foreach (var dir in Directory.EnumerateDirectories(temp)) before += GetDirectorySize(dir);
        }
        catch { }
        if (MessageBox.Show($"Будут удалены доступные временные файлы текущего пользователя. Объём до очистки: {FormatBytes(before)}. Продолжить?", "Подтверждение очистки", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        try
        {
            foreach (var file in Directory.EnumerateFiles(temp))
            {
                try { var info = new FileInfo(file); info.Delete(); removed++; } catch { }
            }
            foreach (var dir in Directory.EnumerateDirectories(temp))
            {
                try { Directory.Delete(dir, true); removed++; } catch { }
            }
            foreach (var file in Directory.EnumerateFiles(temp)) try { after += new FileInfo(file).Length; } catch { }
            CleanupResult.Text = $"Готово. Удалено объектов: {removed}. Освобождено примерно {FormatBytes(Math.Max(0, before - after))}. Заблокированные файлы пропущены.";
            StatusText.Text = "Очистка завершена";
        }
        catch (Exception ex) { CleanupResult.Text = $"Очистка остановлена: {ex.Message}"; }
    }

    private static long GetDirectorySize(string path)
    {
        long size = 0;
        try { foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories)) try { size += new FileInfo(file).Length; } catch { } } catch { }
        return size;
    }

    private void SaveNote_Click(object s, RoutedEventArgs e)
    {
        var note = NoteInput.Text.Trim(); if (note.Length == 0) return;
        File.AppendAllText(_notesFile, $"[{DateTime.Now:dd.MM.yyyy HH:mm}] {note}{Environment.NewLine}{Environment.NewLine}");
        NoteInput.Clear(); LoadNotes();
    }
    private void LoadNotes()
    {
        NotesList.Items.Clear();
        if (!File.Exists(_notesFile)) return;
        foreach (var note in File.ReadAllText(_notesFile).Split(Environment.NewLine + Environment.NewLine, StringSplitOptions.RemoveEmptyEntries).Reverse())
            NotesList.Items.Add(note.Trim());
    }
    private void DeleteNote_Click(object sender, RoutedEventArgs e)
    {
        if (NotesList.SelectedItem is not string selected)
        {
            MessageBox.Show(this, "Сначала выбери заметку в списке.", "NEXUS DESKTOP", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (!File.Exists(_notesFile)) return;
        var notes = File.ReadAllText(_notesFile)
            .Split(Environment.NewLine + Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)
            .Select(note => note.Trim())
            .Where(note => !string.Equals(note, selected.Trim(), StringComparison.Ordinal))
            .ToList();
        File.WriteAllText(_notesFile, string.Join(Environment.NewLine + Environment.NewLine, notes));
        LoadNotes();
        StatusText.Text = "Заметка удалена";
    }

    private void FindSpide_Click(object sender, RoutedEventArgs e)
    {
        SpideStatus.Text = "Ищу Spide в меню Пуск и папках установки…";
        var found = new List<string>();
        var menus = new[] { Environment.GetFolderPath(Environment.SpecialFolder.StartMenu), Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu) }.Where(Directory.Exists);
        foreach (var dir in menus) try { foreach (var lnk in Directory.EnumerateFiles(dir, "*.lnk", SearchOption.AllDirectories)) if (Path.GetFileNameWithoutExtension(lnk).Contains("spide", StringComparison.OrdinalIgnoreCase)) found.Add(lnk); } catch { }
        var roots = new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs") }.Where(p => !string.IsNullOrWhiteSpace(p) && Directory.Exists(p)).Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (var dir in roots) try { foreach (var exe in Directory.EnumerateFiles(dir, "*.exe", SearchOption.AllDirectories)) if (Path.GetFileNameWithoutExtension(exe).Contains("spide", StringComparison.OrdinalIgnoreCase) || exe.Contains("spide", StringComparison.OrdinalIgnoreCase)) found.Add(exe); } catch { }
        _spideTarget = found.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(p => p.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) ? 0 : 1).FirstOrDefault() ?? "";
        SpidePathText.Text = _spideTarget.Length == 0 ? "Spide не найден автоматически" : _spideTarget;
        SpideStatus.Text = _spideTarget.Length == 0 ? "Не нашёл ярлык или EXE с названием Spide. Если приложение установлено под другим именем, укажи EXE вручную." : "Найден кандидат. Проверь путь и нажми «Запустить Spide».";
    }
    private void BrowseSpide_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "Выбери исполняемый файл Spide", Filter = "Программы (*.exe)|*.exe|Ярлыки (*.lnk)|*.lnk", CheckFileExists = true };
        if (dialog.ShowDialog(this) != true) return; _spideTarget = dialog.FileName; SpidePathText.Text = _spideTarget; SpideStatus.Text = "Путь выбран. Нажми «Запустить Spide».";
    }
    private void LaunchSpide_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_spideTarget)) { FindSpide_Click(sender, e); if (string.IsNullOrWhiteSpace(_spideTarget)) return; }
        try { LaunchWindowsTarget(_spideTarget); SpideStatus.Text = "Команда запуска Spide отправлена Windows."; } catch (Exception ex) { SpideStatus.Text = "Не удалось запустить Spide: " + ex.Message; }
    }
    private void OpenSpideLocation_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_spideTarget) || !File.Exists(_spideTarget)) { SpideStatus.Text = "Сначала найди Spide или выбери его EXE."; return; }
        try { var explorer = new ProcessStartInfo("explorer.exe") { UseShellExecute = true }; explorer.ArgumentList.Add("/select," + _spideTarget); Process.Start(explorer); } catch (Exception ex) { SpideStatus.Text = ex.Message; }
    }
    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    private static extern void keybd_event(byte virtualKey, byte scanCode, uint flags, UIntPtr extraInfo);
    private const uint KeyUpFlag = 0x0002;
    private static void SendMediaKey(byte key) { keybd_event(key, 0, 0, UIntPtr.Zero); keybd_event(key, 0, KeyUpFlag, UIntPtr.Zero); }
    private void SpidePrevious_Click(object sender, RoutedEventArgs e) { SendMediaKey(0xB1); SpideStatus.Text = "Отправлена команда «Предыдущий трек» Windows."; }
    private void SpidePlayPause_Click(object sender, RoutedEventArgs e) { SendMediaKey(0xB3); SpideStatus.Text = "Отправлена команда Play/Pause Windows."; }
    private void SpideNext_Click(object sender, RoutedEventArgs e) { SendMediaKey(0xB0); SpideStatus.Text = "Отправлена команда «Следующий трек» Windows."; }
    private void SpideStop_Click(object sender, RoutedEventArgs e) { SendMediaKey(0xB2); SpideStatus.Text = "Отправлена команда Stop Windows."; }

    private void LoadAppearance()
    {
        try
        {
            if (File.Exists(_settingsFile))
            {
                var settings = System.Text.Json.JsonSerializer.Deserialize<AppearanceSettings>(File.ReadAllText(_settingsFile));
                if (settings != null)
                {
                    ThemeCombo.SelectedIndex = Math.Clamp(settings.Theme, 0, 3);
                    EffectCombo.SelectedIndex = Math.Clamp(settings.Effect, 0, 4);
                    _wallpaperPath = settings.WallpaperPath ?? "";
                    _activeAnimatedScene = string.IsNullOrWhiteSpace(settings.AnimatedScene)
                        ? "aurora" : settings.AnimatedScene;
                }
            }

            if (_wallpaperPath.StartsWith("video:", StringComparison.OrdinalIgnoreCase) ||
                _wallpaperPath.StartsWith("preset:", StringComparison.OrdinalIgnoreCase) ||
                _wallpaperPath.StartsWith("motion:", StringComparison.OrdinalIgnoreCase))
                _wallpaperPath = "";

            if (!string.IsNullOrWhiteSpace(_wallpaperPath) && File.Exists(_wallpaperPath))
            {
                var image = ApplyDesktopWallpaper(_wallpaperPath);
                WallpaperStatus.Text = "Обои Windows восстановлены: " + Path.GetFileName(_wallpaperPath) +
                    " · " + image.PixelWidth + "×" + image.PixelHeight;
            }
            else if (!string.IsNullOrWhiteSpace(_wallpaperPath))
            {
                _wallpaperPath = "";
                WallpaperStatus.Text = "Сохранённая картинка не найдена. Выбери её или готовый фон.";
            }
        }
        catch (Exception ex)
        {
            WallpaperStatus.Text = "Не удалось восстановить обои: " + ex.Message;
        }

        ApplyAppearance();
    }

    private void ThemeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || ThemeCombo == null) return;
        ApplyAppearance();
        SaveAppearanceSettings();
    }

    private void SaveAppearance_Click(object sender, RoutedEventArgs e)
    {
        SaveAppearanceSettings();
        AppearanceStatus.Text = "Оформление сохранено.";
    }

    private void SaveAppearanceSettings()
    {
        File.WriteAllText(_settingsFile, System.Text.Json.JsonSerializer.Serialize(
            new AppearanceSettings(ThemeCombo.SelectedIndex, EffectCombo.SelectedIndex, _wallpaperPath, _activeAnimatedScene)));
    }

    private void ApplyAppearance()
    {
        var palettes = new[]
        {
            new[] { Color.FromRgb(108,74,200), Color.FromRgb(23,45,98), Color.FromRgb(53,26,87) },
            new[] { Color.FromRgb(20,130,190), Color.FromRgb(18,53,100), Color.FromRgb(28,35,83) },
            new[] { Color.FromRgb(28,145,112), Color.FromRgb(20,76,80), Color.FromRgb(22,42,62) },
            new[] { Color.FromRgb(205,91,94), Color.FromRgb(104,49,112), Color.FromRgb(48,28,67) }
        };

        int theme = Math.Clamp(ThemeCombo?.SelectedIndex ?? 0, 0, 3);
        if (AmbientBackground?.Background is LinearGradientBrush ambient && ambient.GradientStops.Count >= 3)
            for (int i = 0; i < 3; i++) ambient.GradientStops[i].Color = palettes[theme][i];
        var accent = palettes[theme][0];
        var accentBrush = new SolidColorBrush(accent);
        Background = new SolidColorBrush(theme == 1 ? Color.FromRgb(7, 14, 25) : theme == 2 ? Color.FromRgb(7, 18, 17) : theme == 3 ? Color.FromRgb(22, 10, 18) : Color.FromRgb(9, 8, 18));
        if (SidebarPanel != null)
        {
            SidebarPanel.Background = new SolidColorBrush(theme == 1 ? Color.FromRgb(8, 18, 31) : theme == 2 ? Color.FromRgb(8, 22, 20) : theme == 3 ? Color.FromRgb(27, 13, 23) : Color.FromRgb(16, 13, 28));
            SidebarPanel.BorderBrush = new SolidColorBrush(Color.FromArgb(150, accent.R, accent.G, accent.B));
        }
        foreach (var button in new[] { NavOverviewButton, NavMonitorButton, NavMaintenanceButton, NavSecurityButton, NavStartupButton, NavProcessesButton, NavNetworkButton, NavDiagnosticsButton, NavQuickActionsButton, NavNotesButton, NavMusicButton, NavRemoteButton, NavVoiceButton, NavSettingsButton })
            if (button != null && button.Background is SolidColorBrush current && current.Color != Colors.Transparent && button != NavOverviewButton)
                button.BorderBrush = new SolidColorBrush(Color.FromArgb(120, accent.R, accent.G, accent.B));

        int effect = Math.Clamp(EffectCombo?.SelectedIndex ?? 1, 0, 4);
        EffectsCanvas.Visibility = effect == 0 || effect == 4 ? Visibility.Collapsed : Visibility.Visible;
        foreach (var particle in _particles) ResetParticle(particle, true);

        if (!string.IsNullOrWhiteSpace(_activeAnimatedScene))
            BuildAnimatedWallpaper(_activeAnimatedScene);
        else
        {
            WallpaperCanvas.Children.Clear();
            WallpaperCanvas.Visibility = Visibility.Collapsed;
        }

        UpdatePreviewSelection();
        _effectsTimer.Start();

        if (string.IsNullOrWhiteSpace(_wallpaperPath) && WallpaperStatus != null &&
            string.IsNullOrWhiteSpace(WallpaperStatus.Text))
            WallpaperStatus.Text = "Выбери готовые 4K-обои или своё изображение.";
    }

    private static Task<T> RunStaAsync<T>(Func<T> action)
    {
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { completion.SetResult(action()); }
            catch (Exception ex) { completion.SetException(ex); }
        });
        thread.IsBackground = true;
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task;
    }

    private BitmapImage ApplyDesktopWallpaper(string sourcePath)
    {
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.UriSource = new Uri(Path.GetFullPath(sourcePath), UriKind.Absolute);
        image.EndInit();
        image.Freeze();

        string bitmapPath = Path.Combine(_dataDir, "desktop-wallpaper.bmp");
        if (!string.Equals(Path.GetFullPath(sourcePath), Path.GetFullPath(bitmapPath), StringComparison.OrdinalIgnoreCase))
        {
            var encoder = new BmpBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(image));
            using var output = new FileStream(bitmapPath, FileMode.Create, FileAccess.Write, FileShare.None);
            encoder.Save(output);
        }

        if (!SetDesktopWallpaper(bitmapPath))
            throw new System.ComponentModel.Win32Exception(System.Runtime.InteropServices.Marshal.GetLastWin32Error(),
                "Windows не приняла выбранное изображение как фон рабочего стола.");

        _wallpaperPath = bitmapPath;
        return image;
    }

    private void OpenWindowsWallpaperSettings_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("ms-settings:personalization-background") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "Не удалось открыть настройки фона Windows: " + ex.Message,
                "NEXUS DESKTOP", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void BuildAnimatedWallpaper(string style)
    {
        if (WallpaperCanvas == null) return;
        double width = Math.Max(900, WallpaperCanvas.ActualWidth);
        double height = Math.Max(600, WallpaperCanvas.ActualHeight);
        Color background;
        Color[] colors;
        switch (style.ToLowerInvariant())
        {
            case "neon":
                background = Color.FromRgb(5, 5, 17);
                colors = new[] { Color.FromRgb(50, 105, 255), Color.FromRgb(171, 65, 255), Color.FromRgb(255, 54, 158), Color.FromRgb(42, 226, 255), Color.FromRgb(115, 77, 255) };
                break;
            case "silk":
                background = Color.FromRgb(13, 12, 18);
                colors = new[] { Color.FromRgb(232, 183, 125), Color.FromRgb(193, 205, 220), Color.FromRgb(107, 151, 185), Color.FromRgb(239, 133, 119), Color.FromRgb(140, 123, 177) };
                break;
            case "prism":
                background = Color.FromRgb(7, 10, 22);
                colors = new[] { Color.FromRgb(67, 225, 255), Color.FromRgb(155, 103, 255), Color.FromRgb(255, 91, 190), Color.FromRgb(105, 255, 193), Color.FromRgb(255, 187, 94) };
                break;
            default:
                background = Color.FromRgb(6, 9, 20);
                colors = new[] { Color.FromRgb(61, 190, 255), Color.FromRgb(126, 104, 255), Color.FromRgb(255, 116, 196), Color.FromRgb(75, 245, 213), Color.FromRgb(184, 224, 255) };
                break;
        }

        WallpaperCanvas.Children.Clear();
        WallpaperCanvas.Visibility = Visibility.Visible;
        WallpaperCanvas.Background = new LinearGradientBrush(background, Color.FromRgb(12, 13, 31), 38);
        var random = new Random(style.GetHashCode());
        for (int i = 0; i < 8; i++)
        {
            Color color = colors[i % colors.Length];
            double diameter = width * (0.25 + random.NextDouble() * 0.34);
            var glow = new Ellipse
            {
                Width = diameter,
                Height = diameter * (0.52 + random.NextDouble() * 0.45),
                Opacity = 0.34 + random.NextDouble() * 0.18,
                Fill = new RadialGradientBrush(new GradientStopCollection
                {
                    new GradientStop(Color.FromArgb(230, color.R, color.G, color.B), 0),
                    new GradientStop(Color.FromArgb(105, color.R, color.G, color.B), 0.38),
                    new GradientStop(Color.FromArgb(0, color.R, color.G, color.B), 1)
                }),
                RenderTransformOrigin = new Point(0.5, 0.5)
            };
            var motion = new TranslateTransform();
            glow.RenderTransform = motion;
            Canvas.SetLeft(glow, random.NextDouble() * width - diameter * 0.35);
            Canvas.SetTop(glow, random.NextDouble() * height - diameter * 0.25);
            WallpaperCanvas.Children.Add(glow);
            var duration = TimeSpan.FromSeconds(13 + random.Next(0, 13));
            motion.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(-width * 0.075, width * 0.075, new Duration(duration)) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut } });
            motion.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(height * 0.055, -height * 0.055, new Duration(TimeSpan.FromSeconds(17 + random.Next(0, 12)))) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut } });
        }

        for (int i = 0; i < 4; i++)
        {
            Color a = colors[i % colors.Length];
            Color b = colors[(i + 2) % colors.Length];
            var figure = new PathFigure(new Point(-width * 0.1, height * (0.22 + i * 0.17)), new PathSegment[]
            {
                new BezierSegment(
                    new Point(width * 0.22, height * (0.02 + i * 0.16)),
                    new Point(width * 0.54, height * (0.58 + i * 0.06)),
                    new Point(width * 1.1, height * (0.20 + i * 0.17)), true)
            }, false);
            var ribbon = new System.Windows.Shapes.Path
            {
                Data = new PathGeometry(new[] { figure }),
                Stroke = new LinearGradientBrush(Color.FromArgb(0, a.R, a.G, a.B), Color.FromArgb(170, b.R, b.G, b.B), 0),
                StrokeThickness = Math.Max(3, width * 0.0035),
                Opacity = 0.42,
                IsHitTestVisible = false,
                RenderTransform = new TranslateTransform()
            };
            WallpaperCanvas.Children.Add(ribbon);
            var transform = (TranslateTransform)ribbon.RenderTransform;
            transform.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(-height * 0.045, height * 0.045, new Duration(TimeSpan.FromSeconds(19 + i * 3))) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut } });
        }
    }

    private void WallpaperCanvas_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_activeAnimatedScene))
            BuildAnimatedWallpaper(_activeAnimatedScene);
    }

    private async void RefreshSecurity_Click(object sender, RoutedEventArgs e) => await RefreshSecurityAsync();

    private async Task RefreshSecurityAsync()
    {
        SecurityStatusText.Text = "Получаю состояние Microsoft Defender и брандмауэра Windows…";
        try
        {
            string script = "$d = Get-MpComputerStatus -ErrorAction Stop; $f = @(Get-NetFirewallProfile -ErrorAction Stop | Select-Object Name, Enabled); " +
                "$o = [pscustomobject]@{ Defender = [pscustomobject]@{ AntivirusEnabled=$d.AntivirusEnabled; RealTimeProtectionEnabled=$d.RealTimeProtectionEnabled; AMServiceEnabled=$d.AMServiceEnabled; AntivirusSignatureLastUpdated=$d.AntivirusSignatureLastUpdated; QuickScanAge=$d.QuickScanAge; FullScanAge=$d.FullScanAge }; Firewall=$f }; " +
                "$o | ConvertTo-Json -Depth 5 -Compress";
            string output = await RunPowerShellCaptureAsync(script);
            using var json = System.Text.Json.JsonDocument.Parse(output);
            var root = json.RootElement;
            var defender = root.GetProperty("Defender");
            bool av = defender.GetProperty("AntivirusEnabled").GetBoolean();
            bool realtime = defender.GetProperty("RealTimeProtectionEnabled").GetBoolean();
            bool service = defender.GetProperty("AMServiceEnabled").GetBoolean();
            string updated = defender.GetProperty("AntivirusSignatureLastUpdated").ToString();
            string quickAge = defender.GetProperty("QuickScanAge").ToString();
            string fullAge = defender.GetProperty("FullScanAge").ToString();
            DefenderDetailsText.Text = $"Microsoft Defender: {(av ? "включён" : "выключен")}\nЗащита в реальном времени: {(realtime ? "включена" : "выключена")}\nСлужба антивируса: {(service ? "работает" : "не активна")}\nПоследнее обновление баз: {updated}\nДавность быстрой проверки (дни): {quickAge}\nДавность полной проверки (дни): {fullAge}";
            var firewall = root.GetProperty("Firewall");
            var firewallLines = new List<string>();
            foreach (var profile in firewall.EnumerateArray())
            {
                string name = profile.GetProperty("Name").GetString() ?? "Профиль";
                bool enabled = profile.GetProperty("Enabled").GetBoolean();
                firewallLines.Add($"{name}: {(enabled ? "включён" : "выключен")}");
            }
            FirewallDetailsText.Text = "Брандмауэр Windows:\n" + string.Join("\n", firewallLines);
            SecurityStatusText.Text = av && realtime && service
                ? "Основная защита Microsoft Defender активна. Проверь актуальность баз и дату последнего сканирования."
                : "Обнаружено отключённое состояние защиты. Открой Безопасность Windows и проверь параметры.";
        }
        catch (Exception ex)
        {
            SecurityStatusText.Text = "Не удалось прочитать состояние Defender: " + ex.Message;
            DefenderDetailsText.Text = "Проверь, что Microsoft Defender доступен в этой версии Windows и не отключён сторонним антивирусом.";
            FirewallDetailsText.Text = "Состояние брандмауэра не удалось получить.";
        }
    }

    private static async Task<string> RunPowerShellCaptureAsync(string script)
    {
        var start = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = "-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command " + QuotePowerShell(script),
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Не удалось запустить PowerShell.");
        Task<string> stdout = process.StandardOutput.ReadToEndAsync();
        Task<string> stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        string output = await stdout;
        string error = await stderr;
        if (process.ExitCode != 0) throw new InvalidOperationException(string.IsNullOrWhiteSpace(error) ? "PowerShell завершился с ошибкой." : error.Trim());
        if (string.IsNullOrWhiteSpace(output)) throw new InvalidOperationException("Windows не вернула сведения о защите.");
        return output.Trim();
    }

    private static string QuotePowerShell(string script) => "'" + script.Replace("'", "''") + "'";

    private void RunElevatedDefenderCommand(string command, string description)
    {
        try
        {
            var start = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -Command " + QuotePowerShell(command),
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden
            };
            Process.Start(start);
            ScanStatusText.Text = description + " Команда передана Microsoft Defender; сканирование/обновление может продолжаться в фоне.";
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            ScanStatusText.Text = "Действие отменено: подтверждение Windows не было выдано.";
        }
        catch (Exception ex)
        {
            ScanStatusText.Text = "Не удалось запустить действие Defender: " + ex.Message;
        }
    }

    private void UpdateDefender_Click(object sender, RoutedEventArgs e)
    {
        RunElevatedDefenderCommand("Update-MpSignature -ErrorAction Stop", "Обновление антивирусных баз запрошено.");
    }

    private void QuickDefenderScan_Click(object sender, RoutedEventArgs e)
    {
        RunElevatedDefenderCommand("Start-MpScan -ScanType QuickScan -ErrorAction Stop", "Быстрая проверка запущена.");
    }

    private void FullDefenderScan_Click(object sender, RoutedEventArgs e)
    {
        var answer = MessageBox.Show(this, "Полная проверка может занять много времени и нагрузить компьютер. Запустить её?", "NEXUS Security", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes) return;
        RunElevatedDefenderCommand("Start-MpScan -ScanType FullScan -ErrorAction Stop", "Полная проверка запрошена.");
    }

    private void OpenWindowsSecurity_Click(object sender, RoutedEventArgs e) => OpenSystemTarget("windowsdefender:", "Безопасность Windows");
    private void OpenWindowsUpdate_Click(object sender, RoutedEventArgs e) => OpenSystemTarget("ms-settings:windowsupdate", "Центр обновления Windows");
    private void OpenStorageSettings_Click(object sender, RoutedEventArgs e) => OpenSystemTarget("ms-settings:storagesense", "Параметры хранилища");
    private void OpenDeviceManager_Click(object sender, RoutedEventArgs e) => OpenSystemTarget("devmgmt.msc", "Диспетчер устройств");

    private void OpenSystemTarget(string target, string title)
    {
        try
        {
            Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "Не удалось открыть " + title + ": " + ex.Message, "NEXUS", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void NetworkDiagnostics_Click(object sender, RoutedEventArgs e)
    {
        NetworkDiagnosticsResult.Text = "Проверяю DNS и доступность интернета…";
        try
        {
            var dns = await System.Net.Dns.GetHostAddressesAsync("github.com");
            using var ping = new Ping();
            var reply = await ping.SendPingAsync("1.1.1.1", 2500);
            string latency = reply.Status == IPStatus.Success ? (reply.RoundtripTime == 0 ? "менее 1 мс" : $"{reply.RoundtripTime} мс") : "узел не ответил на ping";
            NetworkDiagnosticsResult.Text = dns.Length > 0
                ? $"DNS работает. Интернет: {(reply.Status == IPStatus.Success ? "доступен" : "проверка ping не прошла")} · задержка: {latency}."
                : "DNS не вернул адреса. Проверь подключение.";
        }
        catch (Exception ex)
        {
            NetworkDiagnosticsResult.Text = $"Проверка не завершена: {ex.Message}";
        }
    }

    private async void ApplyBuiltInWallpaper_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.Tag is not string preset) return;

        try
        {
            WallpaperStatus.Text = "Создаю " + preset.ToUpperInvariant() + " в разрешении 3840×2160…";
            UpdateLayout();

            string folder = Path.Combine(_dataDir, "Wallpapers");
            Directory.CreateDirectory(folder);
            string imagePath = Path.Combine(folder, preset + "-4k.bmp");

            var image = await RunStaAsync(() =>
            {
                RenderBuiltInWallpaper(preset, imagePath, 3840, 2160);
                return ApplyDesktopWallpaper(imagePath);
            });

            _activeAnimatedScene = preset;
            ApplyAppearance();
            SaveAppearanceSettings();

            WallpaperStatus.Text = "Готовые обои применены к рабочему столу Windows: " +
                preset.ToUpperInvariant() + " · " + image.PixelWidth + "×" + image.PixelHeight + ".";
            AppearanceStatus.Text = "4K-фон создан локально. Ничего скачивать или устанавливать не пришлось.";
        }
        catch (Exception ex)
        {
            WallpaperStatus.Text = "Не удалось создать или применить фон: " + ex.Message;
            MessageBox.Show(this, WallpaperStatus.Text, "NEXUS DESKTOP", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private static void RenderBuiltInWallpaper(string style, string outputPath, int width, int height)
    {
        var colors = style.ToLowerInvariant() switch
        {
            "ocean" => (Color.FromRgb(5, 23, 48), Color.FromRgb(10, 106, 143), Color.FromRgb(76, 222, 227), Color.FromRgb(13, 48, 94)),
            "neon" => (Color.FromRgb(8, 5, 22), Color.FromRgb(67, 25, 117), Color.FromRgb(35, 205, 255), Color.FromRgb(244, 48, 166)),
            "space" => (Color.FromRgb(2, 4, 18), Color.FromRgb(28, 17, 74), Color.FromRgb(103, 90, 211), Color.FromRgb(228, 129, 210)),
            "sunset" => (Color.FromRgb(36, 20, 57), Color.FromRgb(159, 57, 91), Color.FromRgb(255, 166, 91), Color.FromRgb(255, 220, 147)),
            "sakura" => (Color.FromRgb(35, 20, 45), Color.FromRgb(114, 55, 96), Color.FromRgb(255, 160, 194), Color.FromRgb(255, 220, 224)),
            "prism" => (Color.FromRgb(6, 12, 31), Color.FromRgb(48, 69, 132), Color.FromRgb(72, 234, 255), Color.FromRgb(229, 94, 210)),
            _ => (Color.FromRgb(3, 10, 28), Color.FromRgb(15, 58, 83), Color.FromRgb(78, 238, 203), Color.FromRgb(121, 112, 255))
        };

        var visual = new DrawingVisual();
        var random = new Random(style.GetHashCode(StringComparison.Ordinal));
        var bounds = new Rect(0, 0, width, height);

        using (DrawingContext dc = visual.RenderOpen())
        {
            dc.DrawRectangle(new LinearGradientBrush(colors.Item1, colors.Item2, 35), null, bounds);

            // Wide soft glows make each generated background look layered rather than flat.
            for (int i = 0; i < 9; i++)
            {
                Color glow = i % 2 == 0 ? colors.Item3 : colors.Item4;
                var brush = new RadialGradientBrush(new GradientStopCollection
                {
                    new GradientStop(Color.FromArgb(110, glow.R, glow.G, glow.B), 0),
                    new GradientStop(Color.FromArgb(35, glow.R, glow.G, glow.B), 0.55),
                    new GradientStop(Color.FromArgb(0, glow.R, glow.G, glow.B), 1)
                });
                double radius = width * (0.12 + random.NextDouble() * 0.22);
                dc.DrawEllipse(brush, null,
                    new Point(random.NextDouble() * width, random.NextDouble() * height),
                    radius, radius * (0.55 + random.NextDouble() * 0.45));
            }

            if (style.Equals("space", StringComparison.OrdinalIgnoreCase))
            {
                for (int i = 0; i < 360; i++)
                {
                    byte alpha = (byte)random.Next(90, 245);
                    double radius = random.NextDouble() < 0.08 ? 3.5 : 1.1 + random.NextDouble() * 1.3;
                    var star = new SolidColorBrush(Color.FromArgb(alpha, 240, 244, 255));
                    dc.DrawEllipse(star, null, new Point(random.NextDouble() * width, random.NextDouble() * height),
                        radius, radius);
                }
                dc.DrawEllipse(new RadialGradientBrush(colors.Item4, colors.Item2), null,
                    new Point(width * 0.72, height * 0.42), width * 0.14, width * 0.14);
                dc.DrawEllipse(new SolidColorBrush(Color.FromRgb(7, 9, 31)), null,
                    new Point(width * 0.69, height * 0.39), width * 0.14, width * 0.14);
            }
            else if (style.Equals("sunset", StringComparison.OrdinalIgnoreCase))
            {
                dc.DrawEllipse(new RadialGradientBrush(colors.Item4, Color.FromArgb(0, colors.Item4.R, colors.Item4.G, colors.Item4.B)),
                    null, new Point(width * 0.72, height * 0.42), width * 0.20, width * 0.20);
                dc.DrawEllipse(new SolidColorBrush(colors.Item4), null,
                    new Point(width * 0.72, height * 0.42), width * 0.095, width * 0.095);

                var mountain = new StreamGeometry();
                using (var ctx = mountain.Open())
                {
                    ctx.BeginFigure(new Point(0, height * 0.82), true, true);
                    ctx.LineTo(new Point(width * 0.23, height * 0.55), true, false);
                    ctx.LineTo(new Point(width * 0.43, height * 0.80), true, false);
                    ctx.LineTo(new Point(width * 0.66, height * 0.59), true, false);
                    ctx.LineTo(new Point(width, height * 0.86), true, false);
                }
                mountain.Freeze();
                dc.DrawGeometry(new SolidColorBrush(Color.FromRgb(24, 19, 51)), null, mountain);
            }

            // Curved luminous ribbons for aurora, ocean, neon, sakura and prism.
            for (int i = 0; i < 6; i++)
            {
                var geometry = new StreamGeometry();
                double y = height * (0.25 + i * 0.105);
                using (var ctx = geometry.Open())
                {
                    ctx.BeginFigure(new Point(-width * 0.08, y), false, false);
                    ctx.BezierTo(
                        new Point(width * 0.22, y - height * (0.28 + i * 0.015)),
                        new Point(width * 0.58, y + height * (0.32 - i * 0.015)),
                        new Point(width * 1.08, y - height * 0.08),
                        true, false);
                }
                geometry.Freeze();

                var ribbonBrush = new LinearGradientBrush(
                    Color.FromArgb(0, colors.Item3.R, colors.Item3.G, colors.Item3.B),
                    Color.FromArgb(175, (byte)(i % 2 == 0 ? colors.Item3.R : colors.Item4.R),
                        (byte)(i % 2 == 0 ? colors.Item3.G : colors.Item4.G),
                        (byte)(i % 2 == 0 ? colors.Item3.B : colors.Item4.B)), 0);
                var pen = new System.Windows.Media.Pen(ribbonBrush, width * (style == "neon" ? 0.0025 : 0.0045))
                {
                    StartLineCap = PenLineCap.Round,
                    EndLineCap = PenLineCap.Round
                };
                dc.DrawGeometry(null, pen, geometry);
            }

            if (style.Equals("ocean", StringComparison.OrdinalIgnoreCase))
            {
                for (int i = 0; i < 10; i++)
                {
                    var wave = new StreamGeometry();
                    using (var ctx = wave.Open())
                    {
                        double y = height * (0.55 + i * 0.045);
                        ctx.BeginFigure(new Point(-width * 0.1, y), false, false);
                        ctx.BezierTo(new Point(width * 0.25, y - 100 - i * 12),
                            new Point(width * 0.65, y + 100 + i * 8),
                            new Point(width * 1.1, y - 25), true, false);
                    }
                    wave.Freeze();
                    dc.DrawGeometry(null, new System.Windows.Media.Pen(new SolidColorBrush(Color.FromArgb(45, 170, 239, 255)), 10 + i * 2), wave);
                }
            }

            if (style.Equals("neon", StringComparison.OrdinalIgnoreCase))
            {
                var gridPen = new System.Windows.Media.Pen(new SolidColorBrush(Color.FromArgb(35, 120, 194, 255)), 2);
                for (int i = 0; i < 24; i++)
                {
                    double x = i * width / 23.0;
                    dc.DrawLine(gridPen, new Point(x, height * 0.58), new Point(width * 0.5 + (x - width * 0.5) * 1.5, height));
                }
            }

            if (style.Equals("sakura", StringComparison.OrdinalIgnoreCase))
            {
                for (int i = 0; i < 75; i++)
                {
                    double x = random.NextDouble() * width;
                    double y = random.NextDouble() * height;
                    double size = 8 + random.NextDouble() * 17;
                    var petal = new SolidColorBrush(Color.FromArgb((byte)random.Next(45, 125), 255, 171, 210));
                    dc.DrawEllipse(petal, null, new Point(x, y), size * 0.7, size * 0.35);
                }
            }

            // Fine grain-like points add detail to all themes.
            for (int i = 0; i < 110; i++)
            {
                byte alpha = (byte)random.Next(12, 40);
                dc.DrawEllipse(new SolidColorBrush(Color.FromArgb(alpha, 255, 255, 255)), null,
                    new Point(random.NextDouble() * width, random.NextDouble() * height), 1.2, 1.2);
            }
        }

        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var encoder = new BmpBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var output = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.None);
        encoder.Save(output);
    }

    private void BuildEffectPreviews()
    {
        EffectPreviewGrid.Children.Clear(); _previewParticles.Clear();
        foreach (var choice in new[] { (1, "Снег"), (2, "Дождь"), (3, "Листья"), (4, "Без частиц") })
        {
            int effect = choice.Item1;
            var panel = new StackPanel();
            var canvas = new Canvas { Width = 125, Height = 76, ClipToBounds = true, Background = new SolidColorBrush(Color.FromRgb(25,20,42)) };
            panel.Children.Add(canvas);
            panel.Children.Add(new TextBlock { Text = choice.Item2, Foreground = Brushes.White, FontSize = 11, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0,7,0,3) });
            var card = new Border { Background = new SolidColorBrush(Color.FromRgb(30,24,48)), BorderBrush = new SolidColorBrush(Color.FromRgb(58,48,78)), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10), Padding = new Thickness(6), Margin = new Thickness(0,0,8,0), Child = panel, Cursor = System.Windows.Input.Cursors.Hand, Tag = effect };
            card.MouseLeftButtonUp += (_, _) => { EffectCombo.SelectedIndex = effect; ApplyAppearance(); };
            EffectPreviewGrid.Children.Add(card);
            if (effect == 4) { canvas.Children.Add(new TextBlock { Text = "NEXUS", Foreground = new SolidColorBrush(Color.FromRgb(153,126,220)), FontSize = 17, FontWeight = FontWeights.Bold, Margin = new Thickness(38,25,0,0) }); continue; }
            for (int i = 0; i < 10; i++)
            {
                var shape = new Ellipse(); canvas.Children.Add(shape);
                var p = new PreviewParticle(canvas, shape, effect, _random.NextDouble()*120, _random.NextDouble()*65, .7+_random.NextDouble()*1.7, (_random.NextDouble()-.5)*1.5);
                ConfigurePreviewParticle(p); _previewParticles.Add(p);
            }
        }
        UpdatePreviewSelection();
    }
    private void ConfigurePreviewParticle(PreviewParticle p)
    {
        double size = p.Effect == 2 ? 1.4 : p.Effect == 3 ? 9 : 4;
        p.Shape.Width = p.Effect == 2 ? size : p.Effect == 3 ? size*1.6 : size;
        p.Shape.Height = p.Effect == 2 ? 10 : p.Effect == 3 ? size*.65 : size;
        p.Shape.Opacity = .8;
        p.Shape.Fill = p.Effect switch { 2 => new SolidColorBrush(Color.FromRgb(155,205,255)), 3 => new SolidColorBrush(Color.FromRgb(214,155,75)), _ => Brushes.White };
        Canvas.SetLeft(p.Shape,p.X); Canvas.SetTop(p.Shape,p.Y);
    }
    private void UpdatePreviewSelection()
    {
        if (EffectPreviewGrid == null || EffectCombo == null) return;
        foreach (var child in EffectPreviewGrid.Children)
            if (child is Border border && border.Tag is int effect)
            { border.BorderBrush = effect == EffectCombo.SelectedIndex ? new SolidColorBrush(Color.FromRgb(177,139,255)) : new SolidColorBrush(Color.FromRgb(58,48,78)); border.BorderThickness = effect == EffectCombo.SelectedIndex ? new Thickness(2) : new Thickness(1); }
    }
    private async void ChooseWallpaper_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Выбери личное изображение для фона Windows",
            Filter = "Изображения (*.jpg;*.jpeg;*.png;*.bmp)|*.jpg;*.jpeg;*.png;*.bmp",
            CheckFileExists = true
        };
        if (dialog.ShowDialog(this) != true) return;

        try
        {
            var image = await RunStaAsync(() => ApplyDesktopWallpaper(dialog.FileName));
            SaveAppearanceSettings();

            string resolution = image.PixelWidth >= 3840 && image.PixelHeight >= 2160 ? "4K" : "обычное разрешение";
            WallpaperStatus.Text = "Фон рабочего стола Windows изменён: " + Path.GetFileName(dialog.FileName) +
                " · " + image.PixelWidth + "×" + image.PixelHeight + " · " + resolution;
            StatusText.Text = "Обои Windows успешно применены.";
        }
        catch (Exception ex)
        {
            WallpaperStatus.Text = "Windows не смогла применить изображение: " + ex.Message;
            MessageBox.Show(this, WallpaperStatus.Text, "Обои Windows", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void ChooseVideoWallpaper_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Выбери видео для рабочего стола",
            Filter = "Видео (*.mp4;*.mkv;*.webm;*.mov;*.avi)|*.mp4;*.mkv;*.webm;*.mov;*.avi",
            CheckFileExists = true
        };
        if (dialog.ShowDialog(this) != true) return;
        _wallpaperPath = "video:" + dialog.FileName;
        _lastAppliedVideoWallpaper = "";
        ApplyAppearance();
        File.WriteAllText(_settingsFile, System.Text.Json.JsonSerializer.Serialize(new AppearanceSettings(ThemeCombo.SelectedIndex, EffectCombo.SelectedIndex, _wallpaperPath)));
        AppearanceStatus.Text = "Видеообои сохранены. При запуске NEXUS они будут применяться автоматически, если Lively установлен.";
    }

    private bool TryApplyLivelyVideoWallpaper(string path, out string message)
    {
        string? lively = FindLivelyExecutable();
        if (lively == null)
        {
            message = "Для настоящих видеообоев нужен бесплатный Lively Wallpaper. Нажми «Установить Lively», затем выбери видео ещё раз.";
            return false;
        }
        try
        {
            var start = new ProcessStartInfo(lively) { UseShellExecute = false, CreateNoWindow = true };
            start.ArgumentList.Add("setwp");
            start.ArgumentList.Add("--file");
            start.ArgumentList.Add(path);
            Process.Start(start);
            message = $"Видеообои установлены: {Path.GetFileName(path)}. Lively воспроизводит ролик на рабочем столе Windows.";
            return true;
        }
        catch (Exception ex)
        {
            message = "Не удалось передать видео в Lively: " + ex.Message;
            return false;
        }
    }

    private static string? FindLivelyExecutable()
    {
        string[] candidates =
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Lively Wallpaper", "Lively.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Lively Wallpaper", "Lively.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Lively Wallpaper", "Lively.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Lively Wallpaper", "Lively.exe")
        };
        return candidates.FirstOrDefault(File.Exists);
    }

    private void OpenLivelyDownload_Click(object sender, RoutedEventArgs e)
    {
        Process.Start(new ProcessStartInfo("https://livelywallpaper.net") { UseShellExecute = true });
    }

    private void CloseLivelyVideoWallpaper()
    {
        if (_lastAppliedVideoWallpaper.Length == 0 || FindLivelyExecutable() is not string lively) return;
        try
        {
            var start = new ProcessStartInfo(lively) { UseShellExecute = false, CreateNoWindow = true };
            start.ArgumentList.Add("closewp");
            start.ArgumentList.Add("--monitor");
            start.ArgumentList.Add("-1");
            Process.Start(start);
        }
        catch { }
        _lastAppliedVideoWallpaper = "";
    }

    private void ClearWallpaper_Click(object sender, RoutedEventArgs e)
    {
        CloseLivelyVideoWallpaper();
        _wallpaperPath = "";
        WallpaperStatus.Text = "Обои отключены.";
        ApplyAppearance();
    }
    private void InitializeParticles()
    {
        EffectsCanvas.Children.Clear(); _particles.Clear();
        for (int n=0;n<54;n++) { var e = new Ellipse(); var p = new VisualParticle(e,1,0,_random.NextDouble()*360,(_random.NextDouble()-.5)*2.2); _particles.Add(p); EffectsCanvas.Children.Add(e); ResetParticle(p,true); }
        _effectsTimer.Start();
    }
    private void ResetParticle(VisualParticle p, bool randomY)
    {
        int effect=Math.Clamp(EffectCombo?.SelectedIndex ?? 1,0,4);
        double w=Math.Max(EffectsCanvas.ActualWidth,900),h=Math.Max(EffectsCanvas.ActualHeight,650);
        double size=effect==2?1.5+_random.NextDouble()*1.5:effect==3?9+_random.NextDouble()*8:3+_random.NextDouble()*5;
        p.Shape.Width=effect==2?size:effect==3?size*1.8:size; p.Shape.Height=effect==2?15+_random.NextDouble()*12:effect==3?size*.65:size;
        p.Shape.Opacity=effect==2?.24+_random.NextDouble()*.28:.25+_random.NextDouble()*.55;
        p.Shape.Fill=effect switch { 2=>new SolidColorBrush(Color.FromRgb(160,205,255)),3=>new SolidColorBrush(new[]{Color.FromRgb(210,145,70),Color.FromRgb(190,90,60),Color.FromRgb(210,180,90)}[_random.Next(3)]),_=>Brushes.White };
        Canvas.SetLeft(p.Shape,_random.NextDouble()*w); Canvas.SetTop(p.Shape,randomY?_random.NextDouble()*h:-25);
        p.Speed=effect==2?9+_random.NextDouble()*8:effect==3?1.2+_random.NextDouble()*2.2:.8+_random.NextDouble()*1.7;
        p.Drift=effect==2?-.5+_random.NextDouble():effect==3?(_random.NextDouble()-.5)*1.4:(_random.NextDouble()-.5)*.8;
        p.Shape.RenderTransform=new RotateTransform(p.Angle);
    }
    private void AnimateParticles()
    {
        if (!IsLoaded) return;
        int effect = Math.Clamp(EffectCombo?.SelectedIndex ?? 1, 0, 4);
        if (EffectsCanvas.Visibility == Visibility.Visible && effect != 0 && effect != 4)
        {
            double w = Math.Max(EffectsCanvas.ActualWidth, 900), h = Math.Max(EffectsCanvas.ActualHeight, 650);
            foreach (var p in _particles)
            {
                double px = Canvas.GetLeft(p.Shape) + p.Drift, py = Canvas.GetTop(p.Shape) + p.Speed;
                p.Angle += p.RotationSpeed;
                if (effect == 3) px += Math.Sin(p.Angle / 24) * .8;
                Canvas.SetLeft(p.Shape, px); Canvas.SetTop(p.Shape, py);
                p.Shape.RenderTransform = new RotateTransform(p.Angle);
                if (py > h + 30 || px < -30 || px > w + 30) ResetParticle(p, false);
            }
        }
        // Preview animations keep running even when the desktop effect is disabled.
        foreach (var p in _previewParticles)
        {
            p.Y += p.Speed; p.X += p.Drift;
            if (p.Effect == 3) p.X += Math.Sin(p.Y / 12) * .55;
            if (p.Y > 82) { p.Y = -8; p.X = _random.NextDouble() * 120; }
            if (p.X < -12) p.X = 130; if (p.X > 135) p.X = -8;
            p.Angle += p.Effect == 3 ? 1.8 : .3;
            Canvas.SetLeft(p.Shape, p.X); Canvas.SetTop(p.Shape, p.Y);
            p.Shape.RenderTransform = new RotateTransform(p.Angle);
        }
    }

    private sealed class VisualParticle
    {
        public Ellipse Shape { get; }
        public double Speed { get; set; }
        public double Drift { get; set; }
        public double Angle { get; set; }
        public double RotationSpeed { get; }

        public VisualParticle(Ellipse shape, double speed, double drift, double angle, double rotationSpeed)
        {
            Shape = shape;
            Speed = speed;
            Drift = drift;
            Angle = angle;
            RotationSpeed = rotationSpeed;
        }
    }

    private sealed class PreviewParticle
    {
        public Canvas Canvas { get; } public Ellipse Shape { get; } public int Effect { get; } public double X { get; set; } public double Y { get; set; } public double Speed { get; } public double Drift { get; } public double Angle { get; set; }
        public PreviewParticle(Canvas canvas, Ellipse shape, int effect, double x, double y, double speed, double drift) { Canvas=canvas; Shape=shape; Effect=effect; X=x; Y=y; Speed=speed; Drift=drift; }
    }
    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool SystemParametersInfo(uint action, uint parameter, string value, uint flags);

    private static bool SetDesktopWallpaper(string path)
    {
        string fullPath = Path.GetFullPath(path);
        try
        {
            using var desktop = Registry.CurrentUser.CreateSubKey(@"Control Panel\Desktop");
            desktop?.SetValue("Wallpaper", fullPath, RegistryValueKind.String);
            desktop?.SetValue("WallpaperStyle", "10", RegistryValueKind.String);
            desktop?.SetValue("TileWallpaper", "0", RegistryValueKind.String);
        }
        catch { }

        bool applied = SystemParametersInfo(20, 0, fullPath, 0x01 | 0x02);
        if (!applied) return false;

        try
        {
            using var desktop = Registry.CurrentUser.OpenSubKey(@"Control Panel\Desktop");
            string? configured = desktop?.GetValue("Wallpaper") as string;
            return string.Equals(configured, fullPath, StringComparison.OrdinalIgnoreCase);
        }
        catch { return applied; }
    }

    private sealed record AppearanceSettings(int Theme, int Effect, string? WallpaperPath = null, string? AnimatedScene = null);
    private sealed record ProcessInfo(int Id, string Name, long Memory, string WindowTitle);
}
