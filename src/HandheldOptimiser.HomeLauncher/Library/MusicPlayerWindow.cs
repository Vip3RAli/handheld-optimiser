using System.ComponentModel;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Interop;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using HandheldOptimiser.PowerService;

namespace HandheldOptimiser.HomeLauncher.Library;

/// <summary>What the player is doing, as the widget shows it.</summary>
internal sealed record MusicState(bool SignedIn, bool Playing, string Title, string Artist, string Art, double Position, double Duration, int Volume = 100, bool Muted = false)
{
    public static readonly MusicState Nothing = new(false, false, "", "", "", 0, 0, 100, false);
}

/// <summary>
/// The YouTube Music page in a browser (WebView2) that is kept off screen, signed in to the player's Google
/// account. It plays what the widget asks for, reports what is playing from the page's own media details,
/// and fetches playlists and search results from YouTube Music's web service with the page's sign-in. It
/// comes on screen only to sign in, and is closed only by <see cref="Quit"/>; the close button puts it back
/// off screen, still playing.
/// </summary>
internal sealed partial class MusicPlayerWindow : Window
{
    // Off screen, out of the taskbar and out of Alt+Tab, where it plays unseen.
    private const double Away = -32000;

    // Saved beside the library's own data, so the sign-in and volume are kept between runs.
    private static readonly string DataFolder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HandheldOptimiser", "Music");

    private static string VolumePath => Path.Combine(DataFolder, "volume.txt");

    internal static int ClampVolume(int value) => Math.Clamp(value, 0, 100);

