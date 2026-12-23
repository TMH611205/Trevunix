using System.Collections.ObjectModel;

namespace Trevunix.Core.Common;

public static class ListSync
{
    /// <summary>
    ///     Makes <paramref name="rows" /> show <paramref name="wanted" />, in that order, by moving
    ///     and updating the rows it already has instead of rebuilding them. A list that refreshes
    ///     every few seconds keeps its scroll position and selection, and costs far less to draw.
    /// </summary>
    public static void Update<TRow, T>(
        ObservableCollection<TRow> rows,
        IReadOnlyList<T> wanted,
        Func<TRow, T, bool> isSame,
        Func<T, TRow> create,
        Action<TRow, T> update
    )
    {
        // Drop what is gone first; otherwise every row below it would count as moved.
        for (var i = rows.Count - 1; i >= 0; i--)
            if (!wanted.Any(item => isSame(rows[i], item)))
                rows.RemoveAt(i);

        for (var i = 0; i < wanted.Count; i++)
        {
            var item = wanted[i];
            var at = i;
            while (at < rows.Count && !isSame(rows[at], item))
                at++;

            if (at == rows.Count)
            {
                var row = create(item);
                update(row, item);
                rows.Insert(i, row);
                continue;
            }
            if (at != i)
                rows.Move(at, i);
            update(rows[i], item);
        }
    }
}
