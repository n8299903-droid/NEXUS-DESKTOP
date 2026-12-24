using System.IO;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Runtime.InteropServices;

namespace NexusDesktop;

public sealed class RemoteControlServer : IDisposable
{
    private TcpListener _listener;
    private readonly CancellationTokenSource _stop = new();
    private string _pin = RandomNumberGenerator.GetInt32(100000, 1000000).ToString();
    private readonly string _appsFile;
    private readonly string _tokenFile;
    private readonly Action<string> _status;
    private string? _token;
    private bool _pinUsed;
    private DateTime _pinExpiresUtc = DateTime.UtcNow.AddMinutes(10);
    private int _failedPins;
    private DateTime _lockoutUntil = DateTime.MinValue;
    public const int DefaultPort = 47821;
    public int Port { get; private set; } = DefaultPort;

    public RemoteControlServer(string appsFile, string tokenFile, Action<string> status)
    {
        _listener = new TcpListener(IPAddress.Any, DefaultPort);
        _appsFile = appsFile; _tokenFile = tokenFile; _status = status;
        try
        {
            if (File.Exists(_tokenFile))
            {
                byte[] protectedBytes = File.ReadAllBytes(_tokenFile);
                byte[] tokenBytes = ProtectedData.Unprotect(protectedBytes, null, DataProtectionScope.CurrentUser);
                _token = Encoding.UTF8.GetString(tokenBytes);
                CryptographicOperations.ZeroMemory(tokenBytes);
            }
        }
        catch (Exception ex) when (ex is IOException or CryptographicException or UnauthorizedAccessException)
        {
            _status("Сохранённая привязка телефона недоступна. Подключи телефон заново.");
            try { File.Delete(_tokenFile); } catch { }
        }
    }

    public void RevokePairing()
    {
        _token = null;
        try { if (File.Exists(_tokenFile)) File.Delete(_tokenFile); } catch { }
        _pin = RandomNumberGenerator.GetInt32(100000, 1000000).ToString();
        _pinUsed = false;
        _pinExpiresUtc = DateTime.UtcNow.AddMinutes(10);
        _failedPins = 0;
        _lockoutUntil = DateTime.MinValue;
        _status("Старая привязка удалена. Новый PIN действует 10 минут и может быть использован один раз.");
    }

    public string PairingCode => _pin;

