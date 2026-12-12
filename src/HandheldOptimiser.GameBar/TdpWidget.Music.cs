using System;
using System.Threading;
using System.Threading.Tasks;
using HandheldOptimiser.PowerService;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Controls.Primitives;
using Windows.UI.Xaml.Media.Imaging;

namespace HandheldOptimiser.GameBar
{
    /// <summary>
    /// The Music card: YouTube Music, played by the launcher's off screen player (its --music mode), which
    /// TDP Engine starts when asked. The card asks the player what is playing each second while it is open
    /// and the widget can be seen, and sends it the presses: play and pause, next, previous, a search, the
    /// player's playlists, and a song or playlist to play.
    /// </summary>
    public sealed partial class TdpWidget
    {
        // Glyphs from Segoe MDL2 Assets.
        private const string PlayGlyph = "";
        private const string PauseGlyph = "";
        private const string VolumeGlyph = "";
        private const string MuteGlyph = "";

        // How long a start waits for the player to answer: the browser takes a few seconds the first time.
        private const int StartTries = 40;

        private readonly DispatcherTimer _musicTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        private readonly DispatcherTimer _musicVolumeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
        private MusicStatus _music = MusicStatus.Off;
        private string _musicArt = "";
        private bool _musicBusy;
        private bool _musicRefreshing;
        private bool _musicTimerHooked;
        private bool _musicVolumeTimerHooked;
        private bool _placingMusicVolume;
        private bool _musicVolumeSliding;
        private int _musicLastAudibleVolume = 80;
        private CancellationTokenSource _musicStartCancel;

        // Whether the list under the card is the player's playlists, which the My Playlists button folds away.
        private bool _showingPlaylists;

        /// <summary>Asks the player for news only while the card is open and the widget can be seen.</summary>
        private void UpdateMusicPolling()
        {
            if (!_musicTimerHooked)
            {
                _musicTimerHooked = true;
                _musicTimer.Tick += (sender, e) => RefreshMusic();
            }

            var musicVisible = _activeTab == TabIdMusic || (_music.Running && _music.SignedIn);
            if (_loaded && (_widget == null || _widget.Visible) && musicVisible)
            {
                if (!_musicTimer.IsEnabled)
                {
                    RefreshMusic();
                    _musicTimer.Start();
                }
            }
            else
            {
                _musicTimer.Stop();
            }
        }

        private async void RefreshMusic()
        {
            if (_musicBusy || _musicRefreshing)
            {
                return;
            }

            _musicRefreshing = true;
            try
            {
                var status = await Task.Run(() => MusicClient.Ask(AutoTdpProtocol.Music.State));
                if (_loaded && !_musicBusy)
                {
                    // A list asked for stays until another is.
                    status.Items = status.Items ?? _music.Items;
                    ShowMusic(status);
                }
            }
            catch
            {
            }
            finally
            {
                _musicRefreshing = false;
            }
        }

        private async void OnMusicStart(object sender, RoutedEventArgs e)
        {
            Unpress(sender);
            if (_musicBusy)
            {
                return;
            }

            _musicBusy = true;
            MusicNote.Text = "Starting YouTube Music…";
            MusicNote.Visibility = Visibility.Visible;
            if (_musicStartCancel != null)
            {
                _musicStartCancel.Cancel();
                _musicStartCancel.Dispose();
            }

            _musicStartCancel = new CancellationTokenSource();
            var token = _musicStartCancel.Token;
            try
            {
                var status = await Task.Run(() =>
                {
                    var engine = EngineClient.StartMusic();
                    if (engine.Error != null && !engine.Reachable)
                    {
                        return new MusicStatus { Error = engine.Error };
                    }

                    // The player opens its pipe once its browser is up.
                    for (var tries = 0; tries < StartTries; tries++)
                    {
                        if (token.IsCancellationRequested)
                        {
                            return null;
                        }

                        var answer = MusicClient.Ask(AutoTdpProtocol.Music.State);
                        if (answer.Running && answer.Error == null)
                        {
                            return answer;
                        }

                        if (token.WaitHandle.WaitOne(500))
                        {
                            return null;
                        }
                    }

                    return new MusicStatus { Error = "YouTube Music did not start. Try again in a moment." };
                });

                if (_loaded && status != null)
                {
                    ShowMusic(status);
                }
            }
            catch
            {
            }
            finally
            {
                _musicBusy = false;
            }
        }

