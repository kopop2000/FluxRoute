using System.IO;
using System.Text;
using System.Text.Json;
using FluxRoute.Core.Models;

namespace FluxRoute.Services;

/// <summary>
/// Пишет два синхронизированных журнала автономного подбора: читаемый run.log и структурированный events.jsonl.
/// </summary>
public sealed class AdaptiveOptimizationJournal : IAsyncDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false
    };

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly StreamWriter _textWriter;
    private readonly StreamWriter _jsonWriter;
    private bool _disposed;

    private AdaptiveOptimizationJournal(string directory)
    {
        DirectoryPath = directory;
        TextLogPath = Path.Combine(directory, "run.log");
        EventsLogPath = Path.Combine(directory, "events.jsonl");

        Directory.CreateDirectory(directory);
        var encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        _textWriter = new StreamWriter(new FileStream(
            TextLogPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 16 * 1024, FileOptions.Asynchronous),
            encoding);
        _jsonWriter = new StreamWriter(new FileStream(
            EventsLogPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 16 * 1024, FileOptions.Asynchronous),
            encoding);
    }

    public string DirectoryPath { get; }
    public string TextLogPath { get; }
    public string EventsLogPath { get; }

    public static AdaptiveOptimizationJournal Create(string runId)
    {
        if (string.IsNullOrWhiteSpace(runId)
            || runId.Any(character =>
                !char.IsAsciiLetterOrDigit(character)
                && character is not '_' and not '-'))
        {
            throw new ArgumentException("Идентификатор запуска содержит недопустимые символы.", nameof(runId));
        }

        var root = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "FluxRoute",
            "adaptive-logs",
            runId);

        return new AdaptiveOptimizationJournal(root);
    }

    public async Task WriteAsync(
        string runId,
        AdaptiveOptimizationPhase phase,
        AdaptiveLogLevel level,
        string eventName,
        string message,
        IReadOnlyDictionary<string, object?>? details = null,
        CancellationToken cancellationToken = default)
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(AdaptiveOptimizationJournal));

        var record = new AdaptiveJournalRecord(
            DateTimeOffset.UtcNow,
            runId,
            phase.ToString(),
            level.ToString(),
            eventName,
            message,
            details ?? new Dictionary<string, object?>());

        var json = JsonSerializer.Serialize(record, JsonOptions);
        var detailsText = details is { Count: > 0 }
            ? " | " + JsonSerializer.Serialize(details, JsonOptions)
            : string.Empty;
        var line = $"{record.Timestamp:O} [{level.ToString().ToUpperInvariant()}] [{phase}] [{eventName}] {message}{detailsText}";

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(AdaptiveOptimizationJournal));

            await _textWriter.WriteLineAsync(line.AsMemory(), cancellationToken).ConfigureAwait(false);
            await _jsonWriter.WriteLineAsync(json.AsMemory(), cancellationToken).ConfigureAwait(false);
            await _textWriter.FlushAsync(cancellationToken).ConfigureAwait(false);
            await _jsonWriter.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed)
                return;

            _disposed = true;
            await _textWriter.FlushAsync().ConfigureAwait(false);
            await _jsonWriter.FlushAsync().ConfigureAwait(false);
            await _textWriter.DisposeAsync().ConfigureAwait(false);
            await _jsonWriter.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            // Keep the semaphore alive for writers that passed the initial disposed check
            // and were already waiting when disposal acquired the gate.
            _gate.Release();
        }
    }

    private sealed record AdaptiveJournalRecord(
        DateTimeOffset Timestamp,
        string RunId,
        string Phase,
        string Level,
        string Event,
        string Message,
        IReadOnlyDictionary<string, object?> Details);
}
