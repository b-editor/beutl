using System.Collections.ObjectModel;

namespace Beutl.ViewModels.SettingsPages;

internal static class SettingsRows
{
    // Makes target show rows, and keeps the instances that isSame(row, shown) finds: they are moved and updated in place.
    public static void Sync<T>(
        ObservableCollection<T> target, IReadOnlyList<T> rows, Func<T, T, bool> isSame, Action<T, T> update)
    {
        for (int i = target.Count - 1; i >= 0; i--)
        {
            if (!rows.Any(row => isSame(row, target[i])))
                target.RemoveAt(i);
        }

        for (int i = 0; i < rows.Count; i++)
        {
            T row = rows[i];
            int existing = -1;
            for (int j = i; j < target.Count && existing < 0; j++)
            {
                if (isSame(row, target[j]))
                    existing = j;
            }

            if (existing < 0)
            {
                target.Insert(i, row);
                continue;
            }

            if (existing != i)
                target.Move(existing, i);
            update(target[i], row);
        }
    }
}
