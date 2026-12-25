#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace DataPieCore;

/// <summary>A piece of filled SQL. Parameter is the name of the parameter that it comes from, or null.</summary>
public sealed record SqlTemplatePart(string Text, string? Parameter, bool Missing = false);

/// <summary>SQL with parameters written as {{name}}.</summary>
public static partial class SqlTemplate
{
    [GeneratedRegex(@"\{\{[ \t]*([^{}\r\n]{1,60}?)[ \t]*\}\}")]
    private static partial Regex Pattern { get; }

    /// <summary>The parameter names in the order they appear, each once.</summary>
    public static string[] Parameters(string sql) => Pattern.Matches(sql).Select(match => match.Groups[1].Value).Where(name => name.Trim().Length > 0).Distinct().ToArray();

    /// <summary>
    /// Puts in the values. Inside quotes the closing quote is doubled, so a value cannot end the text it stands in.
    /// Outside quotes a value is used as it is, for numbers, lists and names.
    /// </summary>
    public static IReadOnlyList<SqlTemplatePart> Fill(string sql, IReadOnlyDictionary<string, string> values)
    {
        var parts = new List<SqlTemplatePart>();
        int position = 0;
        // The character that ends the current text or name; '\n' and '*' stand for comments and '\0' for plain SQL.
        char end = '\0';
        foreach (Match match in Pattern.Matches(sql))
        {
            string name = match.Groups[1].Value;
            if (name.Trim().Length == 0) continue;
            if (match.Index > position) parts.Add(new(sql[position..match.Index], null));
            end = Scan(sql, position, match.Index, end);
            position = match.Index + match.Length;
            if (!values.TryGetValue(name, out var value) || string.IsNullOrWhiteSpace(value)) parts.Add(new(match.Value, name, true));
            else parts.Add(new(end is '\'' or '"' or '`' or ']' ? value.Replace(end.ToString(), new string(end, 2)) : value, name));
        }
        if (position < sql.Length) parts.Add(new(sql[position..], null));
        return parts;
    }

    public static string Text(IEnumerable<SqlTemplatePart> parts) => string.Concat(parts.Select(part => part.Text));

    // A doubled quote closes and opens the text again, which leaves the state right.
    private static char Scan(string sql, int from, int to, char end)
    {
        for (int i = from; i < to; i++)
        {
            char c = sql[i], next = i + 1 < to ? sql[i + 1] : '\0';
            if (end == '\0')
            {
                if (c is '\'' or '"' or '`') end = c;
                else if (c == '[') end = ']';
                else if (c == '-' && next == '-') { end = '\n'; i++; }
                else if (c == '/' && next == '*') { end = '*'; i++; }
            }
            else if (end == '*') { if (c == '*' && next == '/') { end = '\0'; i++; } }
            else if (c == end) end = '\0';
        }
        return end;
    }
}
