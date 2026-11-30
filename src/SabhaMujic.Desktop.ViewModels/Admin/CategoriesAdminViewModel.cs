using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SabhaMujic.Client;
using SabhaMujic.Contracts;
using SabhaMujic.Desktop.ViewModels.Infrastructure;

namespace SabhaMujic.Desktop.ViewModels.Admin;

/// <summary>One category on Admin › Categories: an autosaving name box, its dot colour and track count.</summary>
public sealed partial class CategoryAdminRow : ObservableObject
{
    internal CategoryAdminRow(CategoryDto dto, TagColor color, AutosaveField nameField)
    {
        Dto = dto;
        Color = color;
        NameField = nameField;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Id), nameof(Name), nameof(TrackCount), nameof(TrackCountText))]
    public partial CategoryDto Dto { get; internal set; }

    public Guid Id => Dto.Id;

    /// <summary>The saved name.</summary>
    public string Name => Dto.Name;

    public int TrackCount => Dto.TrackCount;

    public string TrackCountText => TrackCount == 1 ? "1 track" : $"{TrackCount} tracks";

    [ObservableProperty]
    public partial TagColor Color { get; internal set; }

    /// <summary>Rename by typing: saves on Enter, lost focus or a pause in typing; Esc goes back.</summary>
    public AutosaveField NameField { get; }
}

/// <summary>
/// Admin: create, rename (autosaved, inline), delete and reorder categories, and choose each category's tracks
/// ("Add tracks…").
/// </summary>
public sealed partial class CategoriesAdminViewModel : ViewModelBase
{
    private readonly ISabhaClient _client;
    private readonly UiServices _ui;

    public CategoriesAdminViewModel(ISabhaClient client, UiServices ui)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _ui = ui ?? throw new ArgumentNullException(nameof(ui));
    }

    /// <summary>Categories in display order.</summary>
    public ObservableCollection<CategoryAdminRow> Categories { get; } = [];

    [ObservableProperty]
    public partial CategoryAdminRow? SelectedCategory { get; set; }

    /// <summary>Raised after categories were loaded, so other sections can refresh their pickers.</summary>
    public event Action<IReadOnlyList<CategoryDto>>? CategoriesLoaded;

    public Task<bool> LoadAsync() => TryAsync(ReloadAsync, clearError: false);

    [RelayCommand]
    private async Task CreateAsync()
    {
        var name = await _ui.Dialogs.PromptTextAsync("New category", "Category name:").ConfigureAwait(true);
        if (string.IsNullOrWhiteSpace(name))
        {
            return;
        }

        await TryAsync(async () =>
        {
            var created = await _client.Admin.CreateCategoryAsync(name.Trim()).ConfigureAwait(true);
            await ReloadAsync().ConfigureAwait(true);
            SelectedCategory = Categories.FirstOrDefault(c => c.Id == created.Id);
        }).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task DeleteAsync(CategoryAdminRow? category)
    {
        category ??= SelectedCategory;
        if (category is null)
        {
            return;
        }

        var confirmed = await _ui.Dialogs.ConfirmAsync(
            "Delete category",
            $"Delete the category \"{category.Name}\"? {LibraryViewModel.DeleteCategoryExplanation}",
            "Delete category").ConfigureAwait(true);
        if (!confirmed)
        {
            return;
        }

        await TryAsync(async () =>
        {
            await _client.Admin.DeleteCategoryAsync(category.Id).ConfigureAwait(true);
            await ReloadAsync().ConfigureAwait(true);
        }).ConfigureAwait(true);
    }

    /// <summary>
    /// "Add tracks…": a searchable checklist of the library; saving replaces this category's tracks
    /// (<see cref="IAdminApi.SetCategoryTracksAsync"/>) and keeps each track's other categories.
    /// </summary>
    [RelayCommand]
    private async Task AddTracksAsync(CategoryAdminRow? category)
    {
        category ??= SelectedCategory;
        if (category is null)
        {
            return;
        }

        var sheet = new CategoryTracksSheet(_client, category.Id, category.Name);
        if (!await sheet.LoadAsync().ConfigureAwait(true))
        {
            ErrorMessage = sheet.ErrorMessage;
            return;
        }

        if (await _ui.Dialogs.ShowSheetAsync(sheet).ConfigureAwait(true))
        {
            StatusMessage = sheet.SelectedCount == 1
                ? $"\"{category.Name}\" now has 1 track."
                : $"\"{category.Name}\" now has {sheet.SelectedCount} tracks.";
            await TryAsync(ReloadAsync).ConfigureAwait(true);
        }
    }

    [RelayCommand]
    private Task MoveUpAsync(CategoryAdminRow? category) => MoveAsync(category ?? SelectedCategory, -1);

    [RelayCommand]
    private Task MoveDownAsync(CategoryAdminRow? category) => MoveAsync(category ?? SelectedCategory, +1);

    private Task MoveAsync(CategoryAdminRow? category, int delta)
    {
        if (category is null)
        {
            return Task.CompletedTask;
        }

        var order = Categories.Select(c => c.Id).ToList();
        var from = order.IndexOf(category.Id);
        var to = from + delta;
        if (from < 0 || to < 0 || to >= order.Count)
        {
            return Task.CompletedTask;
        }

        order.RemoveAt(from);
        order.Insert(to, category.Id);
        return TryAsync(async () =>
        {
            await _client.Admin.ReorderCategoriesAsync(order).ConfigureAwait(true);
            await ReloadAsync().ConfigureAwait(true);
            SelectedCategory = Categories.FirstOrDefault(c => c.Id == category.Id);
        });
    }

    private async Task ReloadAsync()
    {
        var selected = SelectedCategory?.Id;
        var list = (await _client.Library.GetCategoriesAsync().ConfigureAwait(true)).OrderBy(c => c.SortOrder).ToArray();

        // Keep the row objects, so a name being typed survives a refresh caused by someone else's change.
        var existing = Categories.ToDictionary(c => c.Id);
        var target = new List<CategoryAdminRow>(list.Length);
        for (var i = 0; i < list.Length; i++)
        {
            var dto = list[i];
            if (existing.TryGetValue(dto.Id, out var row))
            {
                row.Dto = dto;
                row.Color = TagColors.ForPosition(i);
                row.NameField.ApplyServerValue(dto.Name);
            }
            else
            {
                row = CreateRow(dto, TagColors.ForPosition(i));
            }

            target.Add(row);
        }

        CollectionSync.Sync(Categories, target);
        SelectedCategory = Categories.FirstOrDefault(c => c.Id == selected);
        CategoriesLoaded?.Invoke(list);
    }

    private CategoryAdminRow CreateRow(CategoryDto dto, TagColor color)
    {
        CategoryAdminRow? row = null;
        var field = new AutosaveField(_ui.Scheduler, dto.Name, async name =>
        {
            try
            {
                var renamed = await _client.Admin.RenameCategoryAsync(dto.Id, name).ConfigureAwait(true);
                row!.Dto = row.Dto with { Name = renamed.Name };
                CategoriesLoaded?.Invoke(Categories.Select(c => c.Dto).ToArray());
                return SaveOutcome.Success(renamed.Name);
            }
            catch (Exception ex)
            {
                return SaveOutcome.Failure(ErrorMessages.For(ex));
            }
        }, what: "The category name");
        field.SaveFailed += message => ErrorMessage = message;
        row = new CategoryAdminRow(dto, color, field);
        return row;
    }
}
