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
    private const string EnglishModelUrl = "https://alphacephei.com/vosk/models/vosk-model-small-en-us-0.15.zip";
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(20) };
    private readonly Model _model;
    private readonly Model _englishModel;
    private readonly VoskRecognizer _recognizer;
    private readonly VoskRecognizer _englishRecognizer;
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
    public static string EnglishModelDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NexusDesktop", "voice-model-en");

    public static bool IsModelInstalled =>
        IsValidModel(ModelDirectory) && IsValidModel(EnglishModelDirectory);

    private static bool IsValidModel(string path) =>
        File.Exists(Path.Combine(path, "am", "final.mdl")) && Directory.Exists(Path.Combine(path, "conf"));

    public static async Task EnsureModelAsync(IProgress<int>? progress = null, CancellationToken cancellationToken = default)
    {
        string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NexusDesktop");
        Directory.CreateDirectory(root);
        await InstallModelAsync(RussianModelUrl, ModelDirectory, "vosk-model-ru.zip", progress, 0, 50, cancellationToken);
        await InstallModelAsync(EnglishModelUrl, EnglishModelDirectory, "vosk-model-en.zip", progress, 50, 50, cancellationToken);
        progress?.Report(100);
    }

    private static async Task InstallModelAsync(string modelUrl, string destinationModel, string zipName,
        IProgress<int>? progress, int progressOffset, int progressSpan, CancellationToken cancellationToken)
    {
        if (IsValidModel(destinationModel))
        {
            progress?.Report(progressOffset + progressSpan);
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
                        progress?.Report(progressOffset + (int)Math.Clamp(received * progressSpan * 0.85d / total, 0, progressSpan - 1));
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
                    progress?.Report(progressOffset + (int)(progressSpan * (0.85d + 0.14d * processedEntries / totalEntries)));
                }
            }

            string? modelRoot = Directory.GetDirectories(staging)
                .FirstOrDefault(d => IsValidModel(d));
            if (modelRoot == null) throw new InvalidDataException("В архиве не найдена модель Vosk.");

            if (Directory.Exists(destinationModel)) Directory.Delete(destinationModel, true);
            Directory.Move(modelRoot, destinationModel);
            progress?.Report(progressOffset + progressSpan);
        }
        finally
        {
            try { if (File.Exists(zipPath)) File.Delete(zipPath); } catch { }
            try { if (Directory.Exists(staging)) Directory.Delete(staging, true); } catch { }
        }
    }

    public VoiceAssistantService()
    {
        if (!IsModelInstalled) throw new DirectoryNotFoundException("Русская и английская модели ещё не установлены.");
        Vosk.Vosk.SetLogLevel(-1);
        _model = new Model(ModelDirectory);
        _englishModel = new Model(EnglishModelDirectory);
        _recognizer = new VoskRecognizer(_model, 16000.0f);
        _englishRecognizer = new VoskRecognizer(_englishModel, 16000.0f);
        _recognizer.SetMaxAlternatives(0);
        _englishRecognizer.SetMaxAlternatives(0);
        _recognizer.SetWords(false);
        _englishRecognizer.SetWords(false);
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
            StatusChanged?.Invoke("Слушаю. Скажи «Джарвис» или «Jarvis».");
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
                ProcessRecognizedText(ReadText(_recognizer.Result()));
            if (_englishRecognizer.AcceptWaveform(e.Buffer, e.BytesRecorded))
                ProcessRecognizedText(ReadText(_englishRecognizer.Result()));
        }
        catch (Exception ex) { StatusChanged?.Invoke("Ошибка распознавания: " + ex.Message); }
    }

    private static string ReadText(string result)
    {
        using var document = JsonDocument.Parse(result);
        return document.RootElement.TryGetProperty("text", out var value) ? (value.GetString() ?? "").Trim() : "";
    }

    private void ProcessRecognizedText(string text)
    {
        if (text.Length == 0) return;
        TranscriptReceived?.Invoke(text);
        var match = Regex.Match(text, @"(?<![\p{L}])(jarvis|джарвис|джарвес|жарвис)(?![\p{L}])",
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
        _englishRecognizer.Dispose();
        _model.Dispose();
        _englishModel.Dispose();
        _disposed = true;
    }
}
