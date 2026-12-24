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
    private const string RussianModelUrl = "https://alphacephei.com/vosk/models/vosk-model-small-ru-0.22.zip";
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(20) };
    private static readonly string[] CommandGrammar =
    {
        "[unk]",
        "джарвис", "джарвес", "жарвис", "джарвиз", "жарвиз", "jarvis",
        "джарвис открой", "джарвис открой max", "джарвис открой макс",
        "джарвис открой роблокс", "джарвис открой приложение роблокс",
        "джарвис открой спайди", "джарвис открой спай", "джарвис открой spy", "джарвис открой spide",
        "джарвис открой нексус десктоп", "джарвис открой nexus desktop", "джарвис открой нексус",
        "джарвис запусти max", "джарвис запусти макс",
        "джарвис запусти роблокс", "джарвис запусти спайди",
        "открой max", "открой макс", "открой приложение max", "открой приложение макс",
        "открой роблокс", "открой roblox", "открой приложение роблокс", "открой приложение roblox",
        "открой спайди", "открой спай", "открой spy", "открой spide",
        "открой нексус десктоп", "открой nexus desktop", "открой нексус",
        "запусти max", "запусти макс", "запусти роблокс", "запусти спайди",
        "включи max", "включи роблокс", "открой steam", "открой стим",
        "открой discord", "открой дискорд", "открой telegram", "открой телеграм",
        "диспетчер задач", "открой диспетчер задач", "проводник", "открой проводник",
        "отмена", "повтори", "стоп"
    };
    private readonly Model _model;
    private readonly VoskRecognizer _recognizer;
    private WaveInEvent? _microphone;
    private DateTime _armedUntilUtc = DateTime.MinValue;
    private DateTime _lastWakeAtUtc = DateTime.MinValue;
    private DateTime _lastCommandAtUtc = DateTime.MinValue;
    private bool _disposed;

    public event Action<string>? StatusChanged;
    public event Action<string>? TranscriptReceived;
    public event Action? WakeWordDetected;
    public event Action<string>? CommandReceived;

    public static string ModelDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NexusDesktop", "voice-model");

    public static bool IsModelInstalled => IsValidModel(ModelDirectory);

    private static bool IsValidModel(string path) =>
        File.Exists(Path.Combine(path, "am", "final.mdl")) && Directory.Exists(Path.Combine(path, "conf"));

    public static async Task EnsureModelAsync(IProgress<int>? progress = null, CancellationToken cancellationToken = default)
    {
        string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NexusDesktop");
        Directory.CreateDirectory(root);
        await InstallModelAsync(RussianModelUrl, ModelDirectory, "vosk-model-ru.zip", progress, cancellationToken);
        progress?.Report(100);
    }

    private static async Task InstallModelAsync(string modelUrl, string destinationModel, string zipName,
        IProgress<int>? progress, CancellationToken cancellationToken)
    {
        if (IsValidModel(destinationModel))
        {
            progress?.Report(100);
            return;
        }

        string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NexusDesktop");
        string zipPath = Path.Combine(root, zipName);
        string staging = Path.Combine(root, Path.GetFileNameWithoutExtension(zipName) + "-installing");
        if (Directory.Exists(staging)) Directory.Delete(staging, true);
        Directory.CreateDirectory(staging);

        try
        {
            using var response = await Http.GetAsync(modelUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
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
                    if (total > 0)
                        progress?.Report((int)Math.Clamp(received * 85d / total, 0, 84));
                }
            }

            using (var archive = ZipFile.OpenRead(zipPath))
            {
                string extractionRoot = Path.GetFullPath(staging) + Path.DirectorySeparatorChar;
                int totalEntries = Math.Max(1, archive.Entries.Count);
                int processedEntries = 0;
                foreach (var entry in archive.Entries)
                {
                    string destination = Path.GetFullPath(Path.Combine(staging, entry.FullName));
                    if (!destination.StartsWith(extractionRoot, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("Архив модели содержит недопустимый путь.");
                    if (string.IsNullOrEmpty(entry.Name)) Directory.CreateDirectory(destination);
                    else
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                        entry.ExtractToFile(destination, true);
                    }
                    processedEntries++;
                    progress?.Report(85 + (int)(14d * processedEntries / totalEntries));
                }
            }

            string? modelRoot = Directory.GetDirectories(staging).FirstOrDefault(IsValidModel);
            if (modelRoot == null) throw new InvalidDataException("В архиве не найдена русская модель Vosk.");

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
        string grammar = JsonSerializer.Serialize(CommandGrammar);
        _recognizer = new VoskRecognizer(_model, 16000.0f, grammar);
        _recognizer.SetMaxAlternatives(5);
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
            StatusChanged?.Invoke("Слушаю русскую речь. Скажи «Джарвис».");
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
            if (_recognizer.AcceptWaveform(e.Buffer, e.BytesRecorded))
                ProcessRecognizedTexts(_recognizer.Result());
        }
        catch (Exception ex) { StatusChanged?.Invoke("Ошибка распознавания: " + ex.Message); }
    }

    private static List<string> ReadTexts(string result)
    {
        using var document = JsonDocument.Parse(result);
        var texts = new List<string>();

        if (document.RootElement.TryGetProperty("text", out var mainText))
        {
            string value = (mainText.GetString() ?? "").Trim();
            if (value.Length > 0) texts.Add(value);
        }

        if (document.RootElement.TryGetProperty("alternatives", out var alternatives) &&
            alternatives.ValueKind == JsonValueKind.Array)
        {
            foreach (var alternative in alternatives.EnumerateArray())
            {
                if (!alternative.TryGetProperty("text", out var textElement)) continue;
                string value = (textElement.GetString() ?? "").Trim();
                if (value.Length > 0 && !texts.Contains(value, StringComparer.OrdinalIgnoreCase))
                    texts.Add(value);
            }
        }

        return texts;
    }

    private void ProcessRecognizedTexts(string result)
    {
        List<string> candidates;
        try { candidates = ReadTexts(result); }
        catch (JsonException) { return; }
        if (candidates.Count == 0) return;

        string selected = candidates
            .OrderByDescending(ScoreRecognitionCandidate)
            .First();

        ProcessRecognizedText(selected);
    }

    private static int ScoreRecognitionCandidate(string text)
    {
        string normalized = text.ToLowerInvariant();
        bool wake = Regex.IsMatch(normalized,
            @"(?<![\\p{L}])(jarvis|джарвис|джарвес|жарвис|джарвиз|жарвиз)(?![\\p{L}])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        bool action = Regex.IsMatch(normalized,
            @"\\b(открой|открыть|запусти|запустить|включи|open|launch|start)\\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return (wake ? 100 : 0) + (action ? 30 : 0) + (normalized.Contains("роблокс") || normalized.Contains("max") ||
            normalized.Contains("макс") || normalized.Contains("spide") || normalized.Contains("spy") ||
            normalized.Contains("нexus") ? 10 : 0);
    }

    private void ProcessRecognizedText(string text)
    {
        if (text.Length == 0) return;
        TranscriptReceived?.Invoke(text);
        var match = Regex.Match(text, @"(?<![\p{L}])(jarvis|джарвис|джарвес|жарвис|джарвиз|жарвиз)(?![\p{L}])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (match.Success)
        {
            bool duplicateWake = DateTime.UtcNow - _lastWakeAtUtc < TimeSpan.FromSeconds(1.2);
            if (!duplicateWake)
            {
                _lastWakeAtUtc = DateTime.UtcNow;
                WakeWordDetected?.Invoke();
                _armedUntilUtc = DateTime.UtcNow.AddSeconds(9);
            }
            string remainder = text.Remove(match.Index, match.Length).Trim(' ', ',', '.', '!', '?', ':', ';');
            if (remainder.Length > 0)
            {
                _armedUntilUtc = DateTime.MinValue;
                EmitCommand(remainder);
            }
            else if (!duplicateWake) StatusChanged?.Invoke("Слушаю команду…");
            return;
        }

        if (DateTime.UtcNow <= _armedUntilUtc)
        {
            _armedUntilUtc = DateTime.MinValue;
            EmitCommand(text);
        }
    }

    private void EmitCommand(string command)
    {
        if (DateTime.UtcNow - _lastCommandAtUtc < TimeSpan.FromSeconds(1.5)) return;
        _lastCommandAtUtc = DateTime.UtcNow;
        CommandReceived?.Invoke(command);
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
