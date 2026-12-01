using System;
using System.Linq;
using System.Threading.Tasks;
using HandheldOptimiser.PowerService;
using Microsoft.Gaming.XboxGameBar;
using Windows.Storage;
using Windows.System.Power;
using Windows.UI;
using Windows.UI.Core;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Automation;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Controls.Primitives;
using Windows.UI.Xaml.Documents;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Navigation;

namespace HandheldOptimiser.GameBar
{
    /// <summary>
    /// TDP Engine in Game Bar: what it is doing, and buttons for the frame rate and fan curve. A change goes
    /// to whatever the library started for the game; with nothing running, it starts TDP Engine for the
    /// busiest program, which stops itself a minute after the game closes.
    /// </summary>
    public sealed partial class TdpWidget : Page
    {
        // The Ally's highest power limit: Armoury Crate's Turbo plugged in, and on battery.
        private const int PluggedInWatts = 30;
        private const int BatteryWatts = 25;

        private readonly DispatcherTimer _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };

        // The slider's choice is sent once it has stopped moving for this long, not at every step.
        private readonly DispatcherTimer _sliderPause = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
        private bool _loaded;
        private bool _placingSlider;
        private bool _placingBoost;
        private bool _placingAcBoost;
        private bool _placingScreenStats;
        private bool _placingGpuMemory;
        private bool _placingMode;
        private bool _placingController;
        private bool _placingPaddle;
        private bool _placingBatteryCare;
        private bool _placingRadeon;
        private bool _placingFrameRate;
        private bool _placingOverlay;

        // The frame rate slider's stops. In Auto the first is None, no target; in Manual it is Off.
        private static readonly int[] FrameRateStops = { 0, 30, 40, 45, 50, 60, 72, 90, 120 };

        private static readonly (string Action, string Label)[] PaddleChoices =
        {
            (AutoTdpProtocol.PaddleNone, "Off"),
            (AutoTdpProtocol.PaddleOverlay, "Toggle overlay"),
            (AutoTdpProtocol.PaddleMode, "Gamepad / Desktop"),
            (AutoTdpProtocol.PaddleKeyboard, "Touch keyboard"),
            (AutoTdpProtocol.PaddleScreenshot, "Screenshot"),
            (AutoTdpProtocol.PaddleMute, "Mute")
        };

        // The stick colours, each a dot in the widget. The shades are for the screen: softer than the LEDs' own,
        // which are AllyCommands.Rgb's, so the dots sit together on a dark card.
        private static readonly (string Colour, string Name, Color Shade)[] StickColours =
        {
            (AutoTdpProtocol.ColourGreen, "Xbox green", Color.FromArgb(255, 0x10, 0x7C, 0x10)),
            (AutoTdpProtocol.ColourWhite, "White", Color.FromArgb(255, 0xFF, 0xFF, 0xFF)),
            (AutoTdpProtocol.ColourRed, "Red", Color.FromArgb(255, 0xEF, 0x44, 0x44)),
            (AutoTdpProtocol.ColourOrange, "Orange", Color.FromArgb(255, 0xF9, 0x73, 0x16)),
            (AutoTdpProtocol.ColourYellow, "Yellow", Color.FromArgb(255, 0xEA, 0xB3, 0x08)),
            (AutoTdpProtocol.ColourBlue, "Blue", Color.FromArgb(255, 0x3B, 0x82, 0xF6)),
            (AutoTdpProtocol.ColourCyan, "Cyan", Color.FromArgb(255, 0x22, 0xD3, 0xEE)),
            (AutoTdpProtocol.ColourPurple, "Purple", Color.FromArgb(255, 0xA8, 0x55, 0xF7)),
            (AutoTdpProtocol.ColourPink, "Pink", Color.FromArgb(255, 0xEC, 0x48, 0x99))
        };

        // The frame rate is sent once the slider has stopped moving for this long, as the power limit is.
        private readonly DispatcherTimer _frameRatePause = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
        private bool _frameRateSliding;

        // The fan curves and stick LED brightness modes, matching the service protocol.
        private static readonly string[] FanModes =
        {
            AutoTdpProtocol.DynamicFans, AutoTdpProtocol.QuietFans, "", AutoTdpProtocol.CoolFans, AutoTdpProtocol.FullFans
        };
        private static readonly string[] LightingModes =
        {
            AutoTdpProtocol.LightingOff, AutoTdpProtocol.LightingLow, AutoTdpProtocol.LightingMedium, AutoTdpProtocol.LightingHigh, AutoTdpProtocol.LightingBattery
        };

        // The Radeon settings' numbers, each a slider over the range the driver gives.
        private readonly NumberSlider _rsrSharpness;
        private readonly NumberSlider _chillMin;
        private readonly NumberSlider _chillMax;
        private readonly NumberSlider _sharpening;

        // TDP Engine's mode and the last manual choices, from its last answer, kept in the widget's own settings
        // so they are right while TDP Engine is not running, which is most of the time between games.
        private const string ModeSetting = "Mode";
        private const string ManualPowerSetting = "ManualPowerLimit";
        private const string ManualFansSetting = "ManualFans";
        private const string DesktopFansSetting = "DesktopFans";

        // The overlay's size while it was last on, which is the size its switch turns it on at.
        private const string OverlaySizeSetting = "OverlaySize";
        private readonly ApplicationDataContainer _saved = ApplicationData.Current.LocalSettings;
        private string _mode;
        private int _manualPower;
        private string _manualFans;
        private string _desktopFans;
        private string _overlaySize;

