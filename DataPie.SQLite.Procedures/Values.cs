using System.Data;
using System.Data.Common;
using System.Globalization;

namespace DataPie.SQLite.Procedures;

/// <summary>Makes values independent of the SQLite provider: arguments get their declared type, and results are read as SQLite stores them.</summary>
internal static partial class ProcedureRuntime
{
    private static readonly string[] DateFormats =
        ["yyyy-MM-dd", "yyyy-MM-dd HH:mm", "yyyy-MM-dd HH:mm:ss.FFFFFFF", "yyyy-MM-ddTHH:mm", "yyyy-MM-ddTHH:mm:ss.FFFFFFF"];

    /// <summary>The value in the declared type. SQLite compares a text such as '5' as greater than every number, without an error.</summary>
    internal static object ToDeclared(object? value, Parameter parameter)
    {
        if (value is null or DBNull) return DBNull.Value;
        try { if (Converted(value, parameter.Type) is { } converted) return converted; }
        catch (Exception ex) when (ex is FormatException or OverflowException or InvalidCastException) { throw Refused(ex); }
        throw Refused(null);

        InvalidInputException Refused(Exception? cause)
        {
            var (english, chinese) = Expected(parameter.Type);
            return new($"Parameter {parameter.Name} must be {english}. The {value.GetType().Name} value cannot be converted.", $"参数 {parameter.Name} 应为{chinese}，传入的 {value.GetType().Name} 值无法转换。", cause) { Code = cause is OverflowException && parameter.Type == DbType.Decimal ? "DP2003" : "DP2002" };
        }
    }

    private static (string English, string Chinese) Expected(DbType type) => type switch
    {
        DbType.Int64 => ("a whole number", "整数"),
        DbType.Decimal or DbType.Double => ("a number", "数字"),
        DbType.Boolean => ("true, false, 1 or 0", "true、false、1 或 0"),
        DbType.DateTime => ("a date such as 2026-01-31 or 2026-01-31 08:30:00", "日期，例如 2026-01-31 或 2026-01-31 08:30:00"),
        DbType.Guid => ("a GUID", "GUID"),
        DbType.Binary => ("a byte array", "字节数组"),
        _ => ("text", "文本")
    };

    /// <summary>The value that SET stores in a variable, in the declared type. As in SQL Server, a whole number loses its decimals.</summary>
    private static object ToVariable(object value, Parameter variable)
    {
        if (value is DBNull) return value;
        Exception? cause = null;
        try
        {
            object? converted = (variable.Type, value) switch
            {
                (DbType.Int64, double number) => checked((long)number),
                // A whole number of more than 15 digits would lose some of them.
                (DbType.Decimal or DbType.Double, long number) => Math.Abs((decimal)number) > 1L << 53 ? value : (double)number,
                (DbType.Decimal, double) => value,
                (DbType.Boolean, _) => Converted(value, variable.Type) is bool flag ? flag ? 1L : 0L : null,
                // Times are kept as they are written, so that they equal the column they were read from.
                (DbType.DateTime, string text) => text.Length >= 10 && DateTime.TryParseExact(text[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _) ? text : null,
                _ => Converted(value, variable.Type)
            };
            if (converted != null) return converted;
        }
        catch (Exception ex) when (ex is FormatException or OverflowException or InvalidCastException) { cause = ex; }
        var (english, chinese) = Expected(variable.Type);
        string shown = value is byte[] ? "BLOB" : Convert.ToString(value, CultureInfo.InvariantCulture)!;
        if (shown.Length > 40) shown = shown[..40] + "…";
        throw new InvalidInputException($"Variable {variable.Name} must be {english}. This value cannot be converted: {shown}", $"变量 {variable.Name} 应为{chinese}，这个值无法转换：{shown}", cause) { Code = "DP2002" };
    }

    private static bool IsDay(Parameter variable) => "date".Equals(variable.SqlType, StringComparison.OrdinalIgnoreCase);

    /// <summary>A day in the form of the DATE columns, because SQLite compares dates as texts.</summary>
    private static object Day(object value, bool withTime)
    {
        string? day = value switch { DateTime date => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), string text => text[..10], _ => null };
        return day == null ? value : withTime ? day + " 00:00:00" : day;
    }

