using HandheldOptimiser.Models;
using HandheldOptimiser.TweakDefinitions;

namespace HandheldOptimiser.Services;

public sealed class ApplyRunSummary
{
    public List<TweakResult> Results { get; } = [];
    public bool RestorePointCreated { get; set; }
    public bool Aborted { get; set; }
    public string? AbortReason { get; set; }

    public bool RebootRequired => Results.Any(r => r.RebootRequired && r.Status == ResultStatus.Success);
    public int Applied => Results.Count(r => r.Status == ResultStatus.Success);
    public int AlreadyDone => Results.Count(r => r.Status == ResultStatus.NoChangeNeeded);
    public int Failures => Results.Count(r => r.IsFailure);
}

/// <summary>
/// Orchestrates everything: restore point, then tweaks, then journalling.
///
/// The ordering matters and is not negotiable. A restore point that is created after the first registry
/// write is worse than useless, because it would snapshot the already-modified machine.
/// </summary>
public sealed class TweakEngine
{
    private readonly LogService _log;
    private readonly RestorePointService _restorePoints;
    private readonly ITweakJournal _journal;
    private readonly TweakContext _context;

    public IReadOnlyList<Tweak> AllTweaks { get; }

    /// <summary>The handheld this is running on, which decides whether device-specific tweaks apply.</summary>
    public HandheldDevice Device { get; }

    public TweakEngine(
        LogService log,
        IRegistryStore registry,
        PowerShellRunner runner,
        RestorePointService restorePoints,
        ITweakJournal journal,
        HandheldDevice device)
    {
        _log = log;
        _restorePoints = restorePoints;
        _journal = journal;
        _context = new TweakContext(log, registry, runner) { Checkpoint = RecordCheckpoint };
        Device = device;

        AllTweaks = TweakCatalog.All;

        PowerActions = TweakDefinitions.PowerActions.All;
    }

    public IReadOnlyList<PowerAction> PowerActions { get; }

    public TweakContext Context => _context;

    public Tweak? FindById(string id) => AllTweaks.FirstOrDefault(t => t.Id == id);

    public bool IsForThisDevice(Tweak tweak) => tweak.OnlyFor is null || tweak.OnlyFor == Device;

    public IEnumerable<Tweak> OneClickTweaks => AllTweaks.Where(t => t.IncludeInOneClick && IsForThisDevice(t));

    public async Task<TweakState> DetectAsync(Tweak tweak, CancellationToken ct = default) =>
        await tweak.DetectAsync(_context, ct);

    /// <summary>
    /// Applies a set of tweaks, creating one restore point first.
    /// </summary>
    /// <param name="createRestorePoint">
    /// When true (the default), the run aborts if no checkpoint could be made. Passing false is only for
    /// a user who has explicitly acknowledged running without a safety net.
    /// </param>
    public async Task<ApplyRunSummary> ApplyAsync(
        IReadOnlyList<Tweak> tweaks,
        string runDescription,
        bool createRestorePoint = true,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        var summary = new ApplyRunSummary();

        if (tweaks.Count == 0)
        {
            _log.Warning("Nothing selected, nothing to do.");
            return summary;
        }

        _log.Info($"=== {runDescription}: {tweaks.Count} tweak(s) selected ===");

        if (createRestorePoint)
        {
            progress?.Report("Creating System Restore point…");

            var rp = await _restorePoints.CreateAsync($"Handheld Optimiser: {runDescription}", ct);
            summary.RestorePointCreated = rp.Created;

            if (!rp.Created)
            {
                summary.Aborted = true;
                summary.AbortReason =
                    $"No System Restore point could be created ({rp.Message}). Nothing was changed. " +
                    "Turn on System Protection for the C: drive, then try again.";

                _log.Error("ABORTED before making any change: no restore point.");
                return summary;
            }
        }
        else
        {
            _log.Warning("Proceeding WITHOUT a restore point at the user's explicit request.");
        }

        foreach (var tweak in tweaks)
        {
            ct.ThrowIfCancellationRequested();

            progress?.Report(tweak.Name);

            var journalEntry = tweak.NewJournalEntry();
            TweakResult result;

            try
            {
                // The registry originals are saved before the script half runs, so a crash, a forced
                // close or a hang in PowerShell cannot leave registry changes with no undo data.
                result = await tweak.ApplyAsync(_context, journalEntry, RecordCheckpoint, ct);
            }
            finally
            {
                // Journalled whenever the tweak captured undo data, whatever its result, and also when
                // it was cancelled or threw. A tweak that stops partway has usually already changed
                // something (the first registry values, some of its services, the home app
                // registration), and without this entry those changes could not be reverted. Values
                // that were already optimised are never snapshotted, so a no-op run records nothing.
                if (journalEntry.RegistrySnapshots.Count > 0 || journalEntry.CapturedState.Count > 0)
                {
                    _journal.Record(journalEntry);
                }
            }

            summary.Results.Add(result);

            switch (result.Status)
            {
                case ResultStatus.Success:
                    _log.Success(result.Message ?? $"{tweak.Name} applied.");
                    break;
                case ResultStatus.NoChangeNeeded:
                    _log.Info(result.Message ?? $"{tweak.Name} was already applied.");
                    break;
                default:
                    _log.Error(result.Message ?? $"{tweak.Name} failed.");
                    break;
            }
        }

        _log.Info($"=== Finished: {summary.Applied} applied, {summary.AlreadyDone} already set, " +
                  $"{summary.Failures} failed ===");

        if (summary.RebootRequired)
        {
            _log.Warning("A restart is required before some of these changes take effect.");
        }

        return summary;
    }

