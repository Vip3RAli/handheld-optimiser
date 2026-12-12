using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace HandheldOptimiser.HomeLauncher.Library;

internal sealed partial class GameActionsMenu
{
    // ----- Achievements -----

    private void OpenAchievements()
    {
        if (_menu.Tile is not { } tile)
        {
            return;
        }

        _achievementFilter = AchievementFilter.All;
        var ach = Achievements.For(tile.Game);
        PopulateAchievementsRows(ach);
        var subtitle = ach is { Total: > 0 }
            ? $"{ach.Unlocked} of {ach.Total} unlocked ({ach.Percentage}%)"
            : "Sync to check your unlocked achievements";
        _menu.Show(_view.AchievementsItems, null, subtitle);

        if (ach is { Total: > 0 }
            && ach.Items.All(i => i.IconUrl is null && i.LockedIconUrl is null)
            && _autoRefreshedIcons.Add(tile.Game.Key))
        {
            _ = SyncGameAchievementsAsync(quiet: true);
        }
    }

    private bool StepAchievementsRow(Button row, int step)
    {
        if (!ReferenceEquals(row, _view.AchievementsFilterItem))
        {
            return false;
        }

        StepAchievementsFilter(step);
        return true;
    }

    private void StepAchievementsFilter(int step)
    {
        if (_menu.Tile is not { } tile)
        {
            return;
        }

        var values = Enum.GetValues<AchievementFilter>();
        var idx = Array.IndexOf(values, _achievementFilter);
        _achievementFilter = values[(idx + step + values.Length) % values.Length];
        PopulateAchievementsRows(Achievements.For(tile.Game));
    }

