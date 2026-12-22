using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace NexusDesktop;

public sealed class RemoteControlServer : IDisposable
{
    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly string _pin = RandomNumberGenerator.GetInt32(100000, 999999).ToString();
    private string? _token;
    private readonly Action<string> _status;
    public const int Port = 47821;

    public RemoteControlServer(Action<string> status)
    {
        _status = status;
        _listener.Prefixes.Add($"http://+:{Port}/");
    }

    public string PairingCode => _pin;
    public string LocalAddress => GetAddresses().FirstOrDefault() ?? "IP не найден";
    public void Start()
    {
        try
        {
            _listener.Start();
            _ = Task.Run(ListenLoop);
            _status("Пульт запущен");
        }
        catch (HttpListenerException ex)
        {
            _status("Не удалось открыть порт: " + ex.Message);
            throw;
        }
    }

    private async Task ListenLoop()
    {
        while (!_stop.IsCancellationRequested && _listener.IsListening)
        {
            HttpListenerContext context;
            try { context = await _listener.GetContextAsync(); }
            catch { break; }
            _ = Task.Run(() => Handle(context));
        }
    }

    private async Task Handle(HttpListenerContext c)
    {
        try
        {
            c.Response.Headers["Access-Control-Allow-Origin"] = "*";
            c.Response.Headers["Access-Control-Allow-Headers"] = "Content-Type, Authorization";
            c.Response.Headers["Access-Control-Allow-Methods"] = "GET, POST, OPTIONS";
            if (c.Request.HttpMethod == "OPTIONS") { c.Response.StatusCode = 204; c.Response.Close(); return; }
            string path = c.Request.Url?.AbsolutePath ?? "/";
            if (path == "/") { await Write(c, Html, "text/html; charset=utf-8"); return; }
            if (path == "/pair" && c.Request.HttpMethod == "POST")
            {
                using var doc = await JsonDocument.ParseAsync(c.Request.InputStream);
                string pin = doc.RootElement.GetProperty("pin").GetString() ?? "";
                if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(pin), Encoding.UTF8.GetBytes(_pin)))
                { await Write(c, "{\"error\":\"Неверный код\"}", "application/json", 401); return; }
                _token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
                await Write(c, JsonSerializer.Serialize(new { token = _token }), "application/json"); return;
            }
            if (!Authorized(c)) { await Write(c, "{\"error\":\"Требуется подключение\"}", "application/json", 401); return; }
            if (path == "/status")
            {
                await Write(c, JsonSerializer.Serialize(new { computer = Environment.MachineName, user = Environment.UserName, uptimeMinutes = (long)(Environment.TickCount64 / 60000) }), "application/json"); return;
            }
            if (path == "/command" && c.Request.HttpMethod == "POST")
            {
                using var doc = await JsonDocument.ParseAsync(c.Request.InputStream);
                string action = doc.RootElement.GetProperty("action").GetString() ?? "";
                string result = Execute(action);
                await Write(c, JsonSerializer.Serialize(new { ok = true, message = result }), "application/json"); return;
            }
            await Write(c, "{\"error\":\"Не найдено\"}", "application/json", 404);
        }
        catch (Exception ex) { try { await Write(c, JsonSerializer.Serialize(new { error = ex.Message }), "application/json", 500); } catch { } }
    }

    private bool Authorized(HttpListenerContext c)
    {
        if (string.IsNullOrEmpty(_token)) return false;
        string header = c.Request.Headers["Authorization"] ?? "";
        return header.StartsWith("Bearer ", StringComparison.Ordinal) &&
            CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(header[7..]), Encoding.UTF8.GetBytes(_token));
    }

    private static string Execute(string action)
    {
        switch (action)
        {
            case "lock": if (!LockWorkStation()) throw new InvalidOperationException("Не удалось заблокировать Windows."); return "Компьютер заблокирован.";
            case "sleep": if (!SetSuspendState(false, true, false)) throw new InvalidOperationException("Windows не смогла перейти в сон."); return "Переход в спящий режим.";
            case "shutdown": StartSystemCommand("/s /t 5"); return "Выключение через 5 секунд.";
            case "restart": StartSystemCommand("/r /t 5"); return "Перезагрузка через 5 секунд.";
            case "cancelShutdown": StartSystemCommand("/a"); return "Запланированное выключение отменено.";
            case "roblox": LaunchApp("Roblox", FindRoblox()); return "Команда запуска Roblox отправлена.";
            case "telegram": LaunchApp("Telegram", FindTelegram()); return "Команда запуска Telegram отправлена.";
            case "discord": LaunchApp("Discord", FindDiscord()); return "Команда запуска Discord отправлена.";
            default: throw new ArgumentException("Неизвестная команда.");
        }
    }

    private static void StartSystemCommand(string args) =>
        Process.Start(new ProcessStartInfo("shutdown.exe", args) { CreateNoWindow = true, UseShellExecute = false });

    private static void LaunchApp(string name, string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            throw new FileNotFoundException($"{name} не найден. Установи программу на компьютере.");
        Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
    }

    private static string? FindRoblox()
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Directory.Exists(Path.Combine(local, "Roblox", "Versions"))
            ? Directory.GetDirectories(Path.Combine(local, "Roblox", "Versions"))
                .SelectMany(d => new[] { Path.Combine(d, "RobloxPlayerLauncher.exe"), Path.Combine(d, "RobloxPlayerBeta.exe") })
                .FirstOrDefault(File.Exists) : null;
    }
    private static string? FindTelegram()
    {
        string roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string[] paths = { Path.Combine(roaming, "Telegram Desktop", "Telegram.exe"), Path.Combine(local, "Programs", "Telegram Desktop", "Telegram.exe") };
        return paths.FirstOrDefault(File.Exists);
    }
    private static string? FindDiscord()
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string root = Path.Combine(local, "Discord");
        return Directory.Exists(root) ? Directory.GetDirectories(root, "app-*")
            .Select(d => Path.Combine(d, "Discord.exe")).FirstOrDefault(File.Exists) : null;
    }

    private static IEnumerable<string> GetAddresses() =>
        NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a.Address))
            .Select(a => a.Address.ToString());

    private static async Task Write(HttpListenerContext c, string body, string type, int status = 200)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(body);
        c.Response.StatusCode = status; c.Response.ContentType = type; c.Response.ContentLength64 = bytes.Length;
        await c.Response.OutputStream.WriteAsync(bytes); c.Response.Close();
    }

    private const string Html = """
<!doctype html><html lang="ru"><meta name="viewport" content="width=device-width,initial-scale=1"><meta charset="utf-8"><title>NEXUS DESKTOP</title>
<style>body{margin:0;background:#0b0913;color:#f7f4ff;font:16px Segoe UI,Arial;padding:22px}.wrap{max-width:560px;margin:auto}.card{background:#19152a;border:1px solid #34294d;border-radius:18px;padding:18px;margin:14px 0}h1{font-size:25px}p{color:#aaa1bc}.grid{display:grid;grid-template-columns:1fr 1fr;gap:10px}button,input{border:0;border-radius:12px;padding:15px;font-size:15px}button{background:#392958;color:white}button.danger{background:#6b304b}input{width:calc(100% - 30px);background:#29213f;color:white;margin:8px 0}#msg{min-height:24px;color:#c7b5ff}</style>
<div class="wrap"><h1>NEXUS DESKTOP</h1><p>Удалённое управление компьютером</p><section class="card" id="pair"><b>Подключение</b><p>Введи код, который показан в приложении на компьютере.</p><input id="pin" inputmode="numeric" placeholder="Код подключения"><button onclick="pair()">Подключить</button></section>
<section class="card" id="controls" hidden><b id="pc">Компьютер подключён</b><p>Питание</p><div class="grid"><button class="danger" onclick="cmd('shutdown')">Выключить</button><button onclick="cmd('restart')">Перезагрузить</button><button onclick="cmd('sleep')">Спящий режим</button><button onclick="cmd('lock')">Заблокировать</button></div><p>Запуск программ</p><div class="grid"><button onclick="cmd('roblox')">Roblox</button><button onclick="cmd('telegram')">Telegram</button><button onclick="cmd('discord')">Discord</button><button onclick="cmd('cancelShutdown')">Отмена выключения</button></div></section><p id="msg"></p></div>
<script>let token=localStorage.getItem('nexusToken');async function pair(){try{let r=await fetch('/pair',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({pin:document.getElementById('pin').value})});let d=await r.json();if(!r.ok)throw Error(d.error);token=d.token;localStorage.setItem('nexusToken',token);show()}catch(e){msg.textContent=e.message}}async function cmd(action){try{let r=await fetch('/command',{method:'POST',headers:{'Content-Type':'application/json','Authorization':'Bearer '+token},body:JSON.stringify({action})});let d=await r.json();if(!r.ok)throw Error(d.error);msg.textContent=d.message}catch(e){msg.textContent=e.message}}async function show(){try{let r=await fetch('/status',{headers:{'Authorization':'Bearer '+token}});if(!r.ok)throw Error('Нужно подключиться заново');let d=await r.json();pairBox.hidden=true;controls.hidden=false;pc.textContent=d.computer+' · '+d.user}catch(e){localStorage.removeItem('nexusToken');token=null;msg.textContent=e.message}}const pairBox=document.getElementById('pair'),controls=document.getElementById('controls'),pc=document.getElementById('pc'),msg=document.getElementById('msg');if(token)show();</script></html>
""";

    [DllImport("user32.dll", SetLastError = true)] private static extern bool LockWorkStation();
    [DllImport("powrprof.dll", SetLastError = true)] private static extern bool SetSuspendState(bool hibernate, bool forceCritical, bool disableWakeEvent);

    public void Dispose()
    {
        _stop.Cancel();
        if (_listener.IsListening) _listener.Stop();
        _listener.Close();
        _stop.Dispose();
    }
}
