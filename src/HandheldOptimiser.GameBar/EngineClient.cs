using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using HandheldOptimiser.PowerService;
using Windows.Data.Json;

namespace HandheldOptimiser.GameBar
{
    /// <summary>One controllable screen's brightness (0..100%), as reported by TDP Engine.</summary>
    internal sealed class DisplayBrightnessInfo
    {
        public string Id;
        public string Name;
        public int Brightness;
        public bool IsBuiltIn;
    }

    /// <summary>What the TDP Engine service said, or why it could not be asked.</summary>
    internal sealed class EngineStatus
    {
        /// <summary>False when the service is not running, so there is nothing to show but off.</summary>
        public bool Reachable;

        public bool Running;
        public double? Fps;
        public int? Watts;
        public int? Temperature;
        public string State;
        public string Error;
        public int TargetFps;
        public string FanCurve;

        /// <summary>The power limit chosen in the widget, or 0 for Auto.</summary>
        public int PowerLimit;

        /// <summary>True while TDP Engine stands in for Armoury Crate on the Ally's controller.</summary>
        public bool Replacing;

        /// <summary>Whether the Ally's controller is found and awake, while replacing.</summary>
        public bool ControllerConnected;

        /// <summary>"gamepad" or "desktop", the mode the controller was last set to, or null when not known.</summary>
        public string ControllerMode;

        /// <summary>Whether the processor's boost is on for the power source in use, or null when not known.</summary>
        public bool? CpuBoost;

        /// <summary>"off", "efficient", or "aggressive", or null when not known.</summary>
        public string CpuBoostMode;

        /// <summary>Whether short-term 43/53 W AC boost bursts are allowed while plugged in.</summary>
        public bool AcBoostBursts;

        /// <summary>Whether AMD FreeSync (VRR) is enabled on a connected display, or null when not offered.</summary>
        public bool? FreeSync;

        /// <summary>Whether AMD Vari-Bright is enabled on a connected display, or null when not offered.</summary>
        public bool? VariBright;

        /// <summary>Whether Radeon Super Resolution is on, or null where it is not offered or not read yet.</summary>
        public bool? Rsr;

        /// <summary>Whether AMD Fluid Motion Frames is on, or null where it is not offered or not read yet.</summary>
        public bool? Afmf;

        /// <summary>
        /// The other Radeon settings, each null where it is not offered or not read yet. A range is lowest,
        /// highest and step, or null.
        /// </summary>
        public int? RsrSharpness;
        public int[] RsrSharpnessRange;
        public bool? AntiLag;
        public bool? Chill;
        public int? ChillMin;
        public int? ChillMax;
        public int[] ChillRange;
        public bool? Sharpening;
        public int? SharpeningStrength;
        public int[] SharpeningRange;

        /// <summary>The overlay's level, corner and layout, or null when not known.</summary>
        public string OverlayLevel;
        public string OverlayCorner;
        public string OverlayLayout;

        /// <summary>Whether the stats screen on the Ally's own panel is switched on.</summary>
        public bool ScreenStats;

        /// <summary>Whether the stats screen is drawn on the lime background, rather than black.</summary>
        public bool ScreenStatsLime;

        /// <summary>"auto" or "manual", or null when TDP Engine did not say, as when it is not running.</summary>
        public string Mode;

        /// <summary>The power limit and fans last chosen in Manual, offered again with no session running.</summary>
        public int ManualPowerLimit;
        public string ManualFans;

        /// <summary>Fan curve used in Auto mode when not in a game or full screen mode.</summary>
        public string DesktopFans;

        /// <summary>The GPU memory Windows has now, in GB with 0 for Auto, or null when not known.</summary>
        public int? GpuMemoryNow;

        /// <summary>The GPU memory size waiting for a restart, or null when nothing waits.</summary>
        public int? GpuMemoryNext;

        /// <summary>The GPU memory sizes that can be set, empty when this device cannot set it or the service did not say.</summary>
        public int[] GpuMemoryOffered = new int[0];

        /// <summary>Whether the 80% battery charge limit is on, or null where this device cannot set it.</summary>
        public bool? BatteryCare;

        /// <summary>What the back paddles (M1 and M2) do while replacing Armoury Crate.</summary>
        public string PaddleAction;

        /// <summary>The thumbstick light ring mode while replacing Armoury Crate.</summary>
        public string ControllerLighting;

        /// <summary>The thumbstick light ring colour while replacing Armoury Crate.</summary>
        public string LightingColour;

        /// <summary>Controllable displays and their current brightness (0..100%), empty when none are known.</summary>
        public DisplayBrightnessInfo[] Displays = new DisplayBrightnessInfo[0];

        public static readonly EngineStatus Off = new EngineStatus();

