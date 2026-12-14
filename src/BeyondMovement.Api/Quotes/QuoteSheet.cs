using System.Text.RegularExpressions;
using BeyondMovement.Modules.Athletes.Domain;
using ClosedXML.Excel;

namespace BeyondMovement.Api.Quotes;

/// <summary>
/// Reads the coach's "Beyond Movement today" sheet: an Excel file with one text per row.
/// <para>
/// The layout the coach keeps: a header row, then <b>Content</b> (the text, line breaks and
/// all) and <b>Riddle answer (for you only)</b>. Columns are found by their header, so their
/// order does not matter and other columns are ignored; an <b>Author</b> column is read if
/// there is one. Without a recognisable header the first column is the text and the second
/// the answer, from the first row.
/// </para>
/// </summary>
public static partial class QuoteSheet
{
    public const int MaxRows = 2000;

    public sealed record Row(int Number, string Text, string? Author, string? Answer);

    public sealed record Problem(int Row, string Message);

    public sealed record Result(IReadOnlyList<Row> Rows, IReadOnlyList<Problem> Problems);

    /// <summary>The rows worth adding, and what is wrong with the others. Null if it is not a workbook.</summary>
    public static Result? Read(Stream xlsx)
    {
        XLWorkbook workbook;
        try
        {
            workbook = new XLWorkbook(xlsx);
        }
        catch (Exception)
        {
            return null;
        }

        using (workbook)
        {
            var sheet = workbook.Worksheets.FirstOrDefault();
            var used = sheet?.RangeUsed();
            if (sheet is null || used is null) return new Result([], []);

            var firstRow = used.FirstRow().RowNumber();
            var lastRow = used.LastRow().RowNumber();
            var lastColumn = used.LastColumn().ColumnNumber();

            int? textColumn = null, authorColumn = null, answerColumn = null;
            for (var c = 1; c <= lastColumn; c++)
            {
                var header = Cell(sheet, firstRow, c).ToLowerInvariant();
                if (header.Contains("answer")) answerColumn ??= c;
                else if (header.StartsWith("author")) authorColumn ??= c;
                else if (header.StartsWith("content") || header.StartsWith("text") || header.StartsWith("quote"))
                    textColumn ??= c;
            }

            var start = firstRow + 1;
            if (textColumn is null)
            {
                textColumn = 1;
                answerColumn ??= 2;
                start = firstRow;
            }

            var rows = new List<Row>();
            var problems = new List<Problem>();
            for (var r = start; r <= lastRow; r++)
            {
                var text = Clean(Cell(sheet, r, textColumn.Value));
                var author = authorColumn is { } a ? Clean(Cell(sheet, r, a)) : "";
                var answer = answerColumn is { } b ? Clean(Cell(sheet, r, b)) : "";
                if (text.Length == 0)
                {
                    if (answer.Length > 0 || author.Length > 0)
                        problems.Add(new Problem(r, "Has an answer or author but no text."));
                    continue;
                }

                if (rows.Count == MaxRows)
                {
                    problems.Add(new Problem(r, $"Only the first {MaxRows} rows are read."));
                    break;
                }

                if (text.Length > Quote.MaxTextLength)
                    problems.Add(new Problem(r, $"Longer than {Quote.MaxTextLength} characters."));
                else if (author.Length > Quote.MaxAuthorLength)
                    problems.Add(new Problem(r, $"Author longer than {Quote.MaxAuthorLength} characters."));
                else if (answer.Length > Quote.MaxAnswerLength)
                    problems.Add(new Problem(r, $"Answer longer than {Quote.MaxAnswerLength} characters."));
                else
                    rows.Add(new Row(r, text, author.Length == 0 ? null : author, answer.Length == 0 ? null : answer));
            }

            return new Result(rows, problems);
        }
    }

    /// <summary>Two texts that differ only in spacing or case are the same text.</summary>
    public static string Key(string text) => Spaces().Replace(text, " ").Trim().ToLowerInvariant();

    private static string Cell(IXLWorksheet sheet, int row, int column)
    {
        try
        {
            return sheet.Cell(row, column).GetFormattedString();
        }
        catch (Exception)
        {
            return "";
        }
    }

    /// <summary>Line breaks kept (the sheet uses a blank line before the prompt), spacing tidied.</summary>
    private static string Clean(string value)
    {
        var lines = value.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n').Select(x => x.Trim());
        return BlankLines().Replace(string.Join('\n', lines), "\n\n").Trim();
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    [GeneratedRegex(@"\n{3,}")]
    private static partial Regex BlankLines();
}