        private void OnMusicSignIn(object sender, RoutedEventArgs e)
        {
            Unpress(sender);
            if (_musicBusy)
            {
                return;
            }

            MusicNote.Text = "Sign in in the YouTube Music window, then come back here. Close Game Bar to see it.";
            MusicNote.Visibility = Visibility.Visible;
            SendMusic(AutoTdpProtocol.Music.SignIn);
        }

        private void OnMusicToggle(object sender, RoutedEventArgs e)
        {
            Unpress(sender);
            var glyph = _music.Playing ? PlayGlyph : PauseGlyph;
            MusicToggle.Content = glyph;
            MusicFooterToggle.Content = glyph;
            SendMusic(AutoTdpProtocol.Music.Toggle);
        }

        private void OnMusicFooterOpen(object sender, RoutedEventArgs e) => SelectTab(TabIdMusic);

        private void UpdateMusicFooterVisibility()
        {
            var active = _music.Running && _music.SignedIn;
            MusicFooterBar.Visibility = Shown(active && _activeTab != TabIdMusic);
        }

        private void OnMusicNext(object sender, RoutedEventArgs e)
        {
            Unpress(sender);
            SendMusic(AutoTdpProtocol.Music.Next);
        }

        private void OnMusicPrevious(object sender, RoutedEventArgs e)
        {
            Unpress(sender);
            SendMusic(AutoTdpProtocol.Music.Previous);
        }

        /// <summary>
        /// Opens the player's playlists, or folds them away when they are open: a long library made the widget
        /// very long, with no way to put it away (the player asked, 2026-11-14).
        /// </summary>
        private void OnMusicPlaylists(object sender, RoutedEventArgs e)
        {
            if (_showingPlaylists)
            {
                ClearMusicList();
                return;
            }

            if (_musicBusy)
            {
                return;
            }

            MusicPlaylistsTile.IsChecked = false;
            MusicNote.Text = "Fetching your playlists…";
            MusicNote.Visibility = Visibility.Visible;
            SendMusic(AutoTdpProtocol.Music.Playlists, playlists: true);
        }

        private void OnMusicClearList(object sender, RoutedEventArgs e) => ClearMusicList();

        private void ClearMusicList()
        {
            _showingPlaylists = false;
            MusicPlaylistsTile.IsChecked = false;
            _music.Items = null;
            ShowMusicItems(_music);
        }

        private void OnMusicSearch(object sender, RoutedEventArgs e)
        {
            Unpress(sender);
            Search();
        }

        private void OnMusicQueryKey(object sender, Windows.UI.Xaml.Input.KeyRoutedEventArgs e)
        {
            if (e.Key == Windows.System.VirtualKey.Enter)
            {
                e.Handled = true;
                Search();
            }
        }

        private void Search()
        {
            if (_musicBusy)
            {
                return;
            }

            var query = MusicQuery.Text.Trim();
            if (query.Length == 0)
            {
                return;
            }

            MusicNote.Text = "Searching…";
            MusicNote.Visibility = Visibility.Visible;
            SendMusic(AutoTdpProtocol.Music.Search, query: query);
        }

        private async void OnMusicQuit(object sender, RoutedEventArgs e)
        {
            Unpress(sender);
            if (_musicBusy)
            {
                return;
            }

            _musicBusy = true;
            try
            {
                await Task.Run(() => MusicClient.Ask(AutoTdpProtocol.Music.Quit));
                _showingPlaylists = false;
                MusicPlaylistsTile.IsChecked = false;
                if (_loaded)
                {
                    ShowMusic(MusicStatus.Off);
                }
            }
            catch
            {
            }
            finally
            {
                _musicBusy = false;
            }
        }

        private void OnMusicItem(object sender, RoutedEventArgs e)
        {
            var button = sender as Button;
            if (button != null && button.Tag is MusicItem item)
            {
                MusicNote.Text = "Playing " + item.Title + "…";
                MusicNote.Visibility = Visibility.Visible;
                if (!_showingPlaylists)
                {
                    ClearMusicList();
                }

                SendMusic(AutoTdpProtocol.Music.Play, item.Kind, item.Id);
            }
        }

