using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using HandheldOptimiser.PowerService;
using HandheldOptimiser.Services;
using Xunit;

namespace HandheldOptimiser.Tests;

/// <summary>
/// A check that never answers is stopped, per-user settings go to the person signed in, and the Game
/// Bar widget's names for the pipe agree with the service's.
/// </summary>
public class ReliabilityTests
{
    // ----- Time limits -----

    [Fact]
    public async Task A_script_that_runs_past_its_time_limit_is_stopped_and_reported_as_timed_out()
    {
        var runner = new PowerShellRunner(TestLog.Instance);
        var clock = Stopwatch.StartNew();

        var outcome = await runner.RunScriptAsync(
            "Start-Sleep -Seconds 60", "Sleep for a minute", echoScript: false, timeout: TimeSpan.FromSeconds(1));

        Assert.True(outcome.TimedOut);
        Assert.False(outcome.Succeeded);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(30), $"Took {clock.Elapsed}");
    }

    [Fact]
    public async Task A_cancel_from_the_caller_is_still_a_cancel_with_a_time_limit_set()
    {
        var runner = new PowerShellRunner(TestLog.Instance);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(1));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runner.RunScriptAsync(
            "Start-Sleep -Seconds 60", "Sleep for a minute", cancel.Token, echoScript: false, timeout: TimeSpan.FromMinutes(5)));
    }

    [Theory]
    [InlineData(90, "90 seconds")]
    [InlineData(120, "2 minutes")]
    [InlineData(600, "10 minutes")]
    public void A_time_limit_reads_as_seconds_or_minutes(int seconds, string expected) =>
        Assert.Equal(expected, PowerShellRunner.Describe(TimeSpan.FromSeconds(seconds)));

    // ----- Whose registry -----

    private const string Admin = "S-1-5-21-1-2-3-1001";
    private const string Player = "S-1-5-21-1-2-3-1002";

    [Fact]
    public void Running_as_the_signed_in_person_keeps_their_own_registry() =>
        Assert.Null(SignedInUser.ChooseOther(Player, Player, _ => true));

    [Fact]
    public void Running_as_another_account_uses_the_signed_in_persons_registry() =>
        Assert.Equal(Player, SignedInUser.ChooseOther(Admin, Player, sid => sid == Player));

    [Fact]
    public void A_registry_that_is_not_loaded_is_not_used() =>
        Assert.Null(SignedInUser.ChooseOther(Admin, Player, _ => false));

    [Theory]
    [InlineData(null, Player)]
    [InlineData(Admin, null)]
    [InlineData(Admin, "")]
    public void An_account_that_cannot_be_found_keeps_the_usual_registry(string? process, string? session) =>
        Assert.Null(SignedInUser.ChooseOther(process, session, _ => true));

    [Fact]
    public void SIDs_are_compared_without_regard_to_case() =>
        Assert.Null(SignedInUser.ChooseOther("s-1-5-21-1-2-3-1002", Player, _ => true));

    // ----- The widget's names -----

    [Fact]
    public void Every_field_the_widget_writes_or_reads_is_one_the_service_sends_or_takes()
    {
        var known = typeof(AutoTdpRequest).GetProperties().Select(p => p.Name)
            .Concat(typeof(AutoTdpStatus).GetProperties().Select(p => p.Name))
            .ToHashSet(StringComparer.Ordinal);

        var fields = typeof(AutoTdpProtocol.Fields).GetFields().Select(f => (string)f.GetRawConstantValue()!).ToList();

        Assert.NotEmpty(fields);
        Assert.All(fields, name => Assert.Contains(name, known));
    }

    [Fact]
    public void The_widgets_fan_and_controller_buttons_name_choices_the_service_knows()
    {
        var xaml = File.ReadAllText(Path.Combine(RepoRoot(), "src", "HandheldOptimiser.GameBar", "TdpWidget.xaml"));
        var code = File.ReadAllText(Path.Combine(RepoRoot(), "src", "HandheldOptimiser.GameBar", "TdpWidget.xaml.cs"));

        // The fan curve is a slider whose stops are the protocol's names, plus "" for the Ally's own (since 2026-10-28).
        Assert.Equal(
            new[] { AutoTdpProtocol.CoolFans, AutoTdpProtocol.DynamicFans, AutoTdpProtocol.FullFans, AutoTdpProtocol.QuietFans }.Order(),
            AutoTdpProtocol.FanModes.Order());
        Assert.Contains("AutoTdpProtocol.DynamicFans, AutoTdpProtocol.QuietFans, \"\", AutoTdpProtocol.CoolFans, AutoTdpProtocol.FullFans", code);

        // The controller is a switch: on is Gamepad, off is Desktop.
        Assert.Contains("ControllerSwitch.IsOn ? AutoTdpProtocol.GamepadMode : AutoTdpProtocol.DesktopMode", code);

        // The Radeon switches and sliders name the settings the launcher's --radeon mode knows, every one of them.
        var radeon = Regex.Matches(xaml, @"<ToggleSwitch\b[^>]*?Toggled=""OnRadeon""[^>]*>")
            .Select(m => Regex.Match(m.Value, "Tag=\"([^\"]*)\"").Groups[1].Value);
        Assert.Equal(RadeonState.Switches.Order(), radeon.Order());
        var numbers = Regex.Matches(code, @"SetRadeonValue\(""([^""]*)""").Select(m => m.Groups[1].Value);
        Assert.Equal(RadeonState.Numbers.Order(), numbers.Order());
    }

    [Fact]
    public void Fan_curve_lives_inside_Performance_section_and_stays_visible_in_auto_mode()
    {
        var xaml = File.ReadAllText(Path.Combine(RepoRoot(), "src", "HandheldOptimiser.GameBar", "TdpWidget.xaml"));
        var code = File.ReadAllText(Path.Combine(RepoRoot(), "src", "HandheldOptimiser.GameBar", "TdpWidget.xaml.cs"));

        Assert.DoesNotContain("CoolingCard", xaml);
        Assert.DoesNotContain("CoolingCard", code);

        var performanceStart = xaml.IndexOf("x:Name=\"PerformanceBody\"", StringComparison.Ordinal);
        var controllerStart = xaml.IndexOf("x:Name=\"ControllerRow\"", StringComparison.Ordinal);
        Assert.True(performanceStart >= 0 && controllerStart > performanceStart);

        var performanceSection = xaml[performanceStart..controllerStart];
        Assert.Matches(@"<Grid\b[^>]*x:Name=""FanRow""", performanceSection);
        Assert.Contains("x:Name=\"FanButtons\"", performanceSection);
        Assert.Contains("x:Name=\"FanNote\"", performanceSection);
        Assert.Contains("FanRow.Visibility = Visibility.Visible;", code);
        Assert.Contains("FanNote.Visibility = Shown(Auto);", code);
    }

    [Fact]
    public void GameBar_frame_rate_stops_match_library_frame_rates()
    {
        var xaml = File.ReadAllText(Path.Combine(RepoRoot(), "src", "HandheldOptimiser.GameBar", "TdpWidget.xaml"));
        var code = File.ReadAllText(Path.Combine(RepoRoot(), "src", "HandheldOptimiser.GameBar", "TdpWidget.xaml.cs"));

        var match = Regex.Match(code, @"FrameRateStops\s*=\s*\{([^}]+)\}");
        Assert.True(match.Success, "Could not find FrameRateStops in TdpWidget.xaml.cs");
        var stops = match.Groups[1].Value.Split(',').Select(s => int.Parse(s.Trim())).ToArray();

        Assert.Equal([0, 30, 40, 45, 50, 60, 72, 90, 120], stops);
        Assert.Contains("x:Name=\"FrameRateSlider\" Minimum=\"0\" Maximum=\"8\"", xaml);
        Assert.Contains("<TextBlock Style=\"{StaticResource Note}\" Text=\"120\" HorizontalAlignment=\"Right\" />", xaml);
    }

    [Fact]
    public void GameBar_active_config_summary_sits_at_top_above_performance_controls()
    {
        var xaml = File.ReadAllText(Path.Combine(RepoRoot(), "src", "HandheldOptimiser.GameBar", "TdpWidget.xaml"));
        var summaryStart = xaml.IndexOf("x:Name=\"SummaryTdp\"", StringComparison.Ordinal);
        var performanceStart = xaml.IndexOf("x:Name=\"PerformanceBody\"", StringComparison.Ordinal);

        Assert.True(summaryStart > 0 && performanceStart > summaryStart);
        Assert.Contains("Text=\"TDP ENGINE STATS\"", xaml);
        Assert.DoesNotContain("HeaderStatusBadge", xaml);
        Assert.Contains("x:Name=\"SummaryFps\"", xaml);
        Assert.Contains("x:Name=\"SummaryFan\"", xaml);
        Assert.Contains("x:Name=\"SummaryCpu\"", xaml);
        Assert.Contains("x:Name=\"LightingButtons\"", xaml);
        Assert.Contains("<Canvas x:Name=\"ColourSwatches\"", xaml);
        Assert.Contains("x:Name=\"HardwareBody\" Visibility=\"Collapsed\"", xaml);
        Assert.Contains("x:Name=\"RadeonBody\" Visibility=\"Collapsed\"", xaml);
        Assert.Contains("x:Name=\"OverlayBody\" Visibility=\"Collapsed\"", xaml);
    }

    /// <summary>The Tag of every button whose Click goes to the named handler, in the order they appear.</summary>
    private static List<string> Tags(string xaml, string handler) =>
        Regex.Matches(xaml, $"<ToggleButton\\b[^>]*?Click=\"{handler}\"[^>]*>")
            .Select(m => Regex.Match(m.Value, "Tag=\"([^\"]*)\"").Groups[1].Value)
            .ToList();

    private static string RepoRoot([CallerFilePath] string here = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", ".."));
}
