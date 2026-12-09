using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace FishZeta.ViewModels;

/// <summary>
/// ObservableCollection supporting O(N) bulk mutations with a single Reset notification
/// to avoid per-item CollectionChanged storms in WPF CollectionView / ItemContainerGenerator.
/// </summary>
public sealed class BatchObservableCollection<T> : ObservableCollection<T>
{
    public void ReplaceAll(IEnumerable<T> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        var list = items as IReadOnlyList<T> ?? items.ToList();

        if (list.Count == Items.Count)
        {
            var identical = true;
            for (var i = 0; i < list.Count; i++)
            {
                if (!EqualityComparer<T>.Default.Equals(Items[i], list[i]))
                {
                    identical = false;
                    break;
                }
            }

            if (identical)
                return;
        }

        CheckReentrancy();
        Items.Clear();
        foreach (var item in list)
            Items.Add(item);

        RaiseReset();
    }

    public void AddRange(IEnumerable<T> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        var list = items as IReadOnlyList<T> ?? items.ToList();
        if (list.Count == 0)
            return;

        if (list.Count == 1)
        {
            Add(list[0]);
            return;
        }

        CheckReentrancy();
        foreach (var item in list)
            Items.Add(item);

        RaiseReset();
    }

    public void RemoveRange(ISet<T> toRemove)
    {
        ArgumentNullException.ThrowIfNull(toRemove);
        if (toRemove.Count == 0 || Items.Count == 0)
            return;

        if (toRemove.Count == 1)
        {
            for (var i = 0; i < Items.Count; i++)
            {
                if (toRemove.Contains(Items[i]))
                {
                    RemoveAt(i);
                    return;
                }
            }
            return;
        }

        CheckReentrancy();
        var kept = new List<T>(Items.Count);
        foreach (var item in Items)
        {
            if (!toRemove.Contains(item))
                kept.Add(item);
        }

        if (kept.Count == Items.Count)
            return;

        Items.Clear();
        foreach (var item in kept)
            Items.Add(item);

        RaiseReset();
    }

    private void RaiseReset()
    {
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}
