using System.Globalization;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;

namespace Attendance.Web.Services;

/// <summary>
/// Extracts Tamil Nadu holiday entries from an uploaded holiday schedule PDF.
/// Expects a table with a Date column (dd-MM-yyyy), a Holiday name column,
/// and a Tamil Nadu / TamilNadu column whose non-empty cells mark applicability.
/// </summary>
public static class HolidayPdfParser
{
    private static readonly string[] DateFormats =
    [
        "dd-MM-yyyy", "d-M-yyyy", "dd/MM/yyyy", "d/M/yyyy", "yyyy-MM-dd"
    ];

    public sealed record ParsedHoliday(DateOnly Date, string Name);

    public static IReadOnlyList<ParsedHoliday> ParseTamilNaduHolidays(byte[] pdfBytes)
    {
        var results = new Dictionary<DateOnly, string>();

        using var doc = PdfDocument.Open(pdfBytes);
        foreach (var page in doc.GetPages())
        {
            var words = page.GetWords().ToList();
            if (words.Count == 0) continue;

            var rows = GroupIntoRows(words, yTolerance: 5.0);
            if (!TryFindHeaderColumns(rows, out var headerIdx, out var holidayLeft, out var tnLeft, out var tnRight))
                continue;

            for (var r = headerIdx + 1; r < rows.Count; r++)
            {
                var row = rows[r];
                var dateWord = row.FirstOrDefault(w => TryParseDate(w.Text, out _));
                if (dateWord is null || !TryParseDate(dateWord.Text, out var date))
                    continue;

                // A non-empty marker (e.g. 1, 2, 3, Yes, ✓) inside the Tamil Nadu column bounds.
                var hasTnMarker = row.Any(w =>
                {
                    var cx = (w.BoundingBox.Left + w.BoundingBox.Right) / 2.0;
                    return cx >= tnLeft - 4.0 && cx <= tnRight && !string.IsNullOrWhiteSpace(w.Text);
                });

                if (!hasTnMarker)
                    continue;

                var nameWords = row
                    .Where(w => w.BoundingBox.Left >= holidayLeft - 12.0 && w.BoundingBox.Right <= tnLeft - 2.0)
                    .OrderBy(w => w.BoundingBox.Left)
                    .Select(w => w.Text);

                var name = string.Join(" ", nameWords).Trim();
                if (string.IsNullOrWhiteSpace(name))
                    name = "Holiday";

                results[date] = name;
            }
        }

        return results
            .OrderBy(kv => kv.Key)
            .Select(kv => new ParsedHoliday(kv.Key, kv.Value))
            .ToList();
    }

    private static List<List<Word>> GroupIntoRows(List<Word> words, double yTolerance)
    {
        var sorted = words.OrderByDescending(w => w.BoundingBox.Bottom).ToList();
        var rows = new List<List<Word>>();

        foreach (var w in sorted)
        {
            var y = w.BoundingBox.Bottom;
            var target = rows.LastOrDefault(r => Math.Abs(r[0].BoundingBox.Bottom - y) <= yTolerance);
            if (target is null)
            {
                rows.Add([w]);
            }
            else
            {
                target.Add(w);
            }
        }

        foreach (var r in rows)
            r.Sort((a, b) => a.BoundingBox.Left.CompareTo(b.BoundingBox.Left));

        return rows;
    }

    private static bool TryFindHeaderColumns(
        List<List<Word>> rows,
        out int headerIdx,
        out double holidayLeft,
        out double tnLeft,
        out double tnRight)
    {
        headerIdx = -1;
        holidayLeft = 0;
        tnLeft = 0;
        tnRight = 0;

        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            var tnIdx = row.FindIndex(w => w.Text.Contains("Tamil", StringComparison.OrdinalIgnoreCase));
            if (tnIdx < 0) continue;

            var holidayWord = row.FirstOrDefault(w => w.Text.Contains("Holiday", StringComparison.OrdinalIgnoreCase));
            if (holidayWord is null) continue;

            headerIdx = i;
            holidayLeft = holidayWord.BoundingBox.Left;

            var tnStartWord = row[tnIdx];
            var tnEndIdx = tnIdx;
            if (tnIdx + 1 < row.Count && row[tnIdx + 1].Text.StartsWith("Nadu", StringComparison.OrdinalIgnoreCase))
                tnEndIdx = tnIdx + 1;

            tnLeft = tnStartWord.BoundingBox.Left;
            var nextColLeft = tnEndIdx + 1 < row.Count
                ? row[tnEndIdx + 1].BoundingBox.Left
                : row[tnEndIdx].BoundingBox.Right + 40.0;

            // Stop before the next column header so numbers in neighbouring state columns don't bleed in.
            tnRight = Math.Max(row[tnEndIdx].BoundingBox.Right + 6.0, nextColLeft - 4.0);
            return true;
        }

        return false;
    }

    private static bool TryParseDate(string text, out DateOnly date) =>
        DateOnly.TryParseExact(text.Trim(), DateFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out date);
}
