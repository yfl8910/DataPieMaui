using System.Data;
using System.Data.Common;
using System.Globalization;

namespace DataPie.SQLite.Procedures;

/// <summary>Keeps procedures in two tables of the database, so that they are copied and backed up with it. The tables are created by the first change.</summary>
internal static class ProcedureStorage
{
    internal const string Table = "_datapie_procedures", History = "_datapie_procedure_history";
    /// <summary>How many earlier definitions are kept for each procedure.</summary>
    internal const int KeptDefinitions = 10;
    internal const int Format = 2;
    private static readonly string[] Columns = ["name", "definition", "note", "source", "modified_at", "format"], HistoryColumns = ["id", "name", "definition", "replaced_at"];

    internal sealed record Stored(string Name, string Definition, string? Note, string? Source, DateTime ModifiedAt, long Format);

    /// <summary>Whether this is one of the two internal tables. A table of the user with such a name has other columns.</summary>
    internal static bool IsInternal(DbConnection db, string table, DbTransaction? transaction = null)
        => table.Equals(Table, StringComparison.OrdinalIgnoreCase) ? HasColumns(db, Table, Columns, transaction) == true
            : table.Equals(History, StringComparison.OrdinalIgnoreCase) && HasColumns(db, History, HistoryColumns, transaction) == true;

    internal static bool IsReserved(string table)
        => table.Equals(Table, StringComparison.OrdinalIgnoreCase) || table.Equals(History, StringComparison.OrdinalIgnoreCase);

