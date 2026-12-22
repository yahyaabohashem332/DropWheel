using System.Globalization;
using ClosedXML.Excel;
using ExcelDataReader;

namespace Petal.Engines.Documents.Sheets;

/// <summary>XLSX through ClosedXML (read and write) and legacy XLS through ExcelDataReader (read only).</summary>
internal static class ExcelSheets
{
    private const int MaxCellText = 32767;

    /// <summary>Cells a sheet may come to once the gaps in its rows are filled: a stray value at XFD1048576 would make billions.</summary>
    private const long MostCells = 20_000_000;

    /// <param name="ct">Looked at every few thousand cells: Cancel stops a big sheet while it is read.</param>
    public static WorkbookModel ReadXlsx(string path, CancellationToken ct = default)
    {
        using var wb = new XLWorkbook(path);
        var model = new WorkbookModel { Title = NullIfBlank(wb.Properties.Title) };
        foreach (var ws in wb.Worksheets)
        {
            var sheet = new SheetModel(ws.Name) { RightToLeft = ws.RightToLeft };
            // Only the cells that hold something, each row as far as its own last one.
            var rows = new SortedDictionary<int, SortedDictionary<int, SheetCell>>();
            var seen = 0;
            foreach (var cell in ws.CellsUsed(XLCellsUsedOptions.Contents))
            {
                if (++seen % 4096 == 0)
                    ct.ThrowIfCancellationRequested();
                var at = cell.Address;
                if (!rows.TryGetValue(at.RowNumber, out var row))
                    rows[at.RowNumber] = row = [];
                row[at.ColumnNumber] = Read(cell);
            }
            if (rows.Values.Sum(r => (long)r.Keys.Max()) + rows.Keys.LastOrDefault() > MostCells)
                throw new InvalidDataException("This sheet is too large to convert.");
            var lastCol = 0;
            ct.ThrowIfCancellationRequested();
            foreach (var (number, cells) in rows)
            {
                if (sheet.Rows.Count % 1024 == 0)
                    ct.ThrowIfCancellationRequested();
                while (sheet.Rows.Count < number - 1)
                    sheet.Rows.Add([]);
                var row = new List<SheetCell>(cells.Keys.Max());
                foreach (var (c, value) in cells)
                {
                    while (row.Count < c - 1)
                        row.Add(default);
                    row.Add(value);
                }
                sheet.Rows.Add(row);
                lastCol = Math.Max(lastCol, row.Count);
            }
            for (var c = 1; c <= lastCol; c++)
                sheet.ColumnWidths[c - 1] = ws.Column(c).Width;
            sheet.Trim();
            model.Sheets.Add(sheet);
        }
        return model;
    }

    private static SheetCell Read(IXLCell cell)
    {
        var value = cell.Value;
        object? raw = value.Type switch
        {
            XLDataType.Blank => null,
            XLDataType.Boolean => value.GetBoolean(),
            XLDataType.Number => value.GetNumber(),
            XLDataType.Text => value.GetText(),
            XLDataType.DateTime => Timed(value.GetDateTime(), value.GetUnifiedNumber(), cell.Style.NumberFormat.Format, cell.Style.NumberFormat.NumberFormatId),
            XLDataType.TimeSpan => value.GetTimeSpan(),
            XLDataType.Error => "#" + value.GetError().ToString().ToUpperInvariant(),
            _ => value.ToString(),
        };
        if (raw is null)
            return default;
        string? display = null;
        try
        {
            display = cell.GetFormattedString();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Exotic number formats: fall back to the raw value.
        }
        return new SheetCell(raw, string.IsNullOrEmpty(display) ? null : display);
    }

    /// <summary>
    /// A date that is really a time or a duration: an elapsed format ([h]:mm, a timesheet's 40:00), or a time of day
    /// alone (8:30), which libraries give as a day of 1899 or 1900.
    /// </summary>
    internal static object Timed(DateTime value, double serial, string? format, int formatId)
    {
        var bare = System.Text.RegularExpressions.Regex.Replace(format ?? "", "\"[^\"]*\"|\\\\.", "");
        var elapsed = formatId == 46 || System.Text.RegularExpressions.Regex.IsMatch(bare, @"\[(h+|m+|s+)\]", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        var timeOnly = formatId is >= 18 and <= 21 or 45 or 47
            || bare.Length > 0 && bare.IndexOfAny(['y', 'Y', 'd', 'D']) < 0 && bare.IndexOfAny(['h', 'H', 's', 'S']) >= 0;
        if (elapsed || timeOnly && serial < 1)
            return TimeSpan.FromDays(serial);
        return value;
    }

