using DataPie.SQLite.Procedures;
using DataPieCore;
using System;
using System.Collections.Generic;
using System.Data;
using System.Data.SQLite;
using System.Linq;

namespace DBUtil;

public partial class SQLiteDbAccess
{
    /// <summary>The parameters of a converted procedure, with the default values that are used when they are omitted.</summary>
    public IReadOnlyList<ProcedureParameter> ReadProcedureParameters(DefinitionObject target)
        => SQLiteProcedureScripts.Load(ConnectionString, target.Name).Metadata.Parameters.Select(Describe).ToArray();

    private static ProcedureParameter Describe(ProcedureRuntime.Parameter parameter)
    {
        var (type, name) = parameter.Type switch
        {
            DbType.Int64 => (SqlDbType.BigInt, "INTEGER"),
            DbType.Decimal => (SqlDbType.Decimal, "DECIMAL"),
            DbType.Double => (SqlDbType.Float, "REAL"),
            DbType.Boolean => (SqlDbType.Bit, "BIT"),
            DbType.DateTime => (SqlDbType.DateTime2, "DATETIME"),
            DbType.Guid => (SqlDbType.UniqueIdentifier, "GUID"),
            DbType.Binary => (SqlDbType.VarBinary, "BLOB"),
            _ => (SqlDbType.NVarChar, "TEXT")
        };
        return new(parameter.Name, type, 0, 0, 0, ParameterDirection.Input)
        {
            TypeName = name, HasDefault = parameter.HasDefault, DefaultText = parameter.HasDefault ? parameter.DefaultValue : null
        };
    }

    /// <summary>Runs a converted procedure in one transaction. Nothing is changed when it fails or is canceled.</summary>
    public ProcedureExecutionResult ExecuteProcedure(DefinitionObject target, IReadOnlyList<ProcedureParameter> expected, IReadOnlyList<IDataParameter> values, System.Threading.CancellationToken cancellation = default, ProcedureOutput? output = null)
    {
        if (!ReadProcedureParameters(target).SequenceEqual(expected)) throw new RefusedOperationException("Procedure parameters changed. Close and reopen the parameter window.", "存储过程的参数已改变，请关闭参数窗口后重新打开。");
        int rows = RunProcedure(target.Name, values.Select(value => (IDataParameter)new SQLiteParameter(value.ParameterName, value.Value)).ToArray(), cancellation, output);
        return new(rows, null, new Dictionary<string, object>());
    }
}