    internal static List<Stored> Read(DbConnection db, DbTransaction? transaction = null, string? name = null)
    {
        var result = new List<Stored>();
        if (HasColumns(db, Table, Columns, transaction) != true) return result;
        using var command = Command(db, transaction, $"SELECT name, definition, note, source, modified_at, format FROM main.{Table}"
            + (name == null ? " ORDER BY name" : " WHERE name = @name"), name == null ? [] : [("@name", name)]);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            string? Text(int column) => reader.IsDBNull(column) ? null : reader.GetString(column);
            result.Add(new(reader.GetString(0), Text(1) ?? "", Text(2), Text(3), Time(Text(4)), reader.GetInt64(5)));
        }
        return result;
    }

    internal static Stored Find(DbConnection db, string name, DbTransaction? transaction = null)
    {
        ArgumentNullException.ThrowIfNull(name);
        return Known(Read(db, transaction, name).SingleOrDefault() ?? throw new ProcedureNotFoundException(name));
    }

    internal static Stored Known(Stored found) => found.Format is >= 1 and <= Format ? found
        : throw new InvalidInputException($"{found.Name} was saved by a newer version of DataPie. Update to use it.", $"{found.Name} 由更新版本的 DataPie 保存，请升级后再使用。");

    /// <summary>Checks saved procedures against the tables that exist now. Returns those that would fail.</summary>
    internal static List<SQLiteProcedureProblem> Check(DbConnection db, IEnumerable<Stored> procedures, Func<string, ProcedureRuntime.Script> parse, DbTransaction? transaction = null)
    {
        var problems = new List<SQLiteProcedureProblem>();
        foreach (var procedure in procedures)
            try { Check(db, parse(Known(procedure).Definition), transaction); }
            catch (Exception ex) when (ex is DbException or InvalidInputException) { problems.Add(new(procedure.Name, ex)); }
        return problems;
    }

    internal static void Create(DbConnection db, string name, string definition, DbTransaction? transaction = null) => Write(db, transaction, inside =>
    {
        CheckName(name);
        CreateTables(db, inside);
        if (Read(db, inside, name).Count > 0) throw Exists(name);
        var script = ProcedureRuntime.ParseText(definition);
        Check(db, script, inside);
        Insert(db, inside, name, definition, Note(script), null, script.MinimumFormat);
    });

    /// <summary>Saves converted procedures in a new database. Their names may be longer than those of new ones.
    /// The tables are created in any case. Otherwise, old files beside the database would be taken for its procedures.</summary>
    internal static void Save(DbConnection db, IEnumerable<Stored> procedures, DbTransaction? transaction = null) => Write(db, transaction, inside =>
    {
        CreateTables(db, inside);
        foreach (var procedure in procedures)
            Insert(db, inside, procedure.Name, procedure.Definition, procedure.Note, procedure.Source,
                ProcedureRuntime.ParseText(procedure.Definition).MinimumFormat);
    });

    /// <summary>Whether this database keeps its procedures itself. Otherwise, there may be files of DataPie 3.1.</summary>
    internal static bool Exists(DbConnection db, DbTransaction? transaction = null) => HasColumns(db, Table, Columns, transaction) == true;

    /// <summary>Saves the procedures of DataPie 3.1 in the database, unless it already keeps its own. Returns how many were saved, and how many cannot be used.</summary>
    internal static (int Saved, int Skipped) Import(DbConnection db, string database, DbTransaction? transaction = null)
    {
        (int Saved, int Skipped) result = default;
        Write(db, transaction, inside =>
        {
            if (Exists(db, inside)) return;
            var (found, skipped) = ProcedureFiles.Read(database);
            if (found.Count > 0) Save(db, found, inside);
            result = (found.Count, skipped);
        });
        return result;
    }

    internal static void Alter(DbConnection db, string name, string definition, string? expected = null, DbTransaction? transaction = null) => Write(db, transaction, inside =>
    {
        var current = Expect(db, inside, name, expected);
        var script = ProcedureRuntime.ParseText(definition);
        Check(db, script, inside);
        if (current.Definition == definition) return;
        Keep(db, inside, current);
        // The explanation of what was not converted goes when these parts are gone.
        Execute(db, inside, $"UPDATE main.{Table} SET definition = @definition, note = @note, modified_at = @now, format = {script.MinimumFormat} WHERE name = @name",
            ("@definition", definition), ("@note", script.Metadata.Warnings.Count > 0 ? current.Note ?? Note(script) : null), ("@now", Now()), ("@name", name));
    });

    private static string? Note(ProcedureRuntime.Script script) => script.Metadata.Warnings.Count > 0 ? string.Join(" | ", script.Metadata.Warnings) : null;

    internal static void Install(DbConnection db, DbTransaction tx, string name, ProcedureImportItem item, bool replace)
    {
        var script = ProcedureRuntime.ParseText(item.Definition);
        Check(db, script, tx);
        if (replace)
        {
            Keep(db, tx, Expect(db, tx, name, item.CurrentDefinition));
            Execute(db, tx, $"DELETE FROM main.{Table} WHERE name = @name", ("@name", name));
        }
        else CreateTables(db, tx);
        Insert(db, tx, name, item.Definition, item.Note ?? Note(script), item.Source, script.MinimumFormat);
    }

    internal static void Drop(DbConnection db, string name, string? expected = null, DbTransaction? transaction = null) => Write(db, transaction, inside =>
    {
        Keep(db, inside, Expect(db, inside, name, expected));
        Execute(db, inside, $"DELETE FROM main.{Table} WHERE name = @name", ("@name", name));
    });

    /// <summary>The earlier definitions move with the procedure.</summary>
    internal static void Rename(DbConnection db, string name, string newName, DbTransaction? transaction = null, string? expected = null) => Write(db, transaction, inside =>
    {
        CheckName(newName);
        var current = Expect(db, inside, name, expected);
        // Only the case of the letters may change.
        if (Read(db, inside, newName).Any(other => other.Name != current.Name)) throw Exists(newName);
        Execute(db, inside, $"UPDATE main.{Table} SET name = @new WHERE name = @name", ("@new", newName), ("@name", name));
        if (HasColumns(db, History, HistoryColumns, inside) != true) return;
        Execute(db, inside, $"UPDATE main.{History} SET name = @new WHERE name = @name", ("@new", newName), ("@name", name));
        Trim(db, inside, newName);
    });

    private static InvalidInputException Exists(string name) => new($"{name} already exists. Choose another name.", $"{name} 已存在，请换一个名称。") { Code = "DP3002", ProcedureName = name };

    /// <summary>The earlier definitions of one procedure or of all, the latest first.</summary>
    internal static List<SQLiteProcedureVersion> ReadHistory(DbConnection db, DbTransaction? transaction = null, string? name = null, long? id = null)
    {
        var result = new List<SQLiteProcedureVersion>();
        if (HasColumns(db, History, HistoryColumns, transaction) != true) return result;
        string filter = id != null ? " WHERE id = @id" : name != null ? " WHERE name = @name" : "";
        using var command = Command(db, transaction, $"SELECT id, name, definition, replaced_at FROM main.{History}{filter} ORDER BY id DESC",
            id != null ? [("@id", id)] : name != null ? [("@name", name)] : []);
        using var reader = command.ExecuteReader();
        while (reader.Read()) result.Add(new(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), Time(reader.GetString(3))));
        return result;
    }

    /// <summary>The last definition of each deleted procedure, the latest first.</summary>
    internal static List<SQLiteProcedureVersion> ReadDeleted(DbConnection db)
    {
        var known = Read(db).Select(stored => stored.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return ReadHistory(db).Where(version => known.Add(version.Name)).ToList();
    }

    internal static int CountDeleted(DbConnection db)
    {
        if (!Exists(db) || HasColumns(db, History, HistoryColumns, null) != true) return 0;
        using var command = Command(db, null, $"SELECT COUNT(DISTINCT name) FROM main.{History} WHERE name NOT IN (SELECT name FROM main.{Table})");
        return Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    /// <summary>Saves an earlier definition again. Returns the name of the procedure.</summary>
    internal static string Restore(DbConnection db, long id, string? expected = null, DbTransaction? transaction = null,
        SQLiteProcedureVersion? preview = null)
    {
        string name = "";
        Write(db, transaction, inside =>
        {
            var version = ReadHistory(db, inside, id: id).SingleOrDefault() ?? throw new InvalidInputException("This earlier definition is no longer kept.", "这份旧内容已不再保留。");
            name = version.Name;
            CreateTables(db, inside);
            var current = Read(db, inside, name).SingleOrDefault();
            if (preview != null && (preview != version || current?.Definition != expected) || current == null && expected != null)
                throw new InvalidInputException("The restore target changed. Preview it again.", "恢复目标已变化，请重新预览。")
                    { Code = "DP3003", ProcedureName = name };
            if (current != null) { Alter(db, name, version.Definition, expected, inside); return; }
            var script = ProcedureRuntime.ParseText(version.Definition);
            Check(db, script, inside);
            Insert(db, inside, name, version.Definition, Note(script), null, script.MinimumFormat);
        });
        return name;
    }

    /// <summary>EXPLAIN compiles the statements without running them, and finds missing tables and columns.</summary>
    internal static void Check(DbConnection db, ProcedureRuntime.Script script, DbTransaction? transaction)
    {
        ProcedureRuntime.CheckVariables(script);
        var variables = script.Metadata.Parameters.Concat(script.Metadata.Locals).Select(p => (p.Name, (object?)null)).ToArray();
        foreach (var step in script.Steps.Where(step => step.Sql != null))
            try
            {
                using var command = Command(db, transaction, "EXPLAIN " + step.Sql, variables);
                using var reader = command.ExecuteReader();
                while (reader.Read()) { }
            }
            catch (DbException ex) { throw ProcedureRuntime.At(script, step, ex); }
    }

    internal static void CheckName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new InvalidInputException("Enter a name.", "请输入名称。");
        if (name.Length > 128) throw new InvalidInputException("The name can have up to 128 characters.", "名称最多 128 个字符。");
        if (name.Any(char.IsControl)) throw new InvalidInputException("The name contains a line break or another control character.", "名称中有换行等控制字符。");
    }

    private static Stored Expect(DbConnection db, DbTransaction transaction, string name, string? expected)
    {
        var current = Find(db, name, transaction);
        return expected == null || current.Definition == expected ? current
            : throw new InvalidInputException("The definition changed meanwhile. Nothing was saved; open it again first.", "定义刚刚被修改过，没有保存。请重新打开后再操作。") { Code = "DP3003", ProcedureName = name };
    }

    private static void CreateTables(DbConnection db, DbTransaction transaction)
    {
        foreach (var (table, columns, sql) in new[]
        {
            (Table, Columns, "name TEXT NOT NULL COLLATE NOCASE PRIMARY KEY, definition TEXT NOT NULL, note TEXT, source TEXT, modified_at TEXT NOT NULL, format INTEGER NOT NULL DEFAULT 1"),
            (History, HistoryColumns, "id INTEGER PRIMARY KEY, name TEXT NOT NULL COLLATE NOCASE, definition TEXT NOT NULL, replaced_at TEXT NOT NULL")
        })
            switch (HasColumns(db, table, columns, transaction))
            {
                case null: Execute(db, transaction, $"CREATE TABLE main.{table} ({sql})"); break;
                case false: throw new InvalidInputException($"The table {table} already exists with other columns, so procedures cannot be saved. Rename it first.", $"已有名为 {table} 的其他表，无法保存存储过程。请先给它改名。");
            }
    }

    private static void Insert(DbConnection db, DbTransaction transaction, string name, string definition, string? note, string? source, int format)
        => Execute(db, transaction, $"INSERT INTO main.{Table}(name, definition, note, source, modified_at, format) VALUES(@name, @definition, @note, @source, @now, {format})",
            ("@name", name), ("@definition", definition), ("@note", note), ("@source", source), ("@now", Now()));

    private static void Keep(DbConnection db, DbTransaction transaction, Stored earlier)
    {
        CreateTables(db, transaction);
        Execute(db, transaction, $"CREATE INDEX IF NOT EXISTS main._datapie_history_name_id ON {History}(name, id DESC)");
        // Going back and forth between two definitions must not push out the others.
        Execute(db, transaction, $"DELETE FROM main.{History} WHERE name = @name AND definition = @definition", ("@name", earlier.Name), ("@definition", earlier.Definition));
        Execute(db, transaction, $"INSERT INTO main.{History}(name, definition, replaced_at) VALUES(@name, @definition, @now)",
            ("@name", earlier.Name), ("@definition", earlier.Definition), ("@now", Now()));
        Trim(db, transaction, earlier.Name);
    }

    private static void Trim(DbConnection db, DbTransaction transaction, string name)
        => Execute(db, transaction, $"DELETE FROM main.{History} WHERE name = @name AND id NOT IN (SELECT id FROM main.{History} WHERE name = @name ORDER BY id DESC LIMIT {KeptDefinitions})", ("@name", name));

    private static string Now() => DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    private static DateTime Time(string? text)
        => DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var time) ? time : default;

    /// <summary>Null if there is no such table, false if it has other columns.</summary>
    private static bool? HasColumns(DbConnection db, string table, string[] expected, DbTransaction? transaction)
    {
        if (db.State != ConnectionState.Open) throw new InvalidOperationException("Open the SQLite connection first.");
        using var command = Command(db, transaction, $"PRAGMA main.table_info({table})");
        using var reader = command.ExecuteReader();
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (reader.Read()) found.Add(reader.GetString(1));
        return found.Count == 0 ? null : found.SetEquals(expected);
    }

    internal static void Write(DbConnection db, DbTransaction? transaction, Action<DbTransaction> change)
    {
        ArgumentNullException.ThrowIfNull(db);
        if (db.State != ConnectionState.Open) throw new InvalidOperationException("Open the SQLite connection first.");
        if (transaction != null && transaction.Connection != db) throw new ArgumentException("The transaction must belong to this connection.", nameof(transaction));
        if (transaction != null) { ProcedureRuntime.Undoable(db, transaction, false, inside => { change(inside!); return true; }); return; }
        // Both providers reserve the database for writing here, before anything is compared.
        using var owned = db.BeginTransaction(IsolationLevel.Serializable);
        change(owned);
        owned.Commit();
    }

    private static DbCommand Command(DbConnection db, DbTransaction? transaction, string sql, params (string Name, object? Value)[] values)
    {
        var command = db.CreateCommand();
        command.CommandText = sql;
        command.Transaction = transaction;
        foreach (var (name, value) in values)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = name;
            parameter.Value = value ?? DBNull.Value;
            command.Parameters.Add(parameter);
        }
        return command;
    }

    private static void Execute(DbConnection db, DbTransaction transaction, string sql, params (string Name, object? Value)[] values)
    {
        using var command = Command(db, transaction, sql, values);
        command.ExecuteNonQuery();
    }
}
