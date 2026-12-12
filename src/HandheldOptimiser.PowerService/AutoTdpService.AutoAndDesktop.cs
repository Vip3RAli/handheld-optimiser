namespace HandheldOptimiser.PowerService;

internal sealed partial class AutoTdpService
{
    // ----- Auto -----

    /// <summary>
    /// Makes a session an Auto one: fans in fine steps. CPU boost is not Auto's: it stays as the player sets it in
    /// the widget, in Auto as in Manual, which the player asked for on 2026-10-28. The first fan step is picked
    /// here; <see cref="Set"/> writes it.
    /// </summary>
    private static void StartAuto(Control control, bool onBattery, int? temperature)
    {
        control.Auto = true;
        control.OnBattery = onBattery;
        control.FanCurve = AutoTdpProtocol.DynamicFans;
        control.Dynamic = null;
        control.DynamicPick = null;
        control.BoostOn = CpuBoost.Read() ?? false;
        control.Fine = new FineFans();
        control.FineStep = null;
        PickFans(control, MonotonicClock.UtcNow, temperature);
    }

    /// <summary>
    /// A session made Auto, or kept Auto, for this frame rate (0 for none): TDP Engine's range for the power
    /// source, its controller kept where the settings are the same, as <see cref="Update"/> keeps it.
    /// </summary>
    private Control ToAuto(Control old, int targetFps)
    {
        var onBattery = CpuBoost.OnBattery();
        var settings = AutoMode.Settings(targetFps, old.Settings?.TemperatureLimit ?? 0, onBattery);
        var controller = old.Controller is { } running && old.Settings == settings ? running
            : new AutoTdpController(settings, Math.Clamp(WattsNow(old) ?? (settings.MinWatts + settings.MaxWatts + 1) / 2,
                settings.MinWatts, settings.MaxWatts));

        var control = old with { Settings = settings, Controller = controller };
        control.AutoSettings = settings;
        control.PowerLimit = 0;
        control.FixedWatts = null;
        if (!old.Auto)
        {
            StartAuto(control, onBattery, _power!.ReadTemperature());
        }

        return control;
    }

    /// <summary>
    /// Updates Auto's upper wattage limit in place when the power source changes, preserving the running
    /// controller's learned history and thermal memory.
    /// </summary>
    private Control SyncAutoPowerSource(Control control, DateTime now, int? temperature)
    {
        if (!control.Auto)
        {
            return control;
        }

        var onBattery = CpuBoost.OnBattery();
        if (onBattery == control.OnBattery || control.Settings is not { } old || control.Controller is not { } running)
        {
            return control;
        }

        var settings = old with { MaxWatts = AutoMode.TopWatts(onBattery) };
        control = control with { Settings = settings };
        control.AutoSettings = settings;
        control.OnBattery = onBattery;
        _control = control;

        if (running.SetMaxWatts(now, settings.MaxWatts) is { } clamped)
        {
            Apply(control, clamped, temperature);
        }

        Log.Write($"Auto: {(onBattery ? "on battery" : "plugged in")}, so up to {settings.MaxWatts} W, at {running.Watts} W");
        return control;
    }

    /// <summary>
    /// One second of an Auto session: the fans follow the power and the player's CPU boost.
    /// </summary>
    private Control TickAuto(Control control, DateTime now, int? temperature)
    {
        // Read each second, as the player can switch it in the widget at any time, and the fans run a little
        // harder while it is on.
        var watts = WattsNow(control) ?? 0;
        control.BoostOn = CpuBoost.Read() ?? control.BoostOn;

        if (PickFans(control, now, temperature))
        {
            ApplyFans(control);
            Log.Write($"Auto: fans step {control.FineStep} of {FineFans.Steps}, {temperature?.ToString() ?? "?"} °C, {watts} W, boost {(control.BoostOn ? "on" : "off")}");
        }

        return control;
    }

    /// <summary>Picks the fans' step in Auto, and sets its curve when the step changed.</summary>
    /// <returns>Whether the step changed, so the curve needs writing.</returns>
    private static bool PickFans(Control control, DateTime now, int? temperature)
    {
        if (control.Fine is not { } fine)
        {
            return false;
        }

        var fanWatts = PowerLimits.EffectiveFanWatts(WattsNow(control), control.LastEnvelope);
        var step = fine.Pick(now, temperature, fanWatts, TopWatts(control), TemperatureLimit(control), control.BoostOn);
        if (step == control.FineStep)
        {
            return false;
        }

        control.FineStep = step;
        control.Curve = FanCurves.Blend(step);
        return true;
    }

