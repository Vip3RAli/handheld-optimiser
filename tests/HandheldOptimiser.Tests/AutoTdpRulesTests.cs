using System.IO;
using System.Text;
using HandheldOptimiser.PowerService;
using Xunit;

namespace HandheldOptimiser.Tests;

/// <summary>
/// The TDP Engine service's decisions that need no hardware: what a request from the library comes to,
/// whose frames count as the game's, and what it makes of a request it cannot read.
/// </summary>
public class AutoTdpRulesTests
{
    // ----- What a request comes to -----

    [Fact]
    public void A_request_with_no_target_fps_returns_null_settings()
    {
        Assert.Null(AutoTdpRules.Settings(new AutoTdpRequest(AutoTdpProtocol.Start)));
        Assert.Null(AutoTdpRules.Settings(new AutoTdpRequest(AutoTdpProtocol.Start, TargetFps: -60)));
    }

    [Fact]
    public void Zero_and_negative_bounds_fall_back_to_service_defaults()
    {
        var settings = AutoTdpRules.Settings(new AutoTdpRequest(AutoTdpProtocol.Start,
            TargetFps: 60, MinWatts: -5, MaxWatts: 0, TemperatureLimit: -40));

        Assert.NotNull(settings);
        Assert.Equal(60, settings!.TargetFps);
        Assert.Equal(AutoTdpProtocol.LowestWatts, settings.MinWatts);
        Assert.Equal(AutoTdpProtocol.DefaultMaxWatts, settings.MaxWatts);
        Assert.Equal(AutoTdpProtocol.DefaultTemperature, settings.TemperatureLimit);
    }

    [Fact]
    public void Numbers_past_the_range_are_held_to_the_highest_limits()
    {
        var settings = AutoTdpRules.Settings(new AutoTdpRequest(AutoTdpProtocol.Start,
            TargetFps: 1000, MinWatts: 100, MaxWatts: 500, TemperatureLimit: 200));

        Assert.NotNull(settings);
        Assert.Equal(AutoTdpProtocol.HighestFps, settings!.TargetFps);
        Assert.Equal(AutoTdpProtocol.HighestWatts, settings.MinWatts);
        Assert.Equal(AutoTdpProtocol.HighestWatts, settings.MaxWatts);
        Assert.Equal(AutoTdpProtocol.HighestTemperature, settings.TemperatureLimit);
        Assert.Equal(AutoTdpProtocol.HighestWatts, AutoTdpRules.StartWatts(99, settings));
    }

    [Fact]
    public void A_highest_limit_under_the_lowest_is_raised_to_it()
    {
        var settings = AutoTdpRules.Settings(new AutoTdpRequest(AutoTdpProtocol.Start,
            TargetFps: 60, MinWatts: 20, MaxWatts: 10, TemperatureLimit: 80))!;

        Assert.Equal(20, settings.MinWatts);
        Assert.Equal(20, settings.MaxWatts);
        Assert.Equal(20, AutoTdpRules.StartWatts(0, settings));
    }