        // Whether the player just picked a GPU memory size, which asks to restart.
        private bool _askRestart;
        private bool _sliding;
        private EngineStatus _status = EngineStatus.Off;
        private bool _busy;
        private readonly ColumnNavigation _column;

        public TdpWidget()
        {
            InitializeComponent();
            _column = new ColumnNavigation(PageRows);
            _mode = _saved.Values[ModeSetting] as string ?? AutoTdpProtocol.AutoModeName;
            _manualPower = _saved.Values[ManualPowerSetting] as int? ?? 0;
            _manualFans = _saved.Values[ManualFansSetting] as string;
            _desktopFans = _saved.Values[DesktopFansSetting] as string;
            _overlaySize = _saved.Values[OverlaySizeSetting] as string ?? AutoTdpProtocol.OverlaySmall;
            _timer.Tick += (sender, e) => Refresh();
            _sliderPause.Tick += (sender, e) => SendSlider();
            _frameRatePause.Tick += (sender, e) => SendFrameRate();

            // Build the circular Stick Colour swatch wheel on the 140x140 Canvas.
            foreach (var colour in StickColours)
            {
                var swatch = new ToggleButton
                {
                    Style = (Style)Resources["Swatch"],
                    Tag = colour.Colour,
                    Background = new SolidColorBrush(colour.Shade)
                };
                AutomationProperties.SetName(swatch, colour.Name);
                swatch.Click += OnColour;
                PlaceSwatchOnWheel(swatch, colour.Colour);
                ColourSwatches.Children.Add(swatch);
            }

            foreach (var choice in PaddleChoices)
            {
                PaddleActions.Items.Add(new ComboBoxItem { Content = choice.Label, Tag = choice.Action });
            }

            // The names sent are RadeonState's, which the launcher's --radeon mode knows.
            _rsrSharpness = new NumberSlider(RsrSharpnessSlider, RsrSharpnessValue, "%",
                value => Send(() => EngineClient.SetRadeonValue("rsr-sharpness", value)));
            _chillMin = new NumberSlider(ChillMinSlider, ChillMinValue, " fps",
                value => Send(() => EngineClient.SetRadeonValue("chill-min", value)));
            _chillMax = new NumberSlider(ChillMaxSlider, ChillMaxValue, " fps",
                value => Send(() => EngineClient.SetRadeonValue("chill-max", value)));
            _sharpening = new NumberSlider(SharpeningSlider, SharpeningValue, "%",
                value => Send(() => EngineClient.SetRadeonValue("sharpening-strength", value)));
            Loaded += (sender, e) =>
            {
                _loaded = true;
                PowerManager.PowerSupplyStatusChanged += OnPowerSupply;
                ShowPowerSupply();
                Show(_status);
                UpdatePolling();
            };
            Unloaded += (sender, e) =>
            {
                _loaded = false;
                if (_widget != null)
                {
                    _widget.VisibleChanged -= OnVisibleChanged;
                }

                if (_musicStartCancel != null)
                {
                    _musicStartCancel.Cancel();
                    _musicStartCancel.Dispose();
                    _musicStartCancel = null;
                }

                PowerManager.PowerSupplyStatusChanged -= OnPowerSupply;
                _timer.Stop();
                _musicTimer.Stop();
                if (_sliding)
                {
                    _sliderPause.Stop();
                    SendSlider();
                }

                if (_frameRateSliding)
                {
                    SendFrameRate();
                }

                _rsrSharpness.Flush();
                _chillMin.Flush();
                _chillMax.Flush();
                _sharpening.Flush();
                FlushMusicVolume();
            };
        }

        private void OnPageKey(object sender, Windows.UI.Xaml.Input.KeyRoutedEventArgs e) => _column.OnKey(sender, e);

        // Game Bar keeps the widget loaded after it closes, so without this it would ask TDP Engine every two
        // seconds for as long as the player is signed in. Null when opened on its own, outside Game Bar.
        private XboxGameBarWidget _widget;

        protected override void OnNavigatedTo(NavigationEventArgs e)
        {
            _widget = e.Parameter as XboxGameBarWidget;
            if (_widget != null)
            {
                _widget.VisibleChanged += OnVisibleChanged;
            }
        }

        protected override void OnNavigatedFrom(NavigationEventArgs e)
        {
            if (_widget != null)
            {
                _widget.VisibleChanged -= OnVisibleChanged;
                _widget = null;
            }
        }

        /// <summary>Game Bar may say so on another thread, and the timer belongs to the window's.</summary>
        private async void OnVisibleChanged(XboxGameBarWidget sender, object args)
        {
            try
            {
                await Dispatcher.RunAsync(CoreDispatcherPriority.Normal, UpdatePolling);
            }
            catch
            {
            }
        }

        private bool _refreshing;

        /// <summary>
        /// Asks TDP Engine for news only while the widget can be seen: Game Bar is open, or the widget is
        /// pinned over the game. Shown again, it asks at once rather than showing stale readings.
        /// </summary>
        private void UpdatePolling()
        {
            if (_loaded && (_widget == null || _widget.Visible))
            {
                if (!_timer.IsEnabled)
                {
                    Refresh();
                    _timer.Start();
                }
            }
            else
            {
                _timer.Stop();
            }

            UpdateMusicPolling();
        }

        private async void Refresh()
        {
            if (_busy || _refreshing || Moving)
            {
                return;
            }

            _refreshing = true;
            try
            {
                var status = await Task.Run(() => EngineClient.Status());
                if (_loaded && !_busy && !Moving)
                {
                    Show(status);
                }
            }
            catch
            {
            }
            finally
            {
                _refreshing = false;
            }
        }

