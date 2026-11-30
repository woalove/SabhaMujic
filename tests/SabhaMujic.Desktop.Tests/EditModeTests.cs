using SabhaMujic.Client;
using SabhaMujic.Contracts;
using SabhaMujic.Desktop.Tests.Fakes;
using SabhaMujic.Desktop.ViewModels;
using SabhaMujic.Desktop.ViewModels.Admin;
using SabhaMujic.Desktop.ViewModels.Editing;
using SabhaMujic.Desktop.ViewModels.Infrastructure;
using static SabhaMujic.Desktop.Tests.TestHelpers;

namespace SabhaMujic.Desktop.Tests;

/// <summary>Library edit mode: gating, ticks, bulk actions, autosaved titles, per-track ordering, failures, live merge.</summary>
public class LibraryEditModeTests
{
    private readonly FakeSabhaClient _client = new();
    private readonly TestUi _ui = new();
    private readonly CategoryDto _dhun;
    private readonly CategoryDto _kirtan;
    private readonly CategoryDto _aarti;
    private readonly TrackDto _morning;
    private readonly TrackDto _evening;
    private readonly TrackDto _flute;
    private readonly LibraryViewModel _vm;

    public LibraryEditModeTests()
    {
        _dhun = new CategoryDto(Guid.NewGuid(), "Dhun", 0, 2);
        _kirtan = new CategoryDto(Guid.NewGuid(), "Kirtan", 1, 0);
        _aarti = new CategoryDto(Guid.NewGuid(), "Aarti", 2, 0);
        _client.Library.Categories.AddRange([_aarti, _dhun, _kirtan]);
        _morning = _client.Library.AddTrack("Morning", _dhun.Id);
        _evening = _client.Library.AddTrack("Evening", _dhun.Id);
        _flute = _client.Library.AddTrack("Flute");
        var cache = new TrackInfoCache(_client);
        _vm = new LibraryViewModel(_client, _ui.Services, cache, new PlaylistsViewModel(_client, _ui.Services, cache));
    }

    private TrackEditGrid Grid => _vm.Editor;

    private TrackEditRow Row(TrackDto track) => Grid.Rows.Single(r => r.TrackId == track.Id);

    private CategoryCell Cell(TrackDto track, CategoryDto category) => Row(track).State.Cells.Single(c => c.Column.Id == category.Id);

    private async Task EditAsync()
    {
        _vm.CanManageCategories = true;
        await _vm.LoadAsync();
        _vm.SetEditing(true);
    }

    [Fact]
    public async Task Edit_mode_is_for_administrators_and_signing_out_leaves_it()
    {
        var (shell, client, _) = ConnectedShell();
        client.Library.Categories.Add(_dhun);
        client.Library.Tracks.Add(_morning);
        await shell.Library.LoadAsync();

        Assert.False(shell.Library.CanEdit);
        Assert.False(shell.Library.ToggleEditCommand.CanExecute(null));
        shell.Library.SetEditing(true);
        Assert.False(shell.Library.IsEditing);
        Assert.False(shell.Playlists.CanEdit);

        client.SetSession(FakeSabhaClient.MakeSession(Role.Admin));
        Assert.True(shell.Library.CanEdit);
        Assert.True(shell.Playlists.CanEdit);
        shell.Library.ToggleEditCommand.Execute(null);
        Assert.True(shell.Library.IsEditing);
        Assert.Equal("Done", shell.Library.EditButtonText);
        Assert.Equal(["Morning"], shell.Library.Editor.Rows.Select(r => r.State.Title.Text));
        Assert.Equal(["Dhun"], shell.Library.Editor.Columns.Select(c => c.Name));

        await shell.LogoutCommand.ExecuteAsync(null);
        Assert.False(shell.Library.IsEditing);
        Assert.False(shell.Library.CanEdit);
        Assert.Empty(shell.Library.Editor.Rows);
    }

    [Fact]
    public async Task Leaving_edit_mode_with_Done_goes_back_to_the_list()
    {
        await EditAsync();
        _vm.ToggleEditCommand.Execute(null);

        Assert.False(_vm.IsEditing);
        Assert.Equal("Edit", _vm.EditButtonText);
        Assert.Empty(Grid.Rows);
        Assert.Equal(3, _vm.Tracks.Count);
    }

