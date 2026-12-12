using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Windows.UI.Text;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Automation;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Controls.Primitives;
using Windows.UI.Xaml.Media;

namespace HandheldOptimiser.GameBar
{
    public sealed partial class TdpWidget
    {
        private static readonly TimeSpan BrightnessPause = TimeSpan.FromMilliseconds(250);
        private readonly List<BrightnessRow> _brightnessRows = new List<BrightnessRow>();

        private bool BrightnessMoving => _brightnessRows.Any(r => r.Moving);

        private void FlushBrightness()
        {
            foreach (var row in _brightnessRows)
            {
                row.Flush();
            }
        }

        private void ShowDisplays(DisplayBrightnessInfo[] displays)
        {
            if (displays == null || displays.Length == 0)
            {
                BrightnessSection.Visibility = Visibility.Collapsed;
                if (_brightnessRows.Count > 0)
                {
                    foreach (var row in _brightnessRows)
                    {
                        row.Dispose();
                    }

                    _brightnessRows.Clear();
                    BrightnessSliders.Children.Clear();
                }

                return;
            }

            BrightnessSection.Visibility = Visibility.Visible;
            if (MatchesExistingDisplays(displays))
            {
                for (var i = 0; i < displays.Length; i++)
                {
                    _brightnessRows[i].Show(displays[i].Brightness);
                }

                return;
            }

            foreach (var row in _brightnessRows)
            {
                row.Dispose();
            }

            _brightnessRows.Clear();
            BrightnessSliders.Children.Clear();

            var labelStyle = (Style)Resources["Label"];
            var noteStyle = (Style)Resources["Note"];
            var sliderStyle = (Style)Resources["Slim"];
            var accentBrush = (Brush)Resources["AccentBright"];

            foreach (var display in displays)
            {
                var panel = new StackPanel { Margin = new Thickness(0, 0, 0, 4) };

                var header = new Grid();
                var title = new TextBlock
                {
                    Style = labelStyle,
                    Text = display.Name,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    Margin = new Thickness(0, 0, 44, 0)
                };
                var valueText = new TextBlock
                {
                    Style = noteStyle,
                    Foreground = accentBrush,
                    FontWeight = FontWeights.SemiBold,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Center,
                    Text = display.Brightness + "%"
                };
                header.Children.Add(title);
                header.Children.Add(valueText);

                var slider = new Slider
                {
                    Minimum = 0,
                    Maximum = 100,
                    StepFrequency = 5,
                    SmallChange = 5,
                    LargeChange = 10,
                    Value = display.Brightness,
                    Style = sliderStyle
                };
                AutomationProperties.SetName(slider, display.Name + " brightness");

                panel.Children.Add(header);
                panel.Children.Add(slider);
                BrightnessSliders.Children.Add(panel);

                var row = new BrightnessRow(display.Id, display.Name, slider, valueText, SendBrightness);
                _brightnessRows.Add(row);
            }
        }

        private bool MatchesExistingDisplays(DisplayBrightnessInfo[] displays)
        {
            if (_brightnessRows.Count != displays.Length)
            {
                return false;
            }

            for (var i = 0; i < displays.Length; i++)
            {
                if (!string.Equals(_brightnessRows[i].Id, displays[i].Id, StringComparison.Ordinal) ||
                    !string.Equals(_brightnessRows[i].Name, displays[i].Name, StringComparison.Ordinal))
                {
                    return false;
                }
            }

            return true;
        }

        private async void SendBrightness(BrightnessRow row, int level)
        {
            if (row.Sending)
            {
                return;
            }

            row.Sending = true;
            try
            {
                var status = await Task.Run(() => EngineClient.SetBrightness(row.Id, level));
                if (_loaded && status != null && status.Error != null)
                {
                    SetState("", status.Error);
                }
            }
            catch
            {
            }
            finally
            {
                row.Sending = false;
            }
        }

        private sealed class BrightnessRow
        {
            private readonly Slider _slider;
            private readonly TextBlock _value;
            private readonly Action<BrightnessRow, int> _send;
            private readonly DispatcherTimer _timer = new DispatcherTimer { Interval = BrightnessPause };
            private bool _placing;

            public BrightnessRow(string id, string name, Slider slider, TextBlock value, Action<BrightnessRow, int> send)
            {
                Id = id;
                Name = name;
                _slider = slider;
                _value = value;
                _send = send;
                _slider.ValueChanged += OnValueChanged;
                _timer.Tick += OnTimerTick;
            }

            public string Id { get; }
            public string Name { get; }
            public bool Moving { get; private set; }
            public bool Sending { get; set; }

            public void Show(int percent)
            {
                if (Moving || Sending)
                {
                    return;
                }

                _placing = true;
                _slider.Value = Math.Max(0, Math.Min(100, percent));
                _placing = false;
                _value.Text = ((int)Math.Round(_slider.Value)) + "%";
            }

            public void Flush()
            {
                if (Moving)
                {
                    SendNow();
                }
            }

            public void Dispose()
            {
                _timer.Stop();
                _timer.Tick -= OnTimerTick;
                _slider.ValueChanged -= OnValueChanged;
            }

            private void OnValueChanged(object sender, RangeBaseValueChangedEventArgs e)
            {
                if (_placing)
                {
                    return;
                }

                Moving = true;
                _value.Text = ((int)Math.Round(_slider.Value)) + "%";
                _timer.Stop();
                _timer.Start();
            }

            private void OnTimerTick(object sender, object e) => SendNow();

            private void SendNow()
            {
                _timer.Stop();
                Moving = false;
                _send(this, (int)Math.Round(_slider.Value));
            }
        }
    }
}