        private void OnMusicVolumeChanged(object sender, RangeBaseValueChangedEventArgs e)
        {
            if (!_loaded || _placingMusicVolume)
            {
                return;
            }

            if (!_musicVolumeTimerHooked)
            {
                _musicVolumeTimerHooked = true;
                _musicVolumeTimer.Tick += (s, args) => SendMusicVolume();
            }

            var volume = Math.Max(0, Math.Min(100, (int)Math.Round(MusicVolumeSlider.Value)));
            if (volume > 0)
            {
                _musicLastAudibleVolume = volume;
            }

            _musicVolumeSliding = true;
            UpdateMusicVolumeDisplay(volume, volume == 0);
            _musicVolumeTimer.Stop();
            _musicVolumeTimer.Start();
        }

        private void OnMusicMute(object sender, RoutedEventArgs e)
        {
            Unpress(sender);
            var current = Math.Max(0, Math.Min(100, (int)Math.Round(MusicVolumeSlider.Value)));
            var target = current > 0 ? 0 : (_musicLastAudibleVolume > 0 ? _musicLastAudibleVolume : 80);
            _musicVolumeTimer.Stop();
            _musicVolumeSliding = false;
            PlaceMusicVolume(target, target == 0);
            SendMusicVolumeImmediate(target);
        }

        private void SendMusicVolume()
        {
            _musicVolumeTimer.Stop();
            var target = Math.Max(0, Math.Min(100, (int)Math.Round(MusicVolumeSlider.Value)));
            _musicVolumeSliding = false;
            SendMusicVolumeImmediate(target);
        }

        private async void SendMusicVolumeImmediate(int volume)
        {
            try
            {
                var status = await Task.Run(() => MusicClient.Ask(AutoTdpProtocol.Music.Volume, volume: volume));
                if (_loaded && !_musicVolumeSliding)
                {
                    status.Items = status.Items ?? _music.Items;
                    ShowMusic(status);
                }
            }
            catch
            {
            }
        }

        private void FlushMusicVolume()
        {
            if (_musicVolumeSliding)
            {
                SendMusicVolume();
            }
        }

        private void PlaceMusicVolume(int volume, bool muted)
        {
            if (volume > 0)
            {
                _musicLastAudibleVolume = volume;
            }

            _placingMusicVolume = true;
            MusicVolumeSlider.Value = volume;
            _placingMusicVolume = false;
            UpdateMusicVolumeDisplay(volume, muted);
        }

        private void UpdateMusicVolumeDisplay(int volume, bool muted)
        {
            var isMuted = muted || volume == 0;
            if (MusicVolumeValue != null)
            {
                MusicVolumeValue.Text = isMuted ? "Muted" : volume + "%";
            }

            if (MusicMute != null)
            {
                MusicMute.Content = isMuted ? MuteGlyph : VolumeGlyph;
            }
        }

        /// <summary>Sends one press to the player on a background thread and shows its answer.</summary>
        /// <param name="playlists">Whether this asks for the playlists, so the list that comes back is theirs.</param>
        private async void SendMusic(string command, string kind = null, string id = null, string query = null, bool playlists = false)
        {
            if (_musicBusy)
            {
                return;
            }

            _musicBusy = true;
            try
            {
                var status = await Task.Run(() => MusicClient.Ask(command, kind, id, query));

                // A new list says whose it is: the playlists, or a search's, which the playlists button does not fold.
                if (status.Items != null)
                {
                    _showingPlaylists = playlists;
                }

                MusicPlaylistsTile.IsChecked = _showingPlaylists;
                status.Items = status.Items ?? _music.Items;
                if (_loaded)
                {
                    ShowMusic(status);
                }
            }
            catch
            {
            }
            finally
            {
                _musicBusy = false;
            }
        }