        public static EngineStatus Failed(string error) => new EngineStatus { Error = error };
    }

    /// <summary>
    /// Talks to the TDP Engine service over its pipe, as the game library does: one line of JSON each way.
    /// The names come from AutoTdpProtocol.Names.cs, shared with the service. Its JSON records are not,
    /// as this project cannot build them, so the JSON is written and read by hand here. Every call
    /// blocks, so call from a background thread.
    /// </summary>
    internal static class EngineClient
    {
        private const string PipePath = @"\\.\pipe\" + AutoTdpProtocol.PipeName;

        /// <param name="wantDisplays">
        /// True while the brightness sliders are on screen. Only then does the service read the displays, which
        /// starts a program in the player's session each time.
        /// </param>
        /// <param name="wantRadeon">
        /// True while the Radeon settings are on screen, or while none is known yet. The service reads them the
        /// same way, so it only does so when asked.
        /// </param>
        public static EngineStatus Status(bool wantDisplays = false, bool wantRadeon = false)
        {
            var request = new JsonObject { [AutoTdpProtocol.Fields.Command] = JsonValue.CreateStringValue(AutoTdpProtocol.Status) };
            if (wantDisplays)
            {
                request[AutoTdpProtocol.Fields.WantDisplays] = JsonValue.CreateBooleanValue(true);
            }

            if (wantRadeon)
            {
                request[AutoTdpProtocol.Fields.WantRadeon] = JsonValue.CreateBooleanValue(true);
            }

            var answer = Send(request.Stringify());
            return answer == null ? EngineStatus.Off : Read(answer);
        }

        /// <summary>
        /// Holds a frame rate (0 for none), a power limit (0 for Auto: with a frame rate it tops TDP Engine's
        /// range, without one it is held as it is) and a fan curve (null for the Ally's own), starting the
        /// service if need be.
        /// </summary>
        /// <param name="start">Start the service even for all zeros: in Auto that is None, a frame rate of its own, not off.</param>
        public static EngineStatus Update(int targetFps, int powerLimit, string fanCurve, bool start = false)
        {
            var request = new JsonObject
            {
                [AutoTdpProtocol.Fields.Command] = JsonValue.CreateStringValue(AutoTdpProtocol.Update),
                [AutoTdpProtocol.Fields.TargetFps] = JsonValue.CreateNumberValue(targetFps),
                [AutoTdpProtocol.Fields.PowerLimit] = JsonValue.CreateNumberValue(powerLimit),
                [AutoTdpProtocol.Fields.FanCurve] = string.IsNullOrEmpty(fanCurve) ? JsonValue.CreateNullValue() : JsonValue.CreateStringValue(fanCurve)
            }.Stringify();

            var answer = Send(request);
            if (answer == null)
            {
                // Turning off what is not running needs nothing.
                if (!start && targetFps == 0 && powerLimit == 0 && string.IsNullOrEmpty(fanCurve))
                {
                    return EngineStatus.Off;
                }

                var problem = StartService();
                if (problem != null)
                {
                    return EngineStatus.Failed(problem);
                }

                // It opens its pipe a moment after starting.
                for (var tries = 0; answer == null && tries < 30; tries++)
                {
                    Thread.Sleep(200);
                    answer = Send(request);
                }
            }

            return answer == null ? EngineStatus.Failed("TDP Engine is not responding. Try again in a moment.") : Read(answer);
        }

        /// <summary>
        /// Turns the processor's boost on or off, starting the service if need be. Windows keeps the setting
        /// in the power plan, so it holds after the service ends.
        /// </summary>
        /// <summary>A true or false field, or null when it is missing or null, as from an older service.</summary>
        private static bool? Flag(JsonObject json, string name) =>
            json.TryGetValue(name, out var value) && value.ValueType == JsonValueType.Boolean ? value.GetBoolean() : (bool?)null;

        /// <summary>Switches a Radeon setting (one of RadeonState's switch names, such as "rsr") on or off, starting the service if need be.</summary>
        public static EngineStatus SetRadeon(string feature, bool on) =>
            SendStarting(new JsonObject
            {
                [AutoTdpProtocol.Fields.Command] = JsonValue.CreateStringValue(AutoTdpProtocol.SetRadeon),
                [AutoTdpProtocol.Fields.RadeonFeature] = JsonValue.CreateStringValue(feature),
                [AutoTdpProtocol.Fields.RadeonOn] = JsonValue.CreateBooleanValue(on)
            }.Stringify());