    /// <summary>
    /// Saves what a tweak has captured so far. A copy is recorded rather than the entry itself: the
    /// journal keeps the object it is first given, and it only saves again when a later record adds
    /// something it does not already hold, so recording the same object twice would never save what
    /// the script half added to it.
    /// </summary>
    private void RecordCheckpoint(TweakJournalEntry entry) =>
        _journal.Record(new TweakJournalEntry
        {
            TweakId = entry.TweakId,
            TweakName = entry.TweakName,
            AppliedAtUtc = entry.AppliedAtUtc,
            RegistrySnapshots = [.. entry.RegistrySnapshots],
            CapturedState = new Dictionary<string, string>(entry.CapturedState)
        });

    public bool HasUndoDataFor(Tweak tweak) => _journal.Find(tweak.Id) is not null;

    public bool CanRevertToDefault(Tweak tweak) => tweak.HasDefaultRollback;

    /// <summary>
    /// Reverts a tweak using the snapshot recorded when it was applied. A tweak with no journal entry
    /// cannot be reverted unless <paramref name="useDefaultIfMissing"/> is true and the tweak defines
    /// known-good Windows defaults.
    /// </summary>
    public async Task<TweakResult> RevertAsync(Tweak tweak, CancellationToken ct = default, bool useDefaultIfMissing = false)
    {
        var entry = _journal.Find(tweak.Id);
        var usingDefault = false;

        if (entry is null)
        {
            if (useDefaultIfMissing && tweak.HasDefaultRollback)
            {
                try
                {
                    entry = await tweak.BuildDefaultRollbackJournalAsync(_context, ct);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _log.Error($"Could not prepare default rollback for \"{tweak.Name}\": {ex.Message}");
                    return TweakResult.Fail(tweak.Id, $"\"{tweak.Name}\" could not be reset to its Windows default. The console has the detail.");
                }

                usingDefault = entry is not null;
            }

            if (entry is null)
            {
                var message = $"No undo data recorded for \"{tweak.Name}\". It was not applied by this app, " +
                              "so there is no original value to restore.";
                _log.Warning(message);
                return TweakResult.Blocked(tweak.Id, message);
            }

            _log.Info($"No undo data recorded for \"{tweak.Name}\"; restoring known-good Windows default.");
        }

        var result = await tweak.RevertAsync(_context, entry, ct);

        if (!result.IsFailure && !usingDefault)
        {
            _journal.Remove(tweak.Id);
        }

        return result;
    }

    public async Task<ApplyRunSummary> RevertAllAsync(
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        var summary = new ApplyRunSummary();
        var entries = _journal.Revertable().ToList();

        if (entries.Count == 0)
        {
            _log.Info("Nothing to revert. The undo journal is empty.");
            return summary;
        }

        _log.Info($"=== Reverting {entries.Count} previously applied tweak(s) ===");

        // Reverse order so tweaks undo in the opposite sequence to how they were applied.
        foreach (var entry in entries.AsEnumerable().Reverse())
        {
            ct.ThrowIfCancellationRequested();

            var tweak = FindById(entry.TweakId);
            if (tweak is null)
            {
                _log.Warning($"Journal references unknown tweak \"{entry.TweakId}\"; skipping.");
                continue;
            }

            progress?.Report(tweak.Name);
            summary.Results.Add(await RevertAsync(tweak, ct));
        }

        _log.Info($"=== Revert finished: {summary.Applied} reverted, {summary.Failures} failed ===");
        return summary;
    }

    public bool HasUndoData => _journal.Revertable().Any();

    /// <summary>
    /// Runs a one-shot maintenance action. Actions that change system configuration take a restore point
    /// first under the same rule as tweaks: no checkpoint, no change. Nothing is journalled, because there
    /// is no prior state to return to.
    /// </summary>
    public async Task<ApplyRunSummary> RunActionAsync(
        PowerAction action,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        var summary = new ApplyRunSummary();

        _log.Info($"=== {action.Name} ===");

        // Checked before the restore point, so a run that cannot go ahead does not leave one behind.
        if (action.Precheck?.Invoke() is { } refusal)
        {
            summary.Aborted = true;
            summary.AbortReason = $"{refusal} Nothing was changed.";
            _log.Warning($"Not run: {refusal}");
            return summary;
        }

        if (action.CreateRestorePoint)
        {
            progress?.Report("Creating System Restore point…");

            var rp = await _restorePoints.CreateAsync($"Handheld Optimiser: {action.Name}", ct);
            summary.RestorePointCreated = rp.Created;

            if (!rp.Created)
            {
                summary.Aborted = true;
                summary.AbortReason =
                    $"No System Restore point could be created ({rp.Message}). Nothing was changed.";
                _log.Error("ABORTED before making any change: no restore point.");
                return summary;
            }
        }

        TweakResult result;
        try
        {
            result = await action.Execute(_context, progress, ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            result = TweakResult.Fail(action.Id, $"\"{action.Name}\" threw: {ex.Message}");
        }

        summary.Results.Add(result);

        if (result.IsFailure)
        {
            _log.Error(result.Message ?? $"{action.Name} failed.");
        }
        else
        {
            _log.Success(result.Message ?? $"{action.Name} finished.");
        }

        if (summary.RebootRequired)
        {
            _log.Warning("A restart is required before this takes full effect.");
        }

        return summary;
    }
}
