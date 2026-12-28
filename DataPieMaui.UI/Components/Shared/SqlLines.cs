using Microsoft.AspNetCore.Components;

namespace DataPieMaui.Components.Shared;

/// <summary>The coloured lines shown in the SQL editor. Lines before and after a change keep their number, so that only the others are drawn again.</summary>
internal sealed class SqlLines
{
    private string? sql;
    private int last;
    private (int Number, MarkupString Html)[] lines = [];

    public (int Number, MarkupString Html)[] Update(string text)
    {
        if (sql == text) return lines;
        sql = text;
        var html = SqlHighlighter.Lines(text).ToArray();
        int shorter = Math.Min(lines.Length, html.Length), before = 0, after = 0;
        while (before < shorter && lines[before].Html.Value == html[before].Value) before++;
        while (after < shorter - before && lines[^(after + 1)].Html.Value == html[^(after + 1)].Value) after++;
        return lines = [.. lines[..before], .. html[before..^after].Select(line => (++last, line)), .. lines[^after..]];
    }
}
