using DataPie.SQLite.Procedures;
using System;
using System.Data;
using System.Data.Common;
using System.Linq;

namespace DataPieCore;

internal static partial class SQLiteProcedureScripts
{
    // Use the normal execution path with a reproducible snapshot for GETDATE().
    internal static int RunAt(DbConnection connection, DbTransaction transaction, string definition,
        IDataParameter[] supplied, DateTime now, Action<DbDataReader> read)
        => new SQLiteProcedure(definition, executionTime: now).Execute(connection,
            supplied.ToDictionary(p => p.ParameterName, p => p.Value), read, transaction);
}