    public string LocalAddress
    {
        get
        {
            try
            {
                var candidates = NetworkInterface.GetAllNetworkInterfaces()
                    .Where(n => n.OperationalStatus == OperationalStatus.Up)
                    .SelectMany(n =>
                    {
                        try
                        {
                            var properties = n.GetIPProperties();
                            bool gateway = properties.GatewayAddresses.Any(g =>
                                g.Address.AddressFamily == AddressFamily.InterNetwork &&
                                !g.Address.Equals(IPAddress.Any));
                            return properties.UnicastAddresses
                                .Where(a =>
                                {
                                    if (a.Address.AddressFamily != AddressFamily.InterNetwork ||
                                        IPAddress.IsLoopback(a.Address)) return false;
                                    var bytes = a.Address.GetAddressBytes();
                                    return !(bytes[0] == 169 && bytes[1] == 254);
                                })
                                .Select(a => new
                                {
                                    Address = a.Address,
                                    Gateway = gateway,
                                    InterfaceType = n.NetworkInterfaceType,
                                    IsPrivate = IsPrivateIpv4(a.Address)
                                });
                        }
                        catch { return Enumerable.Empty<dynamic>(); }
                    })
                    .OrderByDescending(x => x.Gateway)
                    .ThenByDescending(x => x.IsPrivate)
                    .ThenBy(x => x.InterfaceType == NetworkInterfaceType.Wireless80211 ? 0 :
                                 x.InterfaceType == NetworkInterfaceType.Ethernet ? 1 : 2)
                    .Select(x => (string)x.Address.ToString())
                    .FirstOrDefault();

                if (!string.IsNullOrWhiteSpace(candidates)) return candidates;

                return Dns.GetHostAddresses(Dns.GetHostName())
                    .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork &&
                                         !IPAddress.IsLoopback(a) &&
                                         !(a.GetAddressBytes()[0] == 169 && a.GetAddressBytes()[1] == 254))
                    ?.ToString() ?? "IP не найден";
            }
            catch { return "IP не найден"; }
        }
    }

    private static bool IsPrivateIpv4(IPAddress address)
    {
        byte[] b = address.GetAddressBytes();
        return b[0] == 10 ||
               (b[0] == 192 && b[1] == 168) ||
               (b[0] == 172 && b[1] >= 16 && b[1] <= 31);
    }

    public void Start()
    {
        SocketException? lastError = null;
        for (int candidatePort = DefaultPort; candidatePort < DefaultPort + 16; candidatePort++)
        {
            var candidate = new TcpListener(IPAddress.Any, candidatePort);
            try
            {
                candidate.Start();
                _listener = candidate;
                Port = candidatePort;
                _ = Task.Run(ListenLoop);
                _status($"Пульт запущен на порту {Port}");
                return;
            }
            catch (SocketException ex)
            {
                lastError = ex;
                candidate.Stop();
            }
        }

        throw new InvalidOperationException(
            "Не удалось открыть порт для NEXUS REMOTE (проверены порты 47821–47836). " +
            (lastError?.Message ?? "Порт занят или доступ запрещён."));
    }
    private async Task ListenLoop()
    {
        while (!_stop.IsCancellationRequested)
        {
            try { var client = await _listener.AcceptTcpClientAsync(_stop.Token); _ = Task.Run(() => Handle(client)); }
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
                var headerBuffer = new List<byte>(); var one = new byte[1];
                while (headerBuffer.Count < 16384)
                {
                    int read = await stream.ReadAsync(one); if (read == 0) return; headerBuffer.Add(one[0]);
                    int n = headerBuffer.Count;
                    if (n >= 4 && headerBuffer[n-4] == 13 && headerBuffer[n-3] == 10 && headerBuffer[n-2] == 13 && headerBuffer[n-1] == 10) break;
                }
                string[] lines = Encoding.ASCII.GetString(headerBuffer.ToArray()).Split("\r\n");
                string[] request = lines[0].Split(' '); if (request.Length < 2) return;
                string method = request[0], path = request[1].Split('?')[0];
                int length = 0;
                foreach (string line in lines.Skip(1))
                    if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)) int.TryParse(line["Content-Length:".Length..].Trim(), out length);
                if (length < 0 || length > 65536) { await Respond(stream, 413, "Слишком большой запрос", "text/plain"); return; }
                byte[] body = new byte[length]; int offset = 0;
                while (offset < length) { int read = await stream.ReadAsync(body.AsMemory(offset, length-offset)); if (read == 0) return; offset += read; }

                if (method == "OPTIONS") { await Respond(stream, 204, "", "text/plain"); return; }
                if (method == "GET" && path == "/") { await Respond(stream, 200, Html, "text/html; charset=utf-8"); return; }
                if (method == "POST" && path == "/pair")
                {
                    if (DateTime.UtcNow < _lockoutUntil) { await Respond(stream, 429, "{\"error\":\"Слишком много попыток. Подожди 60 секунд.\"}", "application/json"); return; }
                    if (_pinUsed || DateTime.UtcNow > _pinExpiresUtc) { await Respond(stream, 410, "{\"error\":\"Код уже использован или истёк. Перезапусти NEXUS DESKTOP для нового кода.\"}", "application/json"); return; }
                    using var doc = JsonDocument.Parse(body);
                    string pin = doc.RootElement.GetProperty("pin").GetString() ?? "";
                    bool valid = pin.Length == _pin.Length && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(pin), Encoding.UTF8.GetBytes(_pin));
                    if (!valid)
                    {
                        _failedPins++;
                        if (_failedPins >= 5) { _lockoutUntil = DateTime.UtcNow.AddSeconds(60); _failedPins = 0; }
                        await Respond(stream, 401, "{\"error\":\"Неверный код\"}", "application/json"); return;
                    }
                    _failedPins = 0; _pinUsed = true;
                    if (string.IsNullOrEmpty(_token))
                    {
                        _token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
                        byte[] tokenBytes = Encoding.UTF8.GetBytes(_token);
                        byte[] protectedBytes = ProtectedData.Protect(tokenBytes, null, DataProtectionScope.CurrentUser);
                        Directory.CreateDirectory(Path.GetDirectoryName(_tokenFile) ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
                        File.WriteAllBytes(_tokenFile, protectedBytes);
                        CryptographicOperations.ZeroMemory(tokenBytes);
                    }
                    await Respond(stream, 200, JsonSerializer.Serialize(new { token = _token, persistent = true }), "application/json"); return;
                }

                string auth = lines.FirstOrDefault(x => x.StartsWith("Authorization:", StringComparison.OrdinalIgnoreCase)) ?? "";
                string supplied = auth.StartsWith("Authorization: Bearer ", StringComparison.OrdinalIgnoreCase) ? auth["Authorization: Bearer ".Length..].Trim() : "";
                if (string.IsNullOrEmpty(_token) || supplied.Length != _token.Length || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(supplied), Encoding.UTF8.GetBytes(_token)))
                { await Respond(stream, 401, "{\"error\":\"Требуется подключение\"}", "application/json"); return; }

                if (method == "GET" && path == "/status")
                { await Respond(stream, 200, JsonSerializer.Serialize(new { computer = Environment.MachineName, user = Environment.UserName }), "application/json"); return; }
                if (method == "GET" && path == "/volume")
                {
                    var volume = AudioEndpoint.Get();
                    await Respond(stream, 200, JsonSerializer.Serialize(volume), "application/json"); return;
                }
                if (method == "POST" && path == "/volume")
                {
                    using var doc = JsonDocument.Parse(body);
                    if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("volume", out var volumeElement) || !volumeElement.TryGetInt32(out int percent))
                    { await Respond(stream, 400, JsonSerializer.Serialize(new { error = "Укажи громкость от 0 до 100." }), "application/json"); return; }
                    percent = Math.Clamp(percent, 0, 100);
                    bool muted = doc.RootElement.TryGetProperty("muted", out var muteElement) && muteElement.ValueKind == JsonValueKind.True;
                    AudioEndpoint.Set(percent / 100f, muted);
                    var current = AudioEndpoint.Get();
                    _status($"Громкость компьютера изменена с телефона: {current.volume}%.");
                    await Respond(stream, 200, JsonSerializer.Serialize(current), "application/json"); return;
                }
                if (method == "GET" && path == "/apps")
                {
                    var apps = ReadApps().Select(a => new { id = a.Id, name = a.Name, available = File.Exists(a.Path), kind = a.Path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) ? "Ярлык Windows" : "EXE" });
                    await Respond(stream, 200, JsonSerializer.Serialize(apps), "application/json"); return;
                }
                if (method == "POST" && path == "/launch")
                {
                    using var doc = JsonDocument.Parse(body);
                    if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("id", out var idElement) || idElement.ValueKind != JsonValueKind.String)
                    { await Respond(stream, 400, JsonSerializer.Serialize(new { error = "Не выбрано приложение. Обнови страницу и выбери программу из списка." }), "application/json"); return; }
                    string id = idElement.GetString() ?? "";
                    var app = ReadApps().FirstOrDefault(a => string.Equals(a.Id, id, StringComparison.Ordinal));
                    if (app == null)
                    { await Respond(stream, 404, JsonSerializer.Serialize(new { error = "Эта программа больше не добавлена в NEXUS. Обнови список на телефоне." }), "application/json"); return; }
                    if (string.IsNullOrWhiteSpace(app.Name) || string.IsNullOrWhiteSpace(app.Path))
                    { await Respond(stream, 409, JsonSerializer.Serialize(new { error = "У записи приложения не хватает названия или пути. Удали её и добавь заново на ПК." }), "application/json"); return; }
                    if (!File.Exists(app.Path))
                    { await Respond(stream, 404, JsonSerializer.Serialize(new { error = $"Файл или ярлык «{app.Name}» не найден. На ПК заново найди приложение и обнови список." }), "application/json"); return; }

                    _status($"Телефон запросил запуск: {app.Name}");
                    try
                    {
                        var start = new ProcessStartInfo(app.Path)
                        {
                            UseShellExecute = true,
                            WorkingDirectory = Path.GetDirectoryName(app.Path) ?? Environment.CurrentDirectory
                        };
                        var started = Process.Start(start);
                        if (started == null) throw new InvalidOperationException("Windows не подтвердила запуск. Проверь ярлык и права доступа.");
                        _status($"Команда запуска отправлена: {app.Name}");
                        await Respond(stream, 200, JsonSerializer.Serialize(new { ok = true, name = app.Name, computer = Environment.MachineName, message = $"Команда запуска «{app.Name}» отправлена компьютеру {Environment.MachineName}." }), "application/json"); return;
                    }
                    catch (System.ComponentModel.Win32Exception)
                    {
                        _status($"Windows не смогла запустить: {app.Name}");
                        await Respond(stream, 500, JsonSerializer.Serialize(new { error = $"Windows не смогла открыть «{app.Name}». На ПК проверь путь к приложению или заново добавь его ярлык." }), "application/json"); return;
                    }
                }
                if (method == "POST" && path == "/power")
                {
                    using var doc = JsonDocument.Parse(body);
                    if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("action", out var actionElement) || actionElement.ValueKind != JsonValueKind.String)
                    { await Respond(stream, 400, JsonSerializer.Serialize(new { error = "Не выбрано действие питания." }), "application/json"); return; }
                    string action = actionElement.GetString() ?? "";
                    if (action == "sleep")
                    {
                        _status("Телефон запросил переход компьютера в спящий режим.");
                        bool ok = SetSuspendState(false, false, false);
                        if (!ok) { await Respond(stream, 500, JsonSerializer.Serialize(new { error = "Windows не смогла перейти в спящий режим. Проверь настройки питания." }), "application/json"); return; }
                        await Respond(stream, 200, JsonSerializer.Serialize(new { ok = true, message = "Команда перехода в спящий режим отправлена компьютеру." }), "application/json"); return;
                    }
                    if (action is "shutdown" or "restart")
                    {
                        string args = action == "shutdown" ? "/s /t 0" : "/r /t 0";
                        _status(action == "shutdown" ? "Телефон запросил выключение компьютера." : "Телефон запросил перезагрузку компьютера.");
                        var started = Process.Start(new ProcessStartInfo("shutdown.exe", args) { UseShellExecute = false, CreateNoWindow = true });
                        if (started == null) throw new InvalidOperationException("Windows не приняла команду питания.");
                        await Respond(stream, 200, JsonSerializer.Serialize(new { ok = true, message = action == "shutdown" ? "Команда выключения отправлена компьютеру." : "Команда перезагрузки отправлена компьютеру." }), "application/json"); return;
                    }
                    await Respond(stream, 400, JsonSerializer.Serialize(new { error = "Неизвестная команда питания." }), "application/json"); return;
                }
                await Respond(stream, 404, "{\"error\":\"Не найдено\"}", "application/json");
            }
            catch (KeyNotFoundException)
            {
                _status("Запрос с телефона отклонён: в данных отсутствует обязательное поле.");
                try { await Respond(client.GetStream(), 400, JsonSerializer.Serialize(new { error = "В запросе не хватает данных. Обнови страницу NEXUS REMOTE и попробуй снова." }), "application/json"); } catch { }
            }
            catch (JsonException)
            {
                _status("Получен некорректный запрос от телефона.");
                try { await Respond(client.GetStream(), 400, JsonSerializer.Serialize(new { error = "Не удалось прочитать запрос. Обнови страницу и подключись заново." }), "application/json"); } catch { }
            }
            catch (Exception ex)
            {
                _status($"Сбой удалённого запуска ({ex.GetType().Name}). Подробности записаны в диагностике.");
                try { await Respond(client.GetStream(), 500, JsonSerializer.Serialize(new { error = "NEXUS не смог запустить выбранное приложение. На ПК проверь его ярлык и повтори добавление." }), "application/json"); } catch { }
            }
        }
    }

    private List<RemoteApp> ReadApps()
    {
        try
        {
            if (!File.Exists(_appsFile)) return new();
            var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
            return JsonSerializer.Deserialize<List<RemoteApp>>(File.ReadAllText(_appsFile), options)?
                .Where(a => a != null && !string.IsNullOrWhiteSpace(a.Id) && !string.IsNullOrWhiteSpace(a.Name) && !string.IsNullOrWhiteSpace(a.Path))
                .GroupBy(a => a.Id, StringComparer.Ordinal).Select(g => g.First()).ToList() ?? new();
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            _status("Не удалось прочитать список приложений NEXUS. Открой панель на ПК и пересохрани список.");
            return new();
        }
    }
    private static async Task Respond(NetworkStream stream, int status, string body, string type)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(body);
        string reason = status switch { 200 => "OK", 204 => "No Content", 401 => "Unauthorized", 404 => "Not Found", 413 => "Payload Too Large", 429 => "Too Many Requests", _ => "Internal Server Error" };
        string header = $"HTTP/1.1 {status} {reason}\r\nContent-Type: {type}\r\nContent-Length: {bytes.Length}\r\nAccess-Control-Allow-Origin: *\r\nAccess-Control-Allow-Headers: Content-Type, Authorization\r\nAccess-Control-Allow-Methods: GET, POST, OPTIONS\r\nConnection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(header)); if (bytes.Length > 0) await stream.WriteAsync(bytes); await stream.FlushAsync();
    }
    private const string Html = """
<!doctype html><html lang="ru"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1"><meta name="theme-color" content="#100b1d"><title>NEXUS REMOTE</title>
<style>
*{box-sizing:border-box}body{margin:0;background:radial-gradient(ellipse at 15% 0%,#302052 0,#100b1d 48%,#090811 100%);color:#f7f3ff;font:15px Segoe UI,Arial;min-height:100vh;padding:24px}.wrap{max-width:620px;margin:auto}.brand{display:flex;align-items:center;gap:12px;margin:12px 0 28px}.logo{width:44px;height:44px;border-radius:14px;background:linear-gradient(135deg,#a17bff,#5532a0);display:grid;place-items:center;font-size:26px;font-weight:800;box-shadow:0 8px 28px #6b45bd55}.brand small{display:block;color:#a99bbb;letter-spacing:3px;font-size:10px}.brand b{font-size:19px;letter-spacing:1px}.hero{padding:24px;border:1px solid #ffffff16;border-radius:24px;background:linear-gradient(130deg,#241a3aee,#171326ee);box-shadow:0 20px 60px #0005}.eyebrow{color:#b69bff;font-size:10px;letter-spacing:2px;font-weight:700}.hero h1{font-size:25px;margin:9px 0}.muted{color:#a89eb8;line-height:1.55}.panel{margin-top:16px;padding:20px;border-radius:20px;background:#191528;border:1px solid #ffffff12}.inputrow{display:flex;gap:9px;margin-top:14px}input,button{font:inherit;border:0;border-radius:13px;padding:14px}input{min-width:0;flex:1;background:#0f0c19;color:white;border:1px solid #403455;letter-spacing:5px}button{background:linear-gradient(135deg,#8d68e8,#6845bd);color:white;font-weight:650;cursor:pointer}button:active{transform:scale(.98)}.grid{display:grid;grid-template-columns:repeat(2,minmax(0,1fr));gap:12px;margin-top:15px}.app{background:linear-gradient(145deg,#28203b,#1a1628);border:1px solid #ffffff12;border-radius:17px;padding:16px;min-width:0}.apphead{display:flex;align-items:center;gap:10px;margin-bottom:12px}.appicon{width:36px;height:36px;flex:0 0 36px;border-radius:11px;background:linear-gradient(135deg,#9876ef,#4f347f);display:grid;place-items:center;font-weight:800;font-size:17px}.app b{display:block;font-size:15px;overflow-wrap:anywhere}.app small{display:block;color:#a89eb8;font-size:11px;margin-top:3px}.app button{width:100%;padding:11px}.app button:disabled{opacity:.42;cursor:not-allowed}.toolbar{display:flex;justify-content:space-between;align-items:center;gap:10px;margin-top:15px}.toolbar button{padding:9px 12px;font-size:12px}.hidden{display:none}#msg{color:#c6b3ff;min-height:24px;margin-top:12px;font-size:13px}@media(max-width:420px){body{padding:16px}.grid{gap:9px}.app{padding:12px}}
</style></head><body><main class="wrap"><div class="brand"><div class="logo">N</div><div><b>NEXUS REMOTE</b><small>DESKTOP CONTROL</small></div></div>
<section class="hero"><div class="eyebrow">ЛИЧНАЯ ПАНЕЛЬ</div><h1>Управление компьютером</h1><div class="muted">Запускай выбранные программы на своём ПК прямо с телефона.</div></section>
<section class="panel" id="pair"><b>Подключение к компьютеру</b><div class="muted">Введи одноразовый код из NEXUS DESKTOP.</div><div class="inputrow"><input id="pin" inputmode="numeric" maxlength="6" placeholder="••••••"><button onclick="pairNow()">Подключить</button></div></section>
<section class="panel hidden" id="controls"><b id="pc">Компьютер подключён</b><div class="muted">Это список программ, разрешённых на этом ПК. Нажми «Запустить» — приложение откроется на компьютере, не на телефоне.</div><div class="toolbar"><span class="muted" id="appcount">Загружаю список…</span><button onclick="refreshApps()">↻ Обновить список</button></div><div class="panel" style="margin-top:14px"><b>Звук компьютера</b><div class="muted" style="margin:5px 0 10px">Системная громкость Windows</div><div style="display:flex;align-items:center;gap:10px"><button onclick="changeVolume(-5)">−</button><input id="volume" type="range" min="0" max="100" value="35" oninput="document.getElementById('volumeValue').textContent=this.value+'%'" onchange="setVolume()" style="flex:1;padding:0;letter-spacing:0;accent-color:#9876ef"><button onclick="changeVolume(5)">+</button><b id="volumeValue">—</b></div><div class="toolbar"><span class="muted" id="muteState">Загрузка громкости…</span><button id="muteButton" onclick="toggleMute()">Загрузка…</button></div></div><div class="panel" style="margin-top:14px"><b>Питание компьютера</b><div class="muted" style="margin:5px 0 12px">Команды выполняются на подключённом ПК. Перед выключением и перезагрузкой потребуется подтверждение.</div><div class="grid"><button onclick="power('sleep')">☾ Сон</button><button onclick="power('restart')">↻ Перезагрузка</button><button style="grid-column:1/-1;background:linear-gradient(135deg,#a94c63,#733044)" onclick="power('shutdown')">⏻ Выключить компьютер</button></div></div><div class="grid" id="apps"></div></section><div id="msg"></div></main>
<script>
let token=localStorage.getItem('nexusRemoteToken');const $=id=>document.getElementById(id);
async function pairNow(){try{let r=await fetch('/pair',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({pin:$('pin').value})});let d=await r.json();if(!r.ok)throw Error(d.error);token=d.token;localStorage.setItem('nexusRemoteToken',token);await show()}catch(e){$('msg').textContent=e.message}}
async function api(path,body){let r=await fetch(path,{method:body?'POST':'GET',headers:{'Authorization':'Bearer '+token,'Content-Type':'application/json'},body:body?JSON.stringify(body):undefined});let d=await r.json();if(!r.ok)throw Error(d.error||'Ошибка запроса');return d}
async function launch(id){try{$('msg').textContent='Отправляю команду на ПК…';let d=await api('/launch',{id});$('msg').textContent=d.message||'Команда отправлена на компьютер.'}catch(e){$('msg').textContent=e.message}}
async function power(action){const labels={sleep:'перевести компьютер в спящий режим',restart:'перезагрузить компьютер',shutdown:'выключить компьютер'};if(action!=='sleep'&&!confirm('Точно '+labels[action]+'? Несохранённые данные могут быть потеряны.'))return;if(action==='sleep'&&!confirm('Перевести подключённый компьютер в спящий режим?'))return;try{$('msg').textContent='Отправляю команду питания на ПК…';let d=await api('/power',{action});$('msg').textContent=d.message||'Команда питания отправлена.'}catch(e){$('msg').textContent=e.message}}
async function refreshVolume(){try{let v=await api('/volume');$('volume').value=v.volume;$('volumeValue').textContent=v.volume+'%';$('muteState').textContent=v.muted?'Звук выключен':'Звук включён';$('muteButton').textContent=v.muted?'Включить звук':'Выключить звук';$('muteButton').dataset.muted=v.muted?'1':'0'}catch(e){$('muteState').textContent='Не удалось получить громкость';$('msg').textContent=e.message}}
async function setVolume(){try{let d=await api('/volume',{volume:Number($('volume').value),muted:false});$('volumeValue').textContent=d.volume+'%';$('muteState').textContent=d.muted?'Звук выключен':'Звук включён';$('muteButton').textContent=d.muted?'Включить звук':'Выключить звук';$('muteButton').dataset.muted=d.muted?'1':'0'}catch(e){$('msg').textContent=e.message}}
async function changeVolume(delta){$('volume').value=Math.max(0,Math.min(100,Number($('volume').value)+delta));$('volumeValue').textContent=$('volume').value+'%';await setVolume()}
async function toggleMute(){try{let muted=$('muteButton').dataset.muted!=='1';let d=await api('/volume',{volume:Number($('volume').value),muted:muted});$('muteState').textContent=d.muted?'Звук выключен':'Звук включён';$('muteButton').textContent=d.muted?'Включить звук':'Выключить звук';$('muteButton').dataset.muted=d.muted?'1':'0'}catch(e){$('msg').textContent=e.message}}
async function refreshApps(){try{let apps=await api('/apps');$('apps').replaceChildren();$('appcount').textContent='Доступно программ: '+apps.length;for(const a of apps){let el=document.createElement('div');el.className='app';let head=document.createElement('div');head.className='apphead';let ico=document.createElement('div');ico.className='appicon';ico.textContent=(a.name||'?').trim().charAt(0).toUpperCase();let title=document.createElement('div');let name=document.createElement('b');name.textContent=a.name||'Приложение без названия';let meta=document.createElement('small');meta.textContent=a.kind||'Приложение';title.append(name,meta);head.append(ico,title);let btn=document.createElement('button');btn.textContent=a.available?'▶ Запустить':'Файл не найден на ПК';btn.disabled=!a.available;btn.onclick=()=>launch(a.id);el.append(head,btn);$('apps').append(el)}if(!apps.length){let empty=document.createElement('div');empty.className='muted';empty.textContent='Список пока пуст. На компьютере открой NEXUS → Панель администратора → «Найти приложения автоматически», затем обнови список здесь.';$('apps').append(empty)}}catch(e){$('msg').textContent=e.message}}
async function show(){try{let d=await api('/status');$('pc').textContent=d.computer+' · '+d.user;$('pair').classList.add('hidden');$('controls').classList.remove('hidden');await refreshApps();await refreshVolume()}catch(e){localStorage.removeItem('nexusRemoteToken');token=null;$('msg').textContent=e.message}}
if(token)show();
</script></body></html>
""";
    private static class AudioEndpoint
    {
        private static readonly Guid DeviceEnumeratorId = new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E");
        private static readonly Guid AudioEndpointVolumeId = new Guid("5CDF2C82-841E-4546-9722-0CF74078229A");
        private const int ClsctxAll = 23;

        public sealed record VolumeState(int volume, bool muted);

        public static VolumeState Get()
        {
            IAudioEndpointVolume endpoint = GetEndpoint();
            try
            {
                endpoint.GetMasterVolumeLevelScalar(out float scalar);
                endpoint.GetMute(out int muted);
                return new VolumeState((int)Math.Round(Math.Clamp(scalar, 0f, 1f) * 100), muted != 0);
            }
            finally { Marshal.ReleaseComObject(endpoint); }
        }

        public static void Set(float scalar, bool muted)
        {
            IAudioEndpointVolume endpoint = GetEndpoint();
            try
            {
                Guid context = Guid.Empty;
                endpoint.SetMasterVolumeLevelScalar(Math.Clamp(scalar, 0f, 1f), ref context);
                endpoint.SetMute(muted ? 1 : 0, ref context);
            }
            finally { Marshal.ReleaseComObject(endpoint); }
        }

        private static IAudioEndpointVolume GetEndpoint()
        {
            var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumerator();
            IMMDevice? device = null;
            try
            {
                enumerator.GetDefaultAudioEndpoint(0, 1, out device);
                Guid iid = AudioEndpointVolumeId;
                device.Activate(ref iid, ClsctxAll, IntPtr.Zero, out object endpoint);
                return (IAudioEndpointVolume)endpoint;
            }
            finally
            {
                if (device != null) Marshal.ReleaseComObject(device);
                Marshal.ReleaseComObject(enumerator);
            }
        }

        [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
        private class MMDeviceEnumerator { }

        [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDeviceEnumerator
        {
            void EnumAudioEndpoints(int dataFlow, int stateMask, out IntPtr devices);
            void GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice device);
            void GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
            void RegisterEndpointNotificationCallback(IntPtr client);
            void UnregisterEndpointNotificationCallback(IntPtr client);
        }

        [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDevice
        {
            void Activate(ref Guid iid, int clsctx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object interfacePointer);
            void OpenPropertyStore(int access, out IntPtr properties);
            void GetId(out IntPtr id);
            void GetState(out int state);
        }

        [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioEndpointVolume
        {
            void RegisterControlChangeNotify(IntPtr notify);
            void UnregisterControlChangeNotify(IntPtr notify);
            void GetChannelCount(out uint channelCount);
            void SetMasterVolumeLevel(float level, ref Guid eventContext);
            void SetMasterVolumeLevelScalar(float level, ref Guid eventContext);
            void GetMasterVolumeLevel(out float level);
            void GetMasterVolumeLevelScalar(out float level);
            void SetChannelVolumeLevel(uint channel, float level, ref Guid eventContext);
            void SetChannelVolumeLevelScalar(uint channel, float level, ref Guid eventContext);
            void GetChannelVolumeLevel(uint channel, out float level);
            void GetChannelVolumeLevelScalar(uint channel, out float level);
            void SetMute(int isMuted, ref Guid eventContext);
            void GetMute(out int isMuted);
            void GetVolumeStepInfo(out uint step, out uint stepCount);
            void VolumeStepUp(ref Guid eventContext);
            void VolumeStepDown(ref Guid eventContext);
            void QueryHardwareSupport(out uint hardwareSupportMask);
            void GetVolumeRange(out float min, out float max, out float increment);
        }
    }

    [DllImport("powrprof.dll", SetLastError = true, EntryPoint = "SetSuspendState")]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool SetSuspendState(
        [MarshalAs(UnmanagedType.U1)] bool hibernate,
        [MarshalAs(UnmanagedType.U1)] bool forceCritical,
        [MarshalAs(UnmanagedType.U1)] bool disableWakeEvent);

    public void Dispose() { _stop.Cancel(); try { _listener.Stop(); } catch { } _listener.Dispose(); _stop.Dispose(); }
}