        /// <summary>Sets a Radeon setting's number (one of RadeonState's number names, such as "chill-min"), starting the service if need be.</summary>
        public static EngineStatus SetRadeonValue(string feature, int value) =>
            SendStarting(new JsonObject
            {
                [AutoTdpProtocol.Fields.Command] = JsonValue.CreateStringValue(AutoTdpProtocol.SetRadeon),
                [AutoTdpProtocol.Fields.RadeonFeature] = JsonValue.CreateStringValue(feature),
                [AutoTdpProtocol.Fields.RadeonValue] = JsonValue.CreateNumberValue(value)
            }.Stringify());

        /// <summary>Sets a display's brightness (0..100%), starting the service if need be.</summary>
        public static EngineStatus SetBrightness(string displayId, int level) =>
            SendStarting(new JsonObject
            {
                [AutoTdpProtocol.Fields.Command] = JsonValue.CreateStringValue(AutoTdpProtocol.SetBrightness),
                [AutoTdpProtocol.Fields.BrightnessDisplay] = JsonValue.CreateStringValue(displayId ?? string.Empty),
                [AutoTdpProtocol.Fields.BrightnessLevel] = JsonValue.CreateNumberValue(Math.Max(0, Math.Min(100, level)))
            }.Stringify());

        public static EngineStatus SetCpuBoost(bool on)
        {
            var request = new JsonObject
            {
                [AutoTdpProtocol.Fields.Command] = JsonValue.CreateStringValue(AutoTdpProtocol.SetBoost),
                [AutoTdpProtocol.Fields.CpuBoost] = JsonValue.CreateBooleanValue(on)
            }.Stringify();

            return SendStarting(request);
        }

        public static EngineStatus SetCpuBoostMode(string mode)
        {
            var request = new JsonObject
            {
                [AutoTdpProtocol.Fields.Command] = JsonValue.CreateStringValue(AutoTdpProtocol.SetBoost),
                [AutoTdpProtocol.Fields.CpuBoostMode] = JsonValue.CreateStringValue(mode)
            }.Stringify();

            return SendStarting(request);
        }

        public static EngineStatus SetAcBoostBursts(bool allow)
        {
            var request = new JsonObject
            {
                [AutoTdpProtocol.Fields.Command] = JsonValue.CreateStringValue(AutoTdpProtocol.SetAcBoost),
                [AutoTdpProtocol.Fields.AcBoostBursts] = JsonValue.CreateBooleanValue(allow)
            }.Stringify();

            return SendStarting(request);
        }

        public static EngineStatus SetDesktopFans(string fans)
        {
            var request = new JsonObject
            {
                [AutoTdpProtocol.Fields.Command] = JsonValue.CreateStringValue(AutoTdpProtocol.SetDesktopFans),
                [AutoTdpProtocol.Fields.FanCurve] = string.IsNullOrEmpty(fans) ? JsonValue.CreateNullValue() : JsonValue.CreateStringValue(fans)
            }.Stringify();

            return SendStarting(request);
        }

        /// <summary>
        /// Sets the performance overlay's level ("off" to close it), its corner or its layout, any null to
        /// keep it, starting the service if need be. The service starts the overlay and keeps it running.
        /// </summary>
        public static EngineStatus SetOverlay(string level, string corner, string layout)
        {
            var request = new JsonObject
            {
                [AutoTdpProtocol.Fields.Command] = JsonValue.CreateStringValue(AutoTdpProtocol.SetOverlay),
                [AutoTdpProtocol.Fields.OverlayLevel] = TextOrNull(level),
                [AutoTdpProtocol.Fields.OverlayCorner] = TextOrNull(corner),
                [AutoTdpProtocol.Fields.OverlayLayout] = TextOrNull(layout)
            }.Stringify();

            return SendStarting(request);
        }

        /// <summary>
        /// Switches the stats screen on the Ally's own panel on or off, starting the service if need be. The
        /// service starts it and keeps it running; it shows only while a monitor is in use.
        /// </summary>
        public static EngineStatus SetMode(string mode) =>
            SendStarting(new JsonObject
            {
                [AutoTdpProtocol.Fields.Command] = JsonValue.CreateStringValue(AutoTdpProtocol.SetMode),
                [AutoTdpProtocol.Fields.Mode] = JsonValue.CreateStringValue(mode)
            }.Stringify());

        public static EngineStatus SetScreenStats(bool on)
        {
            var request = new JsonObject
            {
                [AutoTdpProtocol.Fields.Command] = JsonValue.CreateStringValue(AutoTdpProtocol.SetScreenStats),
                [AutoTdpProtocol.Fields.ScreenStats] = JsonValue.CreateBooleanValue(on)
            }.Stringify();

            return SendStarting(request);
        }

        /// <summary>Asks TDP Engine to start the YouTube Music player in the player's session, starting TDP Engine if need be.</summary>
        public static EngineStatus StartMusic() =>
            SendStarting(new JsonObject { [AutoTdpProtocol.Fields.Command] = JsonValue.CreateStringValue(AutoTdpProtocol.StartMusic) }.Stringify());

