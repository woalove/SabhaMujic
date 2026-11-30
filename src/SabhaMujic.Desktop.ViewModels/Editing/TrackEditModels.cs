using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SabhaMujic.Contracts;
using SabhaMujic.Desktop.ViewModels.Infrastructure;

namespace SabhaMujic.Desktop.ViewModels.Editing;

/// <summary>One category column in edit mode: a coloured-dot header over one tick box per row.</summary>
public sealed partial class CategoryColumn : ObservableObject
{
    public CategoryColumn(Guid id, string name, TagColor color, int trackCount)
    {
        Id = id;
        Name = name;
        Color = color;
        TrackCount = trackCount;
    }

    public Guid Id { get; }

    [ObservableProperty]
    public partial string Name { get; set; }

    [ObservableProperty]
    public partial TagColor Color { get; set; }

    [ObservableProperty]
    public partial int TrackCount { get; set; }

    /// <summary>Bulk bar menu entry text.</summary>
    public override string ToString() => Name;
}

/// <summary>A tick box: whether the row's track has the column's category. Ticking saves at once.</summary>
public sealed partial class CategoryCell : ObservableObject
{
    internal CategoryCell(TrackEditState state, CategoryColumn column)
    {
        State = state;
        Column = column;
    }

    public TrackEditState State { get; }

    public CategoryColumn Column { get; }

    public bool IsAssigned
    {
        get => State.HasCategory(Column.Id);
        set => State.Owner.SetCategory(State, Column, value);
    }

    /// <summary>True while this tick is being saved.</summary>
    public bool IsSaving => State.IsPending(Column.Id);

    internal void Refresh()
    {
        OnPropertyChanged(nameof(IsAssigned));
        OnPropertyChanged(nameof(IsSaving));
    }
}

/// <summary>
/// Edit-mode state of one track, shared by every row showing it (a playlist can hold a track twice): the last state
/// the service confirmed, the optimistic category ticks, and autosaving title and artist fields.
/// </summary>
public sealed partial class TrackEditState : ObservableObject
{
    private readonly HashSet<Guid> _local;
    private readonly Dictionary<Guid, int> _pending = [];
    private List<CategoryCell>? _cells;
    private int _cellsVersion = -1;

    internal TrackEditState(TrackEditGrid owner, TrackDto track)
    {
        Owner = owner;
        Confirmed = track;
        _local = [.. track.CategoryIds];
        Title = new AutosaveField(owner.Ui.Scheduler, track.Title, text => owner.SaveTitleAsync(this, text), what: "The title");
        Artist = new AutosaveField(owner.Ui.Scheduler, track.Artist ?? "", text => owner.SaveArtistAsync(this, text),
            required: false, what: "The artist");
        Title.SaveFailed += owner.ReportError;
        Artist.SaveFailed += owner.ReportError;
    }

    public TrackEditGrid Owner { get; }

    public Guid Id => Confirmed.Id;

    /// <summary>The track as the service last confirmed it.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DurationText), nameof(DisplayTitle))]
    public partial TrackDto Confirmed { get; internal set; }

    public AutosaveField Title { get; }

    public AutosaveField Artist { get; }

    /// <summary>The saved title (for confirmations and screen readers).</summary>
    public string DisplayTitle => Confirmed.Title;

    public string DurationText => Formatting.Time(Confirmed.DurationSeconds);

    /// <summary>One tick box per category column, created when the row is first shown.</summary>
    public IReadOnlyList<CategoryCell> Cells
    {
        get
        {
            if (_cells is null || _cellsVersion != Owner.ColumnsVersion)
            {
                var existing = _cells?.ToDictionary(c => c.Column.Id) ?? [];
                _cells = [.. Owner.Columns.Select(col => existing.TryGetValue(col.Id, out var cell) && ReferenceEquals(cell.Column, col)
                    ? cell
                    : new CategoryCell(this, col))];
                _cellsVersion = Owner.ColumnsVersion;
            }

            return _cells;
        }
    }

    /// <summary>Grid version when this track's last save finished (see <see cref="TrackEditGrid.Version"/>).</summary>
    internal long LastChangeVersion { get; set; }

    public bool HasCategory(Guid categoryId) => _local.Contains(categoryId);

    public bool IsPending(Guid categoryId) => _pending.ContainsKey(categoryId);

    internal bool HasPendingTicks => _pending.Count > 0;

    /// <summary>The ticked categories, in column order.</summary>
    public IReadOnlyList<Guid> LocalCategoryIds => Owner.InColumnOrder(_local);

    internal void SetLocal(Guid categoryId, bool assigned)
    {
        var changed = assigned ? _local.Add(categoryId) : _local.Remove(categoryId);
        if (changed)
        {
            RefreshCell(categoryId);
        }
    }

    internal void AddPending(Guid categoryId)
    {
        _pending[categoryId] = _pending.GetValueOrDefault(categoryId) + 1;
        RefreshCell(categoryId);
    }

    /// <summary>Returns true when no other save of this category is still queued.</summary>
    internal bool RemovePending(Guid categoryId)
    {
        var left = _pending.GetValueOrDefault(categoryId) - 1;
        if (left <= 0)
        {
            _pending.Remove(categoryId);
        }
        else
        {
            _pending[categoryId] = left;
        }

        RefreshCell(categoryId);
        return left <= 0;
    }

    /// <summary>Takes the service's state for every category that is not being saved right now.</summary>
    internal void ApplyServerCategories(IReadOnlyList<Guid> categoryIds)
    {
        var server = categoryIds.ToHashSet();
        foreach (var id in _local.Union(server).ToArray())
        {
            if (!_pending.ContainsKey(id))
            {
                SetLocal(id, server.Contains(id));
            }
        }
    }

    internal void RefreshCells()
    {
        OnPropertyChanged(nameof(Cells));
        if (_cells is not null)
        {
            foreach (var cell in _cells)
            {
                cell.Refresh();
            }
        }
    }

    private void RefreshCell(Guid categoryId)
    {
        if (_cells is null)
        {
            return;
        }

        foreach (var cell in _cells)
        {
            if (cell.Column.Id == categoryId)
            {
                cell.Refresh();
            }
        }
    }
}

/// <summary>One row of the edit grid: a track at a position in the list, with its row-select check box.</summary>
public sealed partial class TrackEditRow : ObservableObject
{
    internal TrackEditRow(TrackEditGrid owner, TrackEditState state, int index)
    {
        Owner = owner;
        State = state;
        Index = index;
    }

    public TrackEditGrid Owner { get; }

    public TrackEditState State { get; }

    public Guid TrackId => State.Id;

    /// <summary>Position in the list (playlists: the index removed by "Remove from playlist").</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Number))]
    public partial int Index { get; internal set; }

    public int Number => Index + 1;

    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    partial void OnIsSelectedChanged(bool value) => Owner.OnSelectionChanged();

    /// <summary>The row's delete (Library) or remove-from-playlist (playlist) button.</summary>
    [RelayCommand]
    private Task ActionAsync() => Owner.RunRowActionAsync(this);
}
