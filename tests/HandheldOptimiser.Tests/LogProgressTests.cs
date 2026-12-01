using System.IO;
using System.Runtime.CompilerServices;
using HandheldOptimiser.Models;
using HandheldOptimiser.Services;
using Xunit;

namespace HandheldOptimiser.Tests;

public sealed class LogProgressTests
{
    [Theory]
    [InlineData("[========================== 18.5%                          ]", 18.5)]
    [InlineData("[==========================100.0%==========================]", 100.0)]
    [InlineData("Verification 42% complete.", 42.0)]
    [InlineData("Downloading… 67%", 67.0)]
    [InlineData("Progress: 12,5 %", 12.5)]
    [InlineData("Step 1 (20%) -> Step 2 (85%)", 85.0)]
    public void TryParsePercent_extracts_valid_percentage(string line, double expected)
    {
        Assert.True(LogProgressParser.TryParsePercent(line, out var actual));
        Assert.Equal(expected, actual, 2);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("%LOCALAPPDATA%\\HandheldOptimiser")]
    [InlineData(@"\\?\Volume{1234}\:(C%3A)")]
    [InlineData("150%")]
    [InlineData("-5%")]
    public void TryParsePercent_ignores_non_percentage_text(string? line)
    {
        Assert.False(LogProgressParser.TryParsePercent(line, out _));
    }

    [Fact]
    public void LogService_inserts_newest_entries_at_top_and_raises_EntryAdded()
    {
        var log = TestLog.Instance;
        log.Clear();
        LogEntry? latest = null;
        void Handler(LogEntry entry) => latest = entry;
        log.EntryAdded += Handler;

        try
        {
            log.Info("first");
            log.Info("second");

            Assert.Equal(2, log.Entries.Count);
            Assert.Equal("second", log.Entries[0].Message);
            Assert.Equal("first", log.Entries[1].Message);
            Assert.Equal("second", latest?.Message);
        }
        finally
        {
            log.EntryAdded -= Handler;
            log.Clear();
        }
    }

    [Fact]
    public void MainWindow_binds_OperationProgressValue_OneWay()
    {
        var xaml = File.ReadAllText(Path.Combine(RepoRoot(), "src", "HandheldOptimiser", "MainWindow.xaml"));
        Assert.Contains("Value=\"{Binding OperationProgressValue, Mode=OneWay}\"", xaml);
    }

    private static string RepoRoot([CallerFilePath] string here = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", ".."));
}
