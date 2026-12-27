#nullable enable
using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Linq;
using System.Text.RegularExpressions;
using DBUtil;
using static DataPieCore.SqlQueryBuilder;

namespace DataPieCore;

public sealed record ColumnSpec(string Name, string Type, bool Nullable, string Default);
public sealed record IndexColumn(string Name, bool Descending = false);
/// <param name="Constraint">The primary key or unique constraint that owns the index, or empty for a removable index.</param>
public sealed record TableIndex(string Name, IReadOnlyList<IndexColumn> Columns, bool Unique, string Constraint = "", string Details = "");

/// <summary>A user-correctable problem with a structure change.</summary>
public sealed class StructureChangeException(string message, string chineseMessage) : InvalidOperationException(message), ILocalizedError
{
    public string ChineseMessage { get; } = chineseMessage;
}

/// <summary>Statements shown for confirmation and then run in one transaction.</summary>
public sealed class StructurePlan
{
    internal StructurePlan(IEnumerable<string> statements) => Statements = statements.ToArray();
    internal IReadOnlyList<string> Statements { get; }
    internal string? OriginalSql { get; init; }
    internal Action<DbConnection, DbTransaction>? Before { get; init; }
    internal Action<DbConnection, DbTransaction>? After { get; init; }
    internal bool Rebuild { get; init; }
    /// <summary>The change can lose data or break objects that use the column.</summary>
    public bool Destructive { get; init; }
    public string Sql => string.Join(Environment.NewLine, Statements.Select(s => s + ";"));
}

/// <summary>Reads indexes and changes columns or indexes of one table.</summary>
public sealed class TableStructure(string connectionString, string databaseType, string? schema, string table)
{
    private bool SqlServer { get; } = databaseType == DatabaseTypes.SqlServer;
    private string Target => SqlServer ? QuoteIdentifier(schema!, databaseType) + "." + QuoteIdentifier(table, databaseType) : SQLiteName(table);
    private string Quote(string name) => SqlServer ? QuoteIdentifier(name, databaseType) : SQLiteName(name);

    private DbConnection Open()
    {
        var connection = SqlServer ? new Microsoft.Data.SqlClient.SqlConnection(connectionString) : SQLiteConnections.Create(connectionString);
        try { connection.Open(); return connection; }
        catch { connection.Dispose(); throw; }
    }

    private static DbCommand Command(DbConnection connection, DbTransaction? transaction, string sql, params (string Name, object Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        command.CommandTimeout = 1000;
        foreach (var (name, value) in parameters)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = name; parameter.Value = value;
            command.Parameters.Add(parameter);
        }
        return command;
    }
    private static object? Scalar(DbConnection connection, DbTransaction? transaction, string sql, params (string Name, object Value)[] parameters)
    {
        using var command = Command(connection, transaction, sql, parameters);
        return command.ExecuteScalar() is { } value and not DBNull ? value : null;
    }
    private static int Run(DbConnection connection, DbTransaction? transaction, string sql)
    {
        using var command = Command(connection, transaction, sql);
        return command.ExecuteNonQuery();
    }

    public IReadOnlyList<TableIndex> ReadIndexes()
    {
        using var connection = Open();
        return SqlServer ? ReadSqlServerIndexes(connection) : ReadSQLiteIndexes(connection);
    }