        public static EngineStatus SetScreenStatsLime(bool lime)
        {
            var request = new JsonObject
            {
                [AutoTdpProtocol.Fields.Command] = JsonValue.CreateStringValue(AutoTdpProtocol.SetScreenStats),
                [AutoTdpProtocol.Fields.ScreenStatsLime] = JsonValue.CreateBooleanValue(lime)
            }.Stringify();

            return SendStarting(request);
        }

        /// <summary>The GPU memory now, any size waiting for a restart, and the sizes on offer, starting the service if need be.</summary>
        public static EngineStatus GpuMemory() =>
            SendStarting(new JsonObject
            {
                [AutoTdpProtocol.Fields.Command] = JsonValue.CreateStringValue(AutoTdpProtocol.GpuMemoryRequest)
            }.Stringify());

        /// <summary>Sets the GPU memory, in GB with 0 for Auto, used from the next restart.</summary>
        public static EngineStatus SetGpuMemory(int size) =>
            SendStarting(new JsonObject
            {
                [AutoTdpProtocol.Fields.Command] = JsonValue.CreateStringValue(AutoTdpProtocol.SetGpuMemory),
                [AutoTdpProtocol.Fields.GpuMemory] = JsonValue.CreateNumberValue(size)
            }.Stringify());

        /// <summary>
        /// Asks TDP Engine to restart Windows now, as Game Bar cannot. Starting it if need be: it ends itself a
        /// minute after it was last needed, which can pass while the question waits.
        /// </summary>
        public static EngineStatus Restart() =>
            SendStarting(new JsonObject
            {
                [AutoTdpProtocol.Fields.Command] = JsonValue.CreateStringValue(AutoTdpProtocol.Restart)
            }.Stringify());

        private static JsonValue TextOrNull(string text) =>
            text == null ? JsonValue.CreateNullValue() : JsonValue.CreateStringValue(text);

        /// <summary>Sends a request, starting the service first if it is not running.</summary>
        private static EngineStatus SendStarting(string request)
        {
            var answer = Send(request);
            if (answer == null)
            {
                var problem = StartService();
                if (problem != null)
                {
                    return EngineStatus.Failed(problem);
                }

                // It opens its pipe a moment after starting.
                for (var tries = 0; answer == null && tries < 30; tries++)
                {
                    Thread.Sleep(200);
                    answer = Send(request);
                }
            }

            return answer == null ? EngineStatus.Failed("TDP Engine is not responding. Try again in a moment.") : Read(answer);
        }

        /// <summary>Sets the Ally controller's mode, "gamepad" or "desktop". The service always runs while it replaces
        /// Armoury Crate, which is the only time this is offered, so it is never started here.
        /// </summary>
        public static EngineStatus SetControllerMode(string mode)
        {
            var request = new JsonObject
            {
                [AutoTdpProtocol.Fields.Command] = JsonValue.CreateStringValue(AutoTdpProtocol.SetControls),
                [AutoTdpProtocol.Fields.ControllerMode] = JsonValue.CreateStringValue(mode)
            }.Stringify();

            var answer = Send(request);
            return answer == null ? EngineStatus.Failed("TDP Engine is not responding. Try again in a moment.") : Read(answer);
        }

        /// <summary>Switches the 80% battery charge limit on or off, starting the service if need be.</summary>
        public static EngineStatus SetBatteryCare(bool on) =>
            SendStarting(new JsonObject
            {
                [AutoTdpProtocol.Fields.Command] = JsonValue.CreateStringValue(AutoTdpProtocol.SetBatteryCare),
                [AutoTdpProtocol.Fields.BatteryCare] = JsonValue.CreateBooleanValue(on)
            }.Stringify());

        /// <summary>Sets what the back paddles (M1 and M2) do while replacing Armoury Crate.</summary>
        public static EngineStatus SetPaddle(string action)
        {
            var request = new JsonObject
            {
                [AutoTdpProtocol.Fields.Command] = JsonValue.CreateStringValue(AutoTdpProtocol.SetPaddle),
                [AutoTdpProtocol.Fields.PaddleAction] = JsonValue.CreateStringValue(action)
            }.Stringify();

            var answer = Send(request);
            return answer == null ? EngineStatus.Failed("TDP Engine is not responding. Try again in a moment.") : Read(answer);
        }