    private void PopulateAchievementsRows(GameAchievements? ach)
    {
        CancelAchievementIcons();
        _achievementRows = [];
        _view.AchievementsList.ItemsSource = null;

        if (ach is not { Total: > 0, Items.Count: > 0 })
        {
            _view.AchievementsSummary.Visibility = Visibility.Collapsed;
            _view.AchievementsFilterItem.Visibility = Visibility.Collapsed;
            _view.AchievementsList.Visibility = Visibility.Collapsed;
            _view.AchievementsEmptyText.Text = "No achievements cached yet. Press Sync achievements to check your store.";
            _view.AchievementsEmptyText.Visibility = Visibility.Visible;
            return;
        }

        _view.AchievementsSummary.Visibility = Visibility.Visible;
        _view.AchievementsFilterItem.Visibility = Visibility.Visible;
        _view.AchievementsProgressText.Text = $"{ach.Unlocked} of {ach.Total} unlocked ({ach.Percentage}%)";
        _view.AchievementsProgressFill.ScaleX = ach.Total > 0 ? Math.Clamp((double)ach.Unlocked / ach.Total, 0, 1) : 0;

        var totalScore = ach.Items.Sum(i => i.Gamerscore ?? 0);
        if (totalScore > 0)
        {
            var earnedScore = ach.Items.Where(i => i.Unlocked).Sum(i => i.Gamerscore ?? 0);
            _view.AchievementsScoreText.Text = $"{earnedScore:N0} / {totalScore:N0} G";
            _view.AchievementsScoreText.Visibility = Visibility.Visible;
        }
        else
        {
            _view.AchievementsScoreText.Visibility = Visibility.Collapsed;
        }

        var lockedCount = Math.Max(0, ach.Total - ach.Unlocked);
        _view.AchievementsFilterItem.Tag = _achievementFilter switch
        {
            AchievementFilter.Unlocked => $"Unlocked ({ach.Unlocked})",
            AchievementFilter.Locked => $"Locked ({lockedCount})",
            _ => $"All ({ach.Total})"
        };

        var now = DateTimeOffset.UtcNow;
        var filtered = AchievementRowModel.FilterAndSort(ach.Items, _achievementFilter);
        _achievementRows = filtered.Select(item => new AchievementRowModel(item, now)).ToList();

        if (_achievementRows.Count == 0)
        {
            _view.AchievementsList.Visibility = Visibility.Collapsed;
            _view.AchievementsEmptyText.Text = _achievementFilter == AchievementFilter.Unlocked
                ? "No unlocked achievements yet."
                : "Every achievement is unlocked!";
            _view.AchievementsEmptyText.Visibility = Visibility.Visible;
            return;
        }

        _view.AchievementsEmptyText.Visibility = Visibility.Collapsed;
        _view.AchievementsList.Visibility = Visibility.Visible;
        _view.AchievementsList.ItemsSource = _achievementRows;
        _view.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, LoadVisibleAchievementIcons);
    }

    private void LoadVisibleAchievementIcons()
    {
        if (!ReferenceEquals(_menu.List, _view.AchievementsItems) || _menu.Tile is not { } tile || _achievementRows.Count == 0)
        {
            return;
        }

        var center = _view.AchievementsList.SelectedIndex >= 0 ? _view.AchievementsList.SelectedIndex : 0;
        if (Visuals.Child<ScrollViewer>(_view.AchievementsList) is { ViewportHeight: > 0 } scroller)
        {
            center = Math.Max(center, (int)scroller.VerticalOffset);
        }

        var from = Math.Max(0, center - 6);
        var to = Math.Min(_achievementRows.Count - 1, center + 14);
        var cts = _achievementIconsCts ??= new CancellationTokenSource();
        var token = cts.Token;
        var gameKey = tile.Game.Key;

        for (var i = from; i <= to; i++)
        {
            var row = _achievementRows[i];
            if (row.IconRequested || row.Icon is not null || row.Item.DisplayIconUrl is not { } url)
            {
                continue;
            }

            row.IconRequested = true;
            _ = LoadRowIconAsync(row, gameKey, url, token);
        }
    }

    private async Task LoadRowIconAsync(AchievementRowModel row, string gameKey, string url, CancellationToken token)
    {
        var icon = await Task.Run(() => AchievementIcons.LoadAsync(gameKey, url, token), token);
        if (icon is not null && !token.IsCancellationRequested && ReferenceEquals(_menu.List, _view.AchievementsItems))
        {
            row.Icon = icon;
        }
    }

    private void CancelAchievementIcons()
    {
        _achievementIconsCts?.Cancel();
        _achievementIconsCts?.Dispose();
        _achievementIconsCts = null;
    }

    private void ClearAchievementsBrowser()
    {
        CancelAchievementIcons();
        _achievementRows = [];
        _view.AchievementsList.ItemsSource = null;
    }

    private async Task SyncGameAchievementsAsync(bool quiet)
    {
        if (_syncingAchievements || _menu.Tile is not { } tile)
        {
            return;
        }

        _syncingAchievements = true;
        _view.AchievementsSyncItem.Tag = "Syncing...";
        try
        {
            var synced = await Achievements.SyncGameAsync(tile.Game);
            _continue.ForgetInfo();
            _continue.Update();

            if (tile.Game.Store == GameStore.Xbox && StoreSessions.SignedIn(GameStore.Xbox))
            {
                XboxAccountApi.InvalidateProfileCache();
                _host.RefreshAccount(force: true);
            }

            if (!ReferenceEquals(_menu.List, _view.AchievementsItems) || _menu.Tile != tile)
            {
                return;
            }

            PopulateAchievementsRows(synced);
            _menu.Subtitle = synced is { Total: > 0 }
                ? $"{synced.Unlocked} of {synced.Total} unlocked ({synced.Percentage}%)"
                : "No achievements found for this game";
            if (!quiet)
            {
                _menu.ShowItems(_view.AchievementsSyncItem);
            }
        }
        catch (Exception ex) when (!LibraryApp.IsFatal(ex))
        {
            Program.Log($"Could not sync achievements for {tile.Game.Key}: {ex.Message}");
            if (!quiet)
            {
                _notices.Show("Achievements could not be synced right now.");
            }
        }
        finally
        {
            _syncingAchievements = false;
            _view.AchievementsSyncItem.Tag = null;
        }
    }

    // ----- Save Guard snapshots -----

    private void OpenSaveSnapshots()
    {
        if (_menu.Tile is not { } tile)
        {
            return;
        }

        RefreshSaveSnapshotsRows(tile);
        _menu.Show(_view.SaveSnapshotsItems, null, "Up to 3 rotating backups of this game's save folder");
    }

    private void RefreshSaveSnapshotsRows(GameTile tile)
    {
        _menu.ClearRows(_view.SaveSnapshotsItems);
        var folder = SaveGuard.FindSaveFolder(tile.Game);
        _view.BackupSaveNowItem.IsEnabled = folder is not null;
        _view.BackupSaveNowItem.Tag = folder is null ? "No save folder found" : null;
        _view.SaveFolderSettingItem.Tag = SaveGuard.CustomSaveFolder(tile.Game) is { Length: > 0 }
            ? "Custom"
            : folder is not null ? "Auto" : "Not found";

        var now = DateTimeOffset.UtcNow;
        var snapshots = SaveGuard.SnapshotsFor(tile.Game);
        for (var i = 0; i < snapshots.Count; i++)
        {
            AddRestoreRow(tile, snapshots[i], $"Restore snapshot {i + 1}", snapshots[i].Describe(now));
        }

        if (SaveGuard.BeforeRestoreFor(tile.Game) is { } before)
        {
            AddRestoreRow(tile, before, "Undo last restore", before.Describe(now));
        }
    }

    private bool _saveBusy;

    /// <summary>A row that puts a snapshot back. It asks first: the save as it is now is replaced.</summary>
    private void AddRestoreRow(GameTile tile, SaveSnapshot snapshot, string label, string detail)
    {
        Button? row = null;
        row = _menu.AddRow(_view.SaveSnapshotsItems, _view.BackupSaveNowItem, label, detail, async () =>
        {
            if (_saveBusy)
            {
                return;
            }

            if (!ReferenceEquals(_menu.Armed, row))
            {
                _menu.Armed = row;
                row!.Tag = "Press again to restore";
                _notices.Show($"{tile.Title}'s save now is replaced. It is kept, and Undo last restore brings it back.");
                return;
            }

            _menu.Armed = null;
            _saveBusy = true;
            _notices.Show($"Restoring {tile.Title}'s save...");
            try
            {
                var ok = await Task.Run(() => SaveGuard.RestoreSnapshot(snapshot, SaveGuard.FindSaveFolder(tile.Game)));
                RefreshSaveSnapshotsRows(tile);
                _menu.ShowItems(_view.BackupSaveNowItem);
                _notices.Show(ok
                    ? $"{tile.Title}'s save from {snapshot.Describe(DateTimeOffset.UtcNow)} is back."
                    : $"{tile.Title}'s save could not be restored.");
            }
            catch (Exception ex) when (!LibraryApp.IsFatal(ex))
            {
                Program.Log($"Could not restore save snapshot: {ex.Message}");
                _notices.Show($"{tile.Title}'s save could not be restored.");
            }
            finally
            {
                _saveBusy = false;
            }
        });

        // Moving off a row pressed once disarms it, and its own detail comes back.
        row.LostKeyboardFocus += (_, _) =>
        {
            if (ReferenceEquals(_menu.Armed, row))
            {
                _menu.Armed = null;
                row.Tag = detail;
            }
        };
    }

    private async void BackupSaveNow()
    {
        if (_saveBusy || _menu.Tile is not { } tile)
        {
            return;
        }

        _saveBusy = true;
        _notices.Show($"Backing up saves for {tile.Title}...");
        try
        {
            var created = await Task.Run(() => SaveGuard.CreateSnapshot(tile.Game));
            RefreshSaveSnapshotsRows(tile);
            _menu.ShowItems(_view.BackupSaveNowItem);
            _notices.Show(created is not null
                ? $"Saved backup for {tile.Title} ({CleanResult.Size(created.SizeBytes)})."
                : $"Could not back up saves for {tile.Title}. Set its save folder if needed.");
        }
        catch (Exception ex) when (!LibraryApp.IsFatal(ex))
        {
            Program.Log($"Could not back up saves: {ex.Message}");
            _notices.Show($"Could not back up saves for {tile.Title}.");
        }
        finally
        {
            _saveBusy = false;
        }
    }

    private void EditSaveFolder()
    {
        if (_menu.Tile is not { } tile)
        {
            return;
        }

        _menu.BeginEdit("Save folder",
            "Full path to this game's save files. Leave empty to find it automatically.",
            SaveGuard.CustomSaveFolder(tile.Game) ?? SaveGuard.FindSaveFolder(tile.Game), text =>
            {
                SaveGuard.SaveCustomFolder(tile.Game, text);
                RefreshSaveSnapshotsRows(tile);
                _menu.ShowItems(_view.SaveFolderSettingItem);
            });
    }

    /// <summary>
    /// Picks the save folder with Windows' own folder picker, so a game whose saves were not found needs no
    /// path typed in, which the player asked for on 2026-11-12. It opens on the folder in use, or on
    /// Documents, where most games keep their saves. The library stops reading the controller while the
    /// picker has the focus, so presses meant for the picker never reach the menu behind it.
    /// </summary>
    private void BrowseSaveFolder()
    {
        if (_menu.Tile is not { } tile)
        {
            return;
        }

        var current = SaveGuard.CustomSaveFolder(tile.Game) ?? SaveGuard.FindSaveFolder(tile.Game);
        var picker = new Microsoft.Win32.OpenFolderDialog
        {
            Title = $"{tile.Title}'s save folder",
            InitialDirectory = current is { Length: > 0 } && Directory.Exists(current)
                ? current
                : Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)
        };

        var picked = picker.ShowDialog(_host.Window) == true;
        if (picked)
        {
            SaveGuard.SaveCustomFolder(tile.Game, picker.FolderName);
            RefreshSaveSnapshotsRows(tile);
        }

        _menu.ShowItems(_view.BrowseSaveFolderItem);
        if (picked)
        {
            _notices.Show($"{tile.Title}'s saves are in {picker.FolderName}.");
        }
    }
}
