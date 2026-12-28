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
    public async Task Create_AcceptsGeneratedRunIdFormat()
    {
        var runId = DateTimeOffset.UtcNow.ToString("yyyyMMdd_HHmmss")
            + "_" + Guid.NewGuid().ToString("N")[..8];

        await using var journal = AdaptiveOptimizationJournal.Create(runId);

        Assert.EndsWith(Path.Combine("adaptive-logs", runId), journal.DirectoryPath, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(journal.TextLogPath));
        Assert.True(File.Exists(journal.EventsLogPath));
    }
}