    [Fact]
    public async Task Columns_are_the_categories_in_order_with_cycling_colours()
    {
        await EditAsync();

        Assert.Equal(["Dhun", "Kirtan", "Aarti"], Grid.Columns.Select(c => c.Name));
        Assert.Equal([TagColor.Accent, TagColor.Violet, TagColor.Amber], Grid.Columns.Select(c => c.Color));
        Assert.Equal([true, false, false], Row(_morning).State.Cells.Select(c => c.IsAssigned));
        Assert.Equal([false, false, false], Row(_flute).State.Cells.Select(c => c.IsAssigned));
    }

    [Fact]
    public async Task A_tick_saves_that_category_on_that_track_at_once()
    {
        await EditAsync();

        Cell(_flute, _kirtan).IsAssigned = true;

        var call = Assert.Single(_client.CallsTo("SetCategoryOnTracksAsync"));
        Assert.Equal([_kirtan.Id, new[] { _flute.Id }, true], call.Args);
        Assert.Empty(_client.CallsTo("UpdateTrackAsync"));
        Assert.Equal([_kirtan.Id], Row(_flute).State.Confirmed.CategoryIds);
        Assert.Equal(SaveState.Saved, Grid.SaveState);
        Assert.Equal("Saved", Grid.SaveStatusText);
        Assert.Equal(1, Grid.Columns.Single(c => c.Id == _kirtan.Id).TrackCount);

        Cell(_morning, _dhun).IsAssigned = false;
        Assert.Equal([_dhun.Id, new[] { _morning.Id }, false], _client.CallsTo("SetCategoryOnTracksAsync").Last().Args);

        Cell(_morning, _dhun).IsAssigned = false; // unchanged: no call
        Assert.Equal(2, _client.CallsTo("SetCategoryOnTracksAsync").Count());
    }

    [Fact]
    public async Task Bulk_add_and_remove_send_one_call_with_every_selected_track()
    {
        await EditAsync();
        Assert.False(Grid.HasSelection);

        Row(_morning).IsSelected = true;
        Row(_flute).IsSelected = true;
        Assert.Equal(2, Grid.SelectedCount);
        Assert.Equal("2 selected", Grid.SelectionText);
        Assert.Equal("Delete 2 tracks…", Grid.BulkActionText);
        Assert.Null(Grid.AllSelected);

        var aarti = Grid.Columns.Single(c => c.Id == _aarti.Id);
        await Grid.AddCategoryToSelectedCommand.ExecuteAsync(aarti);

        var add = Assert.Single(_client.CallsTo("SetCategoryOnTracksAsync"));
        Assert.Equal(_aarti.Id, add.Args[0]);
        Assert.Equal([_morning.Id, _flute.Id], (Guid[])add.Args[1]!);
        Assert.Equal(true, add.Args[2]);
        Assert.True(Cell(_morning, _aarti).IsAssigned);
        Assert.True(Cell(_flute, _aarti).IsAssigned);
        Assert.False(Cell(_evening, _aarti).IsAssigned);

        await Grid.RemoveCategoryFromSelectedCommand.ExecuteAsync(Grid.Columns.Single(c => c.Id == _dhun.Id));
        var remove = _client.CallsTo("SetCategoryOnTracksAsync").Last();
        Assert.Equal([_dhun.Id, new[] { _morning.Id, _flute.Id }, false], remove.Args);
        Assert.False(Cell(_morning, _dhun).IsAssigned);
        Assert.True(Cell(_evening, _dhun).IsAssigned);

        Grid.AllSelected = true;
        Assert.Equal(3, Grid.SelectedCount);
        Grid.ClearSelectionCommand.Execute(null);
        Assert.False(Grid.HasSelection);
    }