        /// <summary>True while the player moves any slider and the choice is not sent yet.</summary>
        private bool Moving => _sliding || _frameRateSliding
            || _rsrSharpness.Moving || _chillMin.Moving || _chillMax.Moving || _sharpening.Moving;

        private void OnFrameRateSlider(object sender, RangeBaseValueChangedEventArgs e)
        {
            if (!_loaded || _placingFrameRate)
            {
                return;
            }

            // Held back until it stops, so a sweep from None to 60 is one change rather than four.
            _frameRateSliding = true;
            FrameRateValue.Text = FrameRateName(SliderFrameRate, running: true);
            UpdateSummary(_status);
            _frameRatePause.Stop();
            _frameRatePause.Start();
        }

        private int SliderFrameRate => FrameRateStops[Math.Max(0, Math.Min(FrameRateStops.Length - 1, (int)Math.Round(FrameRateSlider.Value)))];

        // In Auto only the frame rate is sent: TDP Engine picks the rest, and 0 is None, not off. Stopped,
        // the slider rests on None, so None is reached by moving off it and back within the pause.
        private void SendFrameRate()
        {
            _frameRatePause.Stop();
            _frameRateSliding = false;
            var target = SliderFrameRate;
            if (_status.Running && target == CurrentFps)
            {
                Show(_status);
                return;
            }

            if (Auto)
            {
                Change(target, 0, null, start: true);
            }
            else
            {
                Change(target, CurrentPower, CurrentFans);
            }
        }

        /// <summary>What the frame rate stop says: a number, None in Auto, Off in Manual or while TDP Engine is stopped.</summary>
        private string FrameRateName(int fps, bool running) =>
            fps > 0 ? fps + " fps" : running && Auto ? "None" : "Off";

        private void OnMode(object sender, RoutedEventArgs e)
        {
            // Set from TDP Engine's answer, not by the player: nothing to send.
            if (_placingMode)
            {
                return;
            }

            var mode = ModeSwitch.IsOn ? AutoTdpProtocol.AutoModeName : AutoTdpProtocol.ManualMode;
            Send(() => EngineClient.SetMode(mode));
        }

        /// <summary>Auto unless TDP Engine said Manual. Kept from its last answer while it is not running.</summary>
        private bool Auto => _mode != AutoTdpProtocol.ManualMode;

        private void OnPowerLimit(object sender, RoutedEventArgs e)
        {
            _sliderPause.Stop();
            _sliding = false;
            Change(CurrentFps, int.Parse((string)((FrameworkElement)sender).Tag), CurrentFans);
        }

        private void OnPowerSlider(object sender, RangeBaseValueChangedEventArgs e)
        {
            if (!_loaded || _placingSlider)
            {
                return;
            }

            // Held back until it stops, so a sweep from 7 to 30 W is one change rather than twenty.
            _sliding = true;
            var watts = (int)e.NewValue;
            PresetSilent.IsChecked = watts == 10;
            PresetBalanced.IsChecked = watts == 15;
            PresetTurbo.IsChecked = watts == 25;
            AutoPower.IsChecked = false;
            PowerValue.Text = watts + " W";
            UpdateSummary(_status);
            _sliderPause.Stop();
            _sliderPause.Start();
        }

        private async void OnPowerSupply(object sender, object e)
        {
            try
            {
                await Dispatcher.RunAsync(CoreDispatcherPriority.Normal, ShowPowerSupply);
            }
            catch
            {
            }
        }

        /// <summary>The slider's top for the charger as it is now; unplugged above the battery's top, the limit comes down to it.</summary>
        private void ShowPowerSupply()
        {
            var top = PowerManager.PowerSupplyStatus == PowerSupplyStatus.NotPresent ? BatteryWatts : PluggedInWatts;
            if ((int)PowerSlider.Maximum == top)
            {
                return;
            }

            // Lowering the top moves the thumb down with it, which is not the player's choice.
            _placingSlider = true;
            PowerSlider.Maximum = top;
            _placingSlider = false;
            PowerMax.Text = top + " W";

            if (CurrentPower > top)
            {
                _sliderPause.Stop();
                _sliding = false;
                Change(CurrentFps, top, CurrentFans);
            }
            else if (_sliding)
            {
                // Mid-move, the thumb may have come down with the top.
                PowerValue.Text = (int)PowerSlider.Value + " W";
            }
        }

        private void SendSlider()
        {
            _sliderPause.Stop();
            _sliding = false;
            Change(CurrentFps, (int)PowerSlider.Value, CurrentFans);
        }

        private void OnControllerMode(object sender, RoutedEventArgs e)
        {
            // Set from TDP Engine's answer, not by the player: nothing to send.
            if (_placingController)
            {
                return;
            }

            var mode = ControllerSwitch.IsOn ? AutoTdpProtocol.GamepadMode : AutoTdpProtocol.DesktopMode;
            Send(() => EngineClient.SetControllerMode(mode));
        }

        private void OnPaddlePicked(object sender, object e)
        {
            if (_placingPaddle || !(PaddleActions.SelectedItem is ComboBoxItem item) || !(item.Tag is string action)
                || action == (_status.PaddleAction ?? AutoTdpProtocol.PaddleNone))
            {
                return;
            }

            Send(() => EngineClient.SetPaddle(action));
        }

        private void OnPaddleKey(object sender, Windows.UI.Xaml.Input.KeyRoutedEventArgs e)
        {
            if (PaddleActions.IsDropDownOpen)
            {
                return;
            }

            OnGpuMemoryKey(sender, e);
        }

