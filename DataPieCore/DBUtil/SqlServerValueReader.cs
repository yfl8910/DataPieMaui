using System;
using System.Collections.Generic;
using System.Data;
using System.Data.SqlTypes;
using System.Globalization;
using System.Linq;
using Microsoft.Data.SqlClient;

namespace DBUtil
{
    // Reads values that .NET cannot represent directly: CLR types (geography, geometry, hierarchyid)
    // as their bytes, and decimals beyond System.Decimal as exact text.
    internal sealed class SqlServerValueReader : ForwardingDataReader
    {
        private readonly SqlDataReader reader;
        private readonly bool[] binary;
        private readonly bool[] exact;
        private readonly bool oneType;
        // Columns that always return text, for callers that need one type per column.
        private readonly HashSet<int> text = new();
        protected override IDataReader Reader => reader;

        private SqlServerValueReader(SqlDataReader reader, bool[] binary, bool sequential, bool? wideDecimalsAsText)
        {
            this.reader = reader;
            this.binary = binary;
            // A sequential reader cannot read a column again after an overflow.
            exact = Enumerable.Range(0, binary.Length).Select(i => sequential && (reader.GetFieldType(i) == typeof(decimal) || reader.GetFieldType(i) == typeof(object))).ToArray();
            oneType = wideDecimalsAsText != null;
            if (wideDecimalsAsText != true) return;
            using var schema = reader.GetSchemaTable();
            for (int i = 0; i < binary.Length; i++)
                if (reader.GetFieldType(i) == typeof(decimal) && Convert.ToInt32(schema.Rows[i]["NumericPrecision"], CultureInfo.InvariantCulture) > 28)
                    text.Add(i);
        }

        /// <param name="wideDecimalsAsText">Null mixes numbers and exact text in one column. Otherwise each column keeps one type:
        /// true reads wide decimal columns as text, false reports an overflow.</param>
        /// <summary>Results without such columns keep their own reader. SQLite results are read by <see cref="SQLiteValueReader"/>.</summary>
        public static IDataReader Wrap(IDataReader reader, bool sequential = false, bool? wideDecimalsAsText = null)
        {
            if (reader is System.Data.SQLite.SQLiteDataReader file) return new SQLiteValueReader(file);
            if (reader is not SqlDataReader sql) return reader;
            var binary = Enumerable.Range(0, sql.FieldCount).Select(i => IsClrType(sql.GetDataTypeName(i))).ToArray();
            return binary.Contains(true) || Enumerable.Range(0, binary.Length).Any(i => sql.GetFieldType(i) is var type && (type == typeof(decimal) || type == typeof(object)))
                ? new SqlServerValueReader(sql, binary, sequential, wideDecimalsAsText) : reader;
        }

        /// <summary>SQL Server reports CLR types with their database and schema, for example "Shop.sys.geography".</summary>
        public static bool IsClrType(string dataTypeName) => dataTypeName.Contains('.');
        public bool IsWideDecimal(int i) => text.Contains(i);

        public override Type GetFieldType(int i) => binary[i] ? typeof(byte[]) : text.Contains(i) ? typeof(string) : reader.GetFieldType(i);
        public override object this[int i] => GetValue(i);
        public override object this[string name] => GetValue(GetOrdinal(name));

        public override object GetValue(int i)
        {
            if (binary[i])
            {
                var bytes = reader.GetSqlBytes(i);
                return bytes.IsNull ? DBNull.Value : bytes.Value;
            }
            if (!exact[i] && !text.Contains(i))
            {
                try { return reader.GetValue(i); }
                catch (OverflowException) when (!oneType || reader.GetFieldType(i) == typeof(object)) { exact[i] = true; }
            }
            return reader.GetSqlValue(i) switch
            {
                INullable { IsNull: true } => DBNull.Value,
                SqlDecimal value => text.Contains(i) ? Text(value) : Decimal(value),
                // The other types a sql_variant can hold. Newer date types are already .NET values.
                SqlString value => value.Value,
                SqlInt32 value => value.Value,
                SqlInt64 value => value.Value,
                SqlInt16 value => value.Value,
                SqlByte value => value.Value,
                SqlBoolean value => value.Value,
                SqlDouble value => value.Value,
                SqlSingle value => value.Value,
                SqlMoney value => value.Value,
                SqlDateTime value => value.Value,
                SqlGuid value => value.Value,
                SqlBinary value => value.Value,
                var value => value
            };
        }

        public override int GetValues(object[] values)
        {
            int count = Math.Min(values.Length, FieldCount);
            for (int i = 0; i < count; i++) values[i] = GetValue(i);
            return count;
        }

        public override DataTable GetSchemaTable()
        {
            var schema = reader.GetSchemaTable();
            schema.Columns["DataType"].ReadOnly = false;
            schema.Columns["ColumnSize"].ReadOnly = false;
            for (int i = 0; i < binary.Length; i++)
            {
                if (binary[i]) schema.Rows[i]["DataType"] = typeof(byte[]);
                if (!text.Contains(i)) continue;
                schema.Rows[i]["DataType"] = typeof(string);
                schema.Rows[i]["ColumnSize"] = 41;
            }
            return schema;
        }

        private static string Text(SqlDecimal value)
        {
            string text = value.ToString();
            return text.Contains('.') ? text.TrimEnd('0').TrimEnd('.') : text;
        }

        private static object Decimal(SqlDecimal value)
        {
            string text = Text(value);
            int point = text.IndexOf('.');
            // Up to 28 digits are exact in System.Decimal. Never round a longer value.
            return text.Count(char.IsAsciiDigit) <= 28 && (point < 0 || text.Length - point - 1 <= 28)
                ? decimal.Parse(text, NumberStyles.Number, CultureInfo.InvariantCulture) : text;
        }

        public override void Dispose() => reader.Dispose();
    }
}
