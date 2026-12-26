using System;
using System.Data;
using System.Data.SQLite;
using System.Globalization;

namespace DBUtil;

/// <summary>
/// Reads values as the table shows them: the number 19.99 as the decimal 19.99, although the nearest floating-point number is slightly
/// smaller, and the time 08:30:00 as its text, to which the provider would add the date of today.
/// </summary>
internal sealed class SQLiteValueReader(SQLiteDataReader reader) : ForwardingDataReader
{
    private enum Form : byte { Unknown, Other, Number, Time }
    private Form[] forms = new Form[reader.FieldCount];
    protected override IDataReader Reader => reader;

    /// <summary>The shortest decimal that is stored as this floating-point number.</summary>
    internal static decimal ToDecimal(double number)
        => decimal.TryParse(number.ToString("R", CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture, out decimal exact) ? exact : (decimal)number;

    // Declared types stay the same for all rows of a result. Without one, the provider goes by the value.
    private Form FormOf(int i)
    {
        if (forms[i] != Form.Unknown) return forms[i];
        var type = reader.GetFieldType(i);
        return forms[i] = type == typeof(decimal) ? Form.Number
            : type == typeof(DateTime) && SQLiteDbAccess.DateColumn(reader.GetDataTypeName(i)) == true ? Form.Time : Form.Other;
    }

    public override Type GetFieldType(int i) => FormOf(i) == Form.Time ? typeof(string) : reader.GetFieldType(i);
    public override object this[int i] => GetValue(i);
    public override object this[string name] => GetValue(GetOrdinal(name));

    public override object GetValue(int i) => FormOf(i) switch
    {
        Form.Number => reader.GetFieldAffinity(i) switch
        {
            TypeAffinity.Double => ToDecimal(reader.GetDouble(i)),
            TypeAffinity.Int64 => (decimal)reader.GetInt64(i),
            _ => reader.GetValue(i)
        },
        Form.Time => reader.GetFieldAffinity(i) switch
        {
            TypeAffinity.Null => DBNull.Value,
            TypeAffinity.Text => reader.GetString(i),
            TypeAffinity.Int64 => reader.GetInt64(i).ToString(CultureInfo.InvariantCulture),
            TypeAffinity.Double => reader.GetDouble(i).ToString(CultureInfo.InvariantCulture),
            _ => reader.GetValue(i)
        },
        _ => reader.GetValue(i)
    };

    public override int GetValues(object[] values)
    {
        int count = Math.Min(values.Length, FieldCount);
        for (int i = 0; i < count; i++) values[i] = GetValue(i);
        return count;
    }

    public override bool NextResult()
    {
        bool found = reader.NextResult();
        forms = new Form[reader.FieldCount];
        return found;
    }

    public override DataTable GetSchemaTable()
    {
        var schema = reader.GetSchemaTable();
        if (schema == null) return null;
        schema.Columns["DataType"].ReadOnly = false;
        for (int i = 0; i < FieldCount; i++) if (FormOf(i) == Form.Time) schema.Rows[i]["DataType"] = typeof(string);
        return schema;
    }

    public override void Dispose() => reader.Dispose();
}
