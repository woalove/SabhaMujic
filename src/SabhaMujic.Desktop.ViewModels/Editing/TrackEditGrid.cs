using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SabhaMujic.Client;
using SabhaMujic.Contracts;
using SabhaMujic.Desktop.ViewModels.Infrastructure;

namespace SabhaMujic.Desktop.ViewModels.Editing;

/// <summary>Where an edit grid is shown; decides the row action and the bulk action.</summary>
public enum TrackEditMode
{
    /// <summary>The Library: rows can be deleted from the library.</summary>
    Library,

    /// <summary>A playlist's track list: rows can be removed from the playlist.</summary>
    Playlist,

    /// <summary>Admin › Tracks: one track's title, artist and categories (no row action).</summary>
    Single,
}

/// <summary>
/// Edit mode (administrators): every row has inline title and artist boxes, one tick box per category, and a delete or
/// remove button; selected rows get bulk actions. Everything saves itself:
/// <list type="bullet">
/// <item>a tick calls <see cref="IAdminApi.SetCategoryOnTracksAsync"/> for that track at once; bulk add/remove calls it
/// once with every selected track;</item>
/// <item>title and artist save on Enter, lost focus or after a pause in typing (<see cref="AutosaveField"/>), through
/// <see cref="IAdminApi.UpdateTrackAsync"/> with the track's latest confirmed categories;</item>
/// <item>saves of the same track run one at a time (<see cref="KeyedSerializer{TKey}"/>), so a title save never races a
/// tick; a failed save puts the confirmed value back and reports the error.</item>
/// </list>
/// Changes from other clients are merged in without touching what is being edited.
/// </summary>
public sealed partial class TrackEditGrid : ObservableObject
{
    private readonly ISabhaClient _client;
    private readonly Dictionary<Guid, TrackEditState> _states = [];
    private readonly KeyedSerializer<Guid> _saves = new();
    private readonly Dictionary<Guid, int> _columnOrder = [];
    private int _activeSaves;
    private bool _columnsLoaded;

