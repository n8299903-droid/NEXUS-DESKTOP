using Microsoft.Win32;
using System.Diagnostics;
using System.IO;
using System.Management;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using System.Windows.Media.Imaging;
using System.Windows.Media;

namespace NexusDesktop;

public partial class MainWindow : Window
{
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly string _dataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NexusDesktop");
    private readonly string _notesFile;
    private readonly string _remoteAppsFile;
    private readonly PerformanceCounter? _cpu;
    private List<ProcessInfo> _processes = new();
    private RemoteControlServer? _remote;

    public MainWindow()
    {
        InitializeComponent();
        Directory.CreateDirectory(_dataDir);
        _notesFile = Path.Combine(_dataDir, "notes.txt");
        _remoteAppsFile = Path.Combine(_dataDir, "remote-apps.json");
        try { _cpu = new PerformanceCounter("Processor", "% Processor Time", "_Total"); _cpu.NextValue(); } catch { }
        _timer.Tick += (_, _) => RefreshSystem();
        _timer.Start();
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        RefreshSystem(); LoadNotes(); LoadRemoteApps();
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
    protected override void OnClosed(EventArgs e) { _remote?.Dispose(); base.OnClosed(e); }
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
        OverviewPage.Visibility = MonitorPage.Visibility = MaintenancePage.Visibility = StartupPage.Visibility = ProcessesPage.Visibility = NotesPage.Visibility = RemotePage.Visibility = Visibility.Collapsed;
        page.Visibility = Visibility.Visible; PageTitle.Text = title; PageSubtitle.Text = subtitle;
    }
    private void NavOverview(object s, RoutedEventArgs e) => ShowPage("Добро пожаловать домой", "Всё важное о твоём компьютере — в одном месте.", OverviewPage);
    private void NavMonitor(object s, RoutedEventArgs e) => ShowPage("Мониторинг системы", "Наблюдай за нагрузкой в реальном времени.", MonitorPage);
    private void NavMaintenance(object s, RoutedEventArgs e) => ShowPage("Обслуживание Windows", "Аккуратная очистка без опасных твиков.", MaintenancePage);
    private void NavStartup(object s, RoutedEventArgs e) { ShowPage("Автозагрузка", "Контролируй приложения, запускающиеся вместе с Windows.", StartupPage); LoadStartup(); }
    private void NavProcesses(object s, RoutedEventArgs e) { ShowPage("Процессы", "Смотри, что сейчас работает на компьютере.", ProcessesPage); LoadProcesses(); }
    private void NavNotes(object s, RoutedEventArgs e) => ShowPage("Заметки и задачи", "Твои записи хранятся локально.", NotesPage);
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

    private void LoadStartup()
    {
        StartupList.Items.Clear();
        foreach (var folder in new[] { Environment.GetFolderPath(Environment.SpecialFolder.Startup), Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup) })
            if (Directory.Exists(folder))
                foreach (var file in Directory.GetFiles(folder)) StartupList.Items.Add($"Папка · {Path.GetFileName(file)}");
        foreach (var hive in new[] { Registry.CurrentUser })
        foreach (var path in new[] { @"Software\Microsoft\Windows\CurrentVersion\Run", @"Software\Microsoft\Windows\CurrentVersion\RunOnce" })
            try { using var key = hive.OpenSubKey(path); if (key != null) foreach (var name in key.GetValueNames()) StartupList.Items.Add($"Реестр · {name}  —  {key.GetValue(name)}"); } catch { }
        if (StartupList.Items.Count == 0) StartupList.Items.Add("Записи автозагрузки не найдены.");
    }
    private void OpenStartupFolder(object s, RoutedEventArgs e) => Process.Start(new ProcessStartInfo("explorer.exe", Environment.GetFolderPath(Environment.SpecialFolder.Startup)) { UseShellExecute = true });

    private void LoadProcesses()
    {
        _processes = Process.GetProcesses().Select(p => { try { return new ProcessInfo(p.Id, p.ProcessName, p.WorkingSet64); } catch { return null; } }).Where(p => p != null).Cast<ProcessInfo>().OrderByDescending(p => p.Memory).ToList();
        DisplayProcesses();
    }
    private void DisplayProcesses()
    {
        var q = ProcessSearch.Text.Trim();
        ProcessList.ItemsSource = _processes.Where(p => p.Name.Contains(q, StringComparison.OrdinalIgnoreCase)).Select(p => $"{p.Name}   ·   PID {p.Id}   ·   {FormatBytes(p.Memory)}").ToList();
    }
    private void ProcessSearch_Changed(object s, TextChangedEventArgs e) { if (ProcessList != null) DisplayProcesses(); }
    private void KillProcess_Click(object s, RoutedEventArgs e)
    {
        if (ProcessList.SelectedItem is not string selected) return;
        var name = selected.Split("   ·")[0];
        var item = _processes.FirstOrDefault(p => p.Name == name);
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
    private sealed record ProcessInfo(int Id, string Name, long Memory);
}
