using System.IO;
using System.Runtime.CompilerServices;
using HandheldOptimiser.PowerService;
using Xunit;

namespace HandheldOptimiser.Tests;

public class DisplayBrightnessTests
{
    [Theory]
    [InlineData(0u, 0u, 100u, 0)]
    [InlineData(0u, 50u, 100u, 50)]
    [InlineData(0u, 100u, 100u, 100)]
    [InlineData(20u, 60u, 100u, 50)]
    [InlineData(0u, 200u, 100u, 100)]
    [InlineData(10u, 5u, 110u, 0)]
    [InlineData(50u, 50u, 50u, 0)]
    public void ToPercent_maps_ddc_range_to_percentage(uint min, uint current, uint max, int expected) =>
        Assert.Equal(expected, DisplayBrightness.ToPercent(min, current, max));

    [Theory]
    [InlineData(0, 0u, 100u, 0u)]
    [InlineData(50, 0u, 100u, 50u)]
    [InlineData(100, 0u, 100u, 100u)]
    [InlineData(50, 20u, 100u, 60u)]
    [InlineData(150, 20u, 100u, 100u)]
    [InlineData(-10, 20u, 100u, 20u)]
    [InlineData(50, 30u, 30u, 30u)]
    public void FromPercent_maps_percentage_to_ddc_range(int percent, uint min, uint max, uint expected) =>
        Assert.Equal(expected, DisplayBrightness.FromPercent(percent, min, max));

    [Theory]
    [InlineData("builtin", true)]
    [InlineData("PHL0947-UID261", true)]
    [InlineData("ext_1", true)]
    [InlineData("", false)]
    [InlineData(null, false)]
    [InlineData("bad id", false)]
    [InlineData("bad;id", false)]
    public void IsValidId_validates_safe_ascii_identifiers(string? id, bool expected) =>
        Assert.Equal(expected, DisplayBrightness.IsValidId(id));

    [Theory]
    [InlineData("builtin", 0, true)]
    [InlineData("PHL0947-UID261", 95, true)]
    [InlineData("builtin", -1, false)]
    [InlineData("builtin", 101, false)]
    [InlineData("builtin", null, false)]
    [InlineData("bad id", 50, false)]
    public void IsValidChange_requires_valid_id_and_0_to_100_level(string? id, int? level, bool expected) =>
        Assert.Equal(expected, DisplayBrightness.IsValidChange(id, level));

    [Fact]
    public void SanitiseExternalId_parses_usb_c_monitor_device_interface_id()
    {
        var id = DisplayBrightness.SanitiseExternalId(
            @"\\?\DISPLAY#PHL0947#5&2c2dfc60&0&UID261#{e6f07b5f-ee97-4a90-b076-33f57bf4eaa7}", 1);

        Assert.Equal("PHL0947-UID261", id);
        Assert.True(DisplayBrightness.IsValidId(id));
    }

    [Fact]
    public void NormaliseInstanceKey_matches_win32_device_id_and_wmi_instance_name()
    {
        var fromWin32 = DisplayBrightness.NormaliseInstanceKey(
            @"\\?\DISPLAY#TMX0002#5&2c2dfc60&0&UID256#{e6f07b5f-ee97-4a90-b076-33f57bf4eaa7}");
        var fromWmi = DisplayBrightness.NormaliseInstanceKey(@"DISPLAY\TMX0002\5&2c2dfc60&0&UID256_0");

        Assert.Equal("DISPLAY\\TMX0002\\5&2C2DFC60&0&UID256", fromWin32);
        Assert.Equal(fromWin32, fromWmi);
    }

    [Theory]
    [InlineData("PHL 276B1\0\0", "Generic PnP Monitor", false, "PHL 276B1")]
    [InlineData("", "Generic PnP Monitor", false, "External display")]
    [InlineData(null, "DELL U2723QE", false, "DELL U2723QE")]
    [InlineData("TL070FVXS01-0", "Generic PnP Monitor", true, "Built-in screen")]
    public void CleanDisplayName_prefers_edid_name_and_skips_generic_label(
        string? friendly, string? fallback, bool isBuiltIn, string expected) =>
        Assert.Equal(expected, DisplayBrightness.CleanDisplayName(friendly, fallback, isBuiltIn));

