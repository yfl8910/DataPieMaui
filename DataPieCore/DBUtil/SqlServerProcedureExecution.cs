using DataPieCore;
using static DataPieCore.SqlQueryBuilder;
using System;
using System.Collections.Generic;
using System.Data;
using Microsoft.Data.SqlClient;
using System.Globalization;
using System.Linq;

namespace DBUtil;

public sealed record ProcedureParameter(string Name, SqlDbType Type, int Size, byte Precision, byte Scale, ParameterDirection Direction)
{
    /// <summary>The type to show instead of that of SQL Server.</summary>
    public string? TypeName { get; init; }
    /// <summary>Whether the parameter can be omitted. SQL Server does not tell.</summary>
    public bool? HasDefault { get; init; }
    /// <summary>The default value. Null means NULL.</summary>
    public string? DefaultText { get; init; }
    public bool Supported => Type is SqlDbType.BigInt or SqlDbType.Int or SqlDbType.SmallInt or SqlDbType.TinyInt or SqlDbType.Bit
        or SqlDbType.Decimal or SqlDbType.Money or SqlDbType.SmallMoney or SqlDbType.Float or SqlDbType.Real
        or SqlDbType.Date or SqlDbType.DateTime or SqlDbType.DateTime2 or SqlDbType.SmallDateTime or SqlDbType.DateTimeOffset or SqlDbType.Time
        or SqlDbType.UniqueIdentifier or SqlDbType.Char or SqlDbType.NChar or SqlDbType.VarChar or SqlDbType.NVarChar or SqlDbType.Text or SqlDbType.NText or SqlDbType.Xml;
    public string Description => TypeName ?? (Type is SqlDbType.Decimal ? $"{Type}({Precision},{Scale})" : Size != 0 ? $"{Type}({(Size == -1 ? "max" : Size.ToString())})" : Type.ToString());
    public SqlParameter Bind(string mode, string text)
    {
        if (!Supported) throw new InvalidInputException($"{Name}: unsupported parameter type {Type}.", $"{Name}：不支持的参数类型 {Type}。");
        object value = DBNull.Value;
        if (mode == "Value")
        {
            var culture = CultureInfo.InvariantCulture;
            try { value = Type switch
            {
                SqlDbType.BigInt => long.Parse(text, culture), SqlDbType.Int => int.Parse(text, culture),
                SqlDbType.SmallInt => short.Parse(text, culture), SqlDbType.TinyInt => byte.Parse(text, culture),
                SqlDbType.Bit => text.Trim() switch { "1" => true, "0" => false, _ => bool.Parse(text) },
                SqlDbType.Decimal or SqlDbType.Money or SqlDbType.SmallMoney => decimal.Parse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, culture),
                SqlDbType.Float => double.Parse(text, NumberStyles.Float, culture), SqlDbType.Real => float.Parse(text, NumberStyles.Float, culture),
                SqlDbType.UniqueIdentifier => Guid.Parse(text),
                SqlDbType.DateTimeOffset => DateTimeOffset.Parse(text, culture),
                SqlDbType.Time => TimeSpan.Parse(text, culture),
                SqlDbType.Date or SqlDbType.DateTime or SqlDbType.DateTime2 or SqlDbType.SmallDateTime => DateTime.Parse(text, culture),
                _ => text
            }; }
            catch (Exception ex) when (ex is FormatException or OverflowException)
            { throw new InvalidInputException($"{Name}: \"{text}\" is not a valid {Description} value.", $"{Name}：“{text}”不是有效的 {Description} 值。", ex); }
            if (value is string s && Size > 0 && s.Length > Size) throw new InvalidInputException($"{Name}: maximum length is {Size}.", $"{Name}：最多 {Size} 个字符。");
            if (value is double d && !double.IsFinite(d) || value is float f && !float.IsFinite(f)) throw new InvalidInputException($"{Name}: enter a finite number.", $"{Name}：请输入有效的数字。");
            if (value is TimeSpan time && (time < TimeSpan.Zero || time >= TimeSpan.FromDays(1))) throw new InvalidInputException($"{Name}: time must be between 00:00:00 and 24:00:00.", $"{Name}：时间必须在 00:00:00 到 24:00:00 之间。");
            if (value is decimal number && Type == SqlDbType.Decimal && Precision > 0)
            {
                string digits = Math.Abs(number).ToString("0.############################", culture);
                string[] parts = digits.Split('.');
                int integers = parts[0].TrimStart('0').Length;
                if (integers > Precision - Scale || parts.Length > 1 && parts[1].Length > Scale) throw new InvalidInputException($"{Name}: value exceeds {Description}.", $"{Name}：数值超出 {Description} 的范围。");
            }
        }
        else if (mode != "NULL") throw new ArgumentException("Invalid parameter mode.");
        return new SqlParameter(Name, Type, Size) { Precision = Precision, Scale = Scale, Direction = Direction, Value = value };
    }
}