        /// <summary>Sets the thumbstick light ring mode while replacing Armoury Crate.</summary>
        public static EngineStatus SetLighting(string lighting)
        {
            var request = new JsonObject
            {
                [AutoTdpProtocol.Fields.Command] = JsonValue.CreateStringValue(AutoTdpProtocol.SetLighting),
                [AutoTdpProtocol.Fields.ControllerLighting] = JsonValue.CreateStringValue(lighting)
            }.Stringify();

            var answer = Send(request);
            return answer == null ? EngineStatus.Failed("TDP Engine is not responding. Try again in a moment.") : Read(answer);
        }

        /// <summary>Sets the thumbstick light ring colour while replacing Armoury Crate.</summary>
        public static EngineStatus SetLightingColour(string colour)
        {
            var request = new JsonObject
            {
                [AutoTdpProtocol.Fields.Command] = JsonValue.CreateStringValue(AutoTdpProtocol.SetLightingColour),
                [AutoTdpProtocol.Fields.LightingColour] = JsonValue.CreateStringValue(colour)
            }.Stringify();

            var answer = Send(request);
            return answer == null ? EngineStatus.Failed("TDP Engine is not responding. Try again in a moment.") : Read(answer);
        }

        private static EngineStatus Read(string answer)
        {
            if (!JsonObject.TryParse(answer, out var json))
            {
                return EngineStatus.Failed("TDP Engine sent an answer the widget could not read. Update Handheld Optimiser.");
            }

            return new EngineStatus
            {
                Reachable = true,
                Running = Flag(json, AutoTdpProtocol.Fields.Running) ?? false,
                Fps = Number(json, AutoTdpProtocol.Fields.Fps),
                Watts = (int?)Number(json, AutoTdpProtocol.Fields.Watts),
                Temperature = (int?)Number(json, AutoTdpProtocol.Fields.Temperature),
                State = Text(json, AutoTdpProtocol.Fields.State),
                Error = Text(json, AutoTdpProtocol.Fields.Error),
                TargetFps = (int)(Number(json, AutoTdpProtocol.Fields.TargetFps) ?? 0),
                FanCurve = Text(json, AutoTdpProtocol.Fields.FanCurve),
                PowerLimit = (int)(Number(json, AutoTdpProtocol.Fields.PowerLimit) ?? 0),
                Replacing = Flag(json, AutoTdpProtocol.Fields.Replacing) ?? false,
                ControllerConnected = Flag(json, AutoTdpProtocol.Fields.ControllerConnected) ?? false,
                ControllerMode = Text(json, AutoTdpProtocol.Fields.ControllerMode),
                CpuBoost = Flag(json, AutoTdpProtocol.Fields.CpuBoost),
                CpuBoostMode = Text(json, AutoTdpProtocol.Fields.CpuBoostMode),
                AcBoostBursts = Flag(json, AutoTdpProtocol.Fields.AcBoostBursts) ?? false,
                Rsr = Flag(json, AutoTdpProtocol.Fields.Rsr),
                Afmf = Flag(json, AutoTdpProtocol.Fields.Afmf),
                RsrSharpness = (int?)Number(json, AutoTdpProtocol.Fields.RsrSharpness),
                RsrSharpnessRange = Range(json, AutoTdpProtocol.Fields.RsrSharpnessRange),
                AntiLag = Flag(json, AutoTdpProtocol.Fields.AntiLag),
                Chill = Flag(json, AutoTdpProtocol.Fields.Chill),
                ChillMin = (int?)Number(json, AutoTdpProtocol.Fields.ChillMin),
                ChillMax = (int?)Number(json, AutoTdpProtocol.Fields.ChillMax),
                ChillRange = Range(json, AutoTdpProtocol.Fields.ChillRange),
                Sharpening = Flag(json, AutoTdpProtocol.Fields.Sharpening),
                SharpeningStrength = (int?)Number(json, AutoTdpProtocol.Fields.SharpeningStrength),
                SharpeningRange = Range(json, AutoTdpProtocol.Fields.SharpeningRange),
                FreeSync = Flag(json, AutoTdpProtocol.Fields.FreeSync),
                VariBright = Flag(json, AutoTdpProtocol.Fields.VariBright),
                OverlayLevel = Text(json, AutoTdpProtocol.Fields.OverlayLevel),
                OverlayCorner = Text(json, AutoTdpProtocol.Fields.OverlayCorner),
                OverlayLayout = Text(json, AutoTdpProtocol.Fields.OverlayLayout),
                ScreenStats = Flag(json, AutoTdpProtocol.Fields.ScreenStats) ?? false,
                ScreenStatsLime = Flag(json, AutoTdpProtocol.Fields.ScreenStatsLime) ?? true,
                GpuMemoryNow = (int?)Number(json, AutoTdpProtocol.Fields.GpuMemoryNow),
                GpuMemoryNext = (int?)Number(json, AutoTdpProtocol.Fields.GpuMemoryNext),
                GpuMemoryOffered = Numbers(json, AutoTdpProtocol.Fields.GpuMemoryOffered),
                Mode = Text(json, AutoTdpProtocol.Fields.Mode),
                ManualPowerLimit = (int)(Number(json, AutoTdpProtocol.Fields.ManualPowerLimit) ?? 0),
                ManualFans = Text(json, AutoTdpProtocol.Fields.ManualFans),
                DesktopFans = Text(json, AutoTdpProtocol.Fields.DesktopFans),
                BatteryCare = Flag(json, AutoTdpProtocol.Fields.BatteryCare),
                PaddleAction = Text(json, AutoTdpProtocol.Fields.PaddleAction),
                ControllerLighting = Text(json, AutoTdpProtocol.Fields.ControllerLighting),
                LightingColour = Text(json, AutoTdpProtocol.Fields.LightingColour),
                Displays = ReadDisplays(json)
            };
        }

