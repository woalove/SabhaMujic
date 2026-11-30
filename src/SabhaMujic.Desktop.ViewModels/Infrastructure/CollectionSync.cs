using System.Collections.ObjectModel;

namespace SabhaMujic.Desktop.ViewModels.Infrastructure;

public static class CollectionSync
{
    /// <summary>
    /// Makes <paramref name="items"/> equal to <paramref name="target"/> (by reference) with the fewest removes, moves and
    /// inserts, so rows that stay keep their containers (focus, a text box being edited, scroll position).
    /// </summary>
    public static void Sync<T>(ObservableCollection<T> items, IReadOnlyList<T> target)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(target);
        var wanted = new HashSet<T>(target, ReferenceEqualityComparer.Instance);
        for (var i = items.Count - 1; i >= 0; i--)
        {
            if (!wanted.Contains(items[i]))
            {
                items.RemoveAt(i);
            }
        }

        for (var i = 0; i < target.Count; i++)
        {
            if (i < items.Count && ReferenceEquals(items[i], target[i]))
            {
                continue;
            }

            var from = -1;
            for (var j = i + 1; j < items.Count; j++)
            {
                if (ReferenceEquals(items[j], target[i]))
                {
                    from = j;
                    break;
                }
            }

            if (from >= 0)
            {
                items.Move(from, i);
            }
            else
            {
                items.Insert(i, target[i]);
            }
        }

        while (items.Count > target.Count)
        {
            items.RemoveAt(items.Count - 1);
        }
    }
}