    private List<TableIndex> ReadSQLiteIndexes(DbConnection connection)
    {
        var found = new List<(string Name, bool Unique, string Origin, bool Partial)>();
        using (var command = Command(connection, null, "PRAGMA main.index_list(" + Target + ")"))
        using (var reader = command.ExecuteReader())
            while (reader.Read()) found.Add((reader.GetString(1), Convert.ToInt32(reader.GetValue(2)) == 1, reader.GetString(3), Convert.ToInt32(reader.GetValue(4)) == 1));
        var result = new List<TableIndex>();
        foreach (var index in found.OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase))
        {
            var columns = new List<IndexColumn>();
            using var command = Command(connection, null, "PRAGMA main.index_xinfo(" + SQLiteName(index.Name) + ")");
            using var reader = command.ExecuteReader();
            while (reader.Read())
                if (Convert.ToInt32(reader.GetValue(5)) == 1)
                    columns.Add(new(reader.IsDBNull(2) ? "(expression)" : reader.GetString(2), Convert.ToInt32(reader.GetValue(3)) == 1));
            result.Add(new(index.Name, columns, index.Unique, index.Origin switch { "pk" => "PRIMARY KEY", "u" => "UNIQUE", _ => "" }, index.Partial ? "WHERE" : ""));
        }
        return result;
    }

    private List<TableIndex> ReadSqlServerIndexes(DbConnection connection)
    {
        const string sql = """
            SELECT i.name, i.is_unique, CASE WHEN i.is_primary_key=1 THEN 'PRIMARY KEY' WHEN i.is_unique_constraint=1 THEN 'UNIQUE' ELSE '' END,
                   i.type_desc, i.has_filter, c.name, ic.is_descending_key, ic.is_included_column
            FROM sys.indexes i
            JOIN sys.tables t ON t.object_id=i.object_id
            LEFT JOIN sys.index_columns ic ON ic.object_id=i.object_id AND ic.index_id=i.index_id
            LEFT JOIN sys.columns c ON c.object_id=ic.object_id AND c.column_id=ic.column_id
            WHERE SCHEMA_NAME(t.schema_id)=@schema AND t.name=@table AND i.index_id>0 AND i.is_hypothetical=0
            ORDER BY i.name, ic.is_included_column, ic.key_ordinal, ic.index_column_id
            """;
        using var command = Command(connection, null, sql, ("@schema", schema!), ("@table", table));
        using var reader = command.ExecuteReader();
        var rows = new List<(string Name, bool Unique, string Constraint, string Details, string? Column, bool Descending, bool Included)>();
        while (reader.Read())
            rows.Add((reader.GetString(0), reader.GetBoolean(1), reader.GetString(2),
                (reader.GetString(3) == "NONCLUSTERED" ? "" : reader.GetString(3)) + (reader.GetBoolean(4) ? " WHERE" : ""),
                reader.IsDBNull(5) ? null : reader.GetString(5), !reader.IsDBNull(6) && reader.GetBoolean(6), !reader.IsDBNull(7) && reader.GetBoolean(7)));
        return rows.GroupBy(r => r.Name).Select(g =>
        {
            var row = g.First();
            string included = string.Join(", ", g.Where(r => r.Included && r.Column != null).Select(r => r.Column));
            // Columnstore indexes list every column as included.
            bool allIncluded = g.All(r => r.Included);
            return new TableIndex(row.Name, g.Where(r => (allIncluded || !r.Included) && r.Column != null).Select(r => new IndexColumn(r.Column!, r.Descending)).ToArray(),
                row.Unique, row.Constraint, (row.Details + (included.Length > 0 && !allIncluded ? " INCLUDE (" + included + ")" : "")).Trim());
        }).ToList();
    }

    // Input checks. The database still has the final word on types and expressions.
    private static readonly Regex TypePattern = new(@"^[\p{L}_][\p{L}\p{N}_ ]*(\(\s*(\d+|max)\s*(,\s*\d+\s*)?\))?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly HashSet<string> NotTypeWords = new(StringComparer.OrdinalIgnoreCase)
        { "NOT", "NULL", "PRIMARY", "KEY", "UNIQUE", "CHECK", "DEFAULT", "COLLATE", "REFERENCES", "GENERATED", "AS", "CONSTRAINT", "AUTOINCREMENT", "IDENTITY" };

    private static string CheckedName(string name, string english, string chinese)
        => string.IsNullOrWhiteSpace(name) ? throw new StructureChangeException(english, chinese) : name.Trim();
    private static string CheckedType(string type)
    {
        type = type.Trim();
        if (!TypePattern.IsMatch(type) || Regex.Matches(type, @"[\p{L}_]+").Any(m => NotTypeWords.Contains(m.Value)))
            throw new StructureChangeException("Enter a data type only, for example INTEGER or nvarchar(50).", "请只填写数据类型，例如 INTEGER 或 nvarchar(50)。");
        return type;
    }
    /// <summary>Literals are used as entered. Any other expression is enclosed in parentheses.</summary>
    internal static string CheckedDefault(string value)
    {
        value = value.Trim();
        if (value.Length == 0) return "";
        List<SQLiteTableSql.Token> tokens;
        try { tokens = SQLiteTableSql.Tokenize(value); }
        catch (FormatException) { throw Invalid(); }
        int depth = 0, closedAt = -1;
        for (int i = 0; i < tokens.Count; i++)
        {
            if (tokens[i].Text == ";" || tokens[i].Text == "(" && ++depth < 0 || tokens[i].Text == ")" && --depth < 0) throw Invalid();
            if (depth == 0 && closedAt < 0) closedAt = i;
        }
        // A comment would hide the rest of the statement.
        if (depth != 0 || tokens.Count == 0 || tokens[^1].End != value.Length || tokens[0].Start != 0) throw Invalid();
        bool enclosed = tokens[0].Text == "(" && closedAt == tokens.Count - 1;
        bool signed = tokens.Count == 2 && tokens[0].Text is "+" or "-" && char.IsDigit(tokens[^1].Text[0]);
        bool literal = tokens.Count == 1 && (tokens[0].Text.EndsWith('\'') || char.IsDigit(tokens[0].Text[0])
            || new[] { "NULL", "TRUE", "FALSE", "CURRENT_DATE", "CURRENT_TIME", "CURRENT_TIMESTAMP" }.Contains(tokens[0].Text, StringComparer.OrdinalIgnoreCase));
        return enclosed || signed || literal ? value : "(" + value + ")";
        static StructureChangeException Invalid() => new("The default value is not a complete SQL expression. Enclose text in single quotes, for example 'New'.",
            "默认值不是完整的 SQL 表达式。文本需要加单引号，例如 '新建'。");
    }
    private static void RequireDefault(ColumnSpec column, string value)
    {
        if (!column.Nullable && (value.Length == 0 || value.Equals("NULL", StringComparison.OrdinalIgnoreCase)))
            throw new StructureChangeException("Enter a default value for a new required column, so that existing rows can be filled.", "新增不允许空值的字段时，请填写默认值，用来填充已有的行。");
    }

    public StructurePlan AddColumn(ColumnSpec column)
    {
        string name = CheckedName(column.Name, "Enter a column name.", "请输入字段名。"), type = CheckedType(column.Type), value = CheckedDefault(column.Default);
        RequireDefault(column, value);
        string sql = "ALTER TABLE " + Target + (SqlServer ? " ADD " : " ADD COLUMN ") + Quote(name) + " " + type
            + (column.Nullable ? SqlServer ? " NULL" : "" : " NOT NULL") + (value.Length == 0 ? "" : " DEFAULT " + value)
            // SQLite fills existing rows with the default; ask SQL Server to do the same.
            + (SqlServer && column.Nullable && value.Length > 0 ? " WITH VALUES" : "");
        return new([sql]);
    }

    public StructurePlan DropColumn(string column)
    {
        var statements = new List<string>();
        if (SqlServer && ReadSqlServerColumn(column).DefaultName is { } constraint) statements.Add("ALTER TABLE " + Target + " DROP CONSTRAINT " + Quote(constraint));
        statements.Add("ALTER TABLE " + Target + " DROP COLUMN " + Quote(column));
        return new(statements) { Destructive = true };
    }

    public StructurePlan CreateIndex(string name, IReadOnlyList<IndexColumn> columns, bool unique)
    {
        name = CheckedName(name, "Enter an index name.", "请输入索引名称。");
        if (columns.Count == 0 || columns.Any(c => string.IsNullOrWhiteSpace(c.Name))) throw new StructureChangeException("Select at least one column.", "请至少选择一个字段。");
        if (columns.DistinctBy(c => c.Name, StringComparer.OrdinalIgnoreCase).Count() != columns.Count) throw new StructureChangeException("Select each column only once.", "同一个字段只能选择一次。");
        return new(["CREATE " + (unique ? "UNIQUE " : "") + "INDEX " + Quote(name) + " ON " + Target + " ("
            + string.Join(", ", columns.Select(c => Quote(c.Name) + (c.Descending ? " DESC" : ""))) + ")"]);
    }

    public StructurePlan DropIndex(TableIndex index)
    {
        if (index.Constraint.Length > 0) throw new StructureChangeException("This index belongs to a primary key or unique constraint and cannot be removed separately.", "此索引属于主键或唯一约束，不能单独删除。");
        return new([SqlServer ? "DROP INDEX " + Quote(index.Name) + " ON " + Target : "DROP INDEX " + SQLiteName(index.Name)]);
    }

    public StructurePlan EditColumn(Column original, ColumnSpec updated)
    {
        string name = CheckedName(updated.Name, "Enter a column name.", "请输入字段名。");
        string oldType = original.DisplayType(databaseType), oldDefault = original.Default ?? "";
        bool renamed = name != original.Name;
        string? type = updated.Type.Trim() == oldType ? null : CheckedType(updated.Type);
        bool? nullable = updated.Nullable == original.IsNullable ? null : updated.Nullable;
        string? value = updated.Default.Trim() == oldDefault ? null : CheckedDefault(updated.Default);
        if (!renamed && type == null && nullable == null && value == null) throw new StructureChangeException("Nothing has changed.", "没有任何修改。");
        if ((type != null || nullable != null || value != null) && !CanRedefine(original))
            throw new StructureChangeException("Primary key, auto-generated ID and computed columns can only be renamed.", "主键、自动生成 ID 和计算列只能改名。");
        return SqlServer ? EditSqlServerColumn(original, name, type, nullable, value) : EditSQLiteColumn(original, name, type, nullable, value);
    }
    public static bool CanRedefine(Column column) => !column.IsPrimaryKey && !column.IsIdentity && column.IsComputed != true;

    private sealed record SqlServerColumn(string? DefaultName, string? Collation, string? UserType);
    private SqlServerColumn ReadSqlServerColumn(string column)
    {
        const string sql = """
            SELECT dc.name, c.collation_name, CASE WHEN ty.is_user_defined=1 AND ty.is_assembly_type=0 THEN QUOTENAME(SCHEMA_NAME(ty.schema_id))+'.'+QUOTENAME(ty.name) END
            FROM sys.columns c JOIN sys.tables t ON t.object_id=c.object_id JOIN sys.types ty ON ty.user_type_id=c.user_type_id
            LEFT JOIN sys.default_constraints dc ON dc.parent_object_id=c.object_id AND dc.parent_column_id=c.column_id
            WHERE SCHEMA_NAME(t.schema_id)=@schema AND t.name=@table AND c.name=@column
            """;
        using var connection = Open();
        using var command = Command(connection, null, sql, ("@schema", schema!), ("@table", table), ("@column", column));
        using var reader = command.ExecuteReader();
        if (!reader.Read()) throw Changed();
        string? Text(int i) => reader.IsDBNull(i) ? null : reader.GetString(i);
        return new(Text(0), Text(1), Text(2));
    }
    private static StructureChangeException Changed() => new("The table structure has changed. Refresh the objects and try again.", "表结构已发生变化，请刷新对象后重试。");

    private StructurePlan EditSqlServerColumn(Column original, string name, string? type, bool? nullable, string? value)
    {
        var statements = new List<string>();
        var current = ReadSqlServerColumn(original.Name);
        bool alter = type != null || nullable != null;
        string kept = value ?? original.Default ?? "";
        // A default constraint blocks type changes, so remove it and add it back under the same name.
        if (current.DefaultName != null && (alter || value != null)) statements.Add("ALTER TABLE " + Target + " DROP CONSTRAINT " + Quote(current.DefaultName));
        if (alter)
        {
            string newType = type ?? current.UserType ?? original.DisplayType(databaseType);
            // Without COLLATE the column silently falls back to the database collation.
            bool collate = current.Collation != null && (type != null || current.UserType == null) && Regex.IsMatch(newType, @"^\s*(n?(var)?char|n?text)\b", RegexOptions.IgnoreCase);
            statements.Add("ALTER TABLE " + Target + " ALTER COLUMN " + Quote(original.Name) + " " + newType + (collate ? " COLLATE " + current.Collation : "")
                + ((nullable ?? original.IsNullable) ? " NULL" : " NOT NULL"));
        }
        if (kept.Length > 0 && (value != null || alter && current.DefaultName != null))
            statements.Add("ALTER TABLE " + Target + " ADD " + (current.DefaultName == null ? "" : "CONSTRAINT " + Quote(current.DefaultName) + " ") + "DEFAULT " + kept + " FOR " + Quote(original.Name));
        if (name != original.Name)
            statements.Add("EXEC sys.sp_rename N" + TextValue(Target + "." + Quote(original.Name)) + ", N" + TextValue(name) + ", N'COLUMN'");
        return new(statements)
        {
            Destructive = alter || name != original.Name,
            Before = nullable == false ? (connection, transaction) => RejectNulls(connection, transaction, original.Name) : null
        };
    }

    private void RejectNulls(DbConnection connection, DbTransaction transaction, string column)
    {
        long count = Convert.ToInt64(Scalar(connection, transaction, "SELECT COUNT(*) FROM " + Target + " WHERE " + Quote(column) + " IS NULL"));
        if (count > 0) throw new StructureChangeException($"{Plural.Of(count, "row has", "rows have")} no value in {column}. Fill them before disallowing empty values.", $"字段 {column} 有 {count:N0} 行为空值，请先填写，再设为不允许空值。");
    }

    private StructurePlan EditSQLiteColumn(Column original, string name, string? type, bool? nullable, string? value)
    {
        string rename = "ALTER TABLE " + Target + " RENAME COLUMN " + Quote(original.Name) + " TO " + Quote(name);
        if (type == null && nullable == null && value == null) return new([rename]) { Destructive = true };

        // SQLite cannot alter a column definition. Rebuild the table as described at https://www.sqlite.org/lang_altertable.html
        using var connection = Open();
        string sql = Scalar(connection, null, "SELECT sql FROM main.sqlite_schema WHERE type='table' AND name=@name", ("@name", table)) as string ?? throw Changed();
        string temporary = "datapie_new_" + Guid.NewGuid().ToString("N")[..8];
        string create;
        try { create = SQLiteTableSql.Rewrite(sql, temporary, original.Name, type, nullable, value); }
        catch (Exception ex) when (ex is FormatException or NotSupportedException)
        {
            throw new StructureChangeException("This table's definition is not supported here. " + ex.Message, "暂不支持修改此表的定义。" + ex.Message);
        }
        var columns = new List<string>();
        bool rowIdAlias = false;
        using (var access = (SQLiteDbAccess)DbAccessFactory.Create(connectionString, databaseType))
            foreach (var column in access.ReadSchemaColumns(table))
            {
                rowIdAlias |= column.IsIdentity;
                if (column.IsComputed != true) columns.Add(column.Name);
            }
        string list = string.Join(", ", columns.Select(SQLiteName));
        bool withoutRowId = Convert.ToInt32(Scalar(connection, null, "SELECT wr FROM pragma_table_list WHERE schema='main' AND name=@name", ("@name", table))) == 1;
        // Keep row identifiers, because external-content search tables may refer to them.
        if (!withoutRowId && !rowIdAlias && new[] { "rowid", "_rowid_", "oid" }.FirstOrDefault(id => !columns.Contains(id, StringComparer.OrdinalIgnoreCase)) is { } rowId) list = rowId + ", " + list;
        var statements = new List<string>
        {
            create,
            "INSERT INTO " + SQLiteName(temporary) + " (" + list + ") SELECT " + list + " FROM " + Target,
            "DROP TABLE " + Target,
            "ALTER TABLE " + SQLiteName(temporary) + " RENAME TO " + Target
        };
        using (var command = Command(connection, null, "SELECT sql FROM main.sqlite_schema WHERE type IN ('index','trigger') AND tbl_name=@name COLLATE NOCASE AND sql IS NOT NULL ORDER BY type, rowid", ("@name", table)))
        using (var reader = command.ExecuteReader())
            while (reader.Read()) statements.Add(reader.GetString(0));
        if (name != original.Name) statements.Add(rename);

        object? sequence = null;
        long violations = 0;
        return new(statements)
        {
            Destructive = true, Rebuild = true, OriginalSql = sql,
            Before = (db, transaction) =>
            {
                if (nullable == false) RejectNulls(db, transaction, original.Name);
                if (type != null) RejectLossyConversion(db, transaction, original.Name, type);
                violations = Convert.ToInt64(Scalar(db, transaction, "SELECT COUNT(*) FROM pragma_foreign_key_check"));
                if (Scalar(db, transaction, "SELECT 1 FROM main.sqlite_schema WHERE name='sqlite_sequence'") != null)
                    sequence = Scalar(db, transaction, "SELECT seq FROM main.sqlite_sequence WHERE name=@name", ("@name", table));
            },
            After = (db, transaction) =>
            {
                // Without this, deleted automatic IDs could be reused.
                if (sequence != null)
                {
                    using var delete = Command(db, transaction, "DELETE FROM main.sqlite_sequence WHERE name=@name", ("@name", table));
                    delete.ExecuteNonQuery();
                    using var insert = Command(db, transaction, "INSERT INTO main.sqlite_sequence(name,seq) VALUES(@name,@seq)", ("@name", table), ("@seq", sequence));
                    insert.ExecuteNonQuery();
                }
                if (Convert.ToInt64(Scalar(db, transaction, "SELECT COUNT(*) FROM pragma_foreign_key_check")) > violations)
                    throw new StructureChangeException("The change would break a foreign key relationship.", "此修改会破坏外键关系，已撤销。");
            }
        };
    }

    /// <summary>SQLite converts stored values to the new column affinity. Reject conversions that change or mix values.</summary>
    private void RejectLossyConversion(DbConnection connection, DbTransaction transaction, string column, string type)
    {
        string upper = type.ToUpperInvariant();
        string affinity = upper.Contains("INT") ? "INTEGER" : new[] { "CHAR", "CLOB", "TEXT" }.Any(upper.Contains) ? "TEXT" : upper.Contains("BLOB") ? "BLOB"
            : new[] { "REAL", "FLOA", "DOUB" }.Any(upper.Contains) ? "REAL" : "NUMERIC";
        if (affinity is "TEXT" or "BLOB") return;
        string name = Quote(column), text = "typeof(" + name + ")='text'";
        // Numbers such as 00123 or long card numbers would lose digits.
        long changed = Convert.ToInt64(Scalar(connection, transaction, $"""
            SELECT COUNT(*) FROM {Target} WHERE {text} AND {name} NOT GLOB '*[^0-9.+-]*' AND
              ({name} GLOB '0[0-9]*' OR {name} GLOB '[+-]0[0-9]*' OR {name} GLOB '+*' OR length(replace({name},'.',''))>15)
              AND {name} NOT GLOB '*[0-9]-*'
            """)) + (affinity == "REAL" ? Convert.ToInt64(Scalar(connection, transaction, $"SELECT COUNT(*) FROM {Target} WHERE typeof({name})='integer' AND abs({name}/2)>4503599627370496")) : 0);
        if (changed > 0) throw new StructureChangeException($"{Plural.Of(changed, "value")}, such as numbers with leading zeros or more than 15 digits, would change if stored as {type}.",
            $"有 {changed:N0} 个值（例如带前导 0 或超过 15 位的编号）改为 {type} 后会变样，已取消修改。");
        if (SQLiteDbAccess.DateColumn(type) != null) { RejectUnreadableDates(connection, transaction, column, type); return; }
        if (upper.Contains("BOOL")) return;
        long mixed = Convert.ToInt64(Scalar(connection, transaction, $"SELECT COUNT(*) FROM {Target} WHERE {text} AND (trim({name})='' OR {name} GLOB '*[^0-9.eE+-]*' OR {name} GLOB '*[0-9]-*' OR {name} NOT GLOB '*[0-9]*')"));
        if (mixed > 0) throw new StructureChangeException($"{Plural.Of(mixed, "value is not a number", "values are not numbers")} and cannot be stored as {type}.", $"有 {mixed:N0} 个值不是数字，不能改为 {type}。");
    }

    // One value that SQLite cannot read as a date makes every query of the table fail.
    private void RejectUnreadableDates(DbConnection connection, DbTransaction transaction, string column, string type)
    {
        string text = SQLiteDateRepair.AsText(column), example = "";
        long count = 0;
        using (var command = Command(connection, transaction, $"SELECT {text}, COUNT(*) FROM {Target} WHERE {Quote(column)} IS NOT NULL GROUP BY 1"))
        using (var reader = command.ExecuteReader())
            while (reader.Read())
            {
                if (reader.IsDBNull(0) || SQLiteDateRepair.IsReadable(reader.GetString(0))) continue;
                if (example.Length == 0) example = reader.GetString(0);
                count += reader.GetInt64(1);
            }
        if (count > 0) throw new StructureChangeException($"{Plural.Of(count, "value is not a date", "values are not dates")} that SQLite can read, {(example.Length == 0 ? "such as empty text" : $"for example \"{example}\"")}. The table could no longer be read after changing the type to {type}. Write them like 2026-01-31 or set them to NULL first.",
            $"有 {count:N0} 个值不是 SQLite 能识别的日期，例如{(example.Length == 0 ? "空文本" : $"“{example}”")}。改为 {type} 后整张表会无法读取，已取消修改。请先把它们改成 2026-01-31 这样的写法，或设为 NULL。");
    }

    public void Execute(StructurePlan plan)
    {
        ConnectionAccess.EnsureWritable(connectionString, databaseType);
        using var connection = Open();
        if (!SqlServer)
        {
            // These settings cannot be changed inside a transaction and end with this connection.
            Run(connection, null, "PRAGMA foreign_keys=" + (plan.Rebuild ? "OFF" : "ON"));
            if (plan.Rebuild) Run(connection, null, "PRAGMA legacy_alter_table=ON");
        }
        using var transaction = connection.BeginTransaction();
        try
        {
            if (plan.OriginalSql != null && plan.OriginalSql != Scalar(connection, transaction, "SELECT sql FROM main.sqlite_schema WHERE type='table' AND name=@name", ("@name", table)) as string) throw Changed();
            plan.Before?.Invoke(connection, transaction);
            for (int i = 0; i < plan.Statements.Count; i++)
            {
                // Rename columns with the modern rules, so that indexes, triggers and views follow.
                if (plan.Rebuild && i == plan.Statements.Count - 1 && plan.Statements[i].Contains(" RENAME COLUMN ", StringComparison.Ordinal)) Run(connection, transaction, "PRAGMA legacy_alter_table=OFF");
                Run(connection, transaction, plan.Statements[i]);
            }
            plan.After?.Invoke(connection, transaction);
            transaction.Commit();
        }
        catch
        {
            try { transaction.Rollback(); } catch { /* Preserve the original failure. */ }
            throw;
        }
    }
}