        private void OnBatteryCare(object sender, RoutedEventArgs e)
        {
            if (_placingBatteryCare)
            {
                return;
            }

            var on = BatteryCareSwitch.IsOn;
            Send(() => EngineClient.SetBatteryCare(on));
        }

        /// <summary>A Radeon setting, named by the switch's Tag. TDP Engine runs the change as the player and answers with them all.</summary>
        private void OnRadeon(object sender, RoutedEventArgs e)
        {
            // Set from TDP Engine's answer, not by the player: nothing to send.
            if (_placingRadeon)
            {
                return;
            }

            var toggle = (ToggleSwitch)sender;
            var feature = (string)toggle.Tag;
            var on = toggle.IsOn;
            Send(() => EngineClient.SetRadeon(feature, on));
        }

        private void OnCpuBoostPicked(object sender, object e)
        {
            var current = _status.CpuBoostMode ?? (_status.CpuBoost == true ? AutoTdpProtocol.BoostAggressive : AutoTdpProtocol.BoostOff);
            if (_placingBoost || !(BoostModeList.SelectedItem is ComboBoxItem item) || !(item.Tag is string mode)
                || (_status.Reachable && mode == current))
            {
                return;
            }

            Send(() => EngineClient.SetCpuBoostMode(mode));
        }

        private void OnBoostKey(object sender, Windows.UI.Xaml.Input.KeyRoutedEventArgs e)
        {
            if (BoostModeList.IsDropDownOpen)
            {
                return;
            }

            OnGpuMemoryKey(sender, e);
        }

        private void OnAcBoost(object sender, RoutedEventArgs e)
        {
            if (_placingAcBoost)
            {
                return;
            }

            var allow = AcBoostSwitch.IsOn;
            Send(() => EngineClient.SetAcBoostBursts(allow));
        }

        private void OnScreenStats(object sender, RoutedEventArgs e)
        {
            // Set from TDP Engine's answer, not by the player: nothing to send.
            if (_placingScreenStats)
            {
                return;
            }

            var on = ScreenStatsSwitch.IsOn;
            Send(() => EngineClient.SetScreenStats(on));
        }

        private void OnFanCurve(object sender, RoutedEventArgs e)
        {
            var fans = (string)((FrameworkElement)sender).Tag;
            Check(FanButtons, fans);
            if (Auto)
            {
                _desktopFans = string.IsNullOrEmpty(fans) ? null : fans;
                _saved.Values[DesktopFansSetting] = _desktopFans;
                UpdateSummary(_status);
                Send(() => EngineClient.SetDesktopFans(fans));
            }
            else
            {
                Change(CurrentFps, CurrentPower, fans);
            }
        }

        private void OnLighting(object sender, RoutedEventArgs e)
        {
            var lighting = (string)((FrameworkElement)sender).Tag;
            Check(LightingButtons, lighting);
            LightingValue.Text = "";
            Send(() => EngineClient.SetLighting(lighting));
        }

        private static void PlaceSwatchOnWheel(ToggleButton swatch, string colour)
        {
            const double center = 70;
            const double halfSwatch = 16;
            const double radius = 48;

            if (colour == AutoTdpProtocol.ColourWhite)
            {
                Canvas.SetLeft(swatch, center - halfSwatch);
                Canvas.SetTop(swatch, center - halfSwatch);
                return;
            }

            double degrees;
            switch (colour)
            {
                case AutoTdpProtocol.ColourRed: degrees = -90; break;
                case AutoTdpProtocol.ColourOrange: degrees = -45; break;
                case AutoTdpProtocol.ColourYellow: degrees = 0; break;
                case AutoTdpProtocol.ColourGreen: degrees = 45; break;
                case AutoTdpProtocol.ColourCyan: degrees = 90; break;
                case AutoTdpProtocol.ColourBlue: degrees = 135; break;
                case AutoTdpProtocol.ColourPurple: degrees = 180; break;
                default: degrees = 225; break;
            }

            var rad = degrees * Math.PI / 180.0;
            Canvas.SetLeft(swatch, center + radius * Math.Cos(rad) - halfSwatch);
            Canvas.SetTop(swatch, center + radius * Math.Sin(rad) - halfSwatch);
        }

        /// <summary>A stick colour's dot. The ring moves to it at once, and TDP Engine's answer confirms it.</summary>
        private void OnColour(object sender, RoutedEventArgs e)
        {
            var colour = (string)((FrameworkElement)sender).Tag;
            ShowColour(colour);
            Send(() => EngineClient.SetLightingColour(colour));
        }

        /// <summary>The ring on the dot of this colour, and the colour's name beside the label.</summary>
        private void ShowColour(string colour)
        {
            Check(ColourSwatches, colour);
            ColourValue.Text = StickColours.FirstOrDefault(c => c.Colour == colour).Name ?? "";
        }

        /// <summary>The overlay's switch: on at the size it had last, or off.</summary>
        private void OnOverlay(object sender, RoutedEventArgs e)
        {
            // Set from TDP Engine's answer, not by the player: nothing to send.
            if (_placingOverlay)
            {
                return;
            }

            var level = OverlaySwitch.IsOn ? _overlaySize : AutoTdpProtocol.OverlayOff;
            Send(() => EngineClient.SetOverlay(level, null, null));
        }

        private void OnOverlaySize(object sender, RoutedEventArgs e)
        {
            var level = (string)((FrameworkElement)sender).Tag;
            Send(() => EngineClient.SetOverlay(level, null, null));
        }

        private void OnOverlayCorner(object sender, RoutedEventArgs e)
        {
            var corner = (string)((FrameworkElement)sender).Tag;
            Send(() => EngineClient.SetOverlay(null, corner, null));
        }