    [Fact]
    public async Task A_title_saved_after_a_tick_waits_for_it_and_carries_the_new_category()
    {
        await EditAsync();
        var gate = new TaskCompletionSource();
        _client.Admin.Gate = m => m == "SetCategoryOnTracksAsync" ? gate.Task : Task.CompletedTask;
        var state = Row(_flute).State;

        Cell(_flute, _kirtan).IsAssigned = true;   // in flight
        state.Title.Text = "Flute (morning)";
        state.Title.Commit();                       // Enter

        Assert.Single(_client.CallsTo("SetCategoryOnTracksAsync"));
        Assert.Empty(_client.CallsTo("UpdateTrackAsync")); // queued behind the tick, never racing it
        Assert.Equal(SaveState.Saving, Grid.SaveState);
        Assert.Equal("Saving…", state.Title.StateText);

        gate.SetResult();
        await Grid.WhenSavedAsync();

        var update = Assert.IsType<TrackUpdateDto>(Assert.Single(_client.CallsTo("UpdateTrackAsync")).Args[0]);
        Assert.Equal("Flute (morning)", update.Title);
        Assert.Equal([_kirtan.Id], update.CategoryIds);
        Assert.True(Cell(_flute, _kirtan).IsAssigned);
        Assert.Equal(SaveState.Saved, state.Title.State);
    }

    [Fact]
    public async Task A_tick_made_while_a_title_saves_waits_for_it()
    {
        await EditAsync();
        var gate = new TaskCompletionSource();
        _client.Admin.Gate = m => m == "UpdateTrackAsync" ? gate.Task : Task.CompletedTask;
        var state = Row(_morning).State;

        state.Title.Text = "Morning dhun";
        state.Title.Commit();
        Cell(_morning, _aarti).IsAssigned = true;

        Assert.Single(_client.CallsTo("UpdateTrackAsync"));
        Assert.Empty(_client.CallsTo("SetCategoryOnTracksAsync"));
        Assert.True(Cell(_morning, _aarti).IsAssigned); // optimistic

        gate.SetResult();
        await Grid.WhenSavedAsync();
        Assert.Equal([_aarti.Id, new[] { _morning.Id }, true], Assert.Single(_client.CallsTo("SetCategoryOnTracksAsync")).Args);
        Assert.True(Cell(_morning, _aarti).IsAssigned); // the title reply did not undo the pending tick
        Assert.Equal([_dhun.Id, _aarti.Id], state.Confirmed.CategoryIds);
    }

    [Fact]
    public async Task Titles_save_after_800_ms_without_typing()
    {
        await EditAsync();
        var title = Row(_evening).State.Title;

        title.Text = "Evening d";
        _ui.Scheduler.Advance(TimeSpan.FromMilliseconds(500));
        title.Text = "Evening dhun";
        _ui.Scheduler.Advance(TimeSpan.FromMilliseconds(700));
        Assert.Empty(_client.CallsTo("UpdateTrackAsync"));
        Assert.True(title.IsDirty);

        _ui.Scheduler.Advance(TimeSpan.FromMilliseconds(100));
        var update = Assert.IsType<TrackUpdateDto>(Assert.Single(_client.CallsTo("UpdateTrackAsync")).Args[0]);
        Assert.Equal(("Evening dhun", "Artist"), (update.Title, update.Artist));
        Assert.Equal([_dhun.Id], update.CategoryIds);
        Assert.False(title.IsDirty);
        Assert.Equal("Evening dhun", title.SavedText);
    }

    [Fact]
    public async Task Esc_reverts_and_saves_nothing()
    {
        await EditAsync();
        var artist = Row(_morning).State.Artist;

        artist.Text = "Someone else";
        artist.Revert();
        _ui.Scheduler.Advance(TimeSpan.FromSeconds(2));

        Assert.Equal("Artist", artist.Text);
        Assert.Empty(_client.CallsTo("UpdateTrackAsync"));
    }

    [Fact]
    public async Task An_empty_title_is_not_saved_and_reverts_with_an_inline_message()
    {
        await EditAsync();
        var title = Row(_morning).State.Title;

        title.Text = "";
        _ui.Scheduler.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal("The title can't be empty.", title.Error); // while typing: a hint, the box keeps what was typed
        Assert.Equal("", title.Text);

        title.Commit(); // lost focus
        Assert.Equal("Morning", title.Text);
        Assert.Equal("The title can't be empty. The previous value was kept.", title.Error);
        Assert.Empty(_client.CallsTo("UpdateTrackAsync"));

        title.Text = "Morning 2"; // typing again clears the message
        Assert.Null(title.Error);
    }

