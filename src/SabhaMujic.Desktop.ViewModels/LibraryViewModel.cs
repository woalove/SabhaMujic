using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SabhaMujic.Client;
using SabhaMujic.Contracts;
using SabhaMujic.Desktop.ViewModels.Admin;
using SabhaMujic.Desktop.ViewModels.Editing;
using SabhaMujic.Desktop.ViewModels.Infrastructure;

namespace SabhaMujic.Desktop.ViewModels;

/// <summary>
/// Category tab: "All" (Id null) or a category, with its dot colour and track count. In edit mode a category tab shows an
/// inline name box (<see cref="NameField"/>, autosaved) and a delete ×.
/// </summary>
public sealed partial class CategoryItemViewModel : ObservableObject
{
    public CategoryItemViewModel(Guid? id, string name, int trackCount, TagColor? color = null)
    {
        Id = id;
        Name = name;
        TrackCount = trackCount;
        Color = color;
    }

    public Guid? Id { get; }

    public bool IsAll => Id is null;

    /// <summary>Dot colour; null for "All" (no dot).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDot))]
    public partial TagColor? Color { get; set; }

    public bool HasDot => Color is not null;

    /// <summary>The saved name.</summary>
    [ObservableProperty]
    public partial string Name { get; set; }

    [ObservableProperty]
    public partial int TrackCount { get; set; }

    /// <summary>Edit mode's rename box (null for "All").</summary>
    public AutosaveField? NameField { get; internal set; }

    public bool CanRename => NameField is not null;
}

/// <summary>One track in the library list.</summary>
public sealed partial class TrackItemViewModel : ObservableObject
{
    public TrackItemViewModel(LibraryViewModel owner, TrackDto track, IReadOnlyList<CategoryPill> pills)
    {
        Owner = owner;
        Track = track;
        Pills = pills ?? [];
        CategoryName = Pills.Count == 0 ? null : string.Join(", ", Pills.Select(p => p.Name));
    }

    public LibraryViewModel Owner { get; }

    public TrackDto Track { get; }

    public Guid Id => Track.Id;

    public string Title => Track.Title;

    public string? Artist => Track.Artist;

    /// <summary>The track's categories joined with commas (null when it has none).</summary>
    public string? CategoryName { get; }

    /// <summary>One pill per category, in category order.</summary>
    public IReadOnlyList<CategoryPill> Pills { get; }

    /// <summary>The track playing now (filled timeline node, accent title).</summary>
    [ObservableProperty]
    public partial bool IsCurrent { get; set; }

    /// <summary>Muted line above the title: duration and artist.</summary>
    public string TopLine => Artist is null ? DurationText : $"{DurationText} · {Artist}";

    public string DurationText => Formatting.Time(Track.DurationSeconds);

    public bool HasSmartLoop => Track.Loop is not null;

    public string AnalysisText => Track.Analysis switch
    {
        AnalysisStatus.Pending => "Waiting for analysis",
        AnalysisStatus.Analyzing => "Analyzing…",
        AnalysisStatus.Ready => Track.Loop is { IsManualOverride: true } ? "Loop: manual" : "Loop: auto",
        AnalysisStatus.Failed => "Analysis failed",
        _ => "",
    };
}

/// <summary>
/// Library browser: category tab row (All + categories with dot colours and counts), debounced search, paged track list,
/// per-track play/queue/playlist commands, and live refresh on <see cref="IClientEvents.LibraryChanged"/>.
/// Administrators also get edit mode (<see cref="Editor"/>): inline titles, artists and category ticks for every row,
/// bulk actions, deleting tracks and categories, and renaming categories on their tabs. Everything autosaves.
/// </summary>
public sealed partial class LibraryViewModel : ViewModelBase
{
    public static readonly TimeSpan SearchDebounce = TimeSpan.FromMilliseconds(300);

    /// <summary>Bursts of library changes (e.g. a bulk import) are coalesced into one refresh.</summary>
    public static readonly TimeSpan RefreshCoalesce = TimeSpan.FromMilliseconds(250);

    public const int DefaultPageSize = 100;