        private void OnOverlayLayout(object sender, RoutedEventArgs e)
        {
            var layout = (string)((FrameworkElement)sender).Tag;
            Send(() => EngineClient.SetOverlay(null, null, layout));
        }

        /// <summary>
        /// While TDP Engine runs, every answer carries the GPU memory. Stopped, the list shows the sizes from
        /// the last answer, and opening it asks again, starting TDP Engine, so they are current.
        /// </summary>
        private void OnGpuMemoryOpened(object sender, object e)
        {
            if (!_status.Reachable)
            {
                Send(() => EngineClient.GpuMemory());
            }
        }

        private void OnGpuMemoryPicked(object sender, object e)
        {
            // Closed on the size it already had: nothing to send.
            if (_placingGpuMemory || !(GpuMemorySizes.SelectedItem is ComboBoxItem item) || !(item.Tag is int size)
                || size == (_status.GpuMemoryNext ?? _status.GpuMemoryNow))
            {
                return;
            }

            _askRestart = true;
            Send(() => EngineClient.SetGpuMemory(size));
        }

        /// <summary>Up and down on the closed box move to the next control, as everywhere else in the widget, instead of changing the size.</summary>
        private void OnGpuMemoryKey(object sender, Windows.UI.Xaml.Input.KeyRoutedEventArgs e)
        {
            if (GpuMemorySizes.IsDropDownOpen)
            {
                return;
            }

            var direction = e.Key == Windows.System.VirtualKey.Up || e.Key == Windows.System.VirtualKey.GamepadDPadUp
                ? Windows.UI.Xaml.Input.FocusNavigationDirection.Up
                : e.Key == Windows.System.VirtualKey.Down || e.Key == Windows.System.VirtualKey.GamepadDPadDown
                    ? Windows.UI.Xaml.Input.FocusNavigationDirection.Down
                    : Windows.UI.Xaml.Input.FocusNavigationDirection.None;

            if (direction != Windows.UI.Xaml.Input.FocusNavigationDirection.None)
            {
                Windows.UI.Xaml.Input.FocusManager.TryMoveFocus(direction);
                e.Handled = true;
            }
        }

        private void OnGpuMemoryRestart(object sender, RoutedEventArgs e)
        {
            ((ToggleButton)sender).IsChecked = false;
            Send(() => EngineClient.Restart());
        }

        private void OnGpuMemoryLater(object sender, RoutedEventArgs e)
        {
            ((ToggleButton)sender).IsChecked = false;
            _askRestart = false;
            GpuMemoryRestart.Visibility = Visibility.Collapsed;
        }

        /// <summary>The GPU memory row: what Windows has, what waits for a restart, and the sizes to pick from.</summary>
        private void ShowGpuMemory(EngineStatus status)
        {
            // An answer that says it cannot be set hides the row. No answer at all leaves it as it was.
            if (!status.Reachable)
            {
                return;
            }

            var offered = status.GpuMemoryOffered;
            GpuMemoryRow.Visibility = offered.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (offered.Length == 0)
            {
                return;
            }

            // The list shows the size from the next restart; while one waits, the line under the name says what Windows has now.
            GpuMemoryNote.Text = status.GpuMemoryNext != null && status.GpuMemoryNow is int now ? SizeName(now) + " until restart" : "";
            GpuMemoryNote.Visibility = GpuMemoryNote.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

            _placingGpuMemory = true;
            if (GpuMemorySizes.Items.Count != offered.Length)
            {
                GpuMemorySizes.Items.Clear();
                foreach (var size in offered)
                {
                    GpuMemorySizes.Items.Add(new ComboBoxItem { Content = SizeName(size), Tag = size });
                }
            }

            var shown = status.GpuMemoryNext ?? status.GpuMemoryNow;
            GpuMemorySizes.SelectedItem = GpuMemorySizes.Items.OfType<ComboBoxItem>().FirstOrDefault(i => i.Tag is int size && size == shown);
            _placingGpuMemory = false;

            // Asked only after the player picks a size, and gone once nothing waits.
            var asking = _askRestart && status.GpuMemoryNext != null && status.Error == null;
            GpuMemoryRestart.Visibility = asking ? Visibility.Visible : Visibility.Collapsed;
            if (asking)
            {
                GpuMemoryQuestion.Text = "Restart now to use " + SizeName(status.GpuMemoryNext.Value) + "?";
            }
        }

        private static string SizeName(int size) => size == 0 ? "Auto" : size + " GB";

        /// <summary>Sends one change on a background thread, shows the answer, and ignores presses meanwhile.</summary>
        private async void Send(Func<EngineStatus> change)
        {
            if (_busy)
            {
                Show(_status);
                return;
            }

            _busy = true;
            ShowBusy("Applying…");
            try
            {
                var status = await Task.Run(change);
                if (_loaded)
                {
                    Show(status);
                }
            }
            catch
            {
            }
            finally
            {
                _busy = false;
            }
        }

        private int CurrentFps => _status.Running ? _status.TargetFps : 0;

        // With nothing running, Manual offers what was chosen in it last.
        private int CurrentPower => _status.Running ? _status.PowerLimit : _manualPower;

        private string CurrentFans => _status.Running ? _status.FanCurve : _manualFans;

        private async void Change(int targetFps, int powerLimit, string fanCurve, bool start = false)
        {
            if (_busy)
            {
                Show(_status);
                return;
            }

            _busy = true;
            ShowBusy(_status.Running ? "Applying…" : "Starting TDP Engine…");
            try
            {
                var status = await Task.Run(() => EngineClient.Update(targetFps, powerLimit, fanCurve, start));
                if (_loaded)
                {
                    Show(status);
                }
            }
            catch
            {
            }
            finally
            {
                _busy = false;
            }
        }

