using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Globalization;
using System.Linq;
using DataPieCore;

namespace DBUtil;

/// <summary>
/// Keeps new texts in a database that was converted from SQL Server in the form of the converted ones: they are not longer than declared,
/// and char and nchar values are filled with spaces, so that they equal the others, for example in a foreign key.
/// Other SQLite databases do not follow the declared length, so converted ones are marked.
/// </summary>
internal static class SQLiteTextColumns
{
    // "DPi2" in the application id of the file, which copies and backups keep. Files with "DPie" declare nchar and nvarchar in bytes.
    private const int ConvertedFromSqlServer = 0x44506932;

    internal static void MarkConverted(DbConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA application_id=" + ConvertedFromSqlServer.ToString(CultureInfo.InvariantCulture);
        command.ExecuteNonQuery();
    }

    internal static bool IsConverted(DbConnection connection, DbTransaction transaction = null)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "PRAGMA application_id";
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture) == ConvertedFromSqlServer;
    }

    /// <summary>The text columns of the table that have a length, and their declared types. Empty if the database was not converted.</summary>
    /// <param name="table">The quoted name of the table.</param>
    internal static Dictionary<string, string> Read(DbConnection connection, DbTransaction transaction, string table)
    {
        var columns = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!IsConverted(connection, transaction)) return columns;
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "PRAGMA table_info(" + table + ")";
        using var reader = command.ExecuteReader();
        while (reader.Read())
            if (Convert.ToString(reader[2]) is { } type && Declared(type).Length > 0) columns.Add(Convert.ToString(reader[1]), type);
        return columns;
    }

    /// <summary>The value to store in a column of this type. As in SQL Server, a text that is too long is refused unless only spaces are cut off.</summary>
    internal static object Fit(object value, string declaredType)
    {
        string text = value switch
        {
            string given => given,
            sbyte or byte or short or ushort or int or uint or long or ulong or decimal => Convert.ToString(value, CultureInfo.InvariantCulture),
            _ => null
        };
        if (text == null) return value;
        var (type, most) = Declared(declaredType);
        bool inBytes = type[0] != 'n';
        while (Size(text, inBytes) > most && text.EndsWith(' ')) text = text[..^1];
        int length = Size(text, inBytes);
        if (length > most)
            throw new RefusedOperationException($"The text is too long: length {length} exceeds the limit of {most}." + (inBytes && length != text.Length ? " Chinese characters count as two." : ""),
                $"文本太长：长度为 {length}，超过上限 {most}。" + (inBytes && length != text.Length ? "一个汉字算 2。" : ""));
        return type is "char" or "nchar" ? Fill(text, most, inBytes) : text;
    }

    /// <summary>Fills a text with spaces. Chinese characters take two bytes in char, but not in nchar.</summary>
    internal static string Fill(string text, int length, bool inBytes)
        => text + new string(' ', Math.Max(0, length - (inBytes ? text.Sum(letter => char.IsAscii(letter) ? 1 : 2) : text.Length)));

    // Letters such as é take one or two bytes, which depends on the collation of the source. They count as one, so that no valid text is refused.
    internal static int Size(string text, bool inBytes) => inBytes ? text.Sum(letter => letter < '\u2E80' || char.IsSurrogate(letter) ? 1 : 2) : text.Length;

    /// <summary>The name and length of a char, varchar, nchar or nvarchar type. The length is 0 if there is none, and for other types.</summary>
    internal static (string Type, int Length) Declared(string type)
    {
        int open = type.IndexOf('(');
        return open > 0 && type.EndsWith(')') && int.TryParse(type[(open + 1)..^1], NumberStyles.None, CultureInfo.InvariantCulture, out int length)
            && type[..open].Trim().ToLowerInvariant() is "char" or "varchar" or "nchar" or "nvarchar" ? (type[..open].Trim().ToLowerInvariant(), length) : (type, 0);
    }
}
