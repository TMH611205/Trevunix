using System.Collections.ObjectModel;
using Trevunix.Core.Common;

namespace Trevunix.Core.Tests;

public class ListSyncTests
{
    private sealed class Row(int id)
    {
        public int Id { get; } = id;
        public string Text { get; set; } = "";
    }

    private static void Show(
        ObservableCollection<Row> rows,
        params (int Id, string Text)[] wanted
    ) =>
        ListSync.Update(
            rows,
            wanted,
            (row, item) => row.Id == item.Id,
            item => new Row(item.Id),
            (row, item) => row.Text = item.Text
        );

    [Fact]
    public void Update_NewOrder_KeepsAndUpdatesTheSameRows()
    {
        var rows = new ObservableCollection<Row>();
        Show(rows, (1, "a"), (2, "b"), (3, "c"));
        var first = rows[0];
        var third = rows[2];

        Show(rows, (3, "c2"), (4, "d"), (1, "a2"));

        Assert.Equal([3, 4, 1], rows.Select(r => r.Id));
        Assert.Equal(["c2", "d", "a2"], rows.Select(r => r.Text));
        Assert.Same(third, rows[0]);
        Assert.Same(first, rows[2]);
    }

    [Fact]
    public void Update_OnlyTheTopRowGone_MovesNothing()
    {
        var rows = new ObservableCollection<Row>();
        Show(rows, (1, "a"), (2, "b"), (3, "c"));
        var changes = 0;
        rows.CollectionChanged += (_, _) => changes++;

        Show(rows, (2, "b"), (3, "c"));

        Assert.Equal([2, 3], rows.Select(r => r.Id));
        Assert.Equal(1, changes);
    }
}