    [Fact]
    public async Task An_empty_artist_is_saved_as_no_artist()
    {
        await EditAsync();
        var artist = Row(_flute).State.Artist;

        artist.Text = "  ";
        artist.Commit();

        Assert.Null(Assert.IsType<TrackUpdateDto>(Assert.Single(_client.CallsTo("UpdateTrackAsync")).Args[0]).Artist);
        Assert.Equal("", artist.Text);
    }

    [Fact]
    public async Task A_failed_tick_is_put_back_and_the_error_shown()
    {
        await EditAsync();
        _client.Admin.Fail = m => m == "SetCategoryOnTracksAsync" ? new SabhaMujicException(ErrorCode.Forbidden, "no") : null;

        Cell(_flute, _kirtan).IsAssigned = true;

        Assert.False(Cell(_flute, _kirtan).IsAssigned);
        Assert.False(Cell(_flute, _kirtan).IsSaving);
        Assert.Equal(ErrorMessages.For(ErrorCode.Forbidden), _vm.ErrorMessage);
        Assert.Equal(SaveState.Failed, Grid.SaveState);
        Assert.Equal("Couldn't save", Grid.SaveStatusText);
    }

    [Fact]
    public async Task A_failed_bulk_add_is_put_back_on_every_row()
    {
        await EditAsync();
        _client.Admin.Fail = m => m == "SetCategoryOnTracksAsync" ? new IOException("pipe") : null;
        Row(_morning).IsSelected = Row(_flute).IsSelected = true;

        await Grid.AddCategoryToSelectedCommand.ExecuteAsync(Grid.Columns.Single(c => c.Id == _kirtan.Id));

        Assert.False(Cell(_morning, _kirtan).IsAssigned);
        Assert.False(Cell(_flute, _kirtan).IsAssigned);
        Assert.Equal(ErrorMessages.ConnectionLost, _vm.ErrorMessage);
    }

    [Fact]
    public async Task A_failed_title_save_is_put_back_and_the_error_shown()
    {
        await EditAsync();
        _client.Admin.Fail = m => m == "UpdateTrackAsync" ? new SabhaMujicException(ErrorCode.NotFound, "gone") : null;
        var title = Row(_morning).State.Title;

        title.Text = "New";
        title.Commit();

        Assert.Equal("Morning", title.Text);
        Assert.Equal(SaveState.Failed, title.State);
        Assert.Equal("Couldn't save", title.StateText);
        Assert.Equal(ErrorMessages.For(ErrorCode.NotFound), title.Error);
        Assert.Equal(ErrorMessages.For(ErrorCode.NotFound), _vm.ErrorMessage);
    }

    [Fact]
    public async Task Changes_from_another_client_merge_without_losing_the_edit_in_progress()
    {
        await EditAsync();
        var state = Row(_morning).State;
        var rowBefore = Row(_morning);
        state.Title.Text = "Morning (typing…)"; // not committed yet

        // The iPhone renames the artist and adds Kirtan to the same track.
        var index = _client.Library.Tracks.FindIndex(t => t.Id == _morning.Id);
        _client.Library.Tracks[index] = _morning with { Title = "Morning (phone)", Artist = "Choir", CategoryIds = [_dhun.Id, _kirtan.Id] };
        _client.Events.LibraryChanged(new LibraryChangedDto(LibraryChangeKind.TrackUpdated, _morning.Id));
        _ui.Scheduler.Advance(LibraryViewModel.RefreshCoalesce); // the page reload merges too

        Assert.Same(rowBefore, Row(_morning)); // same row: the text box keeps focus
        Assert.Equal("Morning (typing…)", state.Title.Text);
        Assert.Equal("Morning (phone)", state.Title.SavedText);
        Assert.Equal("Choir", state.Artist.Text);
        Assert.True(Cell(_morning, _kirtan).IsAssigned);

        // A new category from elsewhere becomes a column; the rows keep their state.
        var bhajan = new CategoryDto(Guid.NewGuid(), "Bhajan", 3, 0);
        _client.Library.Categories.Add(bhajan);
        _client.Events.LibraryChanged(new LibraryChangedDto(LibraryChangeKind.CategoriesChanged, bhajan.Id));
        _ui.Scheduler.Advance(LibraryViewModel.RefreshCoalesce);
        Assert.Equal(["Dhun", "Kirtan", "Aarti", "Bhajan"], Grid.Columns.Select(c => c.Name));
        Assert.Equal(4, state.Cells.Count);
        Assert.Equal("Morning (typing…)", state.Title.Text);
    }

