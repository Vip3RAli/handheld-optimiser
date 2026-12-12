using System;
using System.Linq;
using HandheldOptimiser.PowerService;
using Windows.UI;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Controls.Primitives;
using Windows.UI.Xaml.Documents;
using Windows.UI.Xaml.Media;

namespace HandheldOptimiser.GameBar
{
    public sealed partial class TdpWidget
    {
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
            SetTabVisible(TabHardware, TabColHardware, TabIdHardware, status.Replacing);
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
                LayoutPair(PowerTogglesRow, AcBoostRow, BatteryCareRow);
            }
            ShowRadeon(status);
            ShowOverlay(status.OverlayLevel ?? AutoTdpProtocol.OverlayOff);
            Check(OverlayCorners, status.OverlayCorner ?? "");
            Check(OverlayLayouts, status.OverlayLayout ?? "");
            _placingScreenStats = true;
            ScreenStatsSwitch.IsOn = status.ScreenStats;
            _placingScreenStats = false;
            ShowDisplays(status.Displays);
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

        /// <summary>Updates the 1-row 4-chip summary strip in the telemetry header.</summary>
        private void UpdateSummary(EngineStatus status)
        {
            if (Auto)
            {
                SummaryTdp.Text = status.Running && status.Watts.HasValue ? "Auto (" + status.Watts.Value + "W)" : "Auto TDP";
            }
            else
            {
                var watts = _sliding ? (int)Math.Round(PowerSlider.Value) : CurrentPower;
                switch (watts)
                {
                    case 10: SummaryTdp.Text = "10W Silent"; break;
                    case 15: SummaryTdp.Text = "15W Bal"; break;
                    case 25: SummaryTdp.Text = "25W Turbo"; break;
                    case 0: SummaryTdp.Text = "Auto Range"; break;
                    default: SummaryTdp.Text = watts + "W"; break;
                }
            }

            var fps = _frameRateSliding ? SliderFrameRate : CurrentFps;
            SummaryFps.Text = fps > 0 ? fps + " FPS" : "Unlocked";

            SummaryFan.Text = FanName((Auto ? _desktopFans : CurrentFans) ?? "");

            var boost = status.CpuBoostMode ?? (status.CpuBoost == true ? AutoTdpProtocol.BoostAggressive : AutoTdpProtocol.BoostOff);
            if (boost == AutoTdpProtocol.BoostEfficient)
            {
                SummaryCpu.Text = "Boost: Eff";
                SummaryCpu.Foreground = (Brush)Resources["AccentBright"];
            }
            else if (boost == AutoTdpProtocol.BoostAggressive)
            {
                SummaryCpu.Text = "Boost: Aggr";
                SummaryCpu.Foreground = (Brush)Resources["AccentBright"];
            }
            else
            {
                SummaryCpu.Text = "Boost: Off";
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
            _cpuBoost.Show(resolved);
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

            LayoutPair(AntiLagChillRow, AntiLagRow, ChillRow);
            LayoutPair(DisplayTogglesRow, FreeSyncRow, VariBrightRow);

            var anyRadeon = status.Rsr != null || status.Afmf != null || status.AntiLag != null
                || status.Chill != null || status.Sharpening != null || status.FreeSync != null || status.VariBright != null;
            SetTabVisible(TabGraphics, TabColGraphics, TabIdGraphics, anyRadeon);
        }

        private static void LayoutPair(Grid pair, FrameworkElement left, FrameworkElement right)
        {
            var hasLeft = left.Visibility == Visibility.Visible;
            var hasRight = right.Visibility == Visibility.Visible;
            pair.Visibility = Shown(hasLeft || hasRight);
            if (!hasLeft && !hasRight)
            {
                return;
            }

            if (hasLeft && hasRight)
            {
                Grid.SetColumn(left, 0);
                Grid.SetColumnSpan(left, 1);
                left.Margin = new Thickness(0, 0, 3, 0);

                Grid.SetColumn(right, 1);
                Grid.SetColumnSpan(right, 1);
                right.Margin = new Thickness(3, 0, 0, 0);
            }
            else if (hasLeft)
            {
                Grid.SetColumn(left, 0);
                Grid.SetColumnSpan(left, 2);
                left.Margin = new Thickness(0);
            }
            else
            {
                Grid.SetColumn(right, 0);
                Grid.SetColumnSpan(right, 2);
                right.Margin = new Thickness(0);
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