    /// <summary>What deleting a category means, shown in its confirmation.</summary>
    public const string DeleteCategoryExplanation = "Tracks stay in the library; they just lose this category.";

    private readonly ISabhaClient _client;
    private readonly UiServices _ui;
    private readonly TrackInfoCache _tracks;
    private readonly PlaylistsViewModel _playlists;
    private readonly Debouncer _searchDebouncer;
    private readonly Debouncer _refreshCoalescer;
    private readonly Dictionary<Guid, CategoryPill> _categoryPills = [];
    private readonly Dictionary<Guid, int> _categoryOrder = [];
    private IReadOnlyList<CategoryDto> _orderedCategories = [];
    private IReadOnlyList<TrackDto> _pageItems = [];
    private Guid? _currentTrackId;
    private int _requestSequence;
    private bool _suppressReload;
    private bool _loaded;

    public LibraryViewModel(ISabhaClient client, UiServices ui, TrackInfoCache tracks, PlaylistsViewModel playlists)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _ui = ui ?? throw new ArgumentNullException(nameof(ui));
        _tracks = tracks ?? throw new ArgumentNullException(nameof(tracks));
        _playlists = playlists ?? throw new ArgumentNullException(nameof(playlists));
        _searchDebouncer = new Debouncer(ui.Scheduler, SearchDebounce);
        _refreshCoalescer = new Debouncer(ui.Scheduler, RefreshCoalesce);
        Editor = new TrackEditGrid(client, ui, TrackEditMode.Library)
        {
            RowAction = row => DeleteTracksAsync([(row.TrackId, row.State.DisplayTitle)]),
            BulkAction = rows => DeleteTracksAsync([.. rows.Select(r => (r.TrackId, r.State.DisplayTitle)).Distinct()]),
        };
        Editor.ErrorRaised += message => ErrorMessage = message;
        Editor.TrackSaved += _tracks.Put;
        _client.Events.LibraryChangeReceived += change => _ui.Dispatcher.Post(() => OnLibraryChanged(change));
    }

    public int PageSize { get; init; } = DefaultPageSize;

    public ObservableCollection<CategoryItemViewModel> Categories { get; } = [];

    public ObservableCollection<TrackItemViewModel> Tracks { get; } = [];

    /// <summary>Edit mode's grid (rows are the current page).</summary>
    public TrackEditGrid Editor { get; }

    /// <summary>Targets for "Add to playlist" (shared with the Playlists screen).</summary>
    public ObservableCollection<PlaylistItemViewModel> PlaylistTargets => _playlists.Playlists;

    [ObservableProperty]
    public partial CategoryItemViewModel? SelectedCategory { get; set; }

    /// <summary>
    /// True while an administrator is signed in: shows "Categories…" and "Delete track…" on tracks, "Add tracks…" and
    /// "Delete category…" on category tabs, and the Edit button.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEdit))]
    [NotifyCanExecuteChangedFor(nameof(ToggleEditCommand))]
    public partial bool CanManageCategories { get; set; }

    /// <summary>The Edit / Done toggle is shown (administrators only).</summary>
    public bool CanEdit => CanManageCategories;

    /// <summary>Edit mode: the edit grid replaces the track list.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EditButtonText), nameof(IsBrowsing))]
    public partial bool IsEditing { get; private set; }

    public bool IsBrowsing => !IsEditing;

    public string EditButtonText => IsEditing ? "Done" : "Edit";

    [ObservableProperty]
    public partial string SearchText { get; set; } = "";

    [ObservableProperty]
    public partial TrackItemViewModel? SelectedTrack { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PageCount), nameof(PageText), nameof(IsEmpty))]
    [NotifyCanExecuteChangedFor(nameof(NextPageCommand), nameof(PreviousPageCommand))]
    public partial int TotalCount { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PageText))]
    [NotifyCanExecuteChangedFor(nameof(NextPageCommand), nameof(PreviousPageCommand))]
    public partial int PageIndex { get; private set; }

    public int PageCount => Math.Max(1, (TotalCount + PageSize - 1) / PageSize);

    public bool IsEmpty => TotalCount == 0;

    public string PageText => TotalCount == 0
        ? "No tracks"
        : $"{(PageIndex * PageSize) + 1}–{Math.Min(TotalCount, (PageIndex + 1) * PageSize)} of {TotalCount}";

    /// <summary>The query the current page was loaded with (exposed for diagnostics and tests).</summary>
    public TrackQuery? LastQuery { get; private set; }

    public async Task<bool> LoadAsync()
    {
        var ok = await TryAsync(LoadCategoriesAsync, showBusy: true, clearError: false).ConfigureAwait(true);
        ok &= await LoadPageAsync(0).ConfigureAwait(true);
        _loaded = true;
        return ok;
    }

    public void Reset()
    {
        _loaded = false;
        _searchDebouncer.Cancel();
        _refreshCoalescer.Cancel();
        _requestSequence++;
        _suppressReload = true;
        try
        {
            IsEditing = false;
            Categories.Clear();
            Tracks.Clear();
            _pageItems = [];
            SelectedCategory = null;
            SelectedTrack = null;
            SearchText = "";
            TotalCount = 0;
            PageIndex = 0;
            ErrorMessage = StatusMessage = null;
        }
        finally
        {
            _suppressReload = false;
        }
    }

    // ------------------------------------------------------------------ edit mode

    [RelayCommand(CanExecute = nameof(CanEdit))]
    private void ToggleEdit() => SetEditing(!IsEditing);

    /// <summary>Enters or leaves edit mode (leaving waits for nothing: saves already in flight still finish).</summary>
    public void SetEditing(bool editing)
    {
        editing &= CanEdit;
        if (editing == IsEditing)
        {
            return;
        }

        IsEditing = editing;
        if (editing)
        {
            Editor.ApplyColumns(_orderedCategories);
            Editor.SetRows(_pageItems);
        }
        else
        {
            Editor.Clear();
            if (_loaded)
            {
                Run(async () =>
                {
                    await LoadCategoriesAsync().ConfigureAwait(true);
                    await LoadPageAsync(PageIndex).ConfigureAwait(true);
                });
            }
        }

        foreach (var tab in Categories)
        {
            tab.NameField?.Revert();
        }
    }

    partial void OnCanManageCategoriesChanged(bool value)
    {
        if (!value)
        {
            SetEditing(false); // signed out (or the session ended)
        }
    }

    // ------------------------------------------------------------------ playback

    [RelayCommand]
    private Task PlayNowAsync(TrackItemViewModel? track) => track is null ? Task.CompletedTask : TryAsync(async () =>
    {
        await _client.Playback.PlayTrackAsync(track.Id).ConfigureAwait(true);
        StatusMessage = $"Playing \"{track.Title}\".";
    });

    [RelayCommand]
    private Task PlayNextAsync(TrackItemViewModel? track) => track is null ? Task.CompletedTask : TryAsync(async () =>
    {
        await _client.Playback.EnqueueAsync([track.Id], playNext: true).ConfigureAwait(true);
        StatusMessage = $"\"{track.Title}\" will play next.";
    });

    [RelayCommand]
    private Task AddToQueueAsync(TrackItemViewModel? track) => track is null ? Task.CompletedTask : TryAsync(async () =>
    {
        await _client.Playback.EnqueueAsync([track.Id], playNext: false).ConfigureAwait(true);
        StatusMessage = $"Added \"{track.Title}\" to the queue.";
    });

    /// <summary>Adds <see cref="SelectedTrack"/> to <paramref name="playlist"/> (context menu "Add to playlist").</summary>
    [RelayCommand]
    private async Task AddToPlaylistAsync(PlaylistItemViewModel? playlist)
    {
        if (playlist is null || SelectedTrack is not { } track)
        {
            return;
        }

        ErrorMessage = null;
        if (await _playlists.AddTracksAsync(playlist.Id, [track.Id]).ConfigureAwait(true))
        {
            StatusMessage = $"Added \"{track.Title}\" to \"{playlist.Name}\".";
        }
        else
        {
            ErrorMessage = _playlists.ErrorMessage;
        }
    }

    /// <summary>Marks the row of the track playing now (called when now-playing changes).</summary>
    public void SetCurrentTrack(Guid? trackId)
    {
        _currentTrackId = trackId;
        foreach (var t in Tracks)
        {
            t.IsCurrent = t.Id == trackId;
        }
    }

    // ------------------------------------------------------------------ administration

    /// <summary>Admin: "Categories…" on a track — a checklist of every category, plus "New category".</summary>
    [RelayCommand]
    private async Task EditCategoriesAsync(TrackItemViewModel? track)
    {
        if (track is null || !CanManageCategories)
        {
            return;
        }

        var sheet = new TrackCategoriesSheet(_client, _ui, track.Track);
        if (!await sheet.LoadAsync().ConfigureAwait(true))
        {
            ErrorMessage = sheet.ErrorMessage;
            return;
        }

        if (await _ui.Dialogs.ShowSheetAsync(sheet).ConfigureAwait(true))
        {
            StatusMessage = $"Categories saved for \"{sheet.Track.Title}\".";
            await RefreshAfterCategoryChangeAsync().ConfigureAwait(true);
        }
    }

    /// <summary>Admin: "Add tracks…" on a category tab — a searchable checklist of the library.</summary>
    [RelayCommand]
    private async Task AddTracksToCategoryAsync(CategoryItemViewModel? category)
    {
        if (category?.Id is not { } categoryId || !CanManageCategories)
        {
            return;
        }

        var sheet = new CategoryTracksSheet(_client, categoryId, category.Name);
        if (!await sheet.LoadAsync().ConfigureAwait(true))
        {
            ErrorMessage = sheet.ErrorMessage;
            return;
        }

        if (await _ui.Dialogs.ShowSheetAsync(sheet).ConfigureAwait(true))
        {
            StatusMessage = $"Tracks saved for \"{category.Name}\".";
            await RefreshAfterCategoryChangeAsync().ConfigureAwait(true);
        }
    }

    /// <summary>Admin: the × on a category tab (edit mode) or "Delete category…" on its menu.</summary>
    [RelayCommand]
    private async Task DeleteCategoryAsync(CategoryItemViewModel? category)
    {
        if (category?.Id is not { } categoryId || !CanManageCategories)
        {
            return;
        }

        var confirmed = await _ui.Dialogs.ConfirmAsync(
            "Delete category",
            $"Delete the category \"{category.Name}\"? {DeleteCategoryExplanation}",
            "Delete category").ConfigureAwait(true);
        if (!confirmed)
        {
            return;
        }

        if (await TryAsync(() => _client.Admin.DeleteCategoryAsync(categoryId)).ConfigureAwait(true))
        {
            StatusMessage = $"Deleted the category \"{category.Name}\".";
            await RefreshAfterCategoryChangeAsync().ConfigureAwait(true);
        }
    }

    /// <summary>Admin: "Delete track…" on a track's menu (browsing).</summary>
    [RelayCommand]
    private Task DeleteTrackAsync(TrackItemViewModel? track) =>
        track is null || !CanManageCategories ? Task.CompletedTask : DeleteTracksAsync([(track.Id, track.Title)]);

    /// <summary>Asks once (naming the track, or counting them), then deletes the tracks one by one.</summary>
    private async Task DeleteTracksAsync(IReadOnlyList<(Guid Id, string Title)> tracks)
    {
        if (tracks.Count == 0 || !CanManageCategories)
        {
            return;
        }

        var (title, message, confirm) = tracks.Count == 1
            ? ("Delete track",
               $"Delete \"{tracks[0].Title}\" from the library? It is also removed from playlists and the queue. This can't be undone.",
               "Delete track")
            : ("Delete tracks",
               $"Delete these {tracks.Count} tracks from the library? They are also removed from playlists and the queue. This can't be undone.",
               $"Delete {tracks.Count} tracks");
        if (!await _ui.Dialogs.ConfirmAsync(title, message, confirm).ConfigureAwait(true))
        {
            return;
        }

        ErrorMessage = null;
        var deleted = 0;
        foreach (var (id, _) in tracks)
        {
            if (await TryAsync(() => _client.Admin.DeleteTrackAsync(id), clearError: false).ConfigureAwait(true))
            {
                deleted++;
                Editor.RemoveTrack(id);
                _tracks.Invalidate(id);
            }
        }

        if (deleted > 0)
        {
            StatusMessage = deleted == 1 && tracks.Count == 1 ? $"Deleted \"{tracks[0].Title}\"." : $"Deleted {deleted} of {tracks.Count} tracks.";
            await RefreshAfterCategoryChangeAsync().ConfigureAwait(true);
        }
    }

    private async Task RefreshAfterCategoryChangeAsync()
    {
        await TryAsync(LoadCategoriesAsync, clearError: false).ConfigureAwait(true);
        await LoadPageAsync(PageIndex).ConfigureAwait(true);
    }

    // ------------------------------------------------------------------ paging and search

    private bool CanGoNext() => PageIndex + 1 < PageCount;

    private bool CanGoPrevious() => PageIndex > 0;

    [RelayCommand(CanExecute = nameof(CanGoNext))]
    private Task NextPageAsync() => LoadPageAsync(PageIndex + 1);

    [RelayCommand(CanExecute = nameof(CanGoPrevious))]
    private Task PreviousPageAsync() => LoadPageAsync(PageIndex - 1);

    /// <summary>Runs the search immediately (Enter key), skipping the debounce.</summary>
    [RelayCommand]
    private Task SearchNowAsync()
    {
        _searchDebouncer.Cancel();
        return LoadPageAsync(0);
    }

    [RelayCommand]
    private void ClearSearch() => SearchText = "";

    partial void OnSearchTextChanged(string value)
    {
        if (_suppressReload)
        {
            return;
        }

        _searchDebouncer.Trigger(() => _ = LoadPageAsync(0));
    }

    partial void OnSelectedCategoryChanged(CategoryItemViewModel? value)
    {
        if (_suppressReload || value is null)
        {
            return;
        }

        _ = LoadPageAsync(0);
    }

    private async Task<bool> LoadPageAsync(int pageIndex)
    {
        var sequence = ++_requestSequence;
        var editVersion = Editor.Version;
        var search = string.IsNullOrWhiteSpace(SearchText) ? null : SearchText.Trim();
        var query = new TrackQuery(SelectedCategory?.Id, search, Math.Max(0, pageIndex) * PageSize, PageSize);
        PagedResult<TrackDto>? result = null;
        var ok = await TryAsync(async () =>
        {
            result = await _client.Library.GetTracksAsync(query).ConfigureAwait(true);
        }, clearError: false).ConfigureAwait(true);

        // A newer request (typing, category click) superseded this one: drop the stale response.
        if (!ok || result is null || sequence != _requestSequence)
        {
            return ok;
        }

        // The page vanished (e.g. tracks deleted while on the last page): go back to the last valid page.
        if (result.Items.Count == 0 && result.Total > 0 && pageIndex > 0)
        {
            return await LoadPageAsync((result.Total - 1) / PageSize).ConfigureAwait(true);
        }

        LastQuery = query;
        _pageItems = result.Items;
        var selectedId = SelectedTrack?.Id;
        Tracks.Clear();
        foreach (var track in result.Items)
        {
            _tracks.Put(track);
            var pills = track.CategoryIds
                .Where(_categoryPills.ContainsKey)
                .OrderBy(c => _categoryOrder[c])
                .Select(c => _categoryPills[c])
                .ToArray();
            Tracks.Add(new TrackItemViewModel(this, track, pills) { IsCurrent = track.Id == _currentTrackId });
        }

        if (IsEditing)
        {
            // Merge, so a box being edited and ticks being saved are kept.
            Editor.SetRows(result.Items, editVersion);
        }

        PageIndex = Math.Max(0, pageIndex);
        TotalCount = result.Total;
        SelectedTrack = selectedId is null ? null : Tracks.FirstOrDefault(t => t.Id == selectedId);
        return true;
    }

    private async Task LoadCategoriesAsync()
    {
        var categories = await _client.Library.GetCategoriesAsync().ConfigureAwait(true);
        var all = await _client.Library.GetTracksAsync(new TrackQuery(Take: 1)).ConfigureAwait(true);

        var ordered = categories.OrderBy(c => c.SortOrder).ThenBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
        _orderedCategories = ordered;
        _categoryPills.Clear();
        _categoryOrder.Clear();
        for (var i = 0; i < ordered.Length; i++)
        {
            _categoryPills[ordered[i].Id] = new CategoryPill(ordered[i].Id, ordered[i].Name, TagColors.ForPosition(i));
            _categoryOrder[ordered[i].Id] = i;
        }

        Editor.ApplyColumns(ordered);

        var selectedId = SelectedCategory?.Id;
        _suppressReload = true;
        try
        {
            // Keep the tab objects (a name being edited on a tab survives a refresh).
            var existing = Categories.Where(c => c.Id is not null).ToDictionary(c => c.Id!.Value);
            var allTab = Categories.FirstOrDefault(c => c.IsAll) ?? new CategoryItemViewModel(null, "All", all.Total);
            allTab.TrackCount = all.Total;
            var target = new List<CategoryItemViewModel>(ordered.Length + 1) { allTab };
            for (var i = 0; i < ordered.Length; i++)
            {
                var dto = ordered[i];
                if (!existing.TryGetValue(dto.Id, out var tab))
                {
                    tab = new CategoryItemViewModel(dto.Id, dto.Name, dto.TrackCount, TagColors.ForPosition(i));
                    tab.NameField = CreateTabNameField(tab);
                }

                tab.Name = dto.Name;
                tab.TrackCount = dto.TrackCount;
                tab.Color = TagColors.ForPosition(i);
                tab.NameField?.ApplyServerValue(dto.Name);
                target.Add(tab);
            }

            CollectionSync.Sync(Categories, target);

            // Keep the selection; fall back to "All" if the category was deleted.
            SelectedCategory = Categories.FirstOrDefault(c => c.Id == selectedId) ?? Categories[0];
        }
        finally
        {
            _suppressReload = false;
        }
    }

    /// <summary>Edit mode's rename box on a category tab: saves on Enter, lost focus or a pause in typing.</summary>
    private AutosaveField CreateTabNameField(CategoryItemViewModel tab)
    {
        var field = new AutosaveField(_ui.Scheduler, tab.Name, async name =>
        {
            try
            {
                var renamed = await _client.Admin.RenameCategoryAsync(tab.Id!.Value, name).ConfigureAwait(true);
                tab.Name = renamed.Name;
                return SaveOutcome.Success(renamed.Name);
            }
            catch (Exception ex)
            {
                return SaveOutcome.Failure(ErrorMessages.For(ex));
            }
        }, what: "The category name");
        field.SaveFailed += message => ErrorMessage = message;
        return field;
    }

    private void OnLibraryChanged(LibraryChangedDto change)
    {
        if (change.EntityId is { } id &&
            change.Kind is LibraryChangeKind.TrackUpdated or LibraryChangeKind.TrackRemoved or LibraryChangeKind.AnalysisUpdated)
        {
            _tracks.Invalidate(id);
        }

        if (!_loaded || change.Kind == LibraryChangeKind.PlaylistsChanged)
        {
            return;
        }

        if (IsEditing)
        {
            // Merge the changed track at once; the coalesced page reload below catches additions and removals.
            Run(() => Editor.OnLibraryChangedAsync(change, reloadColumns: false));
        }

        _refreshCoalescer.Trigger(() => Run(async () =>
        {
            var previousCategory = SelectedCategory?.Id;
            await LoadCategoriesAsync().ConfigureAwait(true);
            if (SelectedCategory?.Id != previousCategory)
            {
                await LoadPageAsync(0).ConfigureAwait(true);
            }
            else
            {
                await LoadPageAsync(PageIndex).ConfigureAwait(true);
            }
        }));
    }
}
