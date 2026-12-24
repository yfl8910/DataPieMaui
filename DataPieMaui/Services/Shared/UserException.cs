using DataPieCore;

namespace DataPieMaui.Services.Shared;

/// <summary>An error that the user can correct, explained in both languages.</summary>
public sealed class UserException(string message, string chineseMessage) : InvalidOperationException(message), ILocalizedError
{
    public string ChineseMessage { get; } = chineseMessage;
}

internal static class ExceptionText
{
    /// <summary>The Chinese explanation, or the original message when the database or the system reported the error.</summary>
    public static string Chinese(this Exception ex) => (ex as ILocalizedError)?.ChineseMessage ?? ex.Message;
}
