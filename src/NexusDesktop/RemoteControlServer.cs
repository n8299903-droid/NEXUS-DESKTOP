using System.Diagnostics;
using System.IO;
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
    private readonly TcpListener _listener = new(IPAddress.Any, Port);
    private readonly CancellationTokenSource _stop = new();
    private readonly string _pin = RandomNumberGenerator.GetInt32(100000, 999999).ToString();
    private string? _token;
    private readonly Action<string> _status;
    public const int Port = 47821;

    public RemoteControlServer(Action<string> status) => _status = status;
    public string PairingCode => _pin;
    public string LocalAddress => NetworkInterface.GetAllNetworkInterfaces()
        .Where(n => n.OperationalStatus == OperationalStatus.Up)
        .SelectMany(n => n.GetIPProperties().UnicastAddresses)
        .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a.Address))
        .Select(a => a.Address)
        .OrderByDescending(a => a.GetAddressBytes()[0] == 100 && a.GetAddressBytes()[1] >= 64 && a.GetAddressBytes()[1] <= 127)
        .ThenByDescending(a => a.ToString().StartsWith("192.168.") || a.ToString().StartsWith("10.") || (a.GetAddressBytes()[0] == 172 && a.GetAddressBytes()[1] >= 16 && a.GetAddressBytes()[1] <= 31))
        .Select(a => a.ToString()).FirstOrDefault() ?? "IP не найден";

    public void Start()
    {
        _listener.Start();
        _ = Task.Run(ListenLoop);
        _status("Пульт запущен");
    }

    private async Task ListenLoop()
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                _ = Task.Run(() => Handle(client));
            }
            catch { break; }
        }
    }

    private async Task Handle(TcpClient client)
    {
        using (client)
        {
            try
            {
                var stream = client.GetStream();
                var headerBuffer = new List<byte>();
                var one = new byte[1];
                while (headerBuffer.Count < 16384)
                {
                    int read = await stream.ReadAsync(one);
                    if (read == 0) return;
                    headerBuffer.Add(one[0]);
                    int n = headerBuffer.Count;
                    if (n >= 4 && headerBuffer[n-4] == 13 && headerBuffer[n-3] == 10 && headerBuffer[n-2] == 13 && headerBuffer[n-1] == 10) break;
                }
                string headersText = Encoding.ASCII.GetString(headerBuffer.ToArray());
                string[] lines = headersText.Split("\r\n");
                string[] request = lines[0].Split(' ');
                if (request.Length < 2) return;
                string method = request[0], path = request[1].Split('?')[0];
                int length = 0;
                foreach (string line in lines.Skip(1))
                    if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                        int.TryParse(line["Content-Length:".Length..].Trim(), out length);
                if (length < 0 || length > 65536) { await Respond(stream, 413, "Слишком большой запрос", "text/plain"); return; }
                byte[] body = new byte[length];
                int offset = 0;
                while (offset < length)
                {
                    int read = await stream.ReadAsync(body.AsMemory(offset, length-offset));
                    if (read == 0) return;
                    offset += read;
                }

                if (method == "OPTIONS") { await Respond(stream, 204, "", "text/plain"); return; }
                if (method == "GET" && path == "/") { await Respond(stream, 200, Html, "text/html; charset=utf-8"); return; }
                if (method == "POST" && path == "/pair")
                {
                    using var doc = JsonDocument.Parse(body);
                    string pin = doc.RootElement.GetProperty("pin").GetString() ?? "";
                    if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(pin), Encoding.UTF8.GetBytes(_pin)))
                    { await Respond(stream, 401, "{\"error\":\"Неверный код\"}", "application/json"); return; }
                    _token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
                    await Respond(stream, 200, JsonSerializer.Serialize(new { token = _token }), "application/json"); return;
                }
                string auth = lines.FirstOrDefault(x => x.StartsWith("Authorization:", StringComparison.OrdinalIgnoreCase)) ?? "";
                string supplied = auth.StartsWith("Authorization: Bearer ", StringComparison.OrdinalIgnoreCase) ? auth["Authorization: Bearer ".Length..].Trim() : "";
                if (string.IsNullOrEmpty(_token) || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(supplied), Encoding.UTF8.GetBytes(_token)))
                { await Respond(stream, 401, "{\"error\":\"Требуется подключение\"}", "application/json"); return; }

                if (method == "GET" && path == "/status")
                {
                    await Respond(stream, 200, JsonSerializer.Serialize(new { computer = Environment.MachineName, user = Environment.UserName, uptimeMinutes = (long)(Environment.TickCount64 / 60000) }), "application/json"); return;
                }
                if (method == "POST" && path == "/command")
                {
                    using var doc = JsonDocument.Parse(body);
                    string action = doc.RootElement.GetProperty("action").GetString() ?? "";
                    string result = Execute(action);
                    await Respond(stream, 200, JsonSerializer.Serialize(new { ok = true, message = result }), "application/json"); return;
                }
                await Respond(stream, 404, "{\"error\":\"Не найдено\"}", "application/json");
            }
            catch (Exception ex) { try { await Respond(client.GetStream(), 500, JsonSerializer.Serialize(new { error = ex.Message }), "application/json"); } catch { } }
        }
    }

    private static async Task Respond(NetworkStream stream, int status, string body, string type)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(body);
        string reason = status switch { 200 => "OK", 204 => "No Content", 401 => "Unauthorized", 404 => "Not Found", 413 => "Payload Too Large", _ => "Internal Server Error" };
        string header = $"HTTP/1.1 {status} {reason}\r\nContent-Type: {type}\r\nContent-Length: {bytes.Length}\r\nAccess-Control-Allow-Origin: *\r\nAccess-Control-Allow-Headers: Content-Type, Authorization\r\nAccess-Control-Allow-Methods: GET, POST, OPTIONS\r\nConnection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(header));
        if (bytes.Length > 0) await stream.WriteAsync(bytes);
        await stream.FlushAsync();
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
    private static void StartSystemCommand(string args) => Process.Start(new ProcessStartInfo("shutdown.exe", args) { CreateNoWindow = true, UseShellExecute = false });
    private static void LaunchApp(string name, string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) throw new FileNotFoundException($"{name} не найден. Установи программу на компьютере.");
        Process.Start(new ProcessStartInfo(path!) { UseShellExecute = true });
    }
    private static string? FindRoblox()
    {
        string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Roblox", "Versions");
        return Directory.Exists(root) ? Directory.GetDirectories(root).SelectMany(d => new[] { Path.Combine(d, "RobloxPlayerLauncher.exe"), Path.Combine(d, "RobloxPlayerBeta.exe") }).FirstOrDefault(File.Exists) : null;
    }
    private static string? FindTelegram()
    {
        string roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return new[] { Path.Combine(roaming, "Telegram Desktop", "Telegram.exe"), Path.Combine(local, "Programs", "Telegram Desktop", "Telegram.exe") }.FirstOrDefault(File.Exists);
    }
    private static string? FindDiscord()
    {
        string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Discord");
        return Directory.Exists(root) ? Directory.GetDirectories(root, "app-*").Select(d => Path.Combine(d, "Discord.exe")).FirstOrDefault(File.Exists) : null;
    }

    private const string Html = """
<!doctype html><html lang="ru"><meta name="viewport" content="width=device-width,initial-scale=1"><meta charset="utf-8"><title>NEXUS DESKTOP</title>
<style>body{margin:0;background:#0b0913;color:#f7f4ff;font:16px Segoe UI,Arial;padding:22px}.wrap{max-width:560px;margin:auto}.card{background:#19152a;border:1px solid #34294d;border-radius:18px;padding:18px;margin:14px 0}h1{font-size:25px}p{color:#aaa1bc}.grid{display:grid;grid-template-columns:1fr 1fr;gap:10px}button,input{border:0;border-radius:12px;padding:15px;font-size:15px}button{background:#392958;color:white}button.danger{background:#6b304b}input{width:calc(100% - 30px);background:#29213f;color:white;margin:8px 0}#msg{min-height:24px;color:#c7b5ff}</style>
<div class="wrap"><h1>NEXUS DESKTOP</h1><p>Удалённое управление компьютером</p><section class="card" id="pair"><b>Подключение</b><p>Введи код, который показан в приложении на компьютере.</p><input id="pin" inputmode="numeric" placeholder="Код подключения"><button onclick="pair()">Подключить</button></section>
<section class="card" id="controls" hidden><b id="pc">Компьютер подключён</b><p>Питание</p><div class="grid"><button class="danger" onclick="cmd('shutdown')">Выключить</button><button onclick="cmd('restart')">Перезагрузить</button><button onclick="cmd('sleep')">Спящий режим</button><button onclick="cmd('lock')">Заблокировать</button></div><p>Запуск программ</p><div class="grid"><button onclick="cmd('roblox')">Roblox</button><button onclick="cmd('telegram')">Telegram</button><button onclick="cmd('discord')">Discord</button><button onclick="cmd('cancelShutdown')">Отмена выключения</button></div></section><p id="msg"></p></div>
<script>let token=localStorage.getItem('nexusToken');async function pair(){try{let r=await fetch('/pair',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({pin:document.getElementById('pin').value})});let d=await r.json();if(!r.ok)throw Error(d.error);token=d.token;localStorage.setItem('nexusToken',token);show()}catch(e){msg.textContent=e.message}}async function cmd(action){try{let r=await fetch('/command',{method:'POST',headers:{'Content-Type':'application/json','Authorization':'Bearer '+token},body:JSON.stringify({action})});let d=await r.json();if(!r.ok)throw Error(d.error);msg.textContent=d.message}catch(e){msg.textContent=e.message}}async function show(){try{let r=await fetch('/status',{headers:{'Authorization':'Bearer '+token}});if(!r.ok)throw Error('Нужно подключиться заново');let d=await r.json();pairBox.hidden=true;controls.hidden=false;pc.textContent=d.computer+' · '+d.user}catch(e){localStorage.removeItem('nexusToken');token=null;msg.textContent=e.message}}const pairBox=document.getElementById('pair'),controls=document.getElementById('controls'),pc=document.getElementById('pc'),msg=document.getElementById('msg');if(token)show();</script></html>
""";
    [DllImport("user32.dll", SetLastError = true)] private static extern bool LockWorkStation();
    [DllImport("powrprof.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.U1)] private static extern bool SetSuspendState([MarshalAs(UnmanagedType.U1)] bool hibernate, [MarshalAs(UnmanagedType.U1)] bool forceCritical, [MarshalAs(UnmanagedType.U1)] bool disableWakeEvent);
    public void Dispose() { _stop.Cancel(); try { _listener.Stop(); } catch { } _listener.Dispose(); _stop.Dispose(); }
}
