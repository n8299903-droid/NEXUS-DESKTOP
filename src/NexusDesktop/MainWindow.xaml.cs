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
        EnsureDesktopShortcut(); RefreshSystem(); LoadNotes(); LoadRemoteApps();
        LoadAppearance(); InitializeParticles(); BuildEffectPreviews();
        try
        {
            _remote = new RemoteControlServer(_remoteAppsFile, Path.Combine(_dataDir, "remote-token.dpapi"), message => Dispatcher.Invoke(() => RemoteStatus.Text = message));
            _remote.Start();
            RemoteAddress.Text = $"http://{_remote.LocalAddress}:{RemoteControlServer.Port}";
            RemotePin.Text = _remote.PairingCode;
            RemoteStatus.Text = "Пульт запущен. Телефон и ПК должны быть в одной Wi-Fi сети.";
        }
        catch (Exception ex) { RemoteStatus.Text = "Удалённый пульт не запущен: " + ex.Message; }
        ConfigureAutoStart();
        InitializeTrayIcon();
        LoadAvailableVoices();
        await StartVoiceAssistantAsync();
    }
    protected override void OnClosed(EventArgs e)
    {
        _voiceAssistant?.Dispose();
        _voiceSpeaker?.Dispose();
        _remote?.Dispose();
        _trayIcon?.Dispose();
        _effectsTimer.Stop();
        base.OnClosed(e);
    }

    private void ConfigureAutoStart()
    {
        try
        {
            string? executable = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(executable) || !File.Exists(executable)) return;
            using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");
            key?.SetValue("NEXUS DESKTOP", $"\"{executable}\"");
        }
        catch (Exception ex)
        {
            StatusText.Text = "Не удалось включить автозапуск: " + ex.Message;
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
        if (_allowExit) return;
        e.Cancel = true;
        Hide();
        _trayIcon?.ShowBalloonTip(1800, "NEXUS DESKTOP", "Приложение продолжает работать в фоне.", System.Windows.Forms.ToolTipIcon.Info);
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
        OverviewPage.Visibility = MonitorPage.Visibility = MaintenancePage.Visibility = StartupPage.Visibility = ProcessesPage.Visibility = NotesPage.Visibility = MusicPage.Visibility = RemotePage.Visibility = VoicePage.Visibility = SettingsPage.Visibility = Visibility.Collapsed;
        page.Opacity = 0;
        page.Visibility = Visibility.Visible;
        PageTitle.Text = title;
        PageSubtitle.Text = subtitle;
        var active = page == OverviewPage ? NavOverviewButton :
                     page == MonitorPage ? NavMonitorButton :
                     page == MaintenancePage ? NavMaintenanceButton :
                     page == StartupPage ? NavStartupButton :
                     page == ProcessesPage ? NavProcessesButton :
                     page == NotesPage ? NavNotesButton :
                     page == MusicPage ? NavMusicButton : page == VoicePage ? NavVoiceButton : page == SettingsPage ? NavSettingsButton : NavRemoteButton;
        foreach (var button in new[] { NavOverviewButton, NavMonitorButton, NavMaintenanceButton, NavStartupButton, NavProcessesButton, NavNotesButton, NavMusicButton, NavRemoteButton, NavVoiceButton, NavSettingsButton })
        {
            button.Background = button == active ? new SolidColorBrush(Color.FromRgb(58, 43, 82)) : Brushes.Transparent;
            button.Foreground = button == active ? Brushes.White : new SolidColorBrush(Color.FromRgb(205, 197, 220));
        }
        page.BeginAnimation(OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220)));
    }
    private void NavOverview(object s, RoutedEventArgs e) => ShowPage("Добро пожаловать домой", "Всё важное о твоём компьютере — в одном месте.", OverviewPage);
    private void NavMonitor(object s, RoutedEventArgs e) => ShowPage("Мониторинг системы", "Наблюдай за нагрузкой в реальном времени.", MonitorPage);
    private void NavMaintenance(object s, RoutedEventArgs e) => ShowPage("Обслуживание Windows", "Аккуратная очистка без опасных твиков.", MaintenancePage);
    private void NavStartup(object s, RoutedEventArgs e) { ShowPage("Автозагрузка", "Контролируй приложения, запускающиеся вместе с Windows.", StartupPage); LoadStartup(); }
    private void NavProcesses(object s, RoutedEventArgs e) { ShowPage("Процессы", "Смотри, что сейчас работает на компьютере.", ProcessesPage); LoadProcesses(); }
    private void NavNotes(object s, RoutedEventArgs e) => ShowPage("Заметки и задачи", "Твои записи хранятся локально.", NotesPage);
    private void NavMusic(object s, RoutedEventArgs e) => ShowPage("Spide", "Поиск и управление установленным приложением Spide.", MusicPage);
    private void NavSettings(object s, RoutedEventArgs e) => ShowPage("Оформление", "Цвета и анимированные эффекты интерфейса.", SettingsPage);
    private void NavVoice(object s, RoutedEventArgs e) => ShowPage("Голосовой помощник", "Локальное распознавание русской речи без облачных сервисов.", VoicePage);
    private void NavRemote(object s, RoutedEventArgs e) { ShowPage("Панель администратора", "Настрой приложения и подключи телефон через QR-код.", RemotePage); LoadRemoteApps(); }


    private async void VoiceStart_Click(object sender, RoutedEventArgs e) => await StartVoiceAssistantAsync();

    private async Task StartVoiceAssistantAsync()
    {
        VoiceStartButton.IsEnabled = false;
        VoiceProgressBar.Visibility = Visibility.Visible;
        VoiceProgressBar.Value = 0;
        VoiceProgressText.Text = "Проверка русской и английской моделей…";
        try
        {
            if (!VoiceAssistantService.IsModelInstalled)
            {
                VoiceStatus.Text = "Загружаю русскую и английскую модели распознавания. Это нужно сделать один раз; общий размер загрузки может быть около 100 МБ.";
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
                SpeakVoiceResponse("Слушаю команду", "I am listening");
            });
            _voiceAssistant.CommandReceived += command => Dispatcher.InvokeAsync(() => ExecuteVoiceCommand(command));
            _voiceAssistant.Start();
            VoiceStopButton.IsEnabled = true;
            VoiceStatus.Text = "Слушаю. Скажи «Джарвис» или «Jarvis».";
            VoiceProgressText.Text = "Обе модели установлены локально. Интернет больше не нужен.";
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
            @"^(jarvis|джарвис|джарвес|жарвис)[\s,.:;!-]*", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase).Trim();

        string appQuery = requested;
        foreach (string prefix in new[] { "запусти ", "открой ", "включи ", "стартуй ", "запуск ", "open ", "launch ", "start ", "run " })
        {
            if (requested.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                appQuery = requested[prefix.Length..].Trim();
                break;
            }
        }

        string appName = NormalizeVoiceName(appQuery);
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
                .Where(v => v.Enabled)
                .Select(v => v.VoiceInfo)
                .OrderByDescending(v => v.Culture.Name.StartsWith("ru", StringComparison.OrdinalIgnoreCase))
                .ThenBy(v => v.Name)
                .ToList();
            foreach (var voice in voices)
                VoiceVoiceCombo.Items.Add(new ComboBoxItem { Content = $"{voice.Name} · {voice.Culture.Name}", Tag = voice.Name });
            int russianIndex = voices.FindIndex(v => v.Culture.Name.StartsWith("ru", StringComparison.OrdinalIgnoreCase));
            if (VoiceVoiceCombo.Items.Count > 0) VoiceVoiceCombo.SelectedIndex = Math.Max(0, russianIndex);
            if (voices.Count == 0) VoiceStatus.Text = "В Windows не найдены установленные голоса синтеза речи.";
        }
        catch (Exception ex) { VoiceStatus.Text = "Не удалось загрузить список голосов: " + ex.Message; }
    }

    private void VoiceTest_Click(object sender, RoutedEventArgs e) =>
        SpeakVoiceResponse("Привет. Я Джарвис. Готов к работе.", "Hello. I am Jarvis. Ready.");

    private void SpeakVoiceResponse(string russianText, string englishText)
    {
        try
        {
            _voiceSpeaker ??= new SpeechSynthesizer();
            var selected = VoiceVoiceCombo?.SelectedItem as ComboBoxItem;
            string? selectedName = selected?.Tag as string;
            var voices = _voiceSpeaker.GetInstalledVoices()
                .Where(v => v.Enabled)
                .Select(v => v.VoiceInfo)
                .ToList();
            var russianVoice = voices.FirstOrDefault(v => v.Culture.Name.StartsWith("ru", StringComparison.OrdinalIgnoreCase));
            var englishVoice = voices.FirstOrDefault(v => v.Culture.Name.StartsWith("en", StringComparison.OrdinalIgnoreCase));
            _voiceSpeaker.SpeakAsyncCancelAll();
            _voiceSpeaker.Volume = 100;
            _voiceSpeaker.Rate = -1;
            if (!string.IsNullOrWhiteSpace(selectedName))
            {
                _voiceSpeaker.SelectVoice(selectedName);
                bool isRussian = voices.Any(v => v.Name == selectedName && v.Culture.Name.StartsWith("ru", StringComparison.OrdinalIgnoreCase));
                _voiceSpeaker.SpeakAsync(isRussian ? russianText : englishText);
            }
            else if (russianVoice != null)
            {
                _voiceSpeaker.SelectVoice(russianVoice.Name);
                _voiceSpeaker.SpeakAsync(russianText);
            }
            else if (englishVoice != null)
            {
                _voiceSpeaker.SelectVoice(englishVoice.Name);
                _voiceSpeaker.SpeakAsync(englishText);
            }
            else VoiceStatus.Text += " Голосовой ответ недоступен: в Windows не установлены русские или английские голоса.";
        }
        catch (Exception ex) { VoiceStatus.Text += " Не удалось озвучить ответ: " + ex.Message; }
    }

    private string? FindVoiceLaunchTarget(string query)
    {
        string wanted = NormalizeVoiceName(query);
        if (wanted.Length == 0) return null;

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

        var remoteApps = GetRemoteApps();
        var remoteExact = remoteApps.FirstOrDefault(app => NormalizeVoiceName(app.Name) == wanted);
        if (remoteExact != null && (File.Exists(remoteExact.Path) || remoteExact.Path.StartsWith("shell:AppsFolder\\", StringComparison.OrdinalIgnoreCase)))
            return remoteExact.Path;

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

    private static string NormalizeVoiceName(string value)
    {
        string text = value.ToLowerInvariant()
            .Replace("с тим", "steam")
            .Replace("дискорд", "discord")
            .Replace("телеграм", "telegram")
            .Replace("макс", "max")
            .Replace("спайди", "spide")
            .Replace("джарвис", "")
            .Replace("jarvis", "");
        text = System.Text.RegularExpressions.Regex.Replace(text, @"(?<![\p{L}])стим(а|у|е|ом)?(?![\p{L}])", "steam");
        text = System.Text.RegularExpressions.Regex.Replace(text, @"(?<![\p{L}])роблокс(а|у|ом)?(?![\p{L}])", "roblox");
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
        if (MessageBox.Show(this, "Отозвать постоянную привязку телефона? После этого потребуется перезапустить NEXUS и подключить телефон заново.", "NEXUS REMOTE", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        _remote?.RevokePairing();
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
            string url = $"http://{_remote?.LocalAddress}:{RemoteControlServer.Port}";
            using var generator = new QRCoder.QRCodeGenerator();
            using var data = generator.CreateQrCode(url, QRCoder.QRCodeGenerator.ECCLevel.Q);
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
        var visible = GetVisibleWindows();
        _processes = visible.Select(w =>
        {
            try
            {
                using var p = Process.GetProcessById(w.ProcessId);
                return new ProcessInfo(p.Id, p.ProcessName, p.WorkingSet64, w.Title);
            }
            catch { return null; }
        }).Where(p => p != null).Cast<ProcessInfo>()
         .GroupBy(p => p.Id).Select(g => g.First())
         .OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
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
            .Select(p => $"{p.WindowTitle}   ·   {p.Name}.exe   ·   PID {p.Id}   ·   {FormatBytes(p.Memory)}").ToList();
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
        try { Process.GetProcessById(item.Id).Kill(); LoadProcesses(); } catch (Exception ex) { MessageBox.Show($"Не удалось завершить процесс: {ex.Message}"); }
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
        try { if (File.Exists(_settingsFile)) { var s = System.Text.Json.JsonSerializer.Deserialize<AppearanceSettings>(File.ReadAllText(_settingsFile)); if (s != null) { ThemeCombo.SelectedIndex = Math.Clamp(s.Theme,0,3); EffectCombo.SelectedIndex = Math.Clamp(s.Effect,0,4); _wallpaperPath = s.WallpaperPath ?? ""; } } } catch { }
        ApplyAppearance();
    }
    private void SaveAppearance_Click(object sender, RoutedEventArgs e)
    {
        File.WriteAllText(_settingsFile, System.Text.Json.JsonSerializer.Serialize(new AppearanceSettings(ThemeCombo.SelectedIndex, EffectCombo.SelectedIndex, _wallpaperPath)));
        ApplyAppearance(); AppearanceStatus.Text = "Настройки сохранены. Они останутся после перезапуска NEXUS.";
    }
    private void ApplyAppearance()
    {
        var palettes = new[] {
            new[] { Color.FromRgb(108,74,200), Color.FromRgb(23,45,98), Color.FromRgb(53,26,87) },
            new[] { Color.FromRgb(20,130,190), Color.FromRgb(18,53,100), Color.FromRgb(28,35,83) },
            new[] { Color.FromRgb(28,145,112), Color.FromRgb(20,76,80), Color.FromRgb(22,42,62) },
            new[] { Color.FromRgb(205,91,94), Color.FromRgb(104,49,112), Color.FromRgb(48,28,67) }
        };
        int t = Math.Clamp(ThemeCombo?.SelectedIndex ?? 0,0,3);
        if (AmbientBackground.Background is LinearGradientBrush b && b.GradientStops.Count >= 3) for (int k=0;k<3;k++) b.GradientStops[k].Color=palettes[t][k];
        int effect = Math.Clamp(EffectCombo?.SelectedIndex ?? 1,0,4);
        EffectsCanvas.Visibility = effect == 0 || effect == 4 ? Visibility.Collapsed : Visibility.Visible;
        foreach (var particle in _particles) ResetParticle(particle, true);
        if (_wallpaperPath.StartsWith("video:", StringComparison.OrdinalIgnoreCase))
        {
            string videoPath = _wallpaperPath["video:".Length..];
            WallpaperCanvas.Children.Clear();
            WallpaperCanvas.Visibility = Visibility.Collapsed;
            RootLayout.Background = new SolidColorBrush(Color.FromRgb(7, 8, 18));
            if (File.Exists(videoPath))
            {
                WallpaperStatus.Text = $"Видеообои: {Path.GetFileName(videoPath)} · воспроизведение на рабочем столе через Lively Wallpaper.";
                if (!string.Equals(_lastAppliedVideoWallpaper, videoPath, StringComparison.OrdinalIgnoreCase))
                {
                    if (TryApplyLivelyVideoWallpaper(videoPath, out string message))
                    {
                        _lastAppliedVideoWallpaper = videoPath;
                        WallpaperStatus.Text = message;
                    }
                    else WallpaperStatus.Text = message;
                }
            }
            else WallpaperStatus.Text = "Видео не найдено. Выбери файл заново.";
        }
        else if (_wallpaperPath.StartsWith("preset:", StringComparison.OrdinalIgnoreCase))
        {
            string style = _wallpaperPath["preset:".Length..];
            string htmlPath = Path.Combine(AppContext.BaseDirectory, "Wallpapers", style + ".html");
            WallpaperCanvas.Children.Clear();
            WallpaperCanvas.Visibility = Visibility.Collapsed;
            RootLayout.Background = new SolidColorBrush(Color.FromRgb(7, 8, 18));
            if (File.Exists(htmlPath))
            {
                if (!string.Equals(_lastAppliedVideoWallpaper, htmlPath, StringComparison.OrdinalIgnoreCase))
                {
                    if (TryApplyLivelyVideoWallpaper(htmlPath, out string message))
                    {
                        _lastAppliedVideoWallpaper = htmlPath;
                        WallpaperStatus.Text = message;
                    }
                    else WallpaperStatus.Text = message;
                }
            }
            else WallpaperStatus.Text = "Файл анимированных обоев не найден в папке Wallpapers.";
        }
        else if (_wallpaperPath.StartsWith("motion:", StringComparison.OrdinalIgnoreCase))
        {
            string style = _wallpaperPath["motion:".Length..];
            RootLayout.Background = new SolidColorBrush(Color.FromRgb(7, 8, 18));
            BuildAnimatedWallpaper(style);
            if (WallpaperStatus != null) WallpaperStatus.Text = "Анимация внутри NEXUS " + style.ToUpperInvariant() + " · 4K-ready.";
        }
        else if (!string.IsNullOrWhiteSpace(_wallpaperPath) && File.Exists(_wallpaperPath))
        {
            WallpaperCanvas.Children.Clear();
            WallpaperCanvas.Visibility = Visibility.Collapsed;
            try
            {
                var img = new BitmapImage(new Uri(_wallpaperPath));
                RootLayout.Background = new ImageBrush(img) { Stretch = Stretch.UniformToFill, Opacity = 0.52 };
                WallpaperStatus.Text = $"Выбрано: {Path.GetFileName(_wallpaperPath)} · {img.PixelWidth}×{img.PixelHeight}";
            }
            catch { RootLayout.Background = null; WallpaperStatus.Text = "Не удалось загрузить изображение. Выбери другое."; }
        }
        else
        {
            WallpaperCanvas.Children.Clear();
            WallpaperCanvas.Visibility = Visibility.Collapsed;
            RootLayout.Background = null;
            if (WallpaperStatus != null) WallpaperStatus.Text = "Обои отключены.";
        }
        UpdatePreviewSelection();
        _effectsTimer.Start();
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
        if (_wallpaperPath.StartsWith("motion:", StringComparison.OrdinalIgnoreCase))
            BuildAnimatedWallpaper(_wallpaperPath["motion:".Length..]);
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

    private void ApplyPresetWallpaper_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.Tag is not string preset) return;
        _wallpaperPath = "preset:" + preset;
        _lastAppliedVideoWallpaper = "";
        ApplyAppearance();
        File.WriteAllText(_settingsFile, System.Text.Json.JsonSerializer.Serialize(new AppearanceSettings(ThemeCombo.SelectedIndex, EffectCombo.SelectedIndex, _wallpaperPath)));
        AppearanceStatus.Text = "Анимированные обои отправлены в Lively и сохранены. Сцена масштабируется под разрешение монитора.";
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
    private void ChooseWallpaper_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "Выбери обои для NEXUS", Filter = "Изображения (*.jpg;*.jpeg;*.png;*.bmp)|*.jpg;*.jpeg;*.png;*.bmp", CheckFileExists = true };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            CloseLivelyVideoWallpaper();
            var image = new BitmapImage(new Uri(dialog.FileName)); _wallpaperPath = dialog.FileName; SetDesktopWallpaper(dialog.FileName);
            WallpaperStatus.Text = $"Выбрано: {Path.GetFileName(_wallpaperPath)} · {image.PixelWidth}×{image.PixelHeight}" + (image.PixelWidth >= 3840 && image.PixelHeight >= 2160 ? " · 4K" : " · ниже 4K, но использовать можно");
            ApplyAppearance();
        }
        catch (Exception ex) { MessageBox.Show(this, "Не удалось открыть изображение: " + ex.Message, "Обои", MessageBoxButton.OK, MessageBoxImage.Warning); }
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
    private static extern bool SystemParametersInfo(uint action, uint parameter, string value, uint flags);

    private static bool SetDesktopWallpaper(string path) =>
        SystemParametersInfo(20, 0, path, 0x01 | 0x02);

    private sealed record AppearanceSettings(int Theme,int Effect,string? WallpaperPath = null);
    private sealed record ProcessInfo(int Id, string Name, long Memory, string WindowTitle);
}
