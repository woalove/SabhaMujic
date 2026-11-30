using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SabhaMujic.Client;
using SabhaMujic.Contracts;
using SabhaMujic.Desktop.ViewModels.Editing;
using SabhaMujic.Desktop.ViewModels.Infrastructure;

namespace SabhaMujic.Desktop.ViewModels;

public sealed partial class PlaylistItemViewModel : ObservableObject
{
    public PlaylistItemViewModel(PlaylistsViewModel owner, PlaylistDto dto)
    {
        Owner = owner;
        Id = dto.Id;
        NameField = owner.CreateNameField(this, dto.Name);
        Update(dto);
    }

    public PlaylistsViewModel Owner { get; }

    public Guid Id { get; }

    /// <summary>The name box above the playlist's tracks: saves on Enter, lost focus or a pause in typing.</summary>
    public AutosaveField NameField { get; }

    [ObservableProperty]
    public partial string Name { get; private set; } = "";

    [ObservableProperty]
    public partial int TrackCount { get; private set; }

    public string CountText => TrackCount == 1 ? "1 track" : $"{TrackCount} tracks";

    internal void Update(PlaylistDto dto)
    {
        Name = dto.Name;
        NameField.ApplyServerValue(dto.Name);
        TrackCount = dto.TrackIds.Count;
        OnPropertyChanged(nameof(CountText));
    }
}

public sealed partial class PlaylistTrackViewModel : ObservableObject
{
    public PlaylistTrackViewModel(PlaylistsViewModel owner, Guid trackId, int index)
    {
        Owner = owner;
        TrackId = trackId;
        Index = index;
    }

    public PlaylistsViewModel Owner { get; }

    public Guid TrackId { get; }

    public int Index { get; }

    public int Number => Index + 1;

    [ObservableProperty]
    public partial string Title { get; set; } = "…";

    [ObservableProperty]
    public partial string? Artist { get; set; }

    [ObservableProperty]
    public partial string DurationText { get; set; } = "";
}

/// <summary>
/// Playlists: list, create, rename (autosaved), delete, edit track order, remove tracks (with Undo), and enqueue (append
/// or replace). Administrators also get edit mode on the selected playlist's tracks (<see cref="Editor"/>).
/// </summary>
public sealed partial class PlaylistsViewModel : ViewModelBase
{
    private readonly ISabhaClient _client;
    private readonly UiServices _ui;
    private readonly TrackInfoCache _tracks;
    private readonly List<int> _editPositions = [];
    private PlaylistDto? _selected;
    private bool _loaded;

