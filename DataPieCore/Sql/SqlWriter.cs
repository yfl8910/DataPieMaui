using System;
using System.Linq;
using DBUtil;

namespace DataPieCore
{
    public static class SqlWriter
    {
        public static string WriteSelect(TableStruct table, string databaseType, int? rowLimit = null)
        {
            if (rowLimit < 0) throw new ArgumentOutOfRangeException(nameof(rowLimit));
            string columns = string.Join(", ", table.Columns.Select(column => SqlQueryBuilder.QuoteIdentifier(column.Name, databaseType)));
            return SqlQueryBuilder.BuildSelect(columns, QuoteTable(table, databaseType), databaseType, rowLimit);
        }

        public static string WriteUpdate(TableStruct table, string databaseType)
        {
            string assignments = string.Join("," + Environment.NewLine, table.Columns
                .Where(column => !column.IsPrimaryKey)
                .Select(column => $"\t{SqlQueryBuilder.QuoteIdentifier(column.Name, databaseType)} = {column.DisplayType(databaseType)}"));
            return $"UPDATE {QuoteTable(table, databaseType)}{Environment.NewLine}SET{Environment.NewLine}{assignments}{Environment.NewLine}WHERE{Environment.NewLine}{BuildKeyPredicate(table, databaseType)}";
        }

        public static string WriteDelete(TableStruct table, string databaseType)
            => $"DELETE FROM {QuoteTable(table, databaseType)}{Environment.NewLine}WHERE{Environment.NewLine}{BuildKeyPredicate(table, databaseType)}";

        private static string QuoteTable(TableStruct table, string databaseType)
            => SqlQueryBuilder.QuoteTable(table.TableSchemaName, table.Name, databaseType);

        // The placeholders are those of saved SQL. SQL with an unquoted one does not run until it is replaced,
        // and a quoted one matches no key.
        private static string BuildKeyPredicate(TableStruct table, string databaseType)
            => string.Join(Environment.NewLine, table.Columns
                .Where(column => column.IsPrimaryKey)
                .Select((column, index) => $"\t{(index > 0 ? "AND " : "")}{SqlQueryBuilder.QuoteIdentifier(column.Name, databaseType)} = {Placeholder(column, databaseType)}"));

        private static string Placeholder(Column column, string databaseType)
        {
            string type = (column.Type ?? "").ToLowerInvariant();
            bool text = new[] { "char", "text", "clob", "date", "time", "uniqueidentifier" }.Any(type.Contains);
            string value = "{{" + column.Name + "}}";
            if (!text) return value;
            return (databaseType == DatabaseTypes.SqlServer && type.StartsWith('n') ? "N'" : "'") + value + "'";
        }
    }
}
