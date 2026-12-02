using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HandheldOptimiser.Models;
using HandheldOptimiser.Services;

namespace HandheldOptimiser.ViewModels;

/// <summary>
/// One tweak's tile: its name and its switch, with the risk badge, the description and any warning
/// in the detail that opens when the tile is pressed.
/// </summary>
public sealed partial class TweakItemViewModel : ObservableObject, ITile
{
    private readonly TweakEngine _engine;
    private readonly TweakStateStore _states;
    private readonly IShell _shell;

    /// <summary>
    /// Guards against the toggle's change handler firing while we are programmatically syncing the
    /// switch to detected state, which would immediately re-apply or revert the tweak.
    /// </summary>
    private bool _suppressToggleHandling;

    public Tweak Tweak { get; }

    [ObservableProperty]
    private TweakState _state = TweakState.Unknown;

    /// <summary>
    /// False until the tweak's first check answers. The switch cannot be used before then: it would
    /// show "off" for a tweak that may be on, and pressing it would apply or revert on a guess.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StateText), nameof(HasStateNote))]
    private bool _isKnown;

    /// <summary>Whether this tile's detail is showing under its row.</summary>
    [ObservableProperty]
    private bool _isOpen;

    [ObservableProperty]
    private bool _isOn;

    [ObservableProperty]
    private bool _isWorking;

    public TweakItemViewModel(Tweak tweak, TweakEngine engine, TweakStateStore states, IShell shell)
    {
        Tweak = tweak;
        _engine = engine;
        _states = states;
        _shell = shell;

        // Rows live as long as the app does, so this is never unhooked.
        _states.Changed += changed =>
        {
            if (changed.Id == Tweak.Id)
            {
                ShowState();
            }
        };

        ShowState();
    }

    public string Name => Tweak.Name;
    public string Description => Tweak.Description;
    public string? Warning => Tweak.Warning;
    public bool HasWarning => !string.IsNullOrWhiteSpace(Tweak.Warning);
    public bool RequiresReboot => Tweak.RequiresReboot;

    /// <summary>False when the tweak works around a fault on one device family and this is another device.</summary>
    public bool IsForThisDevice => _engine.IsForThisDevice(Tweak);

    public bool HasDeviceBadge => !IsForThisDevice;
    public string DeviceBadge => Tweak.OnlyFor is { } device ? $"{device.DisplayName()} only" : string.Empty;

    public string RiskBadge => Tweak.Risk switch
    {
        RiskLevel.Safe => "Safe",
        RiskLevel.Moderate => "Trade-off",
        RiskLevel.SecurityTradeoff => "Security impact",
        RiskLevel.Breaking => "Breaks features",
        _ => string.Empty
    };

    /// <summary>
    /// Whether the tile says what state the tweak is in. The switch already says on or off, so the
    /// tile only adds words when the answer is neither: still being checked, partly applied, or an error.
    /// </summary>
    public bool HasStateNote => !IsKnown || State is TweakState.Partial or TweakState.Error or TweakState.Unknown;

    public string StateText => !IsKnown ? "Checking…" : State switch
    {
        TweakState.Applied => "Optimised",
        TweakState.NotApplied => "Default",
        TweakState.Partial => "Partly applied",
        TweakState.Error => "Error",
        _ => "Unknown"
    };

    /// <summary>
    /// Shows what the store holds for this tweak. While a later check is out the last state stays up,
    /// so a re-check changes rows in place and does not blank them.
    /// </summary>
    private void ShowState()
    {
        var found = _states.StateOf(Tweak);
        IsKnown = found is not null;
        State = found ?? TweakState.Unknown;
    }

    partial void OnStateChanged(TweakState value)
    {
        OnPropertyChanged(nameof(StateText));
        OnPropertyChanged(nameof(HasStateNote));
        SyncToggleToState();
    }

    /// <summary>
    /// Puts the switch back in line with the detected state. OnStateChanged alone is not enough: when an
    /// apply is aborted or a revert has no undo data, State does not change, so the switch would keep the
    /// position the user tapped it to while the tweak stays as it was.
    /// </summary>
    private void SyncToggleToState()
    {
        _suppressToggleHandling = true;
        IsOn = State == TweakState.Applied;
        _suppressToggleHandling = false;
    }

    /// <summary>
    /// Called by the view when the user flips the switch. Applying runs the full pipeline including a
    /// restore point; reverting uses the journal.
    /// </summary>
    [RelayCommand]
    private async Task ToggleAsync()
    {
        if (_suppressToggleHandling)
        {
            return;
        }

        if (_shell.IsBusy || !IsKnown)
        {
            SyncToggleToState();
            return;
        }

        var turningOn = IsOn;

        // The warning is not on show until the tile is opened, so it is put in front of the player here.
        if (turningOn && TweakPrompts.AsksFirst(Tweak, IsForThisDevice))
        {
            string?[] parts =
            [
                Tweak.Description,
                Tweak.Warning,
                IsForThisDevice
                    ? null
                    : $"This works around a {Tweak.OnlyFor?.DisplayName()} fault, and this device is not a " +
                      $"{Tweak.OnlyFor?.DisplayName()}. Only apply it if you know this device has the same problem."
            ];

            var confirmed = await _shell.ConfirmAsync(
                Tweak.Name,
                string.Join("\n\n", parts.Where(p => !string.IsNullOrWhiteSpace(p))),
                "Apply anyway");

            if (!confirmed)
            {
                SyncToggleToState();
                return;
            }
        }

        var useDefaultFallback = false;
        if (!turningOn && !_engine.HasUndoDataFor(Tweak) && _engine.CanRevertToDefault(Tweak))
        {
            var confirmed = await _shell.ConfirmAsync(
                "Restore Windows default",
                $"No undo data was recorded for \"{Tweak.Name}\", because it was not applied by this app.\n\n" +
                "Handheld Optimiser can restore the standard Windows default instead.",
                "Restore default");

            if (!confirmed)
            {
                SyncToggleToState();
                return;
            }

            useDefaultFallback = true;
        }

        await _shell.RunExclusiveAsync(
            turningOn ? $"Applying {Tweak.Name}"
                : useDefaultFallback ? $"Restoring default for {Tweak.Name}"
                : $"Reverting {Tweak.Name}",
            async (progress, ct) =>
            {
                IsWorking = true;

                try
                {
                    if (turningOn)
                    {
                        var summary = await _engine.ApplyAsync([Tweak], Tweak.Name, createRestorePoint: true, progress, ct);

                        if (summary.Aborted)
                        {
                            await _shell.ConfirmAsync("Nothing was changed", summary.AbortReason ?? "Aborted.", "OK");
                        }

                        if (summary.RebootRequired)
                        {
                            _shell.NotifyRebootRequired();
                        }
                    }
                    else
                    {
                        var result = await _engine.RevertAsync(Tweak, ct, useDefaultIfMissing: useDefaultFallback);

                        if (result.Status == ResultStatus.Blocked)
                        {
                            await _shell.ConfirmAsync("Cannot undo", result.Message ?? "No undo data.", "OK");
                        }

                        if (result.RebootRequired && !result.IsFailure)
                        {
                            _shell.NotifyRebootRequired();
                        }
                    }

                    // One tweak can move another (two that share a setting), so those are checked
                    // again with it. Only this one is waited for; the rest answer in the background.
                    await _states.CheckRelatedAsync([Tweak], ct);
                }
                finally
                {
                    IsWorking = false;
                }
            });

        // Also covers the run being turned away because another operation had just started.
        SyncToggleToState();
    }
}