    [Fact]
    public async Task A_pending_tick_is_not_overwritten_by_a_refresh()
    {
        await EditAsync();
        var gate = new TaskCompletionSource();
        _client.Admin.Gate = m => m == "SetCategoryOnTracksAsync" ? gate.Task : Task.CompletedTask;

        Cell(_flute, _aarti).IsAssigned = true;
        _client.Events.LibraryChanged(new LibraryChangedDto(LibraryChangeKind.TrackUpdated, _flute.Id)); // server data without it
        _ui.Scheduler.Advance(LibraryViewModel.RefreshCoalesce);

        Assert.True(Cell(_flute, _aarti).IsAssigned);
        Assert.True(Cell(_flute, _aarti).IsSaving);
        gate.SetResult();
        await Grid.WhenSavedAsync();
        Assert.True(Cell(_flute, _aarti).IsAssigned);
    }

    [Fact]
    public async Task New_category_in_the_header_adds_a_column_at_once()
    {
        await EditAsync();
        await Grid.AddCategoryCommand.ExecuteAsync(null);
        Assert.Equal("Type a name for the new category first.", Grid.NewCategoryError);

        Grid.NewCategoryName = " Bhajan ";
        await Grid.AddCategoryCommand.ExecuteAsync(null);

        Assert.Equal("Bhajan", _client.CallsTo("CreateCategoryAsync").Single().Args[0]);
        Assert.Equal("Bhajan", Grid.Columns.Last().Name);
        Assert.Equal(TagColor.Blue, Grid.Columns.Last().Color);
        Assert.Equal(4, Row(_morning).State.Cells.Count);
        Assert.Equal("", Grid.NewCategoryName);
    }

    [Fact]
    public async Task Delete_track_from_its_row_asks_naming_the_track()
    {
        await EditAsync();
        _ui.Dialogs.ConfirmResult = false;
        await Row(_flute).ActionCommand.ExecuteAsync(null);
        Assert.Empty(_client.CallsTo("DeleteTrackAsync"));
        Assert.Contains("confirm:Delete track", _ui.Dialogs.Asked);

        _ui.Dialogs.ConfirmResult = true;
        await Row(_flute).ActionCommand.ExecuteAsync(null);

        Assert.Equal(_flute.Id, _client.CallsTo("DeleteTrackAsync").Single().Args[0]);
        Assert.DoesNotContain(Grid.Rows, r => r.TrackId == _flute.Id);
        Assert.Equal("Deleted \"Flute\".", _vm.StatusMessage);
    }

    [Fact]
    public async Task Bulk_delete_asks_once_then_deletes_every_selected_track()
    {
        await EditAsync();
        Row(_morning).IsSelected = Row(_evening).IsSelected = true;

        await Grid.BulkActionCommand.ExecuteAsync(null);

        Assert.Single(_ui.Dialogs.Asked, a => a == "confirm:Delete tracks");
        Assert.Equal([_morning.Id, _evening.Id], _client.CallsTo("DeleteTrackAsync").Select(c => (Guid)c.Args[0]!));
        Assert.Equal([_flute.Id], Grid.Rows.Select(r => r.TrackId));
        Assert.Equal(0, Grid.SelectedCount);
    }

