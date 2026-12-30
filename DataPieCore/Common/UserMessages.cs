using System;

namespace DataPieCore;

/// <summary>An operation that was refused for a reason the user can act on.</summary>
public sealed class RefusedOperationException(string message, string chineseMessage, Exception? cause = null) : InvalidOperationException(message, cause), ILocalizedError
{
    public string ChineseMessage { get; } = chineseMessage;
}

/// <summary>A file has columns that the table does not have. Nothing was imported from it.</summary>
public sealed class UnknownFieldsException(System.Collections.Generic.IReadOnlyList<string> fields)
    : InvalidOperationException("The table does not have these columns of the file: " + string.Join(", ", fields) + "."), ILocalizedError
{
    public string ChineseMessage { get; } = "目标表中没有文件里的这些列：" + string.Join("、", fields) + "。";

    /// <summary>Checks the columns of a file. An empty heading is read as its position, such as Column3, and is not reported.</summary>
    internal static void Check(System.Data.IDataReader file, Func<string, bool> known)
    {
        var unknown = new System.Collections.Generic.List<string>();
        for (int i = 0; i < file.FieldCount; i++)
            if (file.GetName(i) is { Length: > 0 } name && name != "Column" + (i + 1) && !known(name)) unknown.Add(name);
        if (unknown.Count > 0) throw new UnknownFieldsException(unknown);
    }
}

/// <summary>A field value that does not fit the type of its column.</summary>
public sealed class FieldValueException(string message, string chineseMessage, Exception? cause) : FormatException(message, cause), ILocalizedError
{
    public string ChineseMessage { get; } = chineseMessage;
}

/// <summary>Input that must be corrected, such as a search value, a parameter or a definition.</summary>
public sealed class InvalidInputException(string message, string chineseMessage, Exception? cause = null) : ArgumentException(message, cause), ILocalizedError
{
    public string ChineseMessage { get; } = chineseMessage;
}
