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

        private const string TabIdPower = "power";
        private const string TabIdGraphics = "graphics";
        private const string TabIdOverlay = "overlay";
        private const string TabIdHardware = "hardware";
        private const string TabIdMusic = "music";
        private string _activeTab = TabIdPower;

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
        private static readonly string[] CpuBoostModes =
        {
            AutoTdpProtocol.BoostOff, AutoTdpProtocol.BoostEfficient, AutoTdpProtocol.BoostAggressive
        };
        private static readonly string[] CpuBoostNames = { "Off", "Efficient", "Aggressive" };

        private readonly StepSlider _cpuBoost;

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

            // Build the 1-row Stick Colour swatch strip.
            for (var i = 0; i < StickColours.Length; i++)
            {
                var colour = StickColours[i];
                var swatch = new ToggleButton
                {
                    Style = (Style)Resources["Swatch"],
                    Tag = colour.Colour,
                    Background = new SolidColorBrush(colour.Shade)
                };
                AutomationProperties.SetName(swatch, colour.Name);
                swatch.Click += OnColour;
                Grid.SetColumn(swatch, i);
                ColourSwatches.Children.Add(swatch);
            }

            foreach (var choice in PaddleChoices)
            {
                PaddleActions.Items.Add(new ComboBoxItem { Content = choice.Label, Tag = choice.Action });
            }

            // The names sent are RadeonState's, which the launcher's --radeon mode knows.
            _cpuBoost = new StepSlider(BoostSlider, BoostValue, CpuBoostModes, CpuBoostNames,
                mode => Send(() => EngineClient.SetCpuBoostMode(mode)));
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
                    _widget.RequestedOpacityChanged -= OnRequestedOpacityChanged;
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

                _cpuBoost.Flush();
                _rsrSharpness.Flush();
                _chillMin.Flush();
                _chillMax.Flush();
                _sharpening.Flush();
                FlushBrightness();
                FlushMusicVolume();
            };
        }

        private void OnPageKey(object sender, Windows.UI.Xaml.Input.KeyRoutedEventArgs e)
        {
            if (e.Key == Windows.System.VirtualKey.GamepadLeftShoulder || e.Key == Windows.System.VirtualKey.GamepadRightShoulder)
            {
                CycleTab(e.Key == Windows.System.VirtualKey.GamepadRightShoulder ? 1 : -1);
                e.Handled = true;
                return;
            }

            _column.OnKey(sender, e);
        }

        // Game Bar keeps the widget loaded after it closes, so without this it would ask TDP Engine every two
        // seconds for as long as the player is signed in. Null when opened on its own, outside Game Bar.
        private XboxGameBarWidget _widget;

        protected override void OnNavigatedTo(NavigationEventArgs e)
        {
            _widget = e.Parameter as XboxGameBarWidget;
            if (_widget != null)
            {
                _widget.VisibleChanged += OnVisibleChanged;
                _widget.RequestedOpacityChanged += OnRequestedOpacityChanged;
                UpdateBackdropOpacity();
            }
        }

        protected override void OnNavigatedFrom(NavigationEventArgs e)
        {
            if (_widget != null)
            {
                _widget.VisibleChanged -= OnVisibleChanged;
                _widget.RequestedOpacityChanged -= OnRequestedOpacityChanged;
                _widget = null;
            }
        }

        private async void OnRequestedOpacityChanged(XboxGameBarWidget sender, object args)
        {
            try
            {
                await Dispatcher.RunAsync(CoreDispatcherPriority.Normal, UpdateBackdropOpacity);
            }
            catch
            {
            }
        }

        private void UpdateBackdropOpacity()
        {
            if (_widget == null)
            {
                return;
            }

            var raw = _widget.RequestedOpacity;
            var normalised = raw > 1.0 ? raw / 100.0 : raw;
            if (normalised < 0.15)
            {
                normalised = 0.15;
            }
            else if (normalised > 1.0)
            {
                normalised = 1.0;
            }

            GlassBackdrop.Opacity = normalised;
        }

        private void OnTabClick(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement element && element.Tag is string tab)
            {
                SelectTab(tab);
            }
        }

        private void SelectTab(string tab)
        {
            _activeTab = tab;
            TabPower.IsChecked = tab == TabIdPower;
            TabGraphics.IsChecked = tab == TabIdGraphics;
            TabOverlay.IsChecked = tab == TabIdOverlay;
            TabHardware.IsChecked = tab == TabIdHardware;
            TabMusic.IsChecked = tab == TabIdMusic;

            PanelPower.Visibility = Shown(tab == TabIdPower);
            PanelGraphics.Visibility = Shown(tab == TabIdGraphics);
            PanelOverlay.Visibility = Shown(tab == TabIdOverlay);
            PanelHardware.Visibility = Shown(tab == TabIdHardware);
            PanelMusic.Visibility = Shown(tab == TabIdMusic);

            TabContentScroll.ChangeView(null, 0, null, true);
            UpdateMusicPolling();
            UpdateMusicFooterVisibility();

            // The displays and the Radeon settings are only read while their tab is open, so it asks at once
            // rather than at the next tick.
            if ((tab == TabIdOverlay || tab == TabIdGraphics) && _loaded)
            {
                Refresh();
            }
        }

        private void SetTabVisible(ToggleButton tabButton, ColumnDefinition col, string tabId, bool visible)
        {
            tabButton.Visibility = Shown(visible);
            col.Width = visible ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
            if (!visible && _activeTab == tabId)
            {
                SelectTab(TabIdPower);
            }
        }

        private void CycleTab(int delta)
        {
            var visible = new System.Collections.Generic.List<string> { TabIdPower };
            if (TabGraphics.Visibility == Visibility.Visible)
            {
                visible.Add(TabIdGraphics);
            }
            visible.Add(TabIdOverlay);
            if (TabHardware.Visibility == Visibility.Visible)
            {
                visible.Add(TabIdHardware);
            }
            visible.Add(TabIdMusic);

            var index = visible.IndexOf(_activeTab);
            if (index < 0)
            {
                index = 0;
            }
            var next = (index + delta + visible.Count) % visible.Count;
            SelectTab(visible[next]);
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
                // The brightness sliders are on the Screen tab, so the displays are only read while it is open.
                var wantDisplays = _activeTab == TabIdOverlay;

                // The Radeon settings are on the GPU tab, which stays hidden until one is known.
                var wantRadeon = _activeTab == TabIdGraphics || TabGraphics.Visibility != Visibility.Visible;
                var status = await Task.Run(() => EngineClient.Status(wantDisplays, wantRadeon));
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
        private bool Moving => _sliding || _frameRateSliding || _cpuBoost.Moving
            || _rsrSharpness.Moving || _chillMin.Moving || _chillMax.Moving || _sharpening.Moving
            || BrightnessMoving;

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

    }
}
