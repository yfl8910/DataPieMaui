using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Globalization;
using System.Linq;

namespace DBUtil;

/// <summary>
/// SQL Server fills char and nchar values with spaces, and a converted database holds them like that. New values need the same form
/// to equal the others, for example in a foreign key. Other SQLite databases do not fill such columns, so converted ones are marked.
/// </summary>
internal static class SQLiteCharColumns
{
    // "DPie" in the application id of the file, which copies and backups keep.
    private const int ConvertedFromSqlServer = 0x44506965;

    internal static void MarkConverted(DbConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA application_id=" + ConvertedFromSqlServer.ToString(CultureInfo.InvariantCulture);
        command.ExecuteNonQuery();
    }

    /// <summary>The columns of the table to fill, and their declared types. Empty if the database was not converted.</summary>
    /// <param name="table">The quoted name of the table.</param>
    internal static Dictionary<string, string> Read(DbConnection connection, DbTransaction transaction, string table)
    {
        var columns = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "PRAGMA application_id";
        if (Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture) != ConvertedFromSqlServer) return columns;
        command.CommandText = "PRAGMA table_info(" + table + ")";
        using var reader = command.ExecuteReader();
        while (reader.Read())
            if (Convert.ToString(reader[2]) is { } type && Length(type) > 0) columns.Add(Convert.ToString(reader[1]), type);
        return columns;
    }

    /// <summary>Fills a value with spaces up to the length of its column. Longer values stay as they are.</summary>
    internal static object Fill(object value, string declaredType)
    {
        string text = value switch
        {
            string given => given,
            sbyte or byte or short or ushort or int or uint or long or ulong or decimal => Convert.ToString(value, CultureInfo.InvariantCulture),
            _ => null
        };
        return text == null ? value : Fill(text, Length(declaredType), InBytes(declaredType));
    }

    /// <summary>Fills a text with spaces. Chinese characters take two bytes in char, but not in nchar.</summary>
    internal static string Fill(string text, int length, bool inBytes)
        => text + new string(' ', Math.Max(0, length - (inBytes ? text.Sum(letter => char.IsAscii(letter) ? 1 : 2) : text.Length)));

    private static bool InBytes(string type) => type.StartsWith("char", StringComparison.OrdinalIgnoreCase);

    // The conversion declares nchar with its size in bytes, which is twice the number of characters.
    private static int Length(string type)
    {
        int open = type.IndexOf('(');
        if (open < 0 || !type.EndsWith(')') || !int.TryParse(type[(open + 1)..^1], NumberStyles.None, CultureInfo.InvariantCulture, out int length)) return 0;
        return type[..open].Trim().ToLowerInvariant() switch { "char" => length, "nchar" => length / 2, _ => 0 };
    }
}