        private void ShowMusic(MusicStatus status)
        {
            var listChanged = !ReferenceEquals(status.Items, _music.Items);
            _music = status;

            var active = status.Running && status.SignedIn;
            MusicStart.Visibility = Shown(!status.Running);
            MusicSignIn.Visibility = Shown(status.Running && !status.SignedIn);
            MusicMiniPlayer.Visibility = Shown(active);
            MusicPlayer.Visibility = Shown(active);
            MusicTabDot.Visibility = Shown(active);
            UpdateMusicFooterVisibility();

            MusicNote.Text = status.Error
                ?? (!status.Running ? "Plays YouTube Music in the background. Sign in once, then play and pick music from here."
                : !status.SignedIn ? "Sign in to your Google account once. The window opens on the desktop."
                : status.Items != null && status.Items.Count == 0 ? "Nothing found."
                : "");
            MusicNote.Visibility = Shown(MusicNote.Text.Length > 0);

            if (!active)
            {
                MusicItems.Children.Clear();
                _musicArt = "";
                MusicArt.Source = null;
                MusicArtPlaceholder.Visibility = Visibility.Visible;
                _showingPlaylists = false;
                MusicPlaylistsTile.IsChecked = false;
                if (_activeTab != TabIdMusic)
                {
                    _musicTimer.Stop();
                }
                return;
            }

            if (_loaded && (_widget == null || _widget.Visible) && !_musicTimer.IsEnabled)
            {
                _musicTimer.Start();
            }

            var playing = status.Title.Length > 0;
            MusicTitle.Text = playing ? status.Title : "Nothing playing";
            MusicArtist.Text = playing ? status.Artist : "Pick a playlist or search";
            MusicFooterTitle.Text = playing ? status.Title : "YouTube Music";
            var glyph = status.Playing ? PauseGlyph : PlayGlyph;
            MusicToggle.Content = glyph;
            MusicFooterToggle.Content = glyph;
            MusicProgress.Value = status.Duration > 0 ? Math.Min(1, status.Position / status.Duration) : 0;
            MusicPosition.Text = status.Duration > 0 ? FormatTime(status.Position) : "";
            MusicDuration.Text = status.Duration > 0 ? FormatTime(status.Duration) : "";

            if (!_musicVolumeSliding)
            {
                PlaceMusicVolume(status.Volume, status.Muted);
            }

            if (status.Art != _musicArt)
            {
                _musicArt = status.Art;
                MusicArt.Source = Uri.TryCreate(status.Art, UriKind.Absolute, out var art) && art.Scheme == "https"
                    ? new BitmapImage(art) { DecodePixelWidth = 192 }
                    : null;
            }

            MusicArtPlaceholder.Visibility = Shown(MusicArt.Source == null);

            if (listChanged)
            {
                ShowMusicItems(status);
            }
        }

        private static string FormatTime(double seconds)
        {
            var total = Math.Max(0, (int)Math.Floor(seconds));
            var mins = total / 60;
            var secs = total % 60;
            return mins + ":" + (secs < 10 ? "0" + secs : secs.ToString());
        }

        private void ShowMusicItems(MusicStatus status)
        {
            MusicItems.Children.Clear();
            if (status.Items == null || status.Items.Count == 0)
            {
                MusicItemsHeader.Visibility = Visibility.Collapsed;
                return;
            }

            MusicItemsHeading.Text = (_showingPlaylists ? "MY PLAYLISTS" : "SEARCH RESULTS") + " (" + status.Items.Count + ")";
            MusicItemsHeader.Visibility = Visibility.Visible;

            foreach (var item in status.Items)
            {
                var text = new StackPanel { Margin = new Thickness(0, 4, 0, 4) };
                text.Children.Add(new TextBlock { Text = item.Title, Style = (Style)Resources["Label"], TextTrimming = TextTrimming.CharacterEllipsis });
                if (item.Subtitle.Length > 0)
                {
                    text.Children.Add(new TextBlock { Text = item.Subtitle, Style = (Style)Resources["Note"], TextTrimming = TextTrimming.CharacterEllipsis });
                }

                var button = new Button { Style = (Style)Resources["Fold"], Tag = item, Content = text };
                Windows.UI.Xaml.Automation.AutomationProperties.SetName(button, item.Title);
                button.Click += OnMusicItem;
                MusicItems.Children.Add(button);
            }
        }

        // The tiles are toggle buttons; a press here is an action, so none stays lit.
        private static void Unpress(object sender)
        {
            if (sender is ToggleButton tile)
            {
                tile.IsChecked = false;
            }
        }
    }
}