        private static DisplayBrightnessInfo[] ReadDisplays(JsonObject json)
        {
            if (!json.TryGetValue(AutoTdpProtocol.Fields.Displays, out var value) || value.ValueType != JsonValueType.Array)
            {
                return new DisplayBrightnessInfo[0];
            }

            var array = value.GetArray();
            var list = new System.Collections.Generic.List<DisplayBrightnessInfo>(array.Count);
            for (var i = 0; i < array.Count; i++)
            {
                if (array[i].ValueType != JsonValueType.Object)
                {
                    continue;
                }

                var item = array[i].GetObject();
                var id = Text(item, AutoTdpProtocol.DisplayFields.Id);
                var name = Text(item, AutoTdpProtocol.DisplayFields.Name);
                var level = Number(item, AutoTdpProtocol.DisplayFields.Brightness);
                if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(name) || level == null)
                {
                    continue;
                }

                list.Add(new DisplayBrightnessInfo
                {
                    Id = id,
                    Name = name,
                    Brightness = Math.Max(0, Math.Min(100, (int)Math.Round(level.Value))),
                    IsBuiltIn = Flag(item, AutoTdpProtocol.DisplayFields.IsBuiltIn) ?? false
                });
            }

            return list.ToArray();
        }

        private static int[] Numbers(JsonObject json, string name)
        {
            if (!json.TryGetValue(name, out var value) || value.ValueType != JsonValueType.Array)
            {
                return new int[0];
            }

            var list = value.GetArray();
            var numbers = new int[list.Count];
            for (var i = 0; i < list.Count; i++)
            {
                numbers[i] = list[i].ValueType == JsonValueType.Number ? (int)list[i].GetNumber() : 0;
            }

            return numbers;
        }

        /// <summary>A range of lowest, highest and step, or null when it is missing or not three numbers.</summary>
        private static int[] Range(JsonObject json, string name)
        {
            var numbers = Numbers(json, name);
            return numbers.Length == 3 ? numbers : null;
        }

        private static double? Number(JsonObject json, string name) =>
            json.TryGetValue(name, out var value) && value.ValueType == JsonValueType.Number ? value.GetNumber() : (double?)null;

        private static string Text(JsonObject json, string name) =>
            json.TryGetValue(name, out var value) && value.ValueType == JsonValueType.String ? value.GetString() : null;

        /// <returns>The answer line, or null when the service is not running.</returns>
        private static string Send(string request) => Send(request, PipePath);

        /// <summary>Sends one line to the pipe at that path and reads one back, as to the service. Also the music player's.</summary>
        /// <returns>The answer line, or null when nothing answers there.</returns>
        internal static string Send(string request, string pipePath)
        {
            var pipe = Open(pipePath);
            if (pipe == InvalidHandle)
            {
                return null;
            }

            try
            {
                if (pipePath == PipePath && !IsServicePipe(pipe))
                {
                    return null;
                }

                var bytes = Encoding.UTF8.GetBytes(request + "\n");
                if (!WriteOverlapped(pipe, bytes))
                {
                    return null;
                }

                // Buffer raw bytes up to MaxResponseBytes and decode UTF-8 once so multi-byte characters
                // split across 4 KB reads are never corrupted.
                using (var answer = new MemoryStream())
                {
                    var buffer = new byte[4096];
                    uint read;
                    while (ReadOverlapped(pipe, buffer, (uint)buffer.Length, out read) && read > 0)
                    {
                        var take = (int)Math.Min(read, (uint)(MaxResponseBytes - answer.Length));
                        if (take <= 0)
                        {
                            return null;
                        }

                        var newline = Array.IndexOf(buffer, (byte)'\n', 0, take);
                        if (newline >= 0)
                        {
                            answer.Write(buffer, 0, newline);
                            return Encoding.UTF8.GetString(answer.GetBuffer(), 0, (int)answer.Length).TrimEnd('\r');
                        }

                        answer.Write(buffer, 0, take);
                        if (answer.Length >= MaxResponseBytes)
                        {
                            return null;
                        }
                    }

                    return answer.Length > 0 ? Encoding.UTF8.GetString(answer.GetBuffer(), 0, (int)answer.Length).TrimEnd('\r') : null;
                }
            }
            finally
            {
                CloseHandle(pipe);
            }
        }

