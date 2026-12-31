using static DataPie.SQLite.Procedures.ProcedureRuntime;
using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Data.SQLite;
using System.Globalization;
using System.Linq;
using System.Threading;
using DBUtil;

namespace DataPieCore;
internal static partial class SQLiteProcedureScripts
{
    internal static IDbDataParameter[] Bind(Script script, IDataParameter[] supplied, DateTime? executionTime = null)
        => DataPie.SQLite.Procedures.ProcedureRuntime.Bind(script, supplied, () => new SQLiteParameter(), executionTime);

    internal static int Run(DbConnection connection, DbTransaction transaction, Script script, IEnumerable<IDbDataParameter> bound,
        CancellationToken cancellation, Action<DbDataReader>? read = null)
        => DataPie.SQLite.Procedures.ProcedureRuntime.Run(connection, transaction, script, bound, cancellation, read,
            (command, token) => new DbCommandCancellation.Interrupter(command, token), StoredValue);

    // The value as SQLite stores it. A date column would otherwise return a date and not its text.
    private static object StoredValue(DbDataReader reader, int column) => reader is not SQLiteDataReader plain ? reader.GetValue(column)
        : plain.GetFieldAffinity(column) switch
        {
            TypeAffinity.Int64 => plain.GetInt64(column),
            TypeAffinity.Double => plain.GetDouble(column),
            TypeAffinity.Text => plain.GetString(column),
            TypeAffinity.Null => DBNull.Value,
            _ => plain.GetValue(column)
        };
}
