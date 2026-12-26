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

    public RecordDraft(TableEditorSession session, DataRow? original)
    {
        this.session = session;
        this.original = original;
        foreach (DataColumn column in session.Data.Columns)
            if (IsEditable(column.ColumnName)) values[column.ColumnName] = Original(column.ColumnName);
        session.HasDraft = false;
    }

    public bool Adding => original == null;
    public bool Dirty => Adding ? touched.Count > 0 : values.Any(x => x.Value != Original(x.Key));
    public bool IsEditable(string column) => Adding ? session.IsInsertable(column) : session.IsEditable(column);

    /// <summary>The text of an editable column.</summary>
    public string this[string column]
    {
        get => values[column];
        set
        {
            if (!values.ContainsKey(column)) return;
            values[column] = value;
            touched.Add(column);
            session.HasDraft = Dirty;
        }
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
            var inserted = values.Where(x => touched.Contains(x.Key) || session.IsRequiredForInsert(x.Key))
                .ToDictionary(x => x.Key, x => session.Parse(x.Key, x.Value, false, forInsert: true));
            return () => session.Insert(inserted);
        }
        // An untouched NULL stays NULL.
        var changes = values.ToDictionary(x => x.Key, x => session.Parse(x.Key, x.Value, row.IsNull(x.Key) && x.Value.Length == 0))
            .Where(x => !Equals(x.Value, row[x.Key])).ToDictionary(x => x.Key, x => x.Value);
        return () => session.Save(row, changes);
    }

    public static string Text(object value) => value switch
    {
        DBNull => "NULL", byte[] bytes => Convert.ToHexString(bytes),
        _ => DateDisplay.Format(value) ?? Convert.ToString(value, CultureInfo.InvariantCulture) ?? ""
    };
}
