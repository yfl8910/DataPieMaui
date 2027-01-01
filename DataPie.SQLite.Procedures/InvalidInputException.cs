using System.Data.Common;
using System.Globalization;

namespace DataPie.SQLite.Procedures;

/// <summary>An error with a Chinese explanation for the user.</summary>
public interface ILocalizedError
{
    /// <summary>User-facing Chinese message.</summary>
    string ChineseMessage { get; }
}

/// <summary>Stable diagnostic fields. Lines and statement indexes start at one when available.</summary>
public interface IProcedureError : ILocalizedError
{
    /// <summary>Stable DP identifier independent of driver error numbers.</summary>
    string Code { get; }
    /// <summary>Line of the failing statement in the definition.</summary>
    int? LineNumber => null;
    /// <summary>Position in the parsed body including control statements.</summary>
    int? StatementIndex => null;
    /// <summary>Saved name if available.</summary>
    string? ProcedureName => null;
}

/// <summary>Input that must be corrected, such as a search value, a parameter or a definition.</summary>
public sealed class InvalidInputException(string message, string chineseMessage, Exception? cause = null) : ArgumentException(message, cause), IProcedureError
{
    /// <inheritdoc/>
    public string Code { get; init; } = "DP1001";
    /// <inheritdoc/>
    public int? LineNumber { get; internal set; }
    /// <inheritdoc/>
    public int? StatementIndex { get; internal set; }
    /// <inheritdoc/>
    public string? ProcedureName { get; internal set; }
    /// <inheritdoc/>
    public string ChineseMessage { get; } = chineseMessage;
}

/// <summary>A procedure stopped itself with RAISE. The message is its own. Its changes were undone.</summary>
public sealed class ProcedureRaisedException : Exception, IProcedureError
{
    /// <inheritdoc/>
    public string Code => "DP4004";
    /// <inheritdoc/>
    public int? LineNumber { get; internal set; }
    /// <inheritdoc/>
    public int? StatementIndex { get; internal set; }
    /// <inheritdoc/>
    public string? ProcedureName { get; internal set; }
    internal ProcedureRaisedException(object message) : base(message is DBNull ? "The procedure stopped with RAISE." : Convert.ToString(message, CultureInfo.InvariantCulture))
        => ChineseMessage = message is DBNull ? "存储过程用 RAISE 停止了运行。" : Message;

    /// <inheritdoc/>
    public string ChineseMessage { get; }
}

/// <summary>A statement of a procedure failed. <see cref="Exception.InnerException"/> is the error of the driver.</summary>
public sealed class ProcedureStatementException : DbException, IProcedureError
{
    /// <inheritdoc/>
    public string Code => "DP4001";
    /// <inheritdoc/>
    public int? LineNumber => Line;
    /// <inheritdoc/>
    public int? StatementIndex { get; internal set; }
    /// <inheritdoc/>
    public string? ProcedureName { get; internal set; }
    internal ProcedureStatementException(int line, string statement, DbException error) : base($"Line {line} ({statement}): {error.Message.ReplaceLineEndings(" ")}", error)
    {
        (Line, Statement) = (line, statement);
        HResult = error.HResult;
    }

    /// <summary>The line of the definition on which the statement starts, from 1.</summary>
    /// <inheritdoc/>
    public int Line { get; }
    /// <summary>The start of the statement, on one line.</summary>
    /// <inheritdoc/>
    public string Statement { get; }
    /// <inheritdoc/>
    public override int ErrorCode => ((DbException)InnerException!).ErrorCode;
    /// <inheritdoc/>
    public override bool IsTransient => ((DbException)InnerException!).IsTransient;
    /// <inheritdoc/>
    public string ChineseMessage => $"第 {Line} 行（{Statement}）：{InnerException!.Message}";
}

/// <summary>The database has no procedure with this name.</summary>
public sealed class ProcedureNotFoundException(string name) : KeyNotFoundException($"The database has no procedure {name}."), IProcedureError
{
    /// <inheritdoc/>
    public string Code => "DP3001";
    /// <inheritdoc/>
    public string ProcedureName => name;
    /// <inheritdoc/>
    public string ChineseMessage { get; } = $"数据库中没有存储过程 {name}。";
}
