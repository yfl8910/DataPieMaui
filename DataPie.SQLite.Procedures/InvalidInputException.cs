using System.Data.Common;
using System.Globalization;

namespace DataPie.SQLite.Procedures;

/// <summary>An error with a Chinese explanation for the user.</summary>
public interface ILocalizedError { string ChineseMessage { get; } }

/// <summary>Input that must be corrected, such as a search value, a parameter or a definition.</summary>
public sealed class InvalidInputException(string message, string chineseMessage, Exception? cause = null) : ArgumentException(message, cause), ILocalizedError
{
    public string ChineseMessage { get; } = chineseMessage;
}

/// <summary>A procedure stopped itself with RAISE. The message is its own. Its changes were undone.</summary>
public sealed class ProcedureRaisedException : Exception, ILocalizedError
{
    internal ProcedureRaisedException(object message) : base(message is DBNull ? "The procedure stopped with RAISE." : Convert.ToString(message, CultureInfo.InvariantCulture))
        => ChineseMessage = message is DBNull ? "存储过程用 RAISE 停止了运行。" : Message;

    public string ChineseMessage { get; }
}

/// <summary>A statement of a procedure failed. <see cref="Exception.InnerException"/> is the error of the driver.</summary>
public sealed class ProcedureStatementException : DbException, ILocalizedError
{
    internal ProcedureStatementException(int line, string statement, DbException error) : base($"Line {line} ({statement}): {error.Message.ReplaceLineEndings(" ")}", error)
    {
        (Line, Statement) = (line, statement);
        HResult = error.HResult;
    }

    /// <summary>The line of the definition on which the statement starts, from 1.</summary>
    public int Line { get; }
    /// <summary>The start of the statement, on one line.</summary>
    public string Statement { get; }
    public override int ErrorCode => ((DbException)InnerException!).ErrorCode;
    public override bool IsTransient => ((DbException)InnerException!).IsTransient;
    public string ChineseMessage => $"第 {Line} 行（{Statement}）：{InnerException!.Message}";
}

/// <summary>The database has no procedure with this name.</summary>
public sealed class ProcedureNotFoundException(string name) : KeyNotFoundException($"The database has no procedure {name}."), ILocalizedError
{
    public string ChineseMessage { get; } = $"数据库中没有存储过程 {name}。";
}
