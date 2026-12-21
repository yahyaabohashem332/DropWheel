namespace Petal.Engines.Documents.Model;

/// <summary>
/// A cell placed on the table grid. Continuations stand in for the slots covered by a row span from above: one in each
/// row, at the cell's first column and as wide as the cell.
/// </summary>
internal readonly record struct GridCell(TableCell Cell, int Column, int ColSpan, bool IsContinuation);

/// <summary>Places cells on a rectangular grid, resolving row and column spans, so writers can emit regular rows.</summary>
internal static class TableLayout
{
    /// <summary>The widest a cell may claim to be, as in browsers.</summary>
    private const int MostColumns = 1000;

    /// <summary>
    /// The grid's rows and its number of columns. The cells' own spans are put right on the way: none goes past the
    /// table's end or over another cell, and a column where no cell starts (colspan="100" said of a table of three
    /// columns) is gone.
    /// </summary>
    public static (List<List<GridCell>> Rows, int Columns) Layout(Table table)
    {
        var placed = new List<List<GridCell>>();
        var starts = new SortedSet<int>();
        // For each column, the cell that reaches down into the rows after it, and the row where it ends.
        var above = new List<(TableCell? Cell, int Column, int ColSpan, int End)>();

        for (var r = 0; r < table.Rows.Count; r++)
        {
            bool Taken(int c) => c < above.Count && above[c].End > r;

            var row = new List<GridCell>();
            for (var c = 0; c < above.Count; c++)
                if (Taken(c) && above[c].Column == c)
                    row.Add(new GridCell(above[c].Cell!, c, above[c].ColSpan, true));

            var col = 0;
            foreach (var cell in table.Rows[r].Cells)
            {
                while (Taken(col))
                    col++;
                var most = Math.Max(1, Math.Min(cell.ColSpan, MostColumns - col));
                var span = 1;
                while (span < most && !Taken(col + span))
                    span++;
                cell.RowSpan = Math.Clamp(cell.RowSpan, 1, table.Rows.Count - r);
                row.Add(new GridCell(cell, col, span, false));
                starts.Add(col);
                if (cell.RowSpan > 1)
                {
                    while (above.Count < col + span)
                        above.Add(default);
                    for (var c = col; c < col + span; c++)
                        above[c] = (cell, col, span, r + cell.RowSpan);
                }
                col += span;
            }
            row.Sort((a, b) => a.Column.CompareTo(b.Column));
            placed.Add(row);
        }

        var kept = starts.ToList();
        int Before(int column) => kept.BinarySearch(column) is var i && i >= 0 ? i : ~i;
        foreach (var row in placed)
        {
            for (var i = 0; i < row.Count; i++)
            {
                var slot = row[i];
                var column = Before(slot.Column);
                row[i] = slot with { Column = column, ColSpan = Before(slot.Column + slot.ColSpan) - column };
                slot.Cell.ColSpan = row[i].ColSpan;
            }
        }
        return (placed, kept.Count);
    }

    /// <summary>The rows with a place for every column: null where a merged cell reaches, or where a row ends early.</summary>
    public static List<TableCell?[]> Filled(Table table)
    {
        var (rows, columns) = Layout(table);
        return rows.Select(row =>
        {
            var cells = new TableCell?[columns];
            foreach (var slot in row.Where(s => !s.IsContinuation))
                cells[slot.Column] = slot.Cell;
            return cells;
        }).ToList();
    }
}