    [Fact]
    public void Without_a_starting_point_it_starts_halfway_and_otherwise_inside_the_limits()
    {
        var settings = AutoTdpRules.Settings(new AutoTdpRequest(AutoTdpProtocol.Start, 60, 7, 25, 80))!;

        Assert.Equal(16, AutoTdpRules.StartWatts(0, settings));
        Assert.Equal(25, AutoTdpRules.StartWatts(28, settings));
        Assert.Equal(12, AutoTdpRules.StartWatts(12, settings));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void A_blank_game_folder_counts_the_busiest_program(string? folder)
    {
        Assert.Null(AutoTdpRules.GameFolder(folder));
    }

    // ----- Whose frames are the game's -----

    private static readonly Dictionary<int, string> Paths = new()
    {
        [1] = @"C:\Windows\System32\dwm.exe",
        [2] = @"C:\Games\Foo\bin\foo.exe",
        [3] = @"C:\Games\FooBar\foobar.exe",
        [4] = @"C:\Program Files\Browser\browser.exe",
        [5] = @"C:\Games\Foo\launcher.exe"
    };

    private static string? PathOf(int processId) => Paths.GetValueOrDefault(processId);

    [Fact]
    public void The_program_in_front_counts_a_second_copy_of_itself_that_draws_for_it()
    {
        // 4 is the browser's window, 6 its own process drawing the video.
        Dictionary<int, string> paths = new(Paths) { [6] = @"C:\PROGRAM FILES\Browser\browser.exe" };
        var frames = new Dictionary<int, double> { [1] = 240, [2] = 90, [6] = 30 };

        Assert.Equal(30, AutoTdpRules.ProgramFps(frames, 4, id => paths.GetValueOrDefault(id)));
    }

    [Fact]
    public void The_program_in_front_does_not_take_another_programs_frames()
    {
        var frames = new Dictionary<int, double> { [1] = 240, [2] = 90 };

        Assert.Equal(0, AutoTdpRules.ProgramFps(frames, 4, PathOf));
        Assert.Equal(90, AutoTdpRules.ProgramFps(frames, 2, PathOf));
    }

    [Fact]
    public void A_program_whose_path_cannot_be_read_counts_its_own_frames_only()
    {
        var frames = new Dictionary<int, double> { [9] = 45, [4] = 60 };

        Assert.Equal(45, AutoTdpRules.ProgramFps(frames, 9, PathOf));
    }

    [Fact]
    public void With_a_folder_the_busiest_program_inside_it_counts()
    {
        var frames = new Dictionary<int, double> { [1] = 240, [2] = 58, [4] = 120, [5] = 30 };

        Assert.Equal(58, AutoTdpRules.GameFps(frames, @"C:\Games\Foo", PathOf));
    }

    [Fact]
    public void A_folder_does_not_take_in_one_whose_name_starts_the_same()
    {
        var frames = new Dictionary<int, double> { [3] = 90 };

        Assert.Equal(0, AutoTdpRules.GameFps(frames, @"C:\Games\Foo", PathOf));
    }

    [Theory]
    [InlineData(@"C:\Games\Foo\")]
    [InlineData(@"c:\games\foo")]
    public void A_folder_matches_with_a_separator_on_the_end_and_in_any_case(string folder)
    {
        var frames = new Dictionary<int, double> { [2] = 58 };

        Assert.Equal(58, AutoTdpRules.GameFps(frames, folder, PathOf));
    }

    [Fact]
    public void Without_a_folder_the_busiest_program_but_the_compositor_counts()
    {
        var frames = new Dictionary<int, double> { [1] = 240, [2] = 58, [4] = 120 };

        Assert.Equal(120, AutoTdpRules.GameFps(frames, null, PathOf));
    }

    [Fact]
    public void Programs_whose_path_cannot_be_read_do_not_count()
    {
        var frames = new Dictionary<int, double> { [99] = 300, [2] = 58 };

        Assert.Equal(58, AutoTdpRules.GameFps(frames, null, PathOf));
        Assert.Equal(0, AutoTdpRules.GameFps(new Dictionary<int, double> { [99] = 300 }, null, PathOf));
    }

    // ----- Requests it cannot read -----

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("null")]
    [InlineData("not json at all")]
    [InlineData("{")]
    [InlineData("[1, 2, 3]")]
    [InlineData("\"start\"")]
    [InlineData("{\"Command\": 5}")]
    [InlineData("{\"Command\": \"start\", \"TargetFps\": \"sixty\"}")]
    [InlineData("{\"Command\": \"start\", \"TargetFps\": 1e99}")]
    [InlineData("{\"Command\": \"start\", \"MaxWatts\": 99999999999}")]
    public void A_request_it_cannot_read_comes_to_nothing(string? line)
    {
        Assert.Null(AutoTdpProtocol.Read<AutoTdpRequest>(line));
    }

    [Fact]
    public void A_request_with_only_a_command_reads_with_the_rest_unset()
    {
        var request = AutoTdpProtocol.Read<AutoTdpRequest>("{\"Command\":\"start\"}");

        Assert.NotNull(request);
        Assert.Equal(AutoTdpProtocol.Start, request.Command);
        Assert.Equal(0, request.TargetFps);
        Assert.Null(request.GameFolder);
    }

    [Fact]
    public void The_stats_screen_is_on_the_lime_unless_the_service_says_otherwise()
    {
        // An older service sends no ScreenStatsLime, and the stats screen keeps the lime it had.
        Assert.True(AutoTdpProtocol.Read<AutoTdpStatus>("{\"Running\":false}")?.ScreenStatsLime);
        Assert.False(AutoTdpProtocol.Read<AutoTdpStatus>("{\"Running\":false,\"ScreenStatsLime\":false}")?.ScreenStatsLime);

        var request = AutoTdpProtocol.Read<AutoTdpRequest>("{\"Command\":\"set-screen-stats\",\"ScreenStatsLime\":false}");
        Assert.False(request?.ScreenStatsLime);
        Assert.Null(request?.ScreenStats);
    }

    [Fact]
    public void A_request_round_trips()
    {
        var sent = new AutoTdpRequest(AutoTdpProtocol.Start, 60, 7, 25, 80, 14, @"C:\Games\Foo");

        Assert.Equal(sent, AutoTdpProtocol.Read<AutoTdpRequest>(AutoTdpProtocol.Write(sent)));
    }

    // ----- Reading a line off the pipe -----

    private static Task<string?> ReadLine(string text, int limit = AutoTdpRules.MaxRequestBytes) =>
        AutoTdpRules.ReadLineAsync(new MemoryStream(Encoding.UTF8.GetBytes(text)), CancellationToken.None, limit);

    [Fact]
    public async Task A_line_is_read_up_to_its_newline()
    {
        Assert.Equal("{\"Command\":\"status\"}", await ReadLine("{\"Command\":\"status\"}\r\nanything after"));
        Assert.Equal("abc", await ReadLine("abc\n"));
    }

    [Fact]
    public async Task A_line_without_a_newline_is_what_came()
    {
        Assert.Equal("abc", await ReadLine("abc"));
        Assert.Null(await ReadLine(""));
    }

    [Fact]
    public async Task A_line_longer_than_the_limit_is_not_read()
    {
        Assert.Null(await ReadLine(new string('x', 100), limit: 16));
        Assert.Null(await ReadLine(new string('x', 100) + "\n", limit: 16));
        Assert.Equal("short", await ReadLine("short\n" + new string('x', 100), limit: 16));
    }

    [Fact]
    public void Control_characters_are_taken_out_of_text_for_the_log()
    {
        Assert.Equal(@"C:\Games\Foo?[fake] line?", AutoTdpRules.Printable("C:\\Games\\Foo\n[fake] line\r"));
        Assert.Equal(@"C:\Games\Foo", AutoTdpRules.Printable(@"C:\Games\Foo"));
    }

    [Theory]
    [InlineData(@"C:\Games\Foo\bin\foo.exe", @"C:\Games\Foo\", true)]
    [InlineData(@"c:\games\foo\bin\foo.exe", @"C:\Games\Foo", true)]
    [InlineData(@"C:\Games\FooBar\foobar.exe", @"C:\Games\Foo\", false)]
    [InlineData(null, @"C:\Games\Foo\", false)]
    [InlineData(@"C:\Games\Foo\bin\foo.exe", null, false)]
    [InlineData(@"C:\Games\Foo\bin\foo.exe", "", false)]
    public void Suppressed_folder_matches_only_programs_inside_it(string? program, string? suppressed, bool expected)
    {
        Assert.Equal(expected, AutoTdpRules.IsSuppressed(program, suppressed));
    }

    [Fact]
    public void Outside_launch_resolves_saved_profile_fps_learned_watts_and_power_source_off_override()
    {
        var keys = new[] { "C:\\Program Files\\Epic Games\\Fortnite\\\tepic:Fortnite" };
        Assert.Equal("epic:Fortnite", AutoTdpRules.GameKeyForFolder(@"c:\program files\epic games\fortnite", keys));

        var plugged = AutoTdpRules.ResolveOutsideLaunch(
            sharedProfile: "fps=45;fan=dynamic",
            batteryProfile: "fps=off",
            pluggedProfile: "fps=60;boost=efficient",
            onBattery: false,
            fallbackFps: 30,
            learnedWatts: 20);
        Assert.Equal(new AutoTdpRules.OutsideLaunchSettings(Enabled: true, TargetFps: 60, StartWatts: 20), plugged);

        var battery = AutoTdpRules.ResolveOutsideLaunch(
            sharedProfile: "fps=45;fan=dynamic",
            batteryProfile: "fps=off",
            pluggedProfile: "fps=60;boost=efficient",
            onBattery: true,
            fallbackFps: 30,
            learnedWatts: 20);
        Assert.False(battery.Enabled);
    }

    [Fact]
    public void Outside_launch_reads_the_library_settings_it_saves_as_text()
    {
        // LibrarySettings writes AutoTdpFps and AutoTdpTemperature as REG_SZ, as on the Ally ("60", "80").
        Assert.Equal(60, AutoTdpRules.OutsideLaunchFps("60", engineFps: 40));
        Assert.Equal(80, AutoTdpRules.OutsideLaunchTemperature("80"));

        // A DWORD is read too, and nonsense falls back.
        Assert.Equal(45, AutoTdpRules.OutsideLaunchFps(45, engineFps: 40));
        Assert.Equal(40, AutoTdpRules.OutsideLaunchFps("sixty", engineFps: 40));
        Assert.Equal(0, AutoTdpRules.OutsideLaunchTemperature(null));
    }

    [Fact]
    public void Outside_launch_keeps_the_widget_frame_rate_when_the_library_has_none()
    {
        // The library's 0 is its default, "no frame rate of its own", so Auto carries on at the widget's.
        Assert.Equal(40, AutoTdpRules.OutsideLaunchFps("0", engineFps: 40));
        Assert.Equal(40, AutoTdpRules.OutsideLaunchFps(null, engineFps: 40));
        Assert.Equal(AutoTdpProtocol.HighestFps, AutoTdpRules.OutsideLaunchFps("999", engineFps: 40));
    }

    [Fact]
    public void Process_path_cache_reuses_active_entries_until_ttl_expires()
    {
        var calls = 0;
        var cache = new ProcessPathCache(pid =>
        {
            calls++;
            return pid == 42 ? @"C:\Games\Game.exe" : null;
        }, TimeSpan.FromSeconds(10));

        var now = new DateTime(2026, 12, 7, 0, 0, 0, DateTimeKind.Utc);
        Assert.Equal(@"C:\Games\Game.exe", cache.Get(42, now));
        Assert.Equal(@"C:\Games\Game.exe", cache.Get(42, now.AddSeconds(5)));
        Assert.Equal(1, calls);

        Assert.Equal(@"C:\Games\Game.exe", cache.Get(42, now.AddSeconds(11)));
        Assert.Equal(2, calls);
    }
}