    [Fact]
    public async Task Delete_track_is_on_the_browsing_menu_for_administrators_only()
    {
        await _vm.LoadAsync();
        await _vm.DeleteTrackCommand.ExecuteAsync(_vm.Tracks[0]);
        Assert.Empty(_ui.Dialogs.Asked); // not an administrator

        _vm.CanManageCategories = true;
        await _vm.DeleteTrackCommand.ExecuteAsync(_vm.Tracks[0]);
        Assert.Equal(_morning.Id, _client.CallsTo("DeleteTrackAsync").Single().Args[0]);
    }

    [Fact]
    public async Task Delete_category_explains_that_tracks_stay()
    {
        string? message = null;
        var dialogs = new CapturingDialogs(m => message = m);
        var cache = new TrackInfoCache(_client);
        var vm = new LibraryViewModel(_client, _ui.Services with { Dialogs = dialogs }, cache, new PlaylistsViewModel(_client, _ui.Services, cache))
        {
            CanManageCategories = true,
        };
        await vm.LoadAsync();

        await vm.DeleteCategoryCommand.ExecuteAsync(vm.Categories.Single(c => c.Name == "Kirtan"));

        Assert.Equal($"Delete the category \"Kirtan\"? {LibraryViewModel.DeleteCategoryExplanation}", message);
        Assert.Equal("Tracks stay in the library; they just lose this category.", LibraryViewModel.DeleteCategoryExplanation);
        Assert.Equal(_kirtan.Id, _client.CallsTo("DeleteCategoryAsync").Single().Args[0]);
        Assert.DoesNotContain(vm.Categories, c => c.Name == "Kirtan");

        await vm.DeleteCategoryCommand.ExecuteAsync(vm.Categories[0]); // "All" can't be deleted
        Assert.Single(_client.CallsTo("DeleteCategoryAsync"));
    }

    [Fact]
    public async Task Category_tab_rename_autosaves_and_survives_a_refresh_while_typing()
    {
        await EditAsync();
        var tab = _vm.Categories.Single(c => c.Name == "Aarti");
        Assert.True(tab.CanRename);
        Assert.False(_vm.Categories[0].CanRename);

        tab.NameField!.Text = "Aart";
        _client.Events.LibraryChanged(new LibraryChangedDto(LibraryChangeKind.CategoriesChanged, null));
        _ui.Scheduler.Advance(LibraryViewModel.RefreshCoalesce);
        Assert.Same(tab, _vm.Categories.Single(c => c.Id == _aarti.Id));
        Assert.Equal("Aart", tab.NameField.Text);

        tab.NameField.Text = "Aarti (evening)";
        _ui.Scheduler.Advance(AutosaveField.DefaultIdleDelay);
        Assert.Equal([_aarti.Id, "Aarti (evening)"], _client.CallsTo("RenameCategoryAsync").Last().Args);
        Assert.Equal("Aarti (evening)", tab.Name);
    }

    /// <summary>Records the confirmation text; always confirms.</summary>
    private sealed class CapturingDialogs(Action<string> onConfirm) : IDialogService
    {
        public Task<bool> ConfirmAsync(string title, string message, string confirmText = "OK")
        {
            onConfirm(message);
            return Task.FromResult(true);
        }

        public Task<string?> PromptTextAsync(string title, string label, string initialValue = "") => Task.FromResult<string?>(null);

        public Task<string?> PromptSecretAsync(string title, string label) => Task.FromResult<string?>(null);

        public Task<bool> ShowSheetAsync(SheetViewModel sheet) => Task.FromResult(false);
    }
}

/// <summary>Playlist edit mode, remove from playlist with Undo.</summary>
public class PlaylistEditModeTests
{
    private readonly FakeSabhaClient _client = new();
    private readonly TestUi _ui = new();
    private readonly CategoryDto _dhun = new(Guid.NewGuid(), "Dhun", 0, 0);
    private readonly TrackDto[] _tracks;
    private readonly PlaylistDto _sunday;
    private readonly PlaylistsViewModel _vm;