    public PlaylistsViewModel(ISabhaClient client, UiServices ui, TrackInfoCache tracks)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _ui = ui ?? throw new ArgumentNullException(nameof(ui));
        _tracks = tracks ?? throw new ArgumentNullException(nameof(tracks));
        Editor = new TrackEditGrid(client, ui, TrackEditMode.Playlist)
        {
            RowAction = row => RemoveIndexesAsync([PlaylistIndexOf(row)]),
            BulkAction = rows => RemoveIndexesAsync([.. rows.Select(PlaylistIndexOf)]),
        };
        Editor.ErrorRaised += message => ErrorMessage = message;
        Editor.TrackSaved += _tracks.Put;
        _client.Events.LibraryChangeReceived += change => _ui.Dispatcher.Post(() => OnLibraryChanged(change));
    }

    public ObservableCollection<PlaylistItemViewModel> Playlists { get; } = [];

    /// <summary>Tracks of <see cref="SelectedPlaylist"/>, in playlist order.</summary>
    public ObservableCollection<PlaylistTrackViewModel> Tracks { get; } = [];

    /// <summary>Edit mode's grid for the selected playlist's tracks.</summary>
    public TrackEditGrid Editor { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection))]
    public partial PlaylistItemViewModel? SelectedPlaylist { get; set; }

    public bool HasSelection => SelectedPlaylist is not null;

    [ObservableProperty]
    public partial PlaylistTrackViewModel? SelectedTrack { get; set; }

    /// <summary>True while an administrator is signed in: the Edit button is shown.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ToggleEditCommand))]
    public partial bool CanEdit { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EditButtonText), nameof(IsBrowsing))]
    public partial bool IsEditing { get; private set; }

    public bool IsBrowsing => !IsEditing;

    public string EditButtonText => IsEditing ? "Done" : "Edit";

    /// <summary>"Removed … · Undo" after removing tracks (disappears after 5 s).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasToast))]
    public partial UndoToast? Toast { get; private set; }

    public bool HasToast => Toast is not null;

    public Task<bool> LoadAsync() => TryAsync(async () =>
    {
        var list = await _client.Playlists.GetPlaylistsAsync().ConfigureAwait(true);
        ApplyList(list);
        _loaded = true;
    }, clearError: false);

    public void Reset()
    {
        _loaded = false;
        IsEditing = false;
        Editor.Clear();
        Toast?.Dismiss();
        Playlists.Clear();
        Tracks.Clear();
        _selected = null;
        SelectedPlaylist = null;
        ErrorMessage = StatusMessage = null;
    }

    /// <summary>Appends tracks to a playlist (used by the library's "Add to playlist").</summary>
    public async Task<bool> AddTracksAsync(Guid playlistId, IReadOnlyList<Guid> trackIds)
    {
        ArgumentNullException.ThrowIfNull(trackIds);
        PlaylistDto? updated = null;
        var ok = await TryAsync(async () =>
        {
            var current = await _client.Playlists.GetPlaylistAsync(playlistId).ConfigureAwait(true);
            updated = await _client.Playlists
                .SetPlaylistTracksAsync(playlistId, [.. current.TrackIds, .. trackIds])
                .ConfigureAwait(true);
        }).ConfigureAwait(true);

        if (ok && updated is not null)
        {
            ApplyUpdated(updated);
            StatusMessage = $"Added to \"{updated.Name}\".";
        }

        return ok;
    }

    [RelayCommand]
    private async Task CreateAsync()
    {
        var name = await _ui.Dialogs.PromptTextAsync("New playlist", "Playlist name:").ConfigureAwait(true);
        if (string.IsNullOrWhiteSpace(name))
        {
            return;
        }

        await TryAsync(async () =>
        {
            var created = await _client.Playlists.CreatePlaylistAsync(name.Trim()).ConfigureAwait(true);
            var row = new PlaylistItemViewModel(this, created);
            Playlists.Add(row);
            SelectedPlaylist = row;
        }).ConfigureAwait(true);
    }

    /// <summary>The playlist name box saves itself (no Rename button or dialog).</summary>
    internal AutosaveField CreateNameField(PlaylistItemViewModel playlist, string name)
    {
        var field = new AutosaveField(_ui.Scheduler, name, async newName =>
        {
            try
            {
                var updated = await _client.Playlists.RenamePlaylistAsync(playlist.Id, newName).ConfigureAwait(true);
                playlist.Update(updated);
                return SaveOutcome.Success(updated.Name);
            }
            catch (Exception ex)
            {
                return SaveOutcome.Failure(ErrorMessages.For(ex));
            }
        }, what: "The playlist name");
        field.SaveFailed += message => ErrorMessage = message;
        return field;
    }

    [RelayCommand]
    private async Task DeleteAsync(PlaylistItemViewModel? playlist)
    {
        playlist ??= SelectedPlaylist;
        if (playlist is null)
        {
            return;
        }

        var confirmed = await _ui.Dialogs.ConfirmAsync(
            "Delete playlist",
            $"Delete the playlist \"{playlist.Name}\"? The tracks stay in the library.",
            "Delete").ConfigureAwait(true);
        if (!confirmed)
        {
            return;
        }

        await TryAsync(async () =>
        {
            await _client.Playlists.DeletePlaylistAsync(playlist.Id).ConfigureAwait(true);
            Playlists.Remove(playlist);
            if (SelectedPlaylist == playlist)
            {
                SelectedPlaylist = null;
            }
        }).ConfigureAwait(true);
    }

    [RelayCommand]
    private Task EnqueueAppendAsync(PlaylistItemViewModel? playlist)
    {
        playlist ??= SelectedPlaylist;
        return playlist is null ? Task.CompletedTask : TryAsync(async () =>
        {
            await _client.Playback.EnqueuePlaylistAsync(playlist.Id, replaceQueue: false).ConfigureAwait(true);
            StatusMessage = $"Added \"{playlist.Name}\" to the end of the queue.";
        });
    }

    [RelayCommand]
    private async Task EnqueueReplaceAsync(PlaylistItemViewModel? playlist)
    {
        playlist ??= SelectedPlaylist;
        if (playlist is null)
        {
            return;
        }

        var confirmed = await _ui.Dialogs.ConfirmAsync(
            "Replace queue",
            $"Replace the whole queue with \"{playlist.Name}\"?",
            "Replace").ConfigureAwait(true);
        if (!confirmed)
        {
            return;
        }

        await TryAsync(async () =>
        {
            await _client.Playback.EnqueuePlaylistAsync(playlist.Id, replaceQueue: true).ConfigureAwait(true);
            StatusMessage = $"The queue now contains \"{playlist.Name}\".";
        }).ConfigureAwait(true);
    }

    /// <summary>Moves a track inside the selected playlist (drag-and-drop or up/down buttons) and saves the new order.</summary>
    public Task MoveTrackAsync(int oldIndex, int newIndex)
    {
        if (_selected is not { } playlist || oldIndex < 0 || oldIndex >= playlist.TrackIds.Count)
        {
            return Task.CompletedTask;
        }

        newIndex = Math.Clamp(newIndex, 0, playlist.TrackIds.Count - 1);
        if (newIndex == oldIndex)
        {
            return Task.CompletedTask;
        }

        var order = playlist.TrackIds.ToList();
        var id = order[oldIndex];
        order.RemoveAt(oldIndex);
        order.Insert(newIndex, id);
        return SaveOrderAsync(playlist.Id, order, selectIndex: newIndex);
    }

    [RelayCommand]
    private Task MoveTrackUpAsync(PlaylistTrackViewModel? track) =>
        track is null ? Task.CompletedTask : MoveTrackAsync(track.Index, track.Index - 1);

    [RelayCommand]
    private Task MoveTrackDownAsync(PlaylistTrackViewModel? track) =>
        track is null ? Task.CompletedTask : MoveTrackAsync(track.Index, track.Index + 1);

    /// <summary>"Remove from playlist" (row button or menu): no confirmation, but a 5 s Undo.</summary>
    [RelayCommand]
    private Task RemoveTrackAsync(PlaylistTrackViewModel? track) =>
        track is null ? Task.CompletedTask : RemoveIndexesAsync([track.Index]);

    // ------------------------------------------------------------------ edit mode

    [RelayCommand(CanExecute = nameof(CanEdit))]
    private void ToggleEdit() => SetEditing(!IsEditing);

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
            Run(async () =>
            {
                await Editor.LoadColumnsAsync().ConfigureAwait(true);
                if (_selected is { } playlist)
                {
                    await RefreshEditorRowsAsync(playlist).ConfigureAwait(true);
                }
            });
        }
        else
        {
            Editor.Clear();
            _editPositions.Clear();
            if (_selected is { } playlist)
            {
                ApplySelected(playlist); // titles may have changed while editing
            }
        }
    }

    partial void OnCanEditChanged(bool value)
    {
        if (!value)
        {
            SetEditing(false);
        }
    }

    /// <summary>The playlist position of an edit-grid row (rows skip tracks that no longer exist).</summary>
    private int PlaylistIndexOf(TrackEditRow row) =>
        row.Index >= 0 && row.Index < _editPositions.Count ? _editPositions[row.Index] : -1;

    private async Task RefreshEditorRowsAsync(PlaylistDto playlist)
    {
        var version = Editor.Version;
        var tracks = await _tracks.GetManyAsync(playlist.TrackIds).ConfigureAwait(true);
        if (!IsEditing || _selected?.Id != playlist.Id)
        {
            return;
        }

        var rows = new List<TrackDto>(playlist.TrackIds.Count);
        _editPositions.Clear();
        for (var i = 0; i < playlist.TrackIds.Count; i++)
        {
            if (tracks.GetValueOrDefault(playlist.TrackIds[i]) is { } track)
            {
                rows.Add(track);
                _editPositions.Add(i);
            }
        }

        Editor.SetRows(rows, version);
    }

    // ------------------------------------------------------------------ remove + undo

    /// <summary>Removes these positions from the selected playlist and offers Undo for 5 seconds.</summary>
    private async Task RemoveIndexesAsync(IReadOnlyList<int> indexes)
    {
        if (_selected is not { } playlist)
        {
            return;
        }

        var valid = indexes.Where(i => i >= 0 && i < playlist.TrackIds.Count).Distinct().Order().ToArray();
        if (valid.Length == 0)
        {
            return;
        }

        var removed = valid.Select(i => (Index: i, TrackId: playlist.TrackIds[i])).ToArray();
        var skip = valid.ToHashSet();
        var order = playlist.TrackIds.Where((_, i) => !skip.Contains(i)).ToList();
        if (!await SaveOrderAsync(playlist.Id, order, selectIndex: null).ConfigureAwait(true))
        {
            return;
        }

        string message;
        if (removed.Length == 1)
        {
            var title = _tracks.TryGet(removed[0].TrackId, out var t) && t is not null ? t.Title : "the track";
            message = $"Removed \"{title}\" from \"{playlist.Name}\".";
        }
        else
        {
            message = $"Removed {removed.Length} tracks from \"{playlist.Name}\".";
        }

        ShowToast(new UndoToast(_ui.Scheduler, message, () => UndoRemoveAsync(playlist.Id, removed)));
    }

    /// <summary>Puts removed tracks back where they were (in the playlist as it is now).</summary>
    private Task UndoRemoveAsync(Guid playlistId, IReadOnlyList<(int Index, Guid TrackId)> removed) => TryAsync(async () =>
    {
        var current = await _client.Playlists.GetPlaylistAsync(playlistId).ConfigureAwait(true);
        var order = current.TrackIds.ToList();
        foreach (var (index, trackId) in removed.OrderBy(r => r.Index))
        {
            order.Insert(Math.Min(index, order.Count), trackId);
        }

        var updated = await _client.Playlists.SetPlaylistTracksAsync(playlistId, order).ConfigureAwait(true);
        ApplyUpdated(updated);
        StatusMessage = removed.Count == 1 ? "Put the track back." : $"Put {removed.Count} tracks back.";
    });

    private void ShowToast(UndoToast toast)
    {
        Toast?.Dismiss();
        toast.Closed += closed =>
        {
            if (ReferenceEquals(Toast, closed))
            {
                Toast = null;
            }
        };
        Toast = toast;
    }

    // ------------------------------------------------------------------ loading

    partial void OnSelectedPlaylistChanged(PlaylistItemViewModel? value)
    {
        Tracks.Clear();
        _selected = null;
        if (IsEditing)
        {
            Editor.Clear();
            _editPositions.Clear();
        }

        if (value is not null)
        {
            Run(() => LoadSelectedAsync(value.Id));
        }
    }

    private Task<bool> SaveOrderAsync(Guid playlistId, List<Guid> order, int? selectIndex) => TryAsync(async () =>
    {
        var updated = await _client.Playlists.SetPlaylistTracksAsync(playlistId, order).ConfigureAwait(true);
        ApplyUpdated(updated);
        if (selectIndex is { } i && i < Tracks.Count)
        {
            SelectedTrack = Tracks[i];
        }
    });

    private async Task LoadSelectedAsync(Guid playlistId)
    {
        var dto = await _client.Playlists.GetPlaylistAsync(playlistId).ConfigureAwait(true);
        if (SelectedPlaylist?.Id == playlistId)
        {
            ApplySelected(dto);
        }
    }

    private void ApplyList(IReadOnlyList<PlaylistDto> list)
    {
        var selectedId = SelectedPlaylist?.Id;
        var existing = Playlists.ToDictionary(p => p.Id);
        var target = new List<PlaylistItemViewModel>(list.Count);
        foreach (var dto in list)
        {
            if (existing.TryGetValue(dto.Id, out var row))
            {
                row.Update(dto);
            }
            else
            {
                row = new PlaylistItemViewModel(this, dto);
            }

            target.Add(row);
        }

        // Keep the row objects (the name box being edited survives a refresh).
        CollectionSync.Sync(Playlists, target);

        var reselect = selectedId is null ? null : Playlists.FirstOrDefault(p => p.Id == selectedId);
        if (reselect is null)
        {
            SelectedPlaylist = null;
        }
        else if (!ReferenceEquals(reselect, SelectedPlaylist))
        {
            SelectedPlaylist = reselect;
        }
        else
        {
            Run(() => LoadSelectedAsync(reselect.Id));
        }
    }

    private void ApplyUpdated(PlaylistDto dto)
    {
        Playlists.FirstOrDefault(p => p.Id == dto.Id)?.Update(dto);
        if (SelectedPlaylist?.Id == dto.Id)
        {
            ApplySelected(dto);
        }
    }

    private void ApplySelected(PlaylistDto dto)
    {
        _selected = dto;
        Tracks.Clear();
        var rows = new List<PlaylistTrackViewModel>(dto.TrackIds.Count);
        for (var i = 0; i < dto.TrackIds.Count; i++)
        {
            var row = new PlaylistTrackViewModel(this, dto.TrackIds[i], i);
            Tracks.Add(row);
            rows.Add(row);
        }

        if (rows.Count > 0)
        {
            Run(() => FillTracksAsync(rows));
        }

        if (IsEditing)
        {
            Run(() => RefreshEditorRowsAsync(dto));
        }
    }

    /// <summary>One batched lookup for all rows (instead of one request per track).</summary>
    private async Task FillTracksAsync(IReadOnlyList<PlaylistTrackViewModel> rows)
    {
        var tracks = await _tracks.GetManyAsync(rows.Select(r => r.TrackId)).ConfigureAwait(true);
        foreach (var row in rows)
        {
            var track = tracks.GetValueOrDefault(row.TrackId);
            row.Title = track?.Title ?? "Unknown track (removed)";
            row.Artist = track?.Artist;
            row.DurationText = track is null ? "" : Formatting.Time(track.DurationSeconds);
        }
    }

    private void OnLibraryChanged(LibraryChangedDto change)
    {
        if (!_loaded)
        {
            return;
        }

        // A removed track also changes the playlist; the playlist reload below rebuilds the rows (and their positions).
        if (IsEditing && change.Kind != LibraryChangeKind.TrackRemoved)
        {
            Run(() => Editor.OnLibraryChangedAsync(change, reloadColumns: true));
        }

        if (change.Kind is LibraryChangeKind.PlaylistsChanged or LibraryChangeKind.TrackRemoved)
        {
            Run(async () => ApplyList(await _client.Playlists.GetPlaylistsAsync().ConfigureAwait(true)));
        }
    }
}