    /// <summary>Ends Auto for a session, as it ends or turns Manual. Boost was never Auto's, so it is left as it is.</summary>
    private static void EndAuto(Control control)
    {
        control.Auto = false;
        control.Fine = null;
        control.FineStep = null;
    }

    /// <summary>
    /// Auto or Manual, from the widget: saved, and applied at once to a running session. Back to Manual, the
    /// session takes the manual choices as the widget would send them, which ends it when there are none.
    /// Called under the gate.
    /// </summary>
    private AutoTdpStatus SetMode(AutoTdpRequest request, int client)
    {
        var auto = AutoMode.IsAuto(request.Mode);
        _idleSince = MonotonicClock.UtcNow;
        if (auto != _engine.Auto)
        {
            _engine.SetMode(auto);
            Log.Write($"Mode set to {(auto ? "Auto" : "Manual")}");

            if (_control is { } control && _power is not null)
            {
                var target = AutoMode.ShownTarget(control.Settings?.TargetFps ?? 0);
                if (auto)
                {
                    var temperature = _power.ReadTemperature();
                    _control = ToAuto(control, target);
                    Set(_control, temperature);
                    Log.Write($"{Describe(_control)}, changed to Auto in Game Bar");
                    _last = Status(_control, null, temperature);
                }
                else
                {
                    EndAuto(control);
                    return Update(new AutoTdpRequest(AutoTdpProtocol.Update, target, PowerLimit: _engine.ManualPowerLimit,
                        FanCurve: _engine.ManualFans), client);
                }
            }
            else if (!auto)
            {
                StopDesktopFans(restoreVendorMode: true);
            }
            else
            {
                TickDesktopFans(MonotonicClock.UtcNow, _power?.ReadTemperature(), null);
            }
        }

        return _error is not null && _control is null ? new AutoTdpStatus(false, Error: _error) : _last;
    }

    private AutoTdpStatus SetAcBoostBursts(AutoTdpRequest request)
    {
        if (request.AcBoostBursts is not { } allow)
        {
            return _last with { Error = "The request did not say whether to allow AC boost." };
        }

        _engine.SetAcBoostBursts(allow);
        _idleSince = MonotonicClock.UtcNow;
        Log.Write($"AC boost {(allow ? "enabled (up to 43/53 W on charger)" : "disabled")}");

        if (_control is { } control && _power is not null && WattsNow(control) is { } watts)
        {
            Apply(control, watts, _power.ReadTemperature());
        }

        return _error is not null && _control is null ? new AutoTdpStatus(false, Error: _error) : _last;
    }

    // With fans only there are no settings, so Dynamic measures from the default limit.
    private static int TemperatureLimit(Control control) =>
        control.Settings?.TemperatureLimit ?? AutoTdpProtocol.DefaultTemperature;

    /// <summary>The power limit set now: TDP Engine's, or a fixed one from the widget. Null when Armoury Crate sets it.</summary>
    private static int? WattsNow(Control control) => control.Controller?.Watts ?? control.FixedWatts;

    /// <summary>The most it could be: the top of TDP Engine's range, or the highest allowed for a fixed limit. 0 when Armoury Crate sets it.</summary>
    private static int TopWatts(Control control) =>
        control.Settings?.MaxWatts ?? (control.FixedWatts is null ? 0 : AutoTdpProtocol.HighestWatts);

    private AutoTdpStatus SetDesktopFans(AutoTdpRequest request)
    {
        var fans = FanCurve(request.FanCurve ?? request.DesktopFans);
        _engine.SaveDesktopFans(fans);
        _idleSince = MonotonicClock.UtcNow;
        _desktopFansRefused = false;
        _desktopFanFailures = 0;
        _desktopFine = null;
        _desktopFineStep = null;
        Log.Write($"Auto desktop fan curve set to {fans ?? "default"}");

        if (_control is null)
        {
            TickDesktopFans(MonotonicClock.UtcNow, _power?.ReadTemperature(), null);
        }

        return _error is not null && _control is null ? new AutoTdpStatus(false, Error: _error) : _last;
    }