    public PlaylistEditModeTests()
    {
        _client.Library.Categories.Add(_dhun);
        _tracks = [_client.Library.AddTrack("T1"), _client.Library.AddTrack("T2"), _client.Library.AddTrack("T3")];
        _sunday = _client.Playlists.Add("Sunday", [.. _tracks.Select(t => t.Id)]);
        _vm = new PlaylistsViewModel(_client, _ui.Services, new TrackInfoCache(_client));
    }

    private async Task SelectAsync()
    {
        await _vm.LoadAsync();
        _vm.SelectedPlaylist = _vm.Playlists.Single();
    }

    [Fact]
    public async Task Edit_mode_shows_the_playlist_tracks_with_category_ticks()
    {
        await SelectAsync();
        _vm.SetEditing(true);
        Assert.False(_vm.IsEditing); // not an administrator

        _vm.CanEdit = true;
        _vm.ToggleEditCommand.Execute(null);

        Assert.True(_vm.IsEditing);
        Assert.Equal(["T1", "T2", "T3"], _vm.Editor.Rows.Select(r => r.State.Title.Text));
        Assert.Equal(["Dhun"], _vm.Editor.Columns.Select(c => c.Name));
        Assert.Equal("Remove from playlist", _vm.Editor.RowActionText);

        _vm.Editor.Rows[1].State.Cells[0].IsAssigned = true;
        Assert.Equal([_dhun.Id, new[] { _tracks[1].Id }, true], _client.CallsTo("SetCategoryOnTracksAsync").Single().Args);

        _vm.CanEdit = false; // signed out
        Assert.False(_vm.IsEditing);
    }

    [Fact]
    public async Task Remove_from_playlist_needs_no_confirmation_and_can_be_undone()
    {
        await SelectAsync();

        await _vm.RemoveTrackCommand.ExecuteAsync(_vm.Tracks[1]);

        Assert.Empty(_ui.Dialogs.Asked);
        Assert.Equal([_tracks[0].Id, _tracks[2].Id], (Guid[])_client.CallsTo("SetPlaylistTracksAsync").Single().Args[1]!);
        var toast = Assert.IsType<UndoToast>(_vm.Toast);
        Assert.Equal("Removed \"T2\" from \"Sunday\".", toast.Message);

        await toast.UndoCommand.ExecuteAsync(null);

        Assert.Equal([.. _tracks.Select(t => t.Id)], (Guid[])_client.CallsTo("SetPlaylistTracksAsync").Last().Args[1]!);
        Assert.Equal(["T1", "T2", "T3"], _vm.Tracks.Select(t => t.Title));
        Assert.Null(_vm.Toast);
    }

    [Fact]
    public async Task The_undo_toast_goes_away_after_5_seconds()
    {
        await SelectAsync();
        await _vm.RemoveTrackCommand.ExecuteAsync(_vm.Tracks[0]);
        Assert.True(_vm.HasToast);

        _ui.Scheduler.Advance(TimeSpan.FromSeconds(4.9));
        Assert.True(_vm.HasToast);
        _ui.Scheduler.Advance(TimeSpan.FromSeconds(0.2));

        Assert.False(_vm.HasToast);
        Assert.Single(_client.CallsTo("SetPlaylistTracksAsync")); // nothing undone
    }

    [Fact]
    public async Task Edit_mode_row_and_bulk_remove_take_the_right_positions_and_offer_undo()
    {
        await SelectAsync();
        _vm.CanEdit = true;
        _vm.SetEditing(true);

        await _vm.Editor.Rows[2].ActionCommand.ExecuteAsync(null);
        Assert.Equal([_tracks[0].Id, _tracks[1].Id], (Guid[])_client.CallsTo("SetPlaylistTracksAsync").Last().Args[1]!);
        Assert.Equal(["T1", "T2"], _vm.Editor.Rows.Select(r => r.State.Title.Text));

        _vm.Editor.Rows[0].IsSelected = _vm.Editor.Rows[1].IsSelected = true;
        Assert.Equal("Remove 2 from playlist", _vm.Editor.BulkActionText);
        await _vm.Editor.BulkActionCommand.ExecuteAsync(null);

        Assert.Empty((Guid[])_client.CallsTo("SetPlaylistTracksAsync").Last().Args[1]!);
        Assert.Empty(_vm.Editor.Rows);
        Assert.Equal("Removed 2 tracks from \"Sunday\".", _vm.Toast?.Message);

        await _vm.Toast!.UndoCommand.ExecuteAsync(null);
        Assert.Equal([_tracks[0].Id, _tracks[1].Id], (Guid[])_client.CallsTo("SetPlaylistTracksAsync").Last().Args[1]!);
        Assert.Empty(_ui.Dialogs.Asked);
    }