    [Fact]
    public void FormatLine_and_ParseLine_round_trip_displays()
    {
        DisplayBrightness[] input =
        [
            new(DisplayBrightness.BuiltInId, "Built-in screen", 76, true),
            new("PHL0947-UID261", "PHL 276B1", 95, false)
        ];

        var line = DisplayBrightness.FormatLine(input);
        var parsed = DisplayBrightness.ParseLine(line);

        Assert.Equal(input, parsed);
    }

    [Fact]
    public void ParseLine_returns_empty_on_invalid_json()
    {
        Assert.Empty(DisplayBrightness.ParseLine(null));
        Assert.Empty(DisplayBrightness.ParseLine(""));
        Assert.Empty(DisplayBrightness.ParseLine("{not valid"));
    }

    [Fact]
    public void AutoTdpProtocol_round_trips_brightness_request_and_status()
    {
        var reqJson = AutoTdpProtocol.Write(new AutoTdpRequest(
            AutoTdpProtocol.SetBrightness,
            BrightnessDisplay: "PHL0947-UID261",
            BrightnessLevel: 80));
        var req = AutoTdpProtocol.Read<AutoTdpRequest>(reqJson);

        Assert.Equal(AutoTdpProtocol.SetBrightness, req?.Command);
        Assert.Equal("PHL0947-UID261", req?.BrightnessDisplay);
        Assert.Equal(80, req?.BrightnessLevel);

        DisplayBrightness[] displays = [new("PHL0947-UID261", "PHL 276B1", 80, false)];
        var statusJson = AutoTdpProtocol.Write(new AutoTdpStatus(false, Displays: displays));
        var status = AutoTdpProtocol.Read<AutoTdpStatus>(statusJson);

        Assert.NotNull(status?.Displays);
        Assert.Single(status!.Displays!);
        Assert.Equal("PHL 276B1", status.Displays![0].Name);
        Assert.Equal(80, status.Displays![0].Brightness);
    }

    [Fact]
    public void Widget_and_service_wire_display_brightness()
    {
        var root = RepoRoot();
        var xaml = File.ReadAllText(Path.Combine(root, "src", "HandheldOptimiser.GameBar", "TdpWidget.xaml"));
        var client = File.ReadAllText(Path.Combine(root, "src", "HandheldOptimiser.GameBar", "EngineClient.cs"));
        var host = File.ReadAllText(Path.Combine(root, "src", "HandheldOptimiser.PowerService", "DisplayBrightnessHost.cs"));

        Assert.Contains("x:Name=\"BrightnessSection\"", xaml);
        Assert.Contains("x:Name=\"BrightnessSliders\"", xaml);
        Assert.Contains("AutoTdpProtocol.SetBrightness", client);
        Assert.Contains("DisplayBrightness.Argument", host);
    }

    [Fact]
    public void Displays_are_only_read_while_the_widget_shows_its_sliders()
    {
        // Each read starts the launcher in the player's session. On 2026-12-11 the service log had one every
        // 15 seconds for days, whatever asked the service, so only the widget's Screen tab asks for one.
        var request = AutoTdpProtocol.Read<AutoTdpRequest>(
            AutoTdpProtocol.Write(new AutoTdpRequest(AutoTdpProtocol.Status, WantDisplays: true)));
        Assert.True(request?.WantDisplays);
        Assert.Null(AutoTdpProtocol.Read<AutoTdpRequest>(AutoTdpProtocol.Write(new AutoTdpRequest(AutoTdpProtocol.Status)))?.WantDisplays);

        var root = RepoRoot();
        var pipe = File.ReadAllText(Path.Combine(root, "src", "HandheldOptimiser.PowerService", "AutoTdpService.Pipe.cs"));
        var widget = File.ReadAllText(Path.Combine(root, "src", "HandheldOptimiser.GameBar", "TdpWidget.xaml.cs"));
        Assert.Contains("_brightness.AddTo(status, wanted: request?.WantDisplays == true)", pipe);
        Assert.Contains("var wantDisplays = _activeTab == TabIdOverlay;", widget);
    }

    private static string RepoRoot([CallerFilePath] string here = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", ".."));
}
