using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace DBUtil;

public sealed record DefinitionObject(string Kind, string Schema, string Name, int Id = 0)
{
    public bool HasParameters { get; init; }
    public string DisplayName => string.IsNullOrEmpty(Schema) ? Name : Schema + "." + Name;
}

/// <summary>What is affected when a view or procedure is deleted.</summary>
/// <param name="Users">Objects whose text uses it. They stay, but may stop working.</param>
/// <param name="Triggers">Its own triggers, which are deleted with it.</param>
public sealed record DefinitionUses(IReadOnlyList<string> Users, IReadOnlyList<string> Triggers);

/// <summary>A change of one column, to find what may need updating.</summary>
/// <param name="RenameOnly">Whether it only gets another name. SQLite then corrects views and triggers itself.</param>
public sealed record ColumnChange(string Name, bool Dropped = false, bool RenameOnly = false)
{
    // SELECT * and INSERT without column names depend on the number of columns.
    private static readonly Regex AllColumns = new(@"\b(SELECT|DISTINCT|ALL|TOP\s*\(?\s*\w+\s*\)?)\s*\*|[.,]\s*\*|\bINTO\s+[^\s(]+(\s*\.\s*[^\s(]+)?\s+(VALUES|SELECT|EXEC)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>Whether a definition that uses the table seems to use the column too. It is compared as text, so it may find too much.</summary>
    internal bool MayAffect(string? sql)
    {
        // The text of an encrypted object is not known.
        if (string.IsNullOrEmpty(sql) || Dropped && AllColumns.IsMatch(sql)) return true;
        return new[] { Name, Name.Replace("]", "]]"), Name.Replace("\"", "\"\"") }.Distinct()
            .Any(name => Regex.IsMatch(sql, @"(?<![\w@#$])" + Regex.Escape(name) + @"(?![\w@#$])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant));
    }
}

public sealed record ObjectDefinition(string Sql, string Notice = "")
{
    public bool CanEdit { get; init; }
    public string EditRestriction { get; init; } = "Editing is not available for this object.";
    public string ChineseEditRestriction { get; init; } = "此对象不能编辑。";
    /// <summary>The notice repeats the restriction when there is no definition to show.</summary>
    public string ChineseNotice { get => chineseNotice ?? (Notice.Length > 0 && Notice == EditRestriction ? ChineseEditRestriction : Notice); init => chineseNotice = value; }
    private readonly string? chineseNotice;
    public bool QuotedIdentifier { get; init; } = true;
    public bool AnsiNulls { get; init; } = true;
    public string Version { get; init; } = "";
    /// <summary>For a SQLite procedure, its earlier definitions, the latest first.</summary>
    public IReadOnlyList<DataPie.SQLite.Procedures.SQLiteProcedureVersion> Earlier { get; init; } = [];
}