    [Fact]
    public async Task Undo_puts_tracks_back_into_the_playlist_as_it_is_now()
    {
        await SelectAsync();
        await _vm.RemoveTrackCommand.ExecuteAsync(_vm.Tracks[0]);
        var extra = _client.Library.AddTrack("Added on the phone");
        _client.Playlists.Items[_sunday.Id] = _client.Playlists.Items[_sunday.Id] with
        {
            TrackIds = [_tracks[1].Id, _tracks[2].Id, extra.Id],
        };

        await _vm.Toast!.UndoCommand.ExecuteAsync(null);

        Assert.Equal([_tracks[0].Id, _tracks[1].Id, _tracks[2].Id, extra.Id], (Guid[])_client.CallsTo("SetPlaylistTracksAsync").Last().Args[1]!);
    }

    [Fact]
    public async Task Playlist_rename_saves_on_enter_and_esc_reverts()
    {
        await SelectAsync();
        var name = _vm.SelectedPlaylist!.NameField;

        name.Text = "Typo";
        name.Revert();
        Assert.Equal("Sunday", name.Text);

        name.Text = "";
        name.Commit();
        Assert.Equal("Sunday", name.Text);
        Assert.Equal("The playlist name can't be empty. The previous value was kept.", name.Error);

        name.Text = "Sunday Sabha";
        name.Commit();
        Assert.Equal([_sunday.Id, "Sunday Sabha"], _client.CallsTo("RenamePlaylistAsync").Single().Args);
        Assert.Equal("Sunday Sabha", _vm.Playlists.Single().Name);
        Assert.Null(name.Error);
    }

    [Fact]
    public async Task A_refresh_from_elsewhere_keeps_the_playlist_name_being_typed()
    {
        await SelectAsync();
        var row = _vm.SelectedPlaylist!;
        row.NameField.Text = "Sunday mor";

        _client.Playlists.Add("From the iPhone");
        _client.Events.LibraryChanged(new LibraryChangedDto(LibraryChangeKind.PlaylistsChanged, null));

        Assert.Same(row, _vm.Playlists.Single(p => p.Id == _sunday.Id));
        Assert.Equal("Sunday mor", row.NameField.Text);
    }
}

/// <summary>Admin › Categories: inline rename that saves itself.</summary>
public class CategoryRenameAutosaveTests
{
    [Fact]
    public async Task Rename_saves_after_a_pause_and_a_failure_puts_the_old_name_back()
    {
        var client = new FakeSabhaClient();
        var ui = new TestUi();
        var dhun = new CategoryDto(Guid.NewGuid(), "Dhun", 0, 1);
        client.Library.Categories.Add(dhun);
        var vm = new CategoriesAdminViewModel(client, ui.Services);
        await vm.LoadAsync();
        var row = vm.Categories.Single();
        Assert.Equal("1 track", row.TrackCountText);

        row.NameField.Text = "Dhun (slow)";
        ui.Scheduler.Advance(AutosaveField.DefaultIdleDelay);
        Assert.Equal([dhun.Id, "Dhun (slow)"], client.CallsTo("RenameCategoryAsync").Single().Args);
        Assert.Equal("Dhun (slow)", row.Name);

        client.Admin.Fail = m => m == "RenameCategoryAsync" ? new SabhaMujicException(ErrorCode.Conflict, "A category called \"Kirtan\" already exists.") : null;
        row.NameField.Text = "Kirtan";
        row.NameField.Commit();
        Assert.Equal("Dhun (slow)", row.NameField.Text);
        Assert.Equal(ErrorMessages.For(ErrorCode.Conflict, "A category called \"Kirtan\" already exists."), vm.ErrorMessage);
    }
}
