using System.Collections.Generic;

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
