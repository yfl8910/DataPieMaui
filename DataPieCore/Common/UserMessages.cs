using System;

namespace DataPieCore;

/// <summary>An operation that was refused for a reason the user can act on.</summary>
public sealed class RefusedOperationException(string message, string chineseMessage, Exception cause = null) : InvalidOperationException(message, cause), ILocalizedError
{
    public string ChineseMessage { get; } = chineseMessage;
}

/// <summary>A field value that does not fit the type of its column.</summary>
public sealed class FieldValueException(string message, string chineseMessage, Exception cause) : FormatException(message, cause), ILocalizedError
{
    public string ChineseMessage { get; } = chineseMessage;
}

/// <summary>Input that must be corrected, such as a search value, a parameter or a definition.</summary>
public sealed class InvalidInputException(string message, string chineseMessage, Exception cause = null) : ArgumentException(message, cause), ILocalizedError
{
    public string ChineseMessage { get; } = chineseMessage;
}