    private static int LoadVolume()
    {
        try
        {
            if (File.Exists(VolumePath) && int.TryParse(File.ReadAllText(VolumePath).Trim(), out var saved))
            {
                return ClampVolume(saved);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        return 100;
    }

    private static void SaveVolume(int volume)
    {
        try
        {
            Directory.CreateDirectory(DataFolder);
            File.WriteAllText(VolumePath, volume.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    /// Run as each page is made, before the page's own scripts: keeps the page's handlers for the media
    /// keys, so next and previous work as the page's own buttons do, wherever those are drawn.
    /// </summary>
    private const string KeepHandlers = """
        (() => {
          const session = navigator.mediaSession;
          if (!session || session.__handheldOptimiser) return;
          const set = session.setActionHandler.bind(session);
          window.__handheldOptimiserActions = {};
          session.setActionHandler = (action, handler) => { window.__handheldOptimiserActions[action] = handler; return set(action, handler); };
          session.__handheldOptimiser = true;
        })();
        """;

    /// <summary>
    /// The times come from the page's own progress bar, which counts one song. The video element's clock can
    /// run on from one song into the next, adding them up (seen in the widget, 2026-12-02). During an advert
    /// the bar stays at nought, so the video's clock is used then, and when there is no bar.
    /// </summary>
    private const string ReadState = """
        (() => {
          const video = document.querySelector('video');
          const data = navigator.mediaSession && navigator.mediaSession.metadata;
          const art = data && data.artwork && data.artwork.length ? data.artwork[data.artwork.length - 1].src : '';
          const player = document.getElementById('movie_player');
          const bar = document.getElementById('progress-bar');
          const advert = !!player && player.classList.contains('ad-showing');
          const length = bar && !advert ? Number(bar.getAttribute('aria-valuemax')) : 0;
          const song = length > 0;
          return {
            title: data ? data.title : '', artist: data ? data.artist : '', art,
            playing: !!video && !video.paused,
            position: song ? Number(bar.getAttribute('aria-valuenow')) || 0 : video ? video.currentTime || 0 : 0,
            duration: song ? length : video && isFinite(video.duration) ? video.duration : 0
          };
        })()
        """;

    private const string TogglePlay = """
        (() => {
          const video = document.querySelector('video');
          if (!video) return false;
          if (video.paused) video.play(); else video.pause();
          return true;
        })()
        """;

    private const string ReadContext = "JSON.stringify((window.ytcfg && ytcfg.get('INNERTUBE_CONTEXT')) || null)";

    private static readonly HttpClient Http = HttpClients.Create(TimeSpan.FromSeconds(15), useCookies: false, addUserAgent: false);

    private readonly WebView2 _browser = new();
    private bool _quitting;
    private bool _signingIn;
    private int _volume = LoadVolume();
    private bool _muted;

    public MusicPlayerWindow()
    {
        _muted = _volume == 0;
        Title = "YouTube Music - Handheld Optimiser";
        Width = 1100;
        Height = 760;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Content = _browser;
        PutAway();
    }

    /// <summary>Whether the page is ready to be asked anything.</summary>
    public bool Ready => _browser.CoreWebView2 is not null;

    /// <summary>Starts the browser on YouTube Music. The window must be shown first, as the browser needs one.</summary>
    public async Task StartAsync()
    {
        // Music has to start from a request with no click on the page, as the page is never clicked. The page
        // is never seen, so it is drawn without the graphics card, which is the game's, and in one renderer:
        // measured on the Ally (2026-11-14), the browser took 555 MB private without these. A smaller script
        // heap and the audio service inside the browser process saved about 50 MB more (2026-11-16); the
        // graphics process inside it, tried the same day, cost 67 MB, so it stays apart.
        var options = new CoreWebView2EnvironmentOptions(
            "--autoplay-policy=no-user-gesture-required --disable-gpu --renderer-process-limit=1 --disable-background-networking " +
            "--js-flags=--optimize-for-size --disable-features=AudioServiceOutOfProcess");
        var environment = await CoreWebView2Environment.CreateAsync(null, DataFolder, options);
        await _browser.EnsureCoreWebView2Async(environment);

        var core = _browser.CoreWebView2!;
        core.Settings.AreDevToolsEnabled = false;
        core.Settings.IsStatusBarEnabled = false;
        core.Settings.AreDefaultContextMenusEnabled = false;

        // Off screen nobody sees the page, so its pictures and fonts are refused unless it is signing in.
        // The widget fetches the album art itself, from the address the page gives it, so it still has art.
        core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.Image);
        core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.Font);
        core.WebResourceRequested += (_, e) =>
        {
            if (!_signingIn)
            {
                e.Response = core.Environment.CreateWebResourceResponse(null, 403, "Not shown", "");
            }
        };

        // The page's own prompts are answered here and never shown. YouTube Music asks "Leave site?" when
        // anything new is played while a song is on, and that prompt, unlike the window, lands on the
        // desktop, where it held up the player until it was answered (2026-11-14). Leaving is always right:
        // playing something else is what the player asked for. Any other prompt is dismissed.
        core.Settings.AreDefaultScriptDialogsEnabled = false;
        core.ScriptDialogOpening += (_, e) =>
        {
            if (e.Kind == CoreWebView2ScriptDialogKind.Beforeunload)
            {
                e.Accept();
            }
        };
        await core.AddScriptToExecuteOnDocumentCreatedAsync(KeepHandlers);

        // Back from signing in, the window goes away again; also re-apply saved volume on YouTube Music loads.
        core.NavigationCompleted += async (_, _) =>
        {
            try
            {
                if (Uri.TryCreate(core.Source, UriKind.Absolute, out var sourceUri)
                    && sourceUri.Scheme == Uri.UriSchemeHttps
                    && sourceUri.Host.Equals("music.youtube.com", StringComparison.OrdinalIgnoreCase))
                {
                    await ApplyVolumeAsync(_volume);
                    if (_signingIn && await SignedInAsync())
                    {
                        _signingIn = false;
                        PutAway();
                    }
                }
            }
            catch (Exception ex) when (!LibraryApp.IsFatal(ex))
            {
                Program.Log($"Music sign-in navigation check failed: {ex.Message}");
            }
        };

        // A link that would open a window of its own opens in this one.
        core.NewWindowRequested += (_, e) =>
        {
            e.Handled = true;
            if (Uri.TryCreate(e.Uri, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps)
            {
                core.Navigate(e.Uri);
            }
        };

        core.Navigate(YouTubeMusic.Home);
        core.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Low;
    }

    /// <summary>Whether the page holds a Google sign-in.</summary>
    public async Task<bool> SignedInAsync() => await SapisidAsync() is not null;

    /// <summary>What is playing, from the page.</summary>
    public async Task<MusicState> StateAsync()
    {
        var signedIn = await SignedInAsync();
        try
        {
            using var document = JsonDocument.Parse(await _browser.CoreWebView2!.ExecuteScriptAsync(ReadState));
            var root = document.RootElement;
            return new MusicState(signedIn,
                root.GetProperty("playing").GetBoolean(),
                root.GetProperty("title").GetString() ?? "",
                root.GetProperty("artist").GetString() ?? "",
                root.GetProperty("art").GetString() ?? "",
                root.GetProperty("position").GetDouble(),
                root.GetProperty("duration").GetDouble(),
                _volume,
                _muted);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or COMException)
        {
            return MusicState.Nothing with { SignedIn = signedIn, Volume = _volume, Muted = _muted };
        }
    }

    public async Task SetVolumeAsync(int volume)
    {
        var clamped = ClampVolume(volume);
        _volume = clamped;
        _muted = clamped == 0;
        SaveVolume(clamped);
        await ApplyVolumeAsync(clamped);
    }

    private Task ApplyVolumeAsync(int volume)
    {
        if (_browser.CoreWebView2 is not { } core)
        {
            return Task.CompletedTask;
        }

        return core.ExecuteScriptAsync($$"""
            (() => {
              const v = {{volume}};
              const p = document.getElementById('movie_player');
              if (p && p.setVolume) {
                p.setVolume(v);
                if (v === 0 && p.mute) p.mute();
                else if (v > 0 && p.unMute) p.unMute();
              }
              const video = document.querySelector('video');
              if (video) {
                video.volume = v / 100;
                video.muted = v === 0;
              }
              return true;
            })()
            """);
    }

    public Task ToggleAsync() => _browser.CoreWebView2!.ExecuteScriptAsync(TogglePlay);

    /// <summary>The next or previous song, through the page's own handler, or its button when it has none.</summary>
    public Task SkipAsync(bool forward)
    {
        var action = forward ? "nexttrack" : "previoustrack";
        var button = forward ? ".next-button" : ".previous-button";
        return _browser.CoreWebView2!.ExecuteScriptAsync($$"""
            (() => {
              const handler = window.__handheldOptimiserActions && window.__handheldOptimiserActions['{{action}}'];
              if (handler) { handler({ action: '{{action}}' }); return true; }
              const button = document.querySelector('{{button}}');
              if (button) { button.click(); return true; }
              return false;
            })()
            """);
    }

    /// <summary>Plays a song or playlist. False when the id is not one YouTube makes.</summary>
    public bool Play(string? kind, string? id)
    {
        if (YouTubeMusic.PlayUrl(kind, id) is not { } url)
        {
            return false;
        }

        _browser.CoreWebView2!.Navigate(url);
        return true;
    }

    /// <summary>The player's own playlists.</summary>
    public Task<IReadOnlyList<MusicItem>> PlaylistsAsync() => AskAsync("browse", YouTubeMusic.PlaylistsBody);

    /// <summary>Songs and playlists for a search.</summary>
    public Task<IReadOnlyList<MusicItem>> SearchAsync(string query) =>
        AskAsync("search", context => YouTubeMusic.SearchBody(context, query));

    /// <summary>Brings the window on screen at Google's sign-in. It goes away again once back at YouTube Music signed in.</summary>
    public void ShowSignIn()
    {
        _signingIn = true;
        var area = SystemParameters.WorkArea;
        Left = area.Left + Math.Max(0, (area.Width - Width) / 2);
        Top = area.Top + Math.Max(0, (area.Height - Height) / 2);
        ShowInTaskbar = true;
        SetToolWindow(false);
        Activate();
        _browser.CoreWebView2?.Navigate(YouTubeMusic.SignIn);
    }

    /// <summary>Closes the window and the browser for good.</summary>
    public void Quit()
    {
        _quitting = true;
        Close();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        SetToolWindow(true);
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        // Closed by the player while signing in, it goes back off screen and keeps playing.
        if (!_quitting)
        {
            e.Cancel = true;
            _signingIn = false;
            PutAway();
        }

        base.OnClosing(e);
    }

    private void PutAway()
    {
        Left = Away;
        Top = Away;
        ShowInTaskbar = false;
        ShowActivated = false;
        SetToolWindow(true);
    }

    // Out of Alt+Tab while away, as a tool window.
    private void SetToolWindow(bool on)
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (handle == 0)
        {
            return;
        }

        var style = GetWindowLongPtrW(handle, ExStyle);
        SetWindowLongPtrW(handle, ExStyle, on ? style | ExToolWindow : style & ~ExToolWindow);
    }

    private const int ExStyle = -20;
    private const nint ExToolWindow = 0x00000080;

    [LibraryImport("user32.dll")]
    private static partial nint GetWindowLongPtrW(nint window, int index);

    [LibraryImport("user32.dll")]
    private static partial nint SetWindowLongPtrW(nint window, int index, nint value);

    private async Task<string?> SapisidAsync()
    {
        if (_browser.CoreWebView2 is not { } core)
        {
            return null;
        }

        var cookies = await core.CookieManager.GetCookiesAsync(YouTubeMusic.Origin);
        return cookies.FirstOrDefault(c => c.Name == "SAPISID")?.Value;
    }

    /// <summary>Asks YouTube Music's web service, signed in as the page is, and reads the items out of its answer.</summary>
    private async Task<IReadOnlyList<MusicItem>> AskAsync(string endpoint, Func<string?, string> body)
    {
        var core = _browser.CoreWebView2!;
        string? context = null;
        try
        {
            // The script's answer is JSON, and the context in it a string of JSON.
            context = JsonSerializer.Deserialize<string?>(await core.ExecuteScriptAsync(ReadContext));
        }
        catch (JsonException)
        {
            // The plain context is used.
        }

        var cookies = await core.CookieManager.GetCookiesAsync(YouTubeMusic.Origin);
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{YouTubeMusic.Origin}/youtubei/v1/{endpoint}?prettyPrint=false")
        {
            Content = new StringContent(body(context), System.Text.Encoding.UTF8, "application/json")
        };
        request.Headers.TryAddWithoutValidation("Cookie", string.Join("; ", cookies.Select(c => $"{c.Name}={c.Value}")));
        request.Headers.TryAddWithoutValidation("Origin", YouTubeMusic.Origin);
        request.Headers.TryAddWithoutValidation("X-Origin", YouTubeMusic.Origin);
        request.Headers.TryAddWithoutValidation("Referer", YouTubeMusic.Home);
        request.Headers.TryAddWithoutValidation("X-Goog-AuthUser", "0");
        request.Headers.TryAddWithoutValidation("User-Agent", core.Settings.UserAgent);
        if (cookies.FirstOrDefault(c => c.Name == "SAPISID")?.Value is { } sapisid)
        {
            request.Headers.TryAddWithoutValidation("Authorization", YouTubeMusic.AuthHeader(sapisid, DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
        }

        using var response = await Http.SendAsync(request);
        if (!response.IsSuccessStatusCode)
        {
            Program.Log($"YouTube Music answered {(int)response.StatusCode} to a {endpoint}");
            return [];
        }

        return YouTubeMusic.Items(await response.Content.ReadAsStringAsync());
    }
}
