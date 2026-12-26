using DataPieCore;
using System.Data;
using System.Globalization;

namespace DataPieMaui.Services.Shared;

/// <summary>The unsaved text of one record in the table editor. Without an original row it is a new record.</summary>
public sealed class RecordDraft
{
    private readonly TableEditorSession session;
    private readonly DataRow? original;
    private readonly Dictionary<string, string> values = new();
    private readonly HashSet<string> touched = [];
    // Text that the user set to NULL. An empty text is a value of its own.
    private readonly HashSet<string> nulls = [];

    public RecordDraft(TableEditorSession session, DataRow? original)
    {
        this.session = session;
        this.original = original;
        foreach (DataColumn column in session.Data.Columns)
            if (IsEditable(column.ColumnName)) values[column.ColumnName] = Original(column.ColumnName);
        session.HasDraft = false;
    }

    public bool Adding => original == null;
    public bool Dirty => Adding ? touched.Count > 0 : values.Any(x => x.Value != Original(x.Key) || IsNull(x.Key) != WasNull(x.Key));
    public bool IsEditable(string column) => Adding ? session.IsInsertable(column) : session.IsEditable(column);

    /// <summary>The text of an editable column.</summary>
    public string this[string column]
    {
        get => values[column];
        set
        {
            if (!values.ContainsKey(column)) return;
            values[column] = value;
            nulls.Remove(column);
            touched.Add(column);
            session.HasDraft = Dirty;
        }
    }

    /// <summary>Whether an edited field is saved as NULL: a field that is empty and was NULL, was set to NULL or has no empty value.</summary>
    public bool IsNull(string column) => values.TryGetValue(column, out var value) && value.Length == 0
        && (WasNull(column) || nulls.Contains(column) || session.Data.Columns[column]!.DataType != typeof(string));
    /// <summary>Whether NULL has to be chosen, because clearing the field leaves an empty text.</summary>
    public bool CanSetNull(string column) => !Adding && session.Data.Columns[column] is { AllowDBNull: true } field && field.DataType == typeof(string)
        && IsEditable(column) && !IsNull(column);
    public void SetNull(string column)
    {
        if (!CanSetNull(column)) return;
        this[column] = "";
        nulls.Add(column);
        session.HasDraft = Dirty;
    }

    public bool WasNull(string column) => original != null && original.IsNull(column);
    public string OriginalText(string column) => original == null ? "" : Text(original[column]);
    private string Original(string column) => original == null || original.IsNull(column) ? "" : Text(original[column]);

    public bool IsLongText(DataColumn column)
    {
        if (column.DataType != typeof(string)) return false;
        string value = Original(column.ColumnName);
        return value.Length > 160 || value.Contains('\n') || value.Contains('\r');
    }

    /// <summary>Checks the text and returns the step that writes the record.</summary>
    public Action Prepare()
    {
        if (original is not { } row)
        {
            // An empty field uses the default of the database or NULL.
            if (values.FirstOrDefault(x => x.Value.Length == 0 && session.IsRequiredForInsert(x.Key)).Key is { } required)
                throw new RefusedOperationException($"{required} is required.", $"请填写 {required}。");
            var inserted = values.Where(x => x.Value.Length > 0)
                .ToDictionary(x => x.Key, x => session.Parse(x.Key, x.Value, false, forInsert: true));
            return () => session.Insert(inserted);
        }
        // Fields that were not edited are not checked, so an old invalid value does not keep the others from being saved.
        var changes = values.Where(x => x.Value != Original(x.Key) || IsNull(x.Key) != WasNull(x.Key)).ToDictionary(x => x.Key, x => session.Parse(x.Key, x.Value, IsNull(x.Key)))
            .Where(x => !Equals(x.Value, row[x.Key])).ToDictionary(x => x.Key, x => x.Value);
        return () => session.Save(row, changes);
    }

    public static string Text(object value) => value switch
    {
        DBNull => "NULL", byte[] bytes => Convert.ToHexString(bytes),
        _ => DateDisplay.Format(value) ?? Convert.ToString(value, CultureInfo.InvariantCulture) ?? ""
    };
}