    /// <returns>How many texts were cut to the 32,767 characters a cell holds.</returns>
    public static int WriteXlsx(WorkbookModel model, string path)
    {
        var cut = 0;
        using var wb = new XLWorkbook();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var sheet in model.Sheets.Count > 0 ? model.Sheets : [new SheetModel("Sheet1")])
        {
            var ws = wb.AddWorksheet(SheetName(sheet.Name, names));
            ws.RightToLeft = sheet.RightToLeft;
            for (var r = 0; r < sheet.Rows.Count; r++)
            {
                var row = sheet.Rows[r];
                for (var c = 0; c < row.Count; c++)
                {
                    var cell = row[c];
                    if (cell.IsEmpty)
                        continue;
                    var target = ws.Cell(r + 1, c + 1);
                    switch (cell.Value)
                    {
                        case double d when double.IsFinite(d):
                            target.Value = d;
                            break;
                        case bool b:
                            target.Value = b;
                            break;
                        case DateTime dt:
                            target.Value = dt;
                            target.Style.DateFormat.Format = dt.TimeOfDay == TimeSpan.Zero ? "yyyy-mm-dd" : "yyyy-mm-dd hh:mm:ss";
                            break;
                        case TimeSpan ts:
                            target.Value = ts;
                            target.Style.NumberFormat.Format = "[h]:mm:ss";
                            break;
                        default:
                            var text = cell.RawText;
                            // A leading apostrophe is Excel's mark for text and would be taken away: the text keeps its own.
                            if (text.StartsWith('\''))
                                text = "'" + text;
                            // Text that looks like a formula stays text: CSV is data, not code.
                            if (text.Length > MaxCellText)
                            {
                                text = text[..MaxCellText];
                                cut++;
                            }
                            target.Value = text;
                            if (text.Contains('\n'))
                                target.Style.Alignment.WrapText = true;
                            break;
                    }
                }
            }
            if (sheet.ColumnWidths.Count > 0)
            {
                foreach (var (c, w) in sheet.ColumnWidths)
                    if (w > 0) ws.Column(c + 1).Width = w;
            }
            else if (sheet.Rows.Count > 0)
            {
                try
                {
                    ws.Columns(1, Math.Max(1, sheet.ColumnCount)).AdjustToContents(1, Math.Min(sheet.Rows.Count, 1000), 4, 60);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    // Column measuring needs fonts; widths are cosmetic.
                }
            }
        }
        if (!string.IsNullOrWhiteSpace(model.Title))
            wb.Properties.Title = model.Title;
        // ClosedXML checks the file extension, and outputs are written under a temporary name.
        using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite))
            wb.SaveAs(stream);
        return cut;
    }

    /// <summary>Excel sheet names: at most 31 characters, none of : \ / ? * [ ], unique.</summary>
    internal static string SheetName(string name, HashSet<string> used)
    {
        var clean = new string((name ?? "").Select(c => ":\\/?*[]".Contains(c) || char.IsControl(c) ? '_' : c).ToArray()).Trim().Trim('\'');
        if (clean.Length == 0 || clean.Equals("History", StringComparison.OrdinalIgnoreCase))
            clean = "Sheet";
        if (clean.Length > 31)
            clean = clean[..31];
        var candidate = clean;
        for (var n = 2; !used.Add(candidate); n++)
        {
            var suffix = $" ({n})";
            candidate = (clean.Length + suffix.Length > 31 ? clean[..(31 - suffix.Length)] : clean) + suffix;
        }
        return candidate;
    }

    public static WorkbookModel ReadXls(string path, CancellationToken ct = default)
    {
        Text.TextFile.EnsureCodePages();
        using var stream = File.OpenRead(path);
        using var reader = ExcelReaderFactory.CreateReader(stream);
        var model = new WorkbookModel();
        do
        {
            var sheet = new SheetModel(reader.Name ?? $"Sheet{model.Sheets.Count + 1}");
            while (reader.Read())
            {
                if (sheet.Rows.Count % 1024 == 0)
                    ct.ThrowIfCancellationRequested();
                var row = new List<SheetCell>(reader.FieldCount);
                for (var i = 0; i < reader.FieldCount; i++)
                {
                    var value = reader.GetValue(i);
                    if (value is null)
                    {
                        row.Add(default);
                        continue;
                    }
                    object normalized = value switch
                    {
                        DateTime dt => Timed(dt, dt.ToOADate(), reader.GetNumberFormatString(i), reader.GetNumberFormatIndex(i)),
                        double or string or bool or TimeSpan => value,
                        int n => (double)n,
                        long l => (double)l,
                        float f => (double)f,
                        decimal m => (double)m,
                        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "",
                    };
                    row.Add(new SheetCell(normalized, Display(normalized, reader.GetNumberFormatString(i))));
                }
                sheet.Rows.Add(row);
            }
            sheet.Trim();
            model.Sheets.Add(sheet);
        }
        while (reader.NextResult());
        return model;
    }

    private static string? Display(object value, string? format)
    {
        if (value is string or bool || string.IsNullOrEmpty(format) || format == "General")
            return null;
        try
        {
            var nf = new ExcelNumberFormat.NumberFormat(format);
            return nf.IsValid ? nf.Format(value, CultureInfo.CurrentCulture) : null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return null;
        }
    }

    private static string? NullIfBlank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;
}
