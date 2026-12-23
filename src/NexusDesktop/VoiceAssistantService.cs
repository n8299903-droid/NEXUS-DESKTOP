using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using NAudio.Wave;
using Vosk;

namespace NexusDesktop;

public sealed class VoiceAssistantService : IDisposable
{
    private const string ModelUrl = "https://alphacephei.com/vosk/models/vosk-model-small-ru-0.22.zip";
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(10) };
    private readonly Model _model;
    private readonly VoskRecognizer _recognizer;
    private WaveInEvent? _microphone;
    private DateTime _armedUntilUtc = DateTime.MinValue;
    private bool _disposed;

    public event Action<string>? StatusChanged;
    public event Action<string>? TranscriptReceived;
    public event Action? WakeWordDetected;
    public event Action<string>? CommandReceived;

    public static string ModelDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NexusDesktop", "voice-model");

    public static bool IsModelInstalled =>
        File.Exists(Path.Combine(ModelDirectory, "am", "final.mdl")) &&
        Directory.Exists(Path.Combine(ModelDirectory, "conf"));

    public static async Task EnsureModelAsync(IProgress<int>? progress = null, CancellationToken cancellationToken = default)
    {
        if (IsModelInstalled) { progress?.Report(100); return; }

        string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NexusDesktop");
        Directory.CreateDirectory(root);
        string zipPath = Path.Combine(root, "vosk-model-ru.zip");
        string staging = Path.Combine(root, "voice-model-installing");
        if (Directory.Exists(staging)) Directory.Delete(staging, true);
        Directory.CreateDirectory(staging);

        try
        {
            using var response = await Http.GetAsync(ModelUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            response.EnsureSuccessStatusCode();
            long total = response.Content.Headers.ContentLength ?? -1;
            await using (var input = await response.Content.ReadAsStreamAsync(cancellationToken))
            await using (var output = new FileStream(zipPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true))
            {
                byte[] buffer = new byte[81920];
                long received = 0;
                int read;
                while ((read = await input.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                    received += read;
                    if (total > 0) progress?.Report((int)Math.Clamp(received * 85d / total, 0, 85));
                }
            }

            using (var archive = ZipFile.OpenRead(zipPath))
            {
                string extractionRoot = Path.GetFullPath(staging) + Path.DirectorySeparatorChar;
                foreach (var entry in archive.Entries)
                {
                    string destination = Path.GetFullPath(Path.Combine(staging, entry.FullName));
                    if (!destination.StartsWith(extractionRoot, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("Архив модели содержит недопустимый путь.");
                    if (string.IsNullOrEmpty(entry.Name)) { Directory.CreateDirectory(destination); continue; }
                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    entry.ExtractToFile(destination, true);
                }
            }

            string? modelRoot = Directory.GetDirectories(staging)
                .FirstOrDefault(d => File.Exists(Path.Combine(d, "am", "final.mdl")));
            if (modelRoot == null) throw new InvalidDataException("В архиве не найдена русская модель Vosk.");

            string destinationModel = ModelDirectory;
            if (Directory.Exists(destinationModel)) Directory.Delete(destinationModel, true);
            Directory.Move(modelRoot, destinationModel);
            progress?.Report(100);
        }
        finally
        {
            try { if (File.Exists(zipPath)) File.Delete(zipPath); } catch { }
            try { if (Directory.Exists(staging)) Directory.Delete(staging, true); } catch { }
        }
    }

    public VoiceAssistantService()
    {
        if (!IsModelInstalled) throw new DirectoryNotFoundException("Русская модель ещё не установлена.");
        Vosk.Vosk.SetLogLevel(-1);
        _model = new Model(ModelDirectory);
        _recognizer = new VoskRecognizer(_model, 16000.0f);
        _recognizer.SetMaxAlternatives(0);
        _recognizer.SetWords(false);
    }

    public void Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_microphone != null) return;

        var microphone = new WaveInEvent
        {
            DeviceNumber = 0,
            WaveFormat = new WaveFormat(16000, 16, 1),
            BufferMilliseconds = 80,
            NumberOfBuffers = 3
        };
        microphone.DataAvailable += Microphone_DataAvailable;
        microphone.RecordingStopped += (_, e) =>
        {
            if (e.Exception != null) StatusChanged?.Invoke("Микрофон остановлен: " + e.Exception.Message);
        };
        _microphone = microphone;
        try
        {
            microphone.StartRecording();
            StatusChanged?.Invoke("Слушаю. Скажи «Джарвис».");
        }
        catch
        {
            _microphone = null;
            microphone.Dispose();
            throw;
        }
    }

    public void Stop()
    {
        var microphone = _microphone;
        _microphone = null;
        if (microphone == null) return;
        try { microphone.StopRecording(); } catch { }
        microphone.Dispose();
        _armedUntilUtc = DateTime.MinValue;
        StatusChanged?.Invoke("Голосовой режим выключен.");
    }

    private void Microphone_DataAvailable(object? sender, WaveInEventArgs e)
    {
        try
        {
            if (!_recognizer.AcceptWaveform(e.Buffer, e.BytesRecorded)) return;
            using var document = JsonDocument.Parse(_recognizer.Result());
            string text = document.RootElement.TryGetProperty("text", out var value) ? value.GetString() ?? "" : "";
            text = text.Trim();
            if (text.Length == 0) return;
            TranscriptReceived?.Invoke(text);

            var match = Regex.Match(text, @"\b(джарвис|джарвес|жарвис)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            if (match.Success)
            {
                WakeWordDetected?.Invoke();
                _armedUntilUtc = DateTime.UtcNow.AddSeconds(9);
                string remainder = (text.Remove(match.Index, match.Length)).Trim(' ', ',', '.', '!', '?', ':', ';');
                if (remainder.Length > 0)
                {
                    _armedUntilUtc = DateTime.MinValue;
                    CommandReceived?.Invoke(remainder);
                }
                else StatusChanged?.Invoke("Слушаю команду…");
                return;
            }

            if (DateTime.UtcNow <= _armedUntilUtc)
            {
                _armedUntilUtc = DateTime.MinValue;
                CommandReceived?.Invoke(text);
            }
        }
        catch (Exception ex) { StatusChanged?.Invoke("Ошибка распознавания: " + ex.Message); }
    }

    public void Dispose()
    {
        if (_disposed) return;
        Stop();
        _recognizer.Dispose();
        _model.Dispose();
        _disposed = true;
    }
}