        private void Show(EngineStatus status)
        {
            _status = status;
            if (status.Reachable && status.Mode != null)
            {
                _mode = status.Mode;
                _manualPower = status.ManualPowerLimit;
                _manualFans = status.ManualFans;
                _desktopFans = status.DesktopFans;
                _saved.Values[ModeSetting] = _mode;
                _saved.Values[ManualPowerSetting] = _manualPower;
                _saved.Values[ManualFansSetting] = _manualFans;
                _saved.Values[DesktopFansSetting] = _desktopFans;
            }

            // Auto hides what TDP Engine picks itself (the power limit) and keeps the fan curve visible for desktop control.
            var manual = Auto ? Visibility.Collapsed : Visibility.Visible;
            _placingMode = true;
            ModeSwitch.IsOn = Auto;
            _placingMode = false;
            ModeNote.Text = Auto ? "Scales power and fans automatically" : "You set power and fans";
            PowerLabel.Visibility = manual;
            PowerPresetsRow.Visibility = manual;
            PowerRow.Visibility = manual;
            FanRow.Visibility = Visibility.Visible;
            FanNote.Visibility = Shown(Auto);
            FrameRateLowest.Text = Auto ? "None" : "Off";

            ShowFrameRate(status);
            ShowPower(CurrentPower);
            Check(FanButtons, (Auto ? _desktopFans : CurrentFans) ?? "");

            // The controller is TDP Engine's only while it replaces Armoury Crate. A switch has no "not known",
            // so while the mode is not known it shows off and a line under its name says so.
            ControllerRow.Visibility = status.Replacing ? Visibility.Visible : Visibility.Collapsed;
            _placingController = true;
            ControllerSwitch.IsOn = status.ControllerMode == AutoTdpProtocol.GamepadMode;
            _placingController = false;
            ControllerNote.Visibility = Shown(status.ControllerMode != AutoTdpProtocol.GamepadMode
                && status.ControllerMode != AutoTdpProtocol.DesktopMode);
            _placingPaddle = true;
            var paddle = status.PaddleAction ?? AutoTdpProtocol.PaddleNone;
            PaddleActions.SelectedItem = PaddleActions.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == paddle);
            _placingPaddle = false;
            Check(LightingButtons, status.ControllerLighting ?? "");
            LightingValue.Text = status.ControllerLighting == null ? "Not set" : "";

            ShowColour(status.LightingColour ?? AutoTdpProtocol.ColourGreen);

            ShowBoost(status.CpuBoostMode, status.CpuBoost);
            if (status.Reachable)
            {
                AcBoostRow.Visibility = Visibility.Visible;
                _placingAcBoost = true;
                AcBoostSwitch.IsOn = status.AcBoostBursts;
                _placingAcBoost = false;
                _placingBatteryCare = true;
                ShowSwitch(BatteryCareRow, BatteryCareSwitch, status.BatteryCare);
                _placingBatteryCare = false;
            }
            ShowRadeon(status);
            ShowOverlay(status.OverlayLevel ?? AutoTdpProtocol.OverlayOff);
            Check(OverlayCorners, status.OverlayCorner ?? "");
            Check(OverlayLayouts, status.OverlayLayout ?? "");
            _placingScreenStats = true;
            ScreenStatsSwitch.IsOn = status.ScreenStats;
            _placingScreenStats = false;
            ShowGpuMemory(status);
            UpdateSummary(status);

            // The readouts only mean something while the engine runs, so the state line stands alone otherwise.
            var readouts = status.Running && status.Error == null;
            ReadoutsDivider.Visibility = readouts ? Visibility.Visible : Visibility.Collapsed;
            Readouts.Visibility = readouts ? Visibility.Visible : Visibility.Collapsed;

            // A hairline between the readouts and the line under them, and none when it stands alone.
            StateLine.BorderThickness = new Thickness(0, readouts ? 1 : 0, 0, 0);

            if (status.Error != null)
            {
                SetState("", status.Error);
                return;
            }

            if (!status.Running)
            {
                SetState("Off", Auto ? ". Move the frame rate slider to start it." : ". Choose a frame rate, power limit or fan setting to start it.");
                return;
            }

            // With fans only, TDP Engine leaves the power limit to the Ally's power mode, which Armoury Crate sets
            // unless TDP Engine is replacing it, so there is no wattage of TDP Engine's to show.
            SetReadout(WattsValue, WattsUnit, " W", status.Watts?.ToString() ?? "Auto", status.Watts != null);
            SetReadout(FpsValue, FpsUnit, " FPS", status.Fps is double fps ? Math.Round(fps).ToString() : "?", status.Fps != null);
            SetReadout(TemperatureValue, TemperatureUnit, " °C", status.Temperature?.ToString() ?? "?", status.Temperature != null);

