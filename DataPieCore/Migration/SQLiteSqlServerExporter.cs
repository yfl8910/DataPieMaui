// Not checked for null yet; the signatures are annotated.
#nullable enable annotations
#nullable disable warnings
using static DataPieCore.SqlQueryBuilder;
using System.Data.Common;
using System;
using System.Collections.Generic;
using System.Data.SQLite;
using System.Linq;
using System.Text;
using DBUtil;
namespace DataPieCore;

public sealed record SqlServerScriptExport(string Sql, int Tables, int Indexes, int Views, int Procedures, IReadOnlyList<MigrationIssue> Issues);
public static class SQLiteSqlServerExporter
{
    private const int TextSampleRows = 1000;
    private static bool IsText(string type) => !type.Contains("INT") &&
        (type.Contains("CHAR") || type.Contains("TEXT") || type.Contains("CLOB"));
    /// <summary>The type that the column had in SQL Server, or null if a converted database does not tell it. Integers were not kept apart.</summary>
    private static string? OriginalType(string declared)
    {
        string type = declared.Split('(')[0].Trim().ToUpperInvariant();
        bool sized = declared.Contains('(');
        return type switch
        {
            "BIT" or "UNIQUEIDENTIFIER" or "MONEY" or "SMALLMONEY" or "DATE" or "DATETIME" or "SMALLDATETIME" or "DATETIME2" or "REAL" or "SQL_VARIANT" => type,
            "DECIMAL" or "NUMERIC" when declared.Contains(',') => "DECIMAL" + declared[declared.IndexOf('(')..].Replace(" ", ""),
            "VARBINARY" when sized => type + declared[declared.IndexOf('(')..],
            // The conversion writes texts without a limit like this. Times are plain TEXT columns.
            "NVARCHAR" when !sized => "NVARCHAR(MAX)",
            "VARCHAR" when !sized => "VARCHAR(MAX)",
            "NTEXT" or "XML" => "NVARCHAR(MAX)",
            "TEXT" when sized => "VARCHAR(MAX)",
            _ => null
        };
    }

    /// <summary>The declared type, if SQL Server has it. Other databases can hold any characters, and do not fill char columns.</summary>
    private static string? DeclaredTextType(string declared, bool converted)
    {
        var (type, length) = SQLiteTextColumns.Declared(declared);
        if (!converted) type = "nvarchar";
        return length == 0 || length > (type[0] == 'n' ? 4000 : 8000) ? null : $"{type.ToUpperInvariant()}({length})";
    }

