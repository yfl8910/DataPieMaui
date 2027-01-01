using DataPieCore;
using DBUtil;

namespace DataPieMaui.Services.Shared;

/// <summary>A new view or procedure: its name, what follows the name, and the check before it is created. A failure keeps the draft.</summary>
public sealed class NewDefinitionForm(string kind, string databaseType, string database, IReadOnlyList<string> schemas, string schema, string body,
    Func<DefinitionObject, string, Task> create, DefinitionObject? copyOf = null, string name = "", CopiedDefinition? copied = null) : IDialogForm, IDialogTask
{
    private readonly string initial = body, initialName = name;
    public string Title => (Kind == "View", CopyOf != null) switch { (true, false) => "New view", (false, false) => "New stored procedure", (true, true) => "Copy view", _ => "Copy stored procedure" };
    public string ChineseTitle => (Kind == "View", CopyOf != null) switch { (true, false) => "新建视图", (false, false) => "新建存储过程", (true, true) => "复制视图", _ => "复制存储过程" };
    /// <summary>The object that is copied, or null.</summary>
    public DefinitionObject? CopyOf { get; } = copyOf;
    /// <summary>Whether a copied procedure still uses the original, for example because it calls itself.</summary>
    public bool UsesOriginal => Kind == "Procedure" && !IsScript && CopyOf != null && NewDefinition.Mentions(Body, CopyOf.Name);
    public string Kind { get; } = kind;
    /// <summary>Whether this is a SQLite procedure, stored in the database.</summary>
    public bool IsScript => Kind == "Procedure" && databaseType == DatabaseTypes.SQLite;
    public string Database { get; } = database;
    /// <summary>The schemas to choose from. Empty for SQLite.</summary>
    public IReadOnlyList<string> Schemas { get; } = schemas;
    public string Schema { get; set; } = schema;
    public string Name { get; set; } = name;
    public string Body { get; set; } = body;

    private DefinitionObject Target => new(Kind, Schema, Name.Trim());
    /// <summary>The line above the editor, which follows the name.</summary>
    public string Header => NewDefinition.Header(Target with { Name = Target.Name.Length > 0 ? Target.Name : "…" }, databaseType, copied?.Clause ?? "");
    /// <summary>The complete statement while the user checks it.</summary>
    public string? ReviewSql { get; private set; }
    public bool Running { get; private set; }
    private bool Dirty => Created == null && (Name.Trim() != initialName || Body != initial);
    public bool CanClose => !Running && !Dirty;
    /// <summary>Whether the user is asked before the draft is lost.</summary>
    public bool ConfirmDiscard { get; set; }
    public Exception? Error { get; private set; }
    public DefinitionObject? Created { get; private set; }
    public event Action? BecameIdle;

    public bool CanCreate => !Running && !ConfirmDiscard && Created == null &&
        !string.IsNullOrWhiteSpace(Name) && !string.IsNullOrWhiteSpace(Body);

    public void Review()
    {
        if (Running) return;
        Error = null;
        try { ReviewSql = NewDefinition.Prepare(Target, databaseType, Body, copied); }
        catch (Exception ex) { Error = ex; }
    }

    public void Back() { if (!Running) ReviewSql = null; }

    public bool RequestClose()
    {
        if (Running) return false;
        ConfirmDiscard = Dirty;
        return !Dirty;
    }

    public async Task CreateAsync()
    {
        if (!CanCreate) return;
        Running = true; Error = null;
        var target = Target;
        try
        {
            var body = Body;
            NewDefinition.Prepare(target, databaseType, body, copied);
            await create(target, body);
            Created = target;
        }
        catch (Exception ex) { Error = ex; ReviewSql = null; }
        finally { Running = false; BecameIdle?.Invoke(); }
    }
}
