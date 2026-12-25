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
            if (databaseType == DatabaseTypes.SqlServer && !string.IsNullOrEmpty(table.TableSchemaName))
                return $"SELECT {(rowLimit.HasValue ? $"TOP {rowLimit.Value} " : "")}{string.Join(", ", table.Columns.Select(c => SqlQueryBuilder.QuoteIdentifier(c.Name, databaseType)))} FROM {QuoteTable(table, databaseType)}";
            return SqlQueryBuilder.BuildQuery(table.Columns.Select(column => column.Name).ToArray(),
                table.Name, databaseType, rowLimit);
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
            => databaseType == DatabaseTypes.SqlServer && !string.IsNullOrEmpty(table.TableSchemaName)
                ? SqlQueryBuilder.QuoteIdentifier(table.TableSchemaName, databaseType) + "." + SqlQueryBuilder.QuoteIdentifier(table.Name, databaseType)
                : SqlQueryBuilder.QuoteIdentifier(table.Name, databaseType);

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