            if (Auto)
            {
                // The readouts, the frame rate slider and the boost switch already say all of it, so no line:
                // the player had it removed on 2026-11-11 to save the height.
                StateLine.Visibility = Visibility.Collapsed;
            }
            else if (status.Watts == null)
            {
                SetState(status.FanCurve == AutoTdpProtocol.DynamicFans ? "Fans controlled automatically" : FanName(status.FanCurve) + " fans",
                    ". Power controlled automatically.");
            }
            else if (status.State == AutoTdpProtocol.FixedState)
            {
                SetState("Fixed power", ". Held at " + status.Watts + " W.");
            }
            else
            {
                Explain(status.State, status.TargetFps);

                // The state line is the only place that says the tile is a ceiling here rather than a fixed limit.
                if (status.PowerLimit > 0)
                {
                    StateDetail.Text += " Using up to " + status.PowerLimit + " W.";
                }
            }
        }

        /// <summary>
        /// The overlay's switch and, while it is on, its size. The size it had last is kept for the next time
        /// the switch turns it on, in the widget's own settings as TDP Engine's answer has only the size in use.
        /// </summary>
        private void ShowOverlay(string level)
        {
            var on = level != AutoTdpProtocol.OverlayOff;
            if (on && level != _overlaySize)
            {
                _overlaySize = level;
                _saved.Values[OverlaySizeSetting] = level;
            }

            _placingOverlay = true;
            OverlaySwitch.IsOn = on;
            _placingOverlay = false;
            OverlayOptions.Visibility = Shown(on);
            Check(OverlaySizes, _overlaySize);
        }

        /// <summary>
        /// The frame rate slider at the target in force, left alone while the player moves it. Stopped, it rests
        /// on the first stop and says Off.
        /// </summary>
        private void ShowFrameRate(EngineStatus status)
        {
            if (_frameRateSliding)
            {
                return;
            }

            var fps = CurrentFps;
            var stop = Array.IndexOf(FrameRateStops, fps);
            if (stop < 0)
            {
                // A target from elsewhere that is not one of the stops: the nearest stop below it.
                stop = FrameRateStops.Count(s => s <= fps) - 1;
            }

            _placingFrameRate = true;
            FrameRateSlider.Value = Math.Max(0, stop);
            _placingFrameRate = false;
            FrameRateValue.Text = FrameRateName(fps, status.Running);
        }

        /// <summary>Updates the 2x2 TDP Engine Stats card at the top of the widget.</summary>
        private void UpdateSummary(EngineStatus status)
        {
            if (Auto)
            {
                SummaryTdp.Text = status.Running && status.Watts.HasValue ? "Auto (" + status.Watts.Value + " W)" : "Auto TDP";
            }
            else
            {
                var watts = _sliding ? (int)Math.Round(PowerSlider.Value) : CurrentPower;
                switch (watts)
                {
                    case 10: SummaryTdp.Text = "10 W (Silent)"; break;
                    case 15: SummaryTdp.Text = "15 W (Balanced)"; break;
                    case 25: SummaryTdp.Text = "25 W (Turbo)"; break;
                    case 0: SummaryTdp.Text = "Auto Range"; break;
                    default: SummaryTdp.Text = watts + " W (Custom)"; break;
                }
            }

            var fps = _frameRateSliding ? SliderFrameRate : CurrentFps;
            SummaryFps.Text = fps > 0 ? fps + " FPS" : "Unlocked";

            SummaryFan.Text = Auto
                ? FanName(_desktopFans ?? "") + " (Desktop)"
                : FanName(CurrentFans ?? "");

            var boost = status.CpuBoostMode ?? (status.CpuBoost == true ? AutoTdpProtocol.BoostAggressive : AutoTdpProtocol.BoostOff);
            if (boost == AutoTdpProtocol.BoostEfficient)
            {
                SummaryCpu.Text = "Efficient";
                SummaryCpu.Foreground = (Brush)Resources["AccentBright"];
            }
            else if (boost == AutoTdpProtocol.BoostAggressive)
            {
                SummaryCpu.Text = "Aggressive";
                SummaryCpu.Foreground = (Brush)Resources["AccentBright"];
            }
            else
            {
                SummaryCpu.Text = "Off";
                SummaryCpu.Foreground = (Brush)Resources["Muted"];
            }
        }

        /// <summary>Auto lit, or the matching preset and slider at the limit in force. The slider stays where it was under Auto.</summary>
        private void ShowPower(int powerLimit)
        {
            if (_sliding)
            {
                return;
            }

            PresetSilent.IsChecked = powerLimit == 10;
            PresetBalanced.IsChecked = powerLimit == 15;
            PresetTurbo.IsChecked = powerLimit == 25;
            AutoPower.IsChecked = powerLimit == 0;
            PowerValue.Text = powerLimit == 0 ? "Auto" : powerLimit + " W";
            if (powerLimit > 0 && (int)PowerSlider.Value != powerLimit)
            {
                _placingSlider = true;
                PowerSlider.Value = powerLimit;
                _placingSlider = false;
            }
        }

        /// <summary>
        /// The boost mode as TDP Engine reports it. While TDP Engine is not running it defaults cleanly so
        /// picking a mode still starts TDP Engine.
        /// </summary>
        private void ShowBoost(string mode, bool? on)
        {
            var resolved = mode ?? (on == true ? AutoTdpProtocol.BoostAggressive : AutoTdpProtocol.BoostOff);
            _placingBoost = true;
            BoostModeList.SelectedItem = BoostModeList.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == resolved);
            _placingBoost = false;
            BoostNote.Text = on == null && mode == null
                ? "Not known while TDP Engine is off"
                : resolved == AutoTdpProtocol.BoostEfficient
                    ? "Saves watts for the iGPU without stutter"
                    : resolved == AutoTdpProtocol.BoostAggressive
                        ? "Fastest bursts, more heat"
                        : "Caps clocks at base; coolest and quietest";
        }

        /// <summary>
        /// The Radeon settings as TDP Engine last read them. Each row is hidden until it is known, and where the
        /// driver does not offer it, and the card with them when none is offered. A setting's slider shows while it
        /// is on. With no answer at all they stay as they were.
        /// </summary>
        private void ShowRadeon(EngineStatus status)
        {
            if (!status.Reachable)
            {
                return;
            }

            _placingRadeon = true;
            ShowSwitch(RsrRow, RsrSwitch, status.Rsr);
            ShowSwitch(AfmfRow, AfmfSwitch, status.Afmf);
            ShowSwitch(AntiLagRow, AntiLagSwitch, status.AntiLag);
            ShowSwitch(ChillRow, ChillSwitch, status.Chill);
            ShowSwitch(SharpeningRow, SharpeningSwitch, status.Sharpening);
            ShowSwitch(FreeSyncRow, FreeSyncSwitch, status.FreeSync);
            ShowSwitch(VariBrightRow, VariBrightSwitch, status.VariBright);
            _placingRadeon = false;

            RsrSharpnessPanel.Visibility = Shown(status.Rsr == true && status.RsrSharpness != null);
            _rsrSharpness.Show(status.RsrSharpness, status.RsrSharpnessRange);
            ChillPanel.Visibility = Shown(status.Chill == true && status.ChillMin != null && status.ChillMax != null);
            _chillMin.Show(status.ChillMin, status.ChillRange);
            _chillMax.Show(status.ChillMax, status.ChillRange);
            SharpeningPanel.Visibility = Shown(status.Sharpening == true && status.SharpeningStrength != null);
            _sharpening.Show(status.SharpeningStrength, status.SharpeningRange);

            RadeonCard.Visibility = Shown(status.Rsr != null || status.Afmf != null || status.AntiLag != null
                || status.Chill != null || status.Sharpening != null || status.FreeSync != null || status.VariBright != null);
        }

        /// <summary>
        /// Folds a card open or shut: Performance and Power, Hardware and Input, Graphics and Upscaling, and Overlay.
        /// The header button's Tag names the card's body. Each starts open: the player tried them all shut on
        /// 2026-11-14 and asked for open, with folding still there for those who want it.
        /// </summary>
        private void OnFold(object sender, RoutedEventArgs e)
        {
            if (sender is Button fold && fold.Tag is string name && FindName(name) is FrameworkElement body)
            {
                var open = body.Visibility != Visibility.Visible;
                body.Visibility = Shown(open);
                if (fold.Content is Grid header)
                {
                    // Shut, the header is all there is of the card, so it sits in the middle of it.
                    header.Margin = new Thickness(0, 0, 0, open ? 4 : 3);
                    if (header.Children.Count > 1 && header.Children[1] is TextBlock chevron)
                    {
                        chevron.Text = open ? "\uE70E" : "\uE70D";
                    }
                }

                if (ReferenceEquals(body, MusicBody))
                {
                    UpdateMusicPolling();
                }
            }
        }

        private static void ShowSwitch(FrameworkElement row, ToggleSwitch toggle, bool? on)
        {
            row.Visibility = Shown(on != null);
            toggle.IsOn = on == true;
        }

        private static Visibility Shown(bool shown) => shown ? Visibility.Visible : Visibility.Collapsed;

        /// <summary>A readout's number, with its unit hidden when the value is a word such as Auto.</summary>
        private static void SetReadout(Run value, Run unit, string unitText, string text, bool known)
        {
            value.Text = text;
            unit.Text = known ? unitText : "";
        }

        /// <summary>The line under the readouts, or in their place: the state's name, then the rest of the sentence.</summary>
        private void SetState(string name, string detail)
        {
            StateName.Text = name;
            StateDetail.Text = detail;
            StateLine.Visibility = Visibility.Visible;
        }

        /// <summary>
        /// Says a change is on its way, where the line is already showing. Where it is not, the change takes a
        /// moment and a line that came and went would move every card under it.
        /// </summary>
        private void ShowBusy(string text)
        {
            if (StateLine.Visibility == Visibility.Visible)
            {
                SetState("", text);
            }
        }

        private static void Check(Panel row, string tag)
        {
            foreach (var button in row.Children.OfType<ToggleButton>())
            {
                button.IsChecked = (string)button.Tag == tag;
            }
        }

        private static string FanName(string fans)
        {
            switch (fans)
            {
                case AutoTdpProtocol.QuietFans: return "Quiet";
                case AutoTdpProtocol.CoolFans: return "Cool";
                case AutoTdpProtocol.FullFans: return "Max";
                case AutoTdpProtocol.DynamicFans: return "Auto";
                default: return "Default";
            }
        }

        /// <summary>The service's state names, from AutoTdpState in AutoTdpProtocol.Names.cs.</summary>
        private void Explain(string state, int targetFps)
        {
            switch (state)
            {
                case nameof(AutoTdpState.Holding): SetState("Holding", ". " + targetFps + " fps at the lowest power it can."); break;
                case nameof(AutoTdpState.Raising): SetState("Raising power", ". Below " + targetFps + " fps."); break;
                case nameof(AutoTdpState.Lowering): SetState("Lowering power", ". Above " + targetFps + " fps, so it can use less."); break;
                case nameof(AutoTdpState.AtMaximum): SetState("At the power limit", ". Cannot reach " + targetFps + " fps. Try lower game settings."); break;
                case nameof(AutoTdpState.NoGain): SetState("No gain from more power", ". It would not raise the frame rate."); break;
                case nameof(AutoTdpState.TooHot): SetState("Too hot", ". At the temperature limit, so power is lowered."); break;
                case nameof(AutoTdpState.Waiting): SetState("Waiting", ". Waiting for the game."); break;
                default: SetState("Checking", ". Watching the result of the change."); break;
            }
        }
    }
}