    private static Dictionary<string, string> InferTextTypes(DbConnection db, string table, List<object[]> columns, bool converted)
    {
        var found = columns.Where(c => IsText(Convert.ToString(c[2]).ToUpperInvariant()) && !(converted && OriginalType(Convert.ToString(c[2])) != null)).ToArray();
        var names = found.Select(c => Convert.ToString(c[1])).ToArray();
        var declared = found.Select(c => DeclaredTextType(Convert.ToString(c[2]), converted)).ToArray();
        var limits = found.Select(c => SQLiteTextColumns.Declared(Convert.ToString(c[2])).Length).ToArray();
        // SQLite does not check declared lengths, so they are only used if every text fits.
        var sized = Enumerable.Range(0, names.Length).Where(i => declared[i] != null).ToArray();
        if (sized.Length > 0)
        {
            using var longest = db.Command("SELECT " + string.Join(", ", sized.Select(i => "max(length(CAST(" + SQLiteName(names[i]) + " AS TEXT)))")) + " FROM " + SQLiteName(table));
            using var lengths = longest.ExecuteReader();
            lengths.Read();
            for (int i = 0; i < sized.Length; i++) if (!lengths.IsDBNull(i) && lengths.GetInt64(i) > limits[sized[i]]) declared[sized[i]] = null;
        }
        var types = names.ToDictionary(name => name, _ => "NVARCHAR(255)");
        if (names.Length == 0) return types;
        // One bounded scan per table. CAST preserves numeric/mixed values as text;
        // .NET string.Length measures UTF-16 code units, including trailing spaces.
        string projection = string.Join(", ", names.Select(name => "CAST(" + SQLiteName(name) + " AS TEXT)"));
        using var command = db.Command("SELECT " + projection + " FROM " + SQLiteName(table) + " LIMIT " + TextSampleRows);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            for (int i = 0; i < names.Length; i++)
            {
                if (reader.IsDBNull(i)) continue;
                string value = reader.GetString(i);
                // Some characters count as two in SQL Server.
                if (declared[i] != null && SQLiteTextColumns.Size(value, declared[i][0] != 'N') > limits[i]) declared[i] = null;
                if (!string.IsNullOrWhiteSpace(value) && value.Length > 255) types[names[i]] = "NVARCHAR(MAX)";
            }
        }
        for (int i = 0; i < names.Length; i++) if (declared[i] != null) types[names[i]] = declared[i];
        return types;
    }
    private static List<object[]> Rows(DbConnection db, string sql) => db.Rows(sql, row =>
    {
        var values = new object[row.FieldCount];
        row.GetValues(values);
        return values;
    });

    public static SqlServerScriptExport Generate(string connectionString)
    {
        var builder = new SQLiteConnectionStringBuilder(connectionString) { ReadOnly = true, FailIfMissing = true, Pooling = false };
        var issues = new List<MigrationIssue>(); var sql = new StringBuilder("-- DataPie SQLite to SQL Server: schema only; no data is copied.\n-- Review and execute in the intended SQL Server database. Tables are mapped to dbo.\n-- Text columns keep their declared length if all their texts fit. The others sample the first 1000 returned rows per table (no explicit ordering).\n-- NULL/empty/whitespace-only values are ignored; UTF-16 length <=255 uses NVARCHAR(255), otherwise NVARCHAR(MAX).\n-- Empty samples use NVARCHAR(255); later rows may require a wider type.\n-- Texts are compared by the collation of the target database; SQLite distinguishes upper and lower case and trailing spaces.\n\nSET ANSI_NULLS, QUOTED_IDENTIFIER ON;\nGO\n\n");
        using var db = SQLiteConnections.Create(builder.ToString()); db.Open();
        bool converted = SQLiteTextColumns.IsConverted(db);
        var tables = Rows(db, "SELECT name,sql FROM sqlite_master WHERE type='table' AND name NOT GLOB 'sqlite_*' ORDER BY name");
        // The columns of exported tables, and the columns that foreign keys can reference.
        var exported = new Dictionary<string, List<SQLiteIndexExport.Column>>(StringComparer.OrdinalIgnoreCase);
        var keys = new Dictionary<string, List<string[]>>(StringComparer.OrdinalIgnoreCase); int indexes = 0;
        foreach (var table in tables)
        {
            string? name = Convert.ToString(table[0]); string definition = Convert.ToString(table[1]);
            var columns = Rows(db, "PRAGMA table_xinfo(" + SQLiteName(name) + ")");
            if (columns.Count == 0 || columns.Any(c => Convert.ToInt32(c[6]) != 0) || definition.TrimStart().StartsWith("CREATE VIRTUAL", StringComparison.OrdinalIgnoreCase))
            { issues.Add(new(MigrationKind.Table, name, MigrationOutcome.Skipped, "generated/hidden columns or virtual table require manual conversion.")); continue; }
            var textTypes = InferTextTypes(db, name, columns, converted);
            var pk = columns.Where(c => Convert.ToInt32(c[5]) > 0).OrderBy(c => Convert.ToInt32(c[5])).ToList();
            bool identity = pk.Count == 1 && Convert.ToString(pk[0][2]).Equals("INTEGER", StringComparison.OrdinalIgnoreCase) && System.Text.RegularExpressions.Regex.IsMatch(definition, @"\bAUTOINCREMENT\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            var fields = new List<string>(); var targets = new List<SQLiteIndexExport.Column>();
            foreach (var column in columns)
            {
                string? columnName = Convert.ToString(column[1]); string type = Convert.ToString(column[2]).ToUpperInvariant();
                string target = type.Contains("INT") ? "BIGINT" : converted && OriginalType(type) is { } original ? original : IsText(type) ? textTypes[columnName]
                    : type.Contains("BLOB") || type.Contains("BINARY") || type.Length == 0 ? "VARBINARY(MAX)" : type.Contains("REAL") || type.Contains("FLOA") || type.Contains("DOUB") ? "FLOAT"
                    : type.Contains("DATE") || type.Contains("TIME") ? "DATETIME2" : type.Contains("BOOL") ? "BIT" : "DECIMAL(38,10)";
                if (target == "DECIMAL(38,10)") issues.Add(new(MigrationKind.Table, name + "." + columnName, MigrationOutcome.Review, "numeric precision mapped to DECIMAL(38,10)."));
                bool key = Convert.ToInt32(column[5]) > 0;
                targets.Add(new(columnName, target, !key && Convert.ToInt32(column[3]) == 0));
                if (column[4] != DBNull.Value) issues.Add(new(MigrationKind.Default, name + "." + columnName, MigrationOutcome.Omitted, "SQLite default omitted; translate it manually."));
                fields.Add("    " + SqlServerName(columnName) + " " + target + (identity && key ? " IDENTITY(1,1)" : "") + (key || Convert.ToInt32(column[3]) != 0 ? " NOT NULL" : " NULL"));
            }
            var primary = pk.Select(c => Convert.ToString(c[1])).ToArray(); keys[name] = new();
            if (targets.Any(c => c.IsLong && primary.Contains(c.Name))) issues.Add(new(MigrationKind.Table, name, MigrationOutcome.Different, "primary key omitted; SQL Server cannot index long texts or binary values."));
            else if (pk.Count > 0) { keys[name].Add(primary); fields.Add("    PRIMARY KEY (" + string.Join(", ", pk.Select(c => SqlServerName(Convert.ToString(c[1])))) + ")"); }
            sql.AppendLine("CREATE TABLE [dbo]." + SqlServerName(name) + " (").AppendLine(string.Join(",\n", fields)).AppendLine(");").AppendLine("GO").AppendLine(); exported.Add(name, targets);
            if (System.Text.RegularExpressions.Regex.IsMatch(definition, @"\bCHECK\s*\(", System.Text.RegularExpressions.RegexOptions.IgnoreCase)) issues.Add(new(MigrationKind.Table, name, MigrationOutcome.Different, "CHECK constraints omitted."));
            foreach (var index in Rows(db, "PRAGMA index_list(" + SQLiteName(name) + ")").Where(row => Convert.ToString(row[3]) != "pk").OrderBy(row => Convert.ToString(row[1]), StringComparer.OrdinalIgnoreCase))
            {
                string? indexName = Convert.ToString(index[1]);
                var columnsOfIndex = Rows(db, "PRAGMA index_xinfo(" + SQLiteName(indexName) + ")").Where(row => Convert.ToInt32(row[5]) == 1).Select(row => new SQLiteIndexExport.Key(row[2] == DBNull.Value ? null : Convert.ToString(row[2]), Convert.ToInt32(row[3]) == 1)).ToList();
                bool constraint = Convert.ToString(index[3]) == "u";
                string? indexDefinition = constraint ? null : Convert.ToString(Rows(db, "SELECT sql FROM sqlite_master WHERE type='index' AND name=" + TextValue(indexName))[0][0]);
                string? create = SQLiteIndexExport.Create(name, indexName, constraint, Convert.ToInt32(index[2]) == 1, columnsOfIndex, indexDefinition, targets, issues, out bool isKey);
                if (create == null) continue;
                sql.AppendLine(create).AppendLine("GO").AppendLine(); indexes++;
                if (isKey) keys[name].Add(columnsOfIndex.Select(key => key.Name).ToArray());
            }
        }
        foreach (var name in exported.Keys)
        {
            foreach (var key in Rows(db, "PRAGMA foreign_key_list(" + SQLiteName(name) + ")").GroupBy(c => Convert.ToInt32(c[0])))
            {
                var parts = key.OrderBy(c => Convert.ToInt32(c[1])).ToList(); string parent = Convert.ToString(parts[0][2]);
                if (!exported.ContainsKey(parent) || parts.Any(c => c[4] == DBNull.Value) || !CanReference(exported[name], exported[parent], keys[parent], parts)) { issues.Add(new(MigrationKind.Table, name, MigrationOutcome.Different, "foreign key to " + parent + " requires manual conversion.")); continue; }
                sql.AppendLine("ALTER TABLE [dbo]." + SqlServerName(name) + " ADD FOREIGN KEY (" + string.Join(", ", parts.Select(c => SqlServerName(Convert.ToString(c[3])))) + ") REFERENCES [dbo]." + SqlServerName(parent) + " (" + string.Join(", ", parts.Select(c => SqlServerName(Convert.ToString(c[4])))) + ");").AppendLine("GO").AppendLine();
                if (Convert.ToString(parts[0][5]) != "NO ACTION" || Convert.ToString(parts[0][6]) != "NO ACTION") issues.Add(new(MigrationKind.Table, name, MigrationOutcome.Different, "foreign key cascading actions omitted."));
            }
        }
        int views = AddViews(db, exported, sql, issues);
        foreach (var item in Rows(db, "SELECT name FROM sqlite_master WHERE type='trigger' ORDER BY name")) issues.Add(new(MigrationKind.Trigger, Convert.ToString(item[0]), MigrationOutcome.Skipped, "manual SQL Server conversion required."));
        var procedures = SQLiteProcedureScripts.SqlServerDefinitions(connectionString, issues);
        foreach (var procedure in procedures) sql.AppendLine(procedure).AppendLine("GO").AppendLine();
        sql.AppendLine("-- Export warnings:");
        foreach (var issue in issues) sql.AppendLine("-- " + issue.ToString().Replace("\r", " ").Replace("\n", " "));
        return new(sql.ToString(), exported.Count, indexes, views, procedures.Count, issues);
    }
    // SQL Server needs a unique key on the referenced columns and the same types on both sides. The length of texts can differ.
    private static bool CanReference(List<SQLiteIndexExport.Column> child, List<SQLiteIndexExport.Column> parent, List<string[]> keys, List<object[]> parts)
    {
        string? Type(List<SQLiteIndexExport.Column> columns, object name) => columns.FirstOrDefault(c => c.Name.Equals(Convert.ToString(name), StringComparison.OrdinalIgnoreCase)) is not { } column ? null : column.Kind == SqlKind.Text && !column.IsLong ? column.Type.Split('(')[0] : column.Type;
        return parts.All(p => Type(child, p[3]) is { } type && type == Type(parent, p[4])) && keys.Any(key => key.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(parts.Select(p => Convert.ToString(p[4]))));
    }

    private static int AddViews(DbConnection db, Dictionary<string, List<SQLiteIndexExport.Column>> tables, StringBuilder sql, List<MigrationIssue> issues)
    {
        var definitions = Rows(db, "SELECT name,sql FROM sqlite_master WHERE type='view' ORDER BY name").ToDictionary(row => Convert.ToString(row[0]), row => Convert.ToString(row[1]), StringComparer.OrdinalIgnoreCase);
        var columns = tables.ToDictionary(table => table.Key, table => (IReadOnlyList<SqlColumn>)table.Value.Select(c => new SqlColumn(c.Name, c.Kind)).ToList(), StringComparer.OrdinalIgnoreCase);
        var done = new HashSet<string>(StringComparer.OrdinalIgnoreCase); int count = 0;
        // A view that another one uses must be created before it.
        IReadOnlyList<SqlColumn>? ColumnsOf(string name)
        {
            if (definitions.TryGetValue(name, out string definition) && done.Add(name)) Add(definitions.Keys.First(key => key.Equals(name, StringComparison.OrdinalIgnoreCase)), definition);
            return columns.GetValueOrDefault(name);
        }
        void Add(string name, string definition)
        {
            try
            {
                var names = Rows(db, "PRAGMA table_info(" + SQLiteName(name) + ")").Select(row => Convert.ToString(row[1])).ToList();
                var view = SQLiteViewExport.Convert(definition, ColumnsOf);
                if (names.Count != view.Columns.Count || names.Any(column => column.Length is 0 or > 128)) throw new NotSupportedException("SQL Server cannot use the column names; name the columns with AS.");
                sql.AppendLine("CREATE VIEW [dbo]." + SqlServerName(name) + " (" + string.Join(", ", names.Select(SqlServerName)) + ") AS").Append(view.Sql).AppendLine(";").AppendLine("GO").AppendLine();
                columns[name] = names.Select((column, i) => view.Columns[i] with { Name = column }).ToList(); count++;
                if (view.OrderLost) issues.Add(new(MigrationKind.View, name, MigrationOutcome.Different, "ORDER BY omitted; SQL Server views have no order, so sort when you query the view."));
                if (view.DatesCompared) issues.Add(new(MigrationKind.View, name, MigrationOutcome.Review, "dates are compared as dates, in SQLite as text; check conditions on whole days and texts used as dates."));
            }
            catch (Exception ex) when (ex is NotSupportedException or DbException) { issues.Add(new(MigrationKind.View, name, MigrationOutcome.Skipped, ex.Message)); }
        }
        foreach (string name in definitions.Keys) ColumnsOf(name);
        return count;
    }
}
