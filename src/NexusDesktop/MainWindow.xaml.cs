using Microsoft.Win32;
using System.Diagnostics;
using System.IO;
using System.Management;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using System.Windows.Media.Imaging;
using System.Windows.Media;
using Ellipse = System.Windows.Shapes.Ellipse;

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
    private readonly Random _random = new();
    private string _spideTarget = "";
    private readonly PerformanceCounter? _cpu;
    private List<ProcessInfo> _processes = new();
    private readonly Dictionary<string, string> _startupLaunchTargets = new(StringComparer.OrdinalIgnoreCase);
    private RemoteControlServer? _remote;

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

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        RefreshSystem(); LoadNotes(); LoadRemoteApps();
        LoadAppearance(); InitializeParticles();
        try
        {
            _remote = new RemoteControlServer(_remoteAppsFile, message => Dispatcher.Invoke(() => RemoteStatus.Text = message));
            _remote.Start();
            RemoteAddress.Text = $"http://{_remote.LocalAddress}:{RemoteControlServer.Port}";
            RemotePin.Text = _remote.PairingCode;
            RemoteStatus.Text = "Пульт запущен. Телефон и ПК должны быть в одной Wi-Fi сети.";
        }
        catch (Exception ex) { RemoteStatus.Text = "Удалённый пульт не запущен: " + ex.Message; }
    }
    protected override void OnClosed(EventArgs e) { _remote?.Dispose(); _effectsTimer.Stop(); base.OnClosed(e); }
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
        OverviewPage.Visibility = MonitorPage.Visibility = MaintenancePage.Visibility = StartupPage.Visibility = ProcessesPage.Visibility = NotesPage.Visibility = MusicPage.Visibility = RemotePage.Visibility = SettingsPage.Visibility = Visibility.Collapsed;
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
                     page == MusicPage ? NavMusicButton : page == SettingsPage ? NavSettingsButton : NavRemoteButton;
        foreach (var button in new[] { NavOverviewButton, NavMonitorButton, NavMaintenanceButton, NavStartupButton, NavProcessesButton, NavNotesButton, NavMusicButton, NavRemoteButton, NavSettingsButton })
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
    private void NavRemote(object s, RoutedEventArgs e) { ShowPage("Панель администратора", "Настрой приложения и подключи телефон через QR-код.", RemotePage); LoadRemoteApps(); }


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
                    string target = ResolveStartupTarget(shortcut);
                    if (!target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || !File.Exists(target) || !known.Add(target)) continue;
                    string name = Path.GetFileNameWithoutExtension(shortcut);
                    if (string.IsNullOrWhiteSpace(name)) name = Path.GetFileNameWithoutExtension(target);
                    apps.Add(new RemoteApp(Guid.NewGuid().ToString("N"), name, target));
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

    private void AddRemoteApp_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "Выбери EXE-файл приложения", Filter = "Программы (*.exe)|*.exe", CheckFileExists = true };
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
        var dialog = new OpenFileDialog { Title = "Выбери EXE-файл", Filter = "Программы (*.exe)|*.exe", CheckFileExists = true, FileName = selected.Path };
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
        try { if (File.Exists(_settingsFile)) { var s = System.Text.Json.JsonSerializer.Deserialize<AppearanceSettings>(File.ReadAllText(_settingsFile)); if (s != null) { ThemeCombo.SelectedIndex = Math.Clamp(s.Theme,0,3); EffectCombo.SelectedIndex = Math.Clamp(s.Effect,0,4); } } } catch { }
        ApplyAppearance();
    }
    private void SaveAppearance_Click(object sender, RoutedEventArgs e)
    {
        File.WriteAllText(_settingsFile, System.Text.Json.JsonSerializer.Serialize(new AppearanceSettings(ThemeCombo.SelectedIndex, EffectCombo.SelectedIndex)));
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
        if (_particles.Count > 0) _effectsTimer.Start();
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
        if(!IsLoaded||EffectsCanvas.Visibility!=Visibility.Visible)return;
        int effect=Math.Clamp(EffectCombo?.SelectedIndex ?? 1,0,4); if(effect==0||effect==4)return;
        double w=Math.Max(EffectsCanvas.ActualWidth,900),h=Math.Max(EffectsCanvas.ActualHeight,650);
        foreach(var p in _particles) { double px=Canvas.GetLeft(p.Shape)+p.Drift,py=Canvas.GetTop(p.Shape)+p.Speed; p.Angle+=p.RotationSpeed; if(effect==3)px+=Math.Sin(p.Angle/24)*.8; Canvas.SetLeft(p.Shape,px); Canvas.SetTop(p.Shape,py); p.Shape.RenderTransform=new RotateTransform(p.Angle); if(py>h+30||px< -30||px>w+30)ResetParticle(p,false); }
    }
    private sealed class VisualParticle
    {
        public Ellipse Shape{get;} public double Speed{get;set;} public double Drift{get;set;} public double Angle{get;set;} public double RotationSpeed{get;}
        public VisualParticle(Ellipse shape,double speed,double drift,double angle,double rotationSpeed){Shape=shape;Speed=speed;Drift=drift;Angle=angle;RotationSpeed=rotationSpeed;}
    }
    private sealed record AppearanceSettings(int Theme,int Effect);
    private sealed record ProcessInfo(int Id, string Name, long Memory, string WindowTitle);
}
