using FluxRoute.Core.Models;
using FluxRoute.Services;

namespace FluxRoute.Core.Tests;

public sealed class AdaptiveOptimizationJournalTests
{
    [Theory]
    [InlineData("../outside")]
    [InlineData(@"..\outside")]
    [InlineData(@"C:\temp")]
    [InlineData("")]
    [InlineData("contains space")]
    public void Create_RejectsUnsafeRunId(string runId)
    {
        Assert.Throws<ArgumentException>(() => AdaptiveOptimizationJournal.Create(runId));
    }

    [Fact]
    public async Task DisposeAsync_IsIdempotent_AndRejectsFutureWrites()
    {
        var runId = DateTimeOffset.UtcNow.ToString("yyyyMMdd_HHmmss")
            + "_" + Guid.NewGuid().ToString("N")[..8];
        var root = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "FluxRoute",
            "adaptive-logs",
            runId);
        var journal = AdaptiveOptimizationJournal.Create(runId);

        try
        {
            await journal.WriteAsync(
                runId,
                AdaptiveOptimizationPhase.Preflight,
                AdaptiveLogLevel.Information,
                "BEFORE_DISPOSE",
                "Journal remains writable before disposal.");

            await journal.DisposeAsync();
            await journal.DisposeAsync();

            await Assert.ThrowsAsync<ObjectDisposedException>(() => journal.WriteAsync(
                runId,
                AdaptiveOptimizationPhase.Preflight,
                AdaptiveLogLevel.Information,
                "AFTER_DISPOSE",
                "This event must not be written."));
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Create_AcceptsGeneratedRunIdFormat_AndWritesBothLogs()
    {
        var runId = DateTimeOffset.UtcNow.ToString("yyyyMMdd_HHmmss")
            + "_" + Guid.NewGuid().ToString("N")[..8];
        var root = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "FluxRoute",
            "adaptive-logs",
            runId);

        try
        {
            await using (var journal = AdaptiveOptimizationJournal.Create(runId))
            {
                Assert.EndsWith(Path.Combine("adaptive-logs", runId), journal.DirectoryPath, StringComparison.OrdinalIgnoreCase);
                Assert.True(File.Exists(journal.TextLogPath));
                Assert.True(File.Exists(journal.EventsLogPath));

                await journal.WriteAsync(
                    runId,
                    AdaptiveOptimizationPhase.Preflight,
                    AdaptiveLogLevel.Information,
                    "TEST_EVENT",
                    "Journal write test",
                    new Dictionary<string, object?> { ["attempt"] = 1 });

                var text = await ReadSharedTextAsync(journal.TextLogPath);
                var events = await ReadSharedTextAsync(journal.EventsLogPath);

                Assert.Contains("TEST_EVENT", text, StringComparison.Ordinal);
                Assert.Contains("Journal write test", text, StringComparison.Ordinal);
                Assert.Contains("\"event\":\"TEST_EVENT\"", events, StringComparison.Ordinal);
                Assert.Contains("\"attempt\":1", events, StringComparison.Ordinal);
            }
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }
    private static async Task<string> ReadSharedTextAsync(string path)
    {
        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite,
            bufferSize: 4096,
            options: FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var reader = new StreamReader(stream);
        return await reader.ReadToEndAsync();
    }

}