public sealed record ProcedureExecutionResult(int RowsAffected, int? ReturnValue, IReadOnlyDictionary<string, object> Outputs);

public partial class SqlServerDbAccess
{
    // Seconds, for procedures that cannot be canceled.
    internal const int ProcedureTimeout = 100000;

    private static int Execute(SqlCommand command, ProcedureOutput? output, System.Threading.CancellationToken cancellation)
    {
        if (output == null) return DbCommandCancellation.ExecuteNonQuery(command, cancellation);
        void Receive(object sender, SqlInfoMessageEventArgs e) { foreach (SqlError message in e.Errors) output.AddMessage(message.Message); }
        command.Connection.InfoMessage += Receive;
        try { return DbCommandCancellation.ExecuteReader(command, CommandBehavior.Default, output.ReadAll, cancellation); }
        finally { command.Connection.InfoMessage -= Receive; }
    }

    public static string QualifiedProcedureName(DefinitionObject target)
    {
        if (target.Kind != "Procedure" || string.IsNullOrEmpty(target.Schema)) throw new ArgumentException("A schema-qualified procedure is required.");
        return SqlServerName(target.Schema) + "." + SqlServerName(target.Name);
    }
    public IReadOnlyList<ProcedureParameter> ReadProcedureParameters(DefinitionObject target)
    {
        using var connection = new SqlConnection(ConnectionString);
        using var command = new SqlCommand(QualifiedProcedureName(target), connection) { CommandType = CommandType.StoredProcedure, CommandTimeout = 30 };
        connection.Open();
        using (var identity = new SqlCommand("SELECT OBJECT_ID(@name, 'P')", connection))
        {
            identity.Parameters.Add("@name", SqlDbType.NVarChar, 776).Value = QualifiedProcedureName(target);
            object id = identity.ExecuteScalar();
            if (id is not int objectId || target.Id > 0 && objectId != target.Id)
                throw new RefusedOperationException("Procedure is missing, inaccessible, unsupported, or was recreated. Reconnect to refresh the list.", "存储过程不存在、无权访问、不受支持或已重新创建，请重新连接以刷新列表。");
        }
        SqlCommandBuilder.DeriveParameters(command);
        return command.Parameters.Cast<SqlParameter>().Where(p => p.Direction != ParameterDirection.ReturnValue)
            .Select(p => new ProcedureParameter(p.ParameterName, p.SqlDbType, p.Size, p.Precision, p.Scale, p.Direction)).ToArray();
    }
    public ProcedureExecutionResult ExecuteProcedure(DefinitionObject target, IReadOnlyList<ProcedureParameter> expected, IReadOnlyList<SqlParameter> values, System.Threading.CancellationToken cancellation = default, ProcedureOutput? output = null)
    {
        DataPieCore.ConnectionAccess.EnsureWritable(ConnectionString, DatabaseTypes.SqlServer);
        if (!ReadProcedureParameters(target).SequenceEqual(expected)) throw new RefusedOperationException("Procedure parameters changed. Close and reopen the parameter window.", "存储过程的参数已改变，请关闭参数窗口后重新打开。");
        using var connection = new SqlConnection(ConnectionString);
        using var command = new SqlCommand(QualifiedProcedureName(target), connection) { CommandType = CommandType.StoredProcedure, CommandTimeout = DbCommandCancellation.TimeLimit(connection, cancellation, ProcedureTimeout) };
        foreach (var value in values) command.Parameters.Add((SqlParameter)((ICloneable)value).Clone());
        string returnName = "@__DataPieReturn";
        while (expected.Any(p => p.Name.Equals(returnName, StringComparison.OrdinalIgnoreCase))) returnName += "_";
        var result = command.Parameters.Add(returnName, SqlDbType.Int); result.Direction = ParameterDirection.ReturnValue;
        connection.Open();
        int rows = Execute(command, output, cancellation);
        var outputs = command.Parameters.Cast<SqlParameter>().Where(p => p.Direction is ParameterDirection.Output or ParameterDirection.InputOutput)
            .ToDictionary(p => p.ParameterName, p => p.Value);
        return new(rows, result.Value is int code ? code : 0, outputs);
    }
}