    public TrackEditGrid(ISabhaClient client, UiServices ui, TrackEditMode mode)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        Ui = ui ?? throw new ArgumentNullException(nameof(ui));
        Mode = mode;
    }

    internal UiServices Ui { get; }

    public TrackEditMode Mode { get; }

    public ObservableCollection<CategoryColumn> Columns { get; } = [];

    public ObservableCollection<TrackEditRow> Rows { get; } = [];

    /// <summary>Changes whenever the columns change (cells are rebuilt lazily).</summary>
    public int ColumnsVersion { get; private set; }

    /// <summary>Counts finished saves. A refresh fetched before a track's last save finished is not applied to it.</summary>
    public long Version { get; private set; }

    /// <summary>Called for a row's action button (delete / remove); set by the owner.</summary>
    public Func<TrackEditRow, Task>? RowAction { get; set; }

    /// <summary>Called for the bulk bar's delete / remove; set by the owner.</summary>
    public Func<IReadOnlyList<TrackEditRow>, Task>? BulkAction { get; set; }

    /// <summary>Raised after a save failed, with the message to show.</summary>
    public event Action<string>? ErrorRaised;

    /// <summary>Raised after the service confirmed a track change (so lists and caches can update).</summary>
    public event Action<TrackDto>? TrackSaved;

    public bool HasRowAction => Mode != TrackEditMode.Single;

    public string RowActionText => Mode == TrackEditMode.Playlist ? "Remove from playlist" : "Delete track…";

    // ------------------------------------------------------------------ status

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SaveStatusText), nameof(HasSaveStatus))]
    public partial SaveState SaveState { get; private set; }

    public string SaveStatusText => SaveState switch
    {
        SaveState.Saving => "Saving…",
        SaveState.Saved => "Saved",
        SaveState.Failed => "Couldn't save",
        _ => "Changes save automatically",
    };

    public bool HasSaveStatus => true;

    /// <summary>The last save error (also raised through <see cref="ErrorRaised"/>).</summary>
    [ObservableProperty]
    public partial string? LastError { get; private set; }

    // ------------------------------------------------------------------ selection

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection), nameof(SelectionText), nameof(BulkActionText), nameof(AllSelected))]
    public partial int SelectedCount { get; private set; }

    public bool HasSelection => SelectedCount > 0;

    public string SelectionText => SelectedCount == 1 ? "1 selected" : $"{SelectedCount} selected";

    public string BulkActionText => Mode == TrackEditMode.Playlist
        ? $"Remove {SelectedCount} from playlist"
        : SelectedCount == 1 ? "Delete 1 track…" : $"Delete {SelectedCount} tracks…";

    /// <summary>Header check box: true when every row is selected, null when some are.</summary>
    public bool? AllSelected
    {
        get => SelectedCount == 0 ? false : SelectedCount == Rows.Count ? true : null;
        set
        {
            var select = value is true || (value is null && SelectedCount < Rows.Count);
            foreach (var row in Rows)
            {
                row.IsSelected = select;
            }
        }
    }

    public IReadOnlyList<TrackEditRow> SelectedRows => Rows.Where(r => r.IsSelected).ToArray();

    internal void OnSelectionChanged() => SelectedCount = Rows.Count(r => r.IsSelected);

    [RelayCommand]
    private void ClearSelection()
    {
        foreach (var row in Rows)
        {
            row.IsSelected = false;
        }
    }

    // ------------------------------------------------------------------ new category

    /// <summary>"+ New category" box in the header.</summary>
    [ObservableProperty]
    public partial string NewCategoryName { get; set; } = "";

    [ObservableProperty]
    public partial string? NewCategoryError { get; private set; }

    partial void OnNewCategoryNameChanged(string value) => NewCategoryError = null;

    /// <summary>Creates the category from <see cref="NewCategoryName"/> and adds its column at once.</summary>
    [RelayCommand]
    private async Task AddCategoryAsync()
    {
        var name = NewCategoryName.Trim();
        if (name.Length == 0)
        {
            NewCategoryError = "Type a name for the new category first.";
            return;
        }

        if (await CreateCategoryAsync(name).ConfigureAwait(true) is not null)
        {
            NewCategoryName = "";
        }
    }

    /// <summary>Creates a category and adds its column (and ticks it for <paramref name="assignTo"/>).</summary>
    public async Task<CategoryColumn?> CreateCategoryAsync(string name, TrackEditState? assignTo = null)
    {
        try
        {
            var created = await _client.Admin.CreateCategoryAsync(name.Trim()).ConfigureAwait(true);
            var column = Columns.FirstOrDefault(c => c.Id == created.Id);
            if (column is null)
            {
                column = new CategoryColumn(created.Id, created.Name, TagColors.ForPosition(Columns.Count), created.TrackCount);
                Columns.Add(column);
                _columnOrder[column.Id] = Columns.Count - 1;
                ColumnsChanged();
            }

            if (assignTo is not null)
            {
                SetCategory(assignTo, column, true);
            }

            return column;
        }
        catch (Exception ex)
        {
            NewCategoryError = ErrorMessages.For(ex);
            ReportError(NewCategoryError);
            return null;
        }
    }

    // ------------------------------------------------------------------ data

    /// <summary>Loads the category columns from the service.</summary>
    public async Task<bool> LoadColumnsAsync()
    {
        try
        {
            ApplyColumns(await _client.Library.GetCategoriesAsync().ConfigureAwait(true));
            return true;
        }
        catch (Exception ex)
        {
            ReportError(ErrorMessages.For(ex));
            return false;
        }
    }

    /// <summary>Sets the columns (categories in sort order), keeping existing column objects.</summary>
    public void ApplyColumns(IReadOnlyList<CategoryDto> categories)
    {
        ArgumentNullException.ThrowIfNull(categories);
        var ordered = categories.OrderBy(c => c.SortOrder).ThenBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
        var existing = Columns.ToDictionary(c => c.Id);
        var target = new List<CategoryColumn>(ordered.Length);
        _columnOrder.Clear();
        for (var i = 0; i < ordered.Length; i++)
        {
            var dto = ordered[i];
            if (!existing.TryGetValue(dto.Id, out var column))
            {
                column = new CategoryColumn(dto.Id, dto.Name, TagColors.ForPosition(i), dto.TrackCount);
            }

            column.Name = dto.Name;
            column.Color = TagColors.ForPosition(i);
            column.TrackCount = dto.TrackCount;
            _columnOrder[dto.Id] = i;
            target.Add(column);
        }

        var changed = target.Count != Columns.Count || target.Where((c, i) => !ReferenceEquals(c, Columns[i])).Any();
        CollectionSync.Sync(Columns, target);
        _columnsLoaded = true;
        if (changed)
        {
            ColumnsChanged();
        }
    }

    /// <summary>
    /// Shows these tracks (in order), keeping the state of tracks already shown: a box being edited and ticks being saved
    /// are not touched. <paramref name="fetchedAtVersion"/> is <see cref="Version"/> when the data was requested.
    /// </summary>
    public void SetRows(IReadOnlyList<TrackDto> tracks, long? fetchedAtVersion = null)
    {
        ArgumentNullException.ThrowIfNull(tracks);
        var version = fetchedAtVersion ?? Version;
        var unused = Rows.GroupBy(r => r.TrackId).ToDictionary(g => g.Key, g => new Queue<TrackEditRow>(g.OrderBy(r => r.Index)));
        var target = new List<TrackEditRow>(tracks.Count);
        for (var i = 0; i < tracks.Count; i++)
        {
            var track = tracks[i];
            var state = StateFor(track, version);
            TrackEditRow row;
            if (unused.TryGetValue(track.Id, out var queue) && queue.Count > 0)
            {
                row = queue.Dequeue();
                row.Index = i;
            }
            else
            {
                row = new TrackEditRow(this, state, i);
            }

            target.Add(row);
        }

        CollectionSync.Sync(Rows, target);
        ForgetUnusedStates();
        OnSelectionChanged();
    }

    /// <summary>Merges one track from the service (e.g. after another client changed it).</summary>
    public void MergeTrack(TrackDto track, long fetchedAtVersion)
    {
        ArgumentNullException.ThrowIfNull(track);
        if (_states.TryGetValue(track.Id, out var state))
        {
            Merge(state, track, fetchedAtVersion);
        }
    }

    /// <summary>Takes away every row of a track (it was deleted).</summary>
    public void RemoveTrack(Guid trackId)
    {
        foreach (var row in Rows.Where(r => r.TrackId == trackId).ToArray())
        {
            Rows.Remove(row);
        }

        Reindex();
        ForgetUnusedStates();
        OnSelectionChanged();
    }

    public void Clear()
    {
        Rows.Clear();
        ForgetUnusedStates();
        OnSelectionChanged();
        NewCategoryName = "";
        NewCategoryError = null;
        LastError = null;
        SaveState = SaveState.Idle;
    }

    /// <summary>Live updates while editing: refetches changed tracks and (optionally) the category columns.</summary>
    public async Task OnLibraryChangedAsync(LibraryChangedDto change, bool reloadColumns)
    {
        ArgumentNullException.ThrowIfNull(change);
        switch (change.Kind)
        {
            case LibraryChangeKind.TrackUpdated or LibraryChangeKind.AnalysisUpdated
                when change.EntityId is { } id && _states.ContainsKey(id):
                var version = Version;
                try
                {
                    MergeTrack(await _client.Library.GetTrackAsync(id).ConfigureAwait(true), version);
                }
                catch (SabhaMujicException ex) when (ex.Code == ErrorCode.NotFound)
                {
                    RemoveTrack(id);
                }
                catch (Exception)
                {
                    // A background refresh; the next change or reload catches up.
                }

                break;
            case LibraryChangeKind.TrackRemoved when change.EntityId is { } removed:
                RemoveTrack(removed);
                break;
            case LibraryChangeKind.CategoriesChanged when reloadColumns:
                await LoadColumnsAsync().ConfigureAwait(true);
                break;
        }
    }

    /// <summary>Completes when every save queued so far has finished.</summary>
    public Task WhenSavedAsync() => _saves.WhenAllIdle();

    public TrackEditState? StateOf(Guid trackId) => _states.GetValueOrDefault(trackId);

    // ------------------------------------------------------------------ ticks

    /// <summary>A tick box was clicked: saves that one category on that one track straight away.</summary>
    internal void SetCategory(TrackEditState state, CategoryColumn column, bool assigned)
    {
        if (state.HasCategory(column.Id) == assigned)
        {
            return;
        }

        _ = ApplyCategoryAsync(column, [state], assigned);
    }

    /// <summary>Bulk bar "Add category ▾": one call with every selected track.</summary>
    [RelayCommand]
    private Task AddCategoryToSelectedAsync(CategoryColumn? column) => column is null
        ? Task.CompletedTask
        : ApplyCategoryAsync(column, SelectedStates(), assigned: true);

    /// <summary>Bulk bar "Remove category ▾": one call with every selected track.</summary>
    [RelayCommand]
    private Task RemoveCategoryFromSelectedAsync(CategoryColumn? column) => column is null
        ? Task.CompletedTask
        : ApplyCategoryAsync(column, SelectedStates(), assigned: false);

    private TrackEditState[] SelectedStates() => Rows.Where(r => r.IsSelected).Select(r => r.State).Distinct().ToArray();

    private Task ApplyCategoryAsync(CategoryColumn column, IReadOnlyList<TrackEditState> states, bool assigned)
    {
        if (states.Count == 0)
        {
            return Task.CompletedTask;
        }

        var categoryId = column.Id;
        foreach (var state in states)
        {
            state.SetLocal(categoryId, assigned);
            state.AddPending(categoryId);
        }

        var ids = states.Select(s => s.Id).ToArray();
        BeginSave();
        return _saves.Enqueue(ids, async () =>
        {
            string? error = null;
            try
            {
                var result = await _client.Admin.SetCategoryOnTracksAsync(categoryId, ids, assigned).ConfigureAwait(true);
                column.TrackCount = result.TrackCount;
                foreach (var state in states)
                {
                    var confirmed = state.Confirmed.CategoryIds.Where(c => c != categoryId);
                    state.Confirmed = state.Confirmed with
                    {
                        CategoryIds = InColumnOrder(assigned ? confirmed.Append(categoryId) : confirmed),
                    };
                    TrackSaved?.Invoke(state.Confirmed);
                }
            }
            catch (Exception ex)
            {
                error = ErrorMessages.For(ex);
            }
            finally
            {
                Version++;
                foreach (var state in states)
                {
                    state.LastChangeVersion = Version;
                    if (state.RemovePending(categoryId) && error is not null)
                    {
                        state.SetLocal(categoryId, state.Confirmed.CategoryIds.Contains(categoryId)); // revert
                    }
                }

                EndSave(error);
            }
        });
    }

    // ------------------------------------------------------------------ title / artist

    internal Task<SaveOutcome> SaveTitleAsync(TrackEditState state, string title) => SaveTextAsync(state, title, artist: null);

    internal Task<SaveOutcome> SaveArtistAsync(TrackEditState state, string artist) => SaveTextAsync(state, title: null, artist);

    private async Task<SaveOutcome> SaveTextAsync(TrackEditState state, string? title, string? artist)
    {
        var outcome = SaveOutcome.Failure("Couldn't save.");
        BeginSave();
        await _saves.Enqueue([state.Id], async () =>
        {
            string? error = null;
            try
            {
                // Runs after every earlier save of this track, so Confirmed holds the latest categories.
                var current = state.Confirmed;
                var update = new TrackUpdateDto(
                    current.Id,
                    title ?? current.Title,
                    artist is null ? current.Artist : artist.Length == 0 ? null : artist,
                    _columnsLoaded ? InColumnOrder(current.CategoryIds.Where(_columnOrder.ContainsKey)) : current.CategoryIds);
                var updated = await _client.Admin.UpdateTrackAsync(update).ConfigureAwait(true);
                state.Confirmed = updated;
                outcome = SaveOutcome.Success(title is not null ? updated.Title : updated.Artist ?? "");

                // The other field takes the service's value unless it is being edited.
                if (title is not null)
                {
                    state.Artist.ApplyServerValue(updated.Artist ?? "");
                }
                else
                {
                    state.Title.ApplyServerValue(updated.Title);
                }

                TrackSaved?.Invoke(updated);
            }
            catch (Exception ex)
            {
                error = ErrorMessages.For(ex);
                outcome = SaveOutcome.Failure(error);
            }
            finally
            {
                Version++;
                state.LastChangeVersion = Version;
                EndSave(error, report: false); // the field reports its own failure
            }
        }).ConfigureAwait(true);
        return outcome;
    }

    // ------------------------------------------------------------------ row actions

    internal Task RunRowActionAsync(TrackEditRow row) => RowAction is null ? Task.CompletedTask : RowAction(row);

    [RelayCommand]
    private Task BulkActionAsync()
    {
        var selected = SelectedRows;
        return selected.Count == 0 || BulkAction is null ? Task.CompletedTask : BulkAction(selected);
    }

    // ------------------------------------------------------------------ helpers

    internal void ReportError(string message)
    {
        LastError = message;
        SaveState = SaveState.Failed;
        ErrorRaised?.Invoke(message);
    }

    internal IReadOnlyList<Guid> InColumnOrder(IEnumerable<Guid> ids) =>
        [.. ids.Distinct().OrderBy(id => _columnOrder.TryGetValue(id, out var position) ? position : int.MaxValue)];

    private void BeginSave()
    {
        _activeSaves++;
        SaveState = SaveState.Saving;
    }

    private void EndSave(string? error, bool report = true)
    {
        _activeSaves--;
        if (error is not null)
        {
            if (report)
            {
                ReportError(error);
            }
            else
            {
                LastError = error;
                SaveState = SaveState.Failed;
            }
        }
        else if (_activeSaves == 0)
        {
            SaveState = SaveState.Saved;
        }
    }

    private TrackEditState StateFor(TrackDto track, long fetchedAtVersion)
    {
        if (_states.TryGetValue(track.Id, out var state))
        {
            Merge(state, track, fetchedAtVersion);
            return state;
        }

        state = new TrackEditState(this, track);
        _states[track.Id] = state;
        return state;
    }

    private static void Merge(TrackEditState state, TrackDto track, long fetchedAtVersion)
    {
        if (fetchedAtVersion < state.LastChangeVersion)
        {
            return; // fetched before this track's last save finished: older than what we have
        }

        state.Confirmed = track;
        state.Title.ApplyServerValue(track.Title);
        state.Artist.ApplyServerValue(track.Artist ?? "");
        state.ApplyServerCategories(track.CategoryIds);
    }

    private void ForgetUnusedStates()
    {
        var shown = Rows.Select(r => r.TrackId).ToHashSet();
        foreach (var id in _states.Keys.ToArray())
        {
            if (!shown.Contains(id) && !_saves.IsBusy(id))
            {
                _states.Remove(id);
            }
        }
    }

    private void Reindex()
    {
        for (var i = 0; i < Rows.Count; i++)
        {
            Rows[i].Index = i;
        }
    }

    private void ColumnsChanged()
    {
        ColumnsVersion++;
        OnPropertyChanged(nameof(ColumnsVersion));
        foreach (var state in _states.Values)
        {
            state.RefreshCells();
        }
    }
}