        private static bool WriteOverlapped(IntPtr pipe, byte[] buffer)
        {
            var offset = 0;
            while (offset < buffer.Length)
            {
                var chunk = buffer.Length - offset;
                var slice = offset == 0 ? buffer : new byte[chunk];
                if (offset > 0)
                {
                    Buffer.BlockCopy(buffer, offset, slice, 0, chunk);
                }

                uint written;
                if (!IoOverlapped(pipe, slice, (uint)chunk, isWrite: true, out written) || written == 0)
                {
                    return false;
                }

                offset += (int)written;
            }

            return true;
        }

        private static bool ReadOverlapped(IntPtr pipe, byte[] buffer, uint count, out uint read) =>
            IoOverlapped(pipe, buffer, count, isWrite: false, out read);

        private static bool IoOverlapped(IntPtr pipe, byte[] buffer, uint count, bool isWrite, out uint transferred)
        {
            transferred = 0;
            var ev = CreateEventW(IntPtr.Zero, true, false, null);
            if (ev == IntPtr.Zero)
            {
                return false;
            }

            var overlappedPtr = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(NativeOverlapped)));
            var pin = GCHandle.Alloc(buffer, GCHandleType.Pinned);
            try
            {
                Marshal.StructureToPtr(new NativeOverlapped { EventHandle = ev }, overlappedPtr, false);
                uint immediate;
                var ok = isWrite
                    ? WriteFile(pipe, buffer, count, out immediate, overlappedPtr)
                    : ReadFile(pipe, buffer, count, out immediate, overlappedPtr);

                if (ok)
                {
                    transferred = immediate;
                    return true;
                }

                var error = Marshal.GetLastWin32Error();
                if (error != ErrorIoPending)
                {
                    return false;
                }

                var waited = WaitForSingleObject(ev, IoTimeoutMs);
                if (waited != WaitObject0)
                {
                    CancelIoEx(pipe, overlappedPtr);
                    uint dummy;
                    GetOverlappedResult(pipe, overlappedPtr, out dummy, true);
                    return false;
                }

                return GetOverlappedResult(pipe, overlappedPtr, out transferred, true);
            }
            finally
            {
                pin.Free();
                Marshal.FreeHGlobal(overlappedPtr);
                CloseHandle(ev);
            }
        }

        private static IntPtr Open(string pipePath)
        {
            var extended = new CreateFile2ExtendedParameters
            {
                Size = (uint)Marshal.SizeOf(typeof(CreateFile2ExtendedParameters)),
                FileFlags = FileFlagOverlapped,
                SecurityQosFlags = SecuritySqosPresent | SecurityIdentification
            };

            // The service takes one request at a time, so a busy pipe is tried again shortly.
            for (var tries = 0; tries < 20; tries++)
            {
                var pipe = CreateFile2(pipePath, GenericRead | GenericWrite, 0, OpenExisting, ref extended);
                if (pipe != InvalidHandle)
                {
                    return pipe;
                }

                if (Marshal.GetLastWin32Error() != ErrorPipeBusy)
                {
                    break;
                }

                Thread.Sleep(50);
            }

            return InvalidHandle;
        }

        private static bool IsServicePipe(IntPtr pipe)
        {
            uint serverPid;
            if (!GetNamedPipeServerProcessId(pipe, out serverPid) || serverPid == 0)
            {
                return false;
            }

            var expectedPid = ServicePid();
            if (expectedPid > 0)
            {
                return serverPid == expectedPid;
            }

            uint sessionId;
            return ProcessIdToSessionId(serverPid, out sessionId) && sessionId == 0;
        }

        private static uint ServicePid()
        {
            var manager = OpenSCManager(null, null, ScManagerConnect);
            if (manager == IntPtr.Zero)
            {
                return 0;
            }

            try
            {
                var service = OpenService(manager, AutoTdpProtocol.ServiceName, ServiceQueryStatus);
                if (service == IntPtr.Zero)
                {
                    return 0;
                }

                try
                {
                    var status = new int[9];
                    int needed;
                    if (!QueryServiceStatusEx(service, ScStatusProcessInfo, status, status.Length * sizeof(int), out needed))
                    {
                        return 0;
                    }

                    return status[1] == ServiceRunningState && status[7] > 0 ? (uint)status[7] : 0;
                }
                finally
                {
                    CloseServiceHandle(service);
                }
            }
            finally
            {
                CloseServiceHandle(manager);
            }
        }

        /// <returns>Why it could not be started, or null.</returns>
        private static string StartService()
        {
            var manager = OpenSCManager(null, null, ScManagerConnect);
            if (manager == IntPtr.Zero)
            {
                return "Windows could not start TDP Engine from Game Bar. Start a game from the Handheld Optimiser game library to start it.";
            }

            try
            {
                var service = OpenService(manager, AutoTdpProtocol.ServiceName, ServiceStart);
                if (service == IntPtr.Zero)
                {
                    return Marshal.GetLastWin32Error() == ErrorServiceDoesNotExist
                        ? "TDP Engine is not installed. Reinstall Handheld Optimiser to add it."
                        : "Windows could not start TDP Engine from Game Bar. Start a game from the Handheld Optimiser game library to start it.";
                }

                try
                {
                    if (!StartServiceW(service, 0, IntPtr.Zero) && Marshal.GetLastWin32Error() != ErrorAlreadyRunning)
                    {
                        return "Windows could not start TDP Engine. Restart the handheld and try again.";
                    }

                    return null;
                }
                finally
                {
                    CloseServiceHandle(service);
                }
            }
            finally
            {
                CloseServiceHandle(manager);
            }
        }

        // .NET Native only binds calls outside the UWP API set when they are marked ExactSpelling. Starting a
        // service is one: Store apps may not, but this widget is sideloaded.
        private static readonly IntPtr InvalidHandle = new IntPtr(-1);
        private const uint GenericRead = 0x80000000;
        private const uint GenericWrite = 0x40000000;
        private const uint OpenExisting = 3;
        private const uint FileFlagOverlapped = 0x40000000;
        private const int ErrorIoPending = 997;
        private const uint SecuritySqosPresent = 0x00100000;
        private const uint SecurityIdentification = 0x00010000;
        private const int ErrorPipeBusy = 231;
        private const uint WaitObject0 = 0;
        private const uint IoTimeoutMs = 5000;
        private const int MaxResponseBytes = 1024 * 1024;
        private const uint ScManagerConnect = 0x0001;
        private const uint ServiceQueryStatus = 0x0004;
        private const uint ServiceStart = 0x0010;
        private const int ScStatusProcessInfo = 0;
        private const int ServiceRunningState = 4;
        private const int ErrorAlreadyRunning = 1056;
        private const int ErrorServiceDoesNotExist = 1060;

        [StructLayout(LayoutKind.Sequential)]
        private struct CreateFile2ExtendedParameters
        {
            public uint Size;
            public uint FileAttributes;
            public uint FileFlags;
            public uint SecurityQosFlags;
            public IntPtr SecurityAttributes;
            public IntPtr TemplateFile;
        }

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateFile2(string fileName, uint access, uint share, uint creation, ref CreateFile2ExtendedParameters parameters);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern IntPtr CreateEventW(IntPtr attributes, bool manualReset, bool initialState, string name);

        [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
        private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

        [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
        private static extern bool GetOverlappedResult(IntPtr file, IntPtr overlapped, out uint transferred, bool wait);

        [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
        private static extern bool CancelIoEx(IntPtr file, IntPtr overlapped);

        [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
        private static extern bool GetNamedPipeServerProcessId(IntPtr pipe, out uint processId);

        [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
        private static extern bool ProcessIdToSessionId(uint processId, out uint sessionId);

        [DllImport("advapi32.dll", SetLastError = true, ExactSpelling = true)]
        private static extern bool QueryServiceStatusEx(IntPtr service, int infoLevel, int[] buffer, int size, out int needed);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool WriteFile(IntPtr file, byte[] buffer, uint count, out uint written, IntPtr overlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool ReadFile(IntPtr file, byte[] buffer, uint count, out uint read, IntPtr overlapped);

        [DllImport("kernel32.dll")]
        private static extern bool CloseHandle(IntPtr handle);

        [DllImport("advapi32.dll", EntryPoint = "OpenSCManagerW", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern IntPtr OpenSCManager(string machine, string database, uint access);

        [DllImport("advapi32.dll", EntryPoint = "OpenServiceW", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern IntPtr OpenService(IntPtr manager, string name, uint access);

        [DllImport("advapi32.dll", SetLastError = true, ExactSpelling = true)]
        private static extern bool StartServiceW(IntPtr service, uint argumentCount, IntPtr arguments);

        [DllImport("advapi32.dll", ExactSpelling = true)]
        private static extern bool CloseServiceHandle(IntPtr handle);
    }
}
