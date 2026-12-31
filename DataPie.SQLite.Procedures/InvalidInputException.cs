namespace DataPie.SQLite.Procedures;

/// <summary>An error with a Chinese explanation for the user.</summary>
public interface ILocalizedError { string ChineseMessage { get; } }

/// <summary>Input that must be corrected, such as a search value, a parameter or a definition.</summary>
public sealed class InvalidInputException(string message, string chineseMessage, Exception? cause = null) : ArgumentException(message, cause), ILocalizedError
{
    public string ChineseMessage { get; } = chineseMessage;
}

/// <summary>The database has no procedure with this name.</summary>
public sealed class ProcedureNotFoundException(string name) : KeyNotFoundException($"The database has no procedure {name}."), ILocalizedError
{
    public string ChineseMessage { get; } = $"数据库中没有存储过程 {name}。";
}
