// Preserve DataPie's existing error contract for clients of the application.
namespace DataPieCore;

/// <summary>An error with a Chinese explanation for the user.</summary>
public interface ILocalizedError { string ChineseMessage { get; } }

/// <summary>Input that must be corrected, such as a search value, a parameter or a definition.</summary>
public sealed class InvalidInputException(string message, string chineseMessage, Exception? cause = null) : ArgumentException(message, cause), ILocalizedError
{
    public string ChineseMessage { get; } = chineseMessage;
}