    /// <summary>Whether DATE columns end with 00:00:00. DataPie writes them so when it converts a SQL Server database, and marks the file with "DPi2", earlier "DPie".</summary>
    private static bool DaysHaveTime(DbConnection connection, DbTransaction? transaction)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA application_id";
        command.Transaction = transaction;
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture) is 0x44506932 or 0x44506965;
    }

    private static object? Converted(object value, DbType type)
    {
        var culture = CultureInfo.InvariantCulture;
        bool number = value is byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal or bool or Enum;
        switch (type)
        {
            case DbType.Int64:
                if (value is string whole) return long.Parse(whole, NumberStyles.Integer, culture);
                if (!number) return null;
                if (value is float or double && Convert.ToDouble(value, culture) is var real && real != Math.Truncate(real)) return null;
                if (value is decimal exact && exact != decimal.Truncate(exact)) return null;
                return Convert.ToInt64(value, culture);
            case DbType.Decimal:
                return value switch
                {
                    string text => decimal.Parse(text, NumberStyles.Float, culture),
                    double large => double.IsFinite(large) ? ToDecimal(large) : null,
                    _ => number ? Convert.ToDecimal(value, culture) : null
                };
            case DbType.Double:
                double floating = value is string digits ? double.Parse(digits, NumberStyles.Float, culture)
                    : number ? Convert.ToDouble(value, culture) : double.NaN;
                return double.IsFinite(floating) ? floating : null;
            case DbType.Boolean: return value is string flag ? flag.Trim() switch { "1" => true, "0" => false, var word => bool.Parse(word) } : number ? Convert.ToBoolean(value, culture) : null;
            case DbType.DateTime:
                DateTime? date = value switch
                {
                    DateTime time => time,
                    DateOnly day => day.ToDateTime(TimeOnly.MinValue),
                    DateTimeOffset time => time.DateTime,
                    string text => DateTime.ParseExact(text.Trim(), DateFormats, culture, DateTimeStyles.None),
                    _ => null
                };
                // One provider would add a Z to a time in UTC, the other would not.
                return date is { } known ? DateTime.SpecifyKind(known, DateTimeKind.Unspecified) : null;
            case DbType.Guid: return value switch { Guid id => id, string text => Guid.Parse(text), byte[] { Length: 16 } bytes => new Guid(bytes), _ => null };
            case DbType.Binary: return value as byte[];
            default: return value switch { string text => text, char letter => letter.ToString(), Guid id => id.ToString(), _ => number && value is not Enum ? Convert.ToString(value, culture) : null };
        }
    }

    /// <summary>Writes a GUID as 16 bytes, like databases converted by DataPie. Otherwise one provider would write bytes and the other text.</summary>
    internal static void StoreGuidAsBytes(IDbDataParameter parameter)
    {
        if (parameter.Value is not Guid id) return;
        parameter.DbType = DbType.Binary;
        parameter.Value = id.ToByteArray();
    }

    /// <summary>The value as SQLite stores it. System.Data.SQLite converts it to the type of the column, for example the text of a date to a date.
    /// Its typed methods refuse a value that is stored in another form, so they are tried in turn.</summary>
    internal static object StoredValue(DbDataReader reader, int column)
    {
        if (reader.IsDBNull(column)) return DBNull.Value;
        var type = reader.GetFieldType(column);
        if (type == typeof(long) || type == typeof(double) || type == typeof(string) || type == typeof(byte[]) || type == typeof(object)) return reader.GetValue(column);
        Func<object> text = () => reader.GetString(column), whole = () => reader.GetInt64(column), real = () => reader.GetDouble(column);
        Func<object>[] forms = type == typeof(Guid) ? [() => Bytes(reader, column), text]
            : type == typeof(DateTime) ? [text, whole, real]
            : type == typeof(decimal) || type == typeof(float) ? [() => reader.GetDouble(column) is var number && number == Math.Truncate(number) ? WholeOr(number) : number, text]
            : [whole, real, text];
        foreach (var form in forms)
            try { return form(); }
            catch (InvalidCastException) { }
        return reader.GetValue(column);

        // 10 and 10.0 are stored differently and divide differently.
        object WholeOr(double number) { try { return reader.GetInt64(column); } catch (InvalidCastException) { return number; } }
    }

    private static byte[] Bytes(DbDataReader reader, int column)
    {
        var bytes = new byte[reader.GetBytes(column, 0, null, 0, 0)];
        reader.GetBytes(column, 0, bytes, 0, bytes.Length);
        return bytes;
    }
}
