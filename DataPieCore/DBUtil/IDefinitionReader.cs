namespace DBUtil;

public sealed record DefinitionObject(string Kind, string Schema, string Name, int Id = 0)
{
    public bool HasParameters { get; init; }
    public string DisplayName => string.IsNullOrEmpty(Schema) ? Name : Schema + "." + Name;
}
public sealed record ObjectDefinition(string Sql, string Notice = "")
{
    public bool CanEdit { get; init; }
    public string EditRestriction { get; init; } = "Editing is not available for this object.";
    public bool QuotedIdentifier { get; init; } = true;
    public bool AnsiNulls { get; init; } = true;
    public string Version { get; init; } = "";
}

// Definitions are read only on request.
public interface IDefinitionReader
{
    ObjectDefinition ReadDefinition(DefinitionObject item);
}