    private bool DesktopFansWanted() =>
        _engine.Auto && !string.IsNullOrEmpty(_engine.DesktopFans) && !_desktopFansRefused;

    private void TickDesktopFans(DateTime now, int? temperature, FrameCounter.FrameRates? frames)
    {
        if (_power is null)
        {
            return;
        }

        var gameRendering = IsGameRenderingForDesktop(frames);
        var fullScreen = IsFullScreenModeActive(now);
        if (!DesktopFans.ShouldApply(_engine.Auto, _engine.DesktopFans, _control is not null, gameRendering, fullScreen)
            || _desktopFansRefused)
        {
            StopDesktopFans(restoreVendorMode: true);
            return;
        }

        byte[]? curve;
        var stepChanged = false;
        if (_engine.DesktopFans == AutoTdpProtocol.DynamicFans)
        {
            _desktopFine ??= new FineFans();
            var boost = CpuBoost.Read() ?? false;
            var step = _desktopFine.Pick(now, temperature, null, 0, AutoTdpProtocol.DefaultTemperature, boost);
            if (step != _desktopFineStep || _desktopCurve is null)
            {
                _desktopFineStep = step;
                curve = FanCurves.Blend(step);
                stepChanged = true;
            }
            else
            {
                curve = _desktopCurve;
            }
        }
        else
        {
            curve = FanCurves.For(_engine.DesktopFans);
            if (curve is null)
            {
                StopDesktopFans(restoreVendorMode: true);
                return;
            }

            stepChanged = _desktopCurve is null || !curve.AsSpan().SequenceEqual(_desktopCurve);
        }

        if (_desktopFansApplied && !stepChanged && now - _desktopLastFans < Reassert)
        {
            return;
        }

        if (!_desktopFansApplied)
        {
            _desktopRestoreMode = _power.ReadVendorMode() ?? _power.DefaultVendorMode;
            MarkHolding(_desktopRestoreMode.Value);
        }

        _desktopLastFans = now;
        if (_power.SetFanCurve(curve))
        {
            var first = !_desktopFansApplied;
            _desktopFansApplied = true;
            _desktopFanFailures = 0;
            _desktopCurve = curve;
            if (first || stepChanged)
            {
                var detail = _engine.DesktopFans == AutoTdpProtocol.DynamicFans && _desktopFineStep is { } s
                    ? $"step {s} of {FineFans.Steps}"
                    : _engine.DesktopFans;
                Log.Write($"Desktop fans: {detail}, {temperature?.ToString() ?? "?"} °C");
            }

            return;
        }

        _desktopFanFailures++;
        if (_desktopFansApplied && _desktopFanFailures < 3)
        {
            Log.Write($"The firmware refused the desktop {_engine.DesktopFans} fan curve (attempt {_desktopFanFailures}); retrying");
            return;
        }

        Log.Write($"The firmware refused the desktop {_engine.DesktopFans} fan curve, so the fans are left as they were");
        _desktopFansRefused = true;
        StopDesktopFans(restoreVendorMode: true);
    }

    private void StopDesktopFans(bool restoreVendorMode)
    {
        if (_desktopFansApplied && restoreVendorMode && _power is not null)
        {
            var mode = _desktopRestoreMode ?? _power.DefaultVendorMode;
            _power.SetVendorMode(mode);
            if (_control is null)
            {
                MarkHolding(null);
            }
        }

        _desktopFansApplied = false;
        _desktopFine = null;
        _desktopFineStep = null;
        _desktopCurve = null;
        _desktopFanFailures = 0;
    }

    private bool IsGameRenderingForDesktop(FrameCounter.FrameRates? frames)
    {
        if (frames is null)
        {
            return false;
        }

        if (_suppressedFolder is not null)
        {
            var (suppressedFps, _, _) = GameFps(frames.Rendered, _suppressedFolder, null);
            if (suppressedFps >= GameFrames)
            {
                return true;
            }
        }

        if (_playerLibrary is { Length: > 0 } library)
        {
            var (libraryFps, _, _) = GameFps(frames.Rendered, null, library);
            if (libraryFps >= GameFrames)
            {
                return true;
            }
        }

        return false;
    }

    private bool IsFullScreenModeActive(DateTime now)
    {
        if (_sessionFullScreen && now - _sessionFullScreenAt <= SessionFullScreenLease)
        {
            return true;
        }

        try
        {
            return IsGamingFullScreenExperienceActive();
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

}
