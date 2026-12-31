using DataPie.SQLite.Procedures;
using DataPieCore;
using static DataPieCore.SqlQueryBuilder;
using System.Data.Common;
using System.Collections.Generic;
using System;
using System.Linq;
using System.Data;
using System.Data.SQLite;

namespace DBUtil
{
    public partial class SQLiteDbAccess : IDbAccess
    {
        public ObjectDefinition ReadDefinition(DefinitionObject item)
        {
            if (item.Kind == "Procedure")
            {
                var script = SQLiteProcedureScripts.ReadDefinition(OpenDatabase(), item.Name);
                return DataPieCore.ConnectionAccess.IsReadOnly(ConnectionString, DatabaseTypes.SQLite) ? script with { CanEdit = false, EditRestriction = "The database connection is read-only.", ChineseEditRestriction = "此数据库连接为只读。" } : script;
            }
            if (item.Kind != "View" || item.Schema != "main") throw new ArgumentException("Unsupported definition object.");
            conn.EnsureOpen();
            string sql = conn.Scalar("SELECT sql FROM main.sqlite_schema WHERE type='view' AND name=@name", null, ("@name", item.Name)) as string ?? throw new RefusedOperationException("View no longer available. Reconnect to refresh the list.", "视图已不存在，请重新连接以刷新列表。");
            string? version = Convert.ToString(conn.Scalar("PRAGMA main.schema_version"));
            return new(sql) { CanEdit = !new SQLiteConnectionStringBuilder(ConnectionString).ReadOnly, Version = version ?? "", EditRestriction = "The database connection is read-only.", ChineseEditRestriction = "此数据库连接为只读。" };
        }

        public ObjectDefinition SaveDefinition(DefinitionObject item, ObjectDefinition original, string draft)
        {
            DataPieCore.ConnectionAccess.EnsureWritable(ConnectionString, DatabaseTypes.SQLite);
            DataPieCore.SQLiteDefinitionValidator.Prepare(item, draft);
            if (item.Kind == "Procedure") return SQLiteProcedureScripts.SaveDefinition(OpenDatabase(), item.Name, original, draft);
            conn.EnsureOpen();
            // Serializable takes the write reservation before the conflict check.
            using var transaction = conn.BeginTransaction(IsolationLevel.Serializable);
            var current = ReadDefinition(item);
            if (!current.CanEdit || original.Sql != current.Sql || original.Version != current.Version)
                throw new RefusedOperationException("The definition changed or is read-only. Reopen it before editing.", "定义已被修改或为只读，请重新打开后再编辑。");
            var triggers = conn.Rows("SELECT sql FROM main.sqlite_schema WHERE type='trigger' AND tbl_name=@name ORDER BY name", row => row.GetString(0), transaction, ("@name", item.Name));
            string quoted = SQLiteName(item.Name);
            List<string> Columns() => conn.Rows("PRAGMA main.table_info(" + quoted + ")", row => row.GetString(1), transaction);
            var originalColumns = Columns();
            // EXPLAIN checks references without evaluating the view.
            void CheckView(string view) => conn.Rows("EXPLAIN SELECT * FROM main." + SQLiteName(view), _ => 0, transaction);
            var validViews = new List<string>();
            foreach (string view in conn.Rows("SELECT name FROM main.sqlite_schema WHERE type='view'", row => row.GetString(0), transaction))
            {
                try { CheckView(view); validViews.Add(view); }
                catch (DbException) { /* Existing invalid views must not block unrelated repairs. */ }
            }
            conn.Execute("DROP VIEW main." + quoted, transaction);
            conn.Execute(draft, transaction);
            if (triggers.Count > 0 && !originalColumns.SequenceEqual(Columns(), StringComparer.OrdinalIgnoreCase))
                throw new RefusedOperationException("This view has triggers. Keep its column names and order unchanged when editing.", "此视图带有触发器，编辑时请保持列名和顺序不变。");
            foreach (string trigger in triggers) conn.Execute(trigger, transaction);
            CheckView(item.Name);
            foreach (string view in validViews) CheckView(view);
            var saved = ReadDefinition(item);
            transaction.Commit();
            return saved;
        }

        public void CreateDefinition(DefinitionObject item, string body, CopiedDefinition? copied = null)
        {
            DataPieCore.ConnectionAccess.EnsureWritable(ConnectionString, DatabaseTypes.SQLite);
            string sql = NewDefinition.Prepare(item, DatabaseTypes.SQLite, body, copied);
            if (item.Kind == "Procedure")
            {
                SQLiteProcedureScripts.Create(OpenDatabase(), item.Name, body);
                return;
            }
            conn.EnsureOpen();
            using var transaction = conn.BeginTransaction(IsolationLevel.Serializable);
            if (conn.Scalar("SELECT 1 FROM main.sqlite_schema WHERE name=@name COLLATE NOCASE", transaction, ("@name", item.Name)) != null)
                throw new RefusedOperationException($"{item.Name} already exists. Choose another name.", $"{item.Name} 已存在，请换一个名称。");
            conn.Execute(sql, transaction);
            // SQLite accepts missing tables and columns. EXPLAIN finds them without reading rows.
            conn.Rows("EXPLAIN SELECT * FROM main." + SQLiteName(item.Name), _ => 0, transaction);
            var columns = conn.Rows("PRAGMA main.table_info(" + SQLiteName(item.Name) + ")", row => row.GetString(1), transaction);
            // It also renames the second of two equal columns to Name:1.
            foreach (string column in columns)
                if (column.LastIndexOf(':') is > 0 and var colon && int.TryParse(column[(colon + 1)..], out _) && columns.Contains(column[..colon], StringComparer.OrdinalIgnoreCase))
                    throw new InvalidInputException($"The query returns two columns named {column[..colon]}. Give one of them another name with AS.", $"查询中有两列都叫 {column[..colon]}，请用 AS 给其中一列改名。");
            transaction.Commit();
        }

        public DefinitionUses ReadUses(DefinitionObject item)
        {
            // Nothing in the database can call procedures, and they have no triggers.
            if (item.Kind == "Procedure") return new([], []);
            return ReadUses(item.Name);
        }

        public DefinitionUses ReadUses(TableStruct table, ColumnChange? change = null) => change == null ? ReadUses(table.Name)
            : new(ReadUsers(table.Name).Where(user => !(change.RenameOnly && user.Kind != "procedure") && change.MayAffect(user.Sql)).Select(user => user.Name).ToList(), []);

        private DefinitionUses ReadUses(string name)
        {
            var users = ReadUsers(name);
            return new(users.Where(user => !user.Own).Select(user => user.Name).ToList(), users.Where(user => user.Own).Select(user => user.Name).ToList());
        }

        /// <summary>The objects that seem to use a table or view. Its own triggers are marked.</summary>
        private List<(string Name, string Sql, string Kind, bool Own)> ReadUsers(string name)
        {
            conn.EnsureOpen();
            // SQLite keeps no list of dependencies, so the text is searched.
            return conn.Rows("SELECT name, sql, type, type='trigger' AND tbl_name=@name COLLATE NOCASE FROM main.sqlite_schema WHERE type='trigger' OR type='view' AND name<>@name COLLATE NOCASE ORDER BY name",
                    row => (Name: row.GetString(0), Sql: row.GetString(1), Kind: row.GetString(2), Own: Convert.ToInt32(row.GetValue(3)) == 1), null, ("@name", name))
                .Concat(SQLiteProcedureScripts.ReadAll(OpenDatabase()).Select(procedure => (procedure.Name, Sql: procedure.Definition, Kind: "procedure", Own: false)))
                .Where(user => user.Own || SQLiteDefinitionValidator.Mentions(user.Sql, name)).ToList();
        }

        /// <summary>Compiles all procedures without running them. Returns their number and those that would fail, for example because a table is gone.</summary>
        public (int Count, IReadOnlyList<(string Name, Exception Error)> Problems) CheckProcedures()
        {
            var procedures = SQLiteProcedureScripts.ReadAll(OpenDatabase());
            var problems = new List<(string, Exception)>();
            foreach (var procedure in procedures)
                try { ProcedureStorage.Check(OpenDatabase(), procedure, SQLiteProcedureScripts.Parse); }
                catch (Exception ex) when (ex is DbException or InvalidInputException) { problems.Add((procedure.Name, ex)); }
            return (procedures.Count, problems);
        }

        public void DropDefinition(DefinitionObject item, string sql)
        {
            DataPieCore.ConnectionAccess.EnsureWritable(ConnectionString, DatabaseTypes.SQLite);
            if (item.Kind == "Procedure")
            {
                SQLiteProcedureScripts.Delete(OpenDatabase(), item.Name, sql);
                return;
            }
            conn.EnsureOpen();
            using var transaction = conn.BeginTransaction(IsolationLevel.Serializable);
            if (ReadDefinition(item).Sql != sql) throw new RefusedOperationException("The definition changed meanwhile. Nothing was deleted; check it again first.", "定义刚刚被修改过，没有删除。请重新查看后再决定。");
            conn.Execute("DROP VIEW main." + SQLiteName(item.Name), transaction);
            transaction.Commit();
        }

        public DbSchema ShowDbSchema()
        {
            conn.EnsureOpen();
            var tables = new List<TableStruct>();
            var objects = new List<DefinitionObject>();
            foreach (var (name, type) in conn.Rows("SELECT name, type FROM main.sqlite_master WHERE type IN ('table','view') AND name NOT GLOB 'sqlite_*'", row => (row.GetString(0), row.GetString(1))))
            {
                if (ProcedureStorage.IsInternal(OpenDatabase(), name)) continue;
                if (type == "table") tables.Add(new TableStruct { Name = name });
                else objects.Add(new("View", "main", name));
            }
            int files = SQLiteProcedureScripts.InFiles(OpenDatabase(), out var procedures);
            objects.AddRange(procedures.Select(procedure => new DefinitionObject("Procedure", "", procedure.Name) { HasParameters = procedure.HasParameters }));
            return new DbSchema { Name = conn.Database, Tables = tables, DefinitionObjects = objects, ProceduresInFiles = files, DeletedProcedures = ProcedureStorage.CountDeleted(OpenDatabase()) };
        }

        internal TableStruct? ReadTable(string name)
        {
            using var connection = SQLiteConnections.Create(ConnectionString);
            connection.Open();
            return connection.Scalar("SELECT 1 FROM main.sqlite_master WHERE type = 'table' AND name = @name", null, ("@name", name)) == null ? null : new TableStruct { Name = name, Columns = ReadSchemaColumns(connection, name) };
        }

        /// <summary>Saves the procedures that DataPie 3.1 wrote beside the database. Returns how many were saved, and how many cannot be used.</summary>
        public (int Saved, int Skipped) SaveProcedureFiles()
        {
            DataPieCore.ConnectionAccess.EnsureWritable(ConnectionString, DatabaseTypes.SQLite);
            return SQLiteProcedureScripts.ImportFiles(OpenDatabase());
        }

        /// <summary>The last definition of each deleted procedure.</summary>
        public List<SQLiteProcedureVersion> ReadDeletedProcedures() => ProcedureStorage.ReadDeleted(OpenDatabase());

        /// <summary>Saves a deleted procedure again.</summary>
        public void RestoreProcedure(SQLiteProcedureVersion version)
        {
            DataPieCore.ConnectionAccess.EnsureWritable(ConnectionString, DatabaseTypes.SQLite);
            ProcedureStorage.Restore(OpenDatabase(), version.Id);
        }

        private DbConnection OpenDatabase()
        {
            conn.EnsureOpen();
            return (DbConnection)conn;
        }

        /// <summary>The procedures of this database. Views and other procedures cannot call them.</summary>
        public List<Proc> GetProcs() => SQLiteProcedureScripts.List(OpenDatabase());

        public List<Column> ReadSchemaColumns(string tableName)
        {
            using var connection = SQLiteConnections.Create(ConnectionString);
            connection.Open();
            return ReadSchemaColumns(connection, tableName);
        }

        internal static List<Column> ReadSchemaColumns(IDbConnection connection, string tableName, IDbTransaction? transaction = null)
        {
            // Hidden columns of virtual tables cannot be queried like fields.
            var columns = connection.Rows("PRAGMA main.table_xinfo(" + SQLiteName(tableName) + ")", row => (Hidden: Convert.ToInt32(row[6]), Column: new Column
            {
                Name = row.GetString(1), Type = row.GetString(2),
                IsNullable = Convert.ToInt32(row[3]) == 0,
                Default = row.IsDBNull(4) ? "" : row[4].ToString(),
                IsPrimaryKey = Convert.ToInt32(row[5]) > 0,
                IsComputed = Convert.ToInt32(row[6]) is 2 or 3
            }), transaction).Where(found => found.Hidden != 1).Select(found => found.Column).ToList();
            // An INTEGER key without an index of its own is the row number.
            if (columns.Where(column => column.IsPrimaryKey).ToArray() is [var key] && key.Type.Equals("INTEGER", StringComparison.OrdinalIgnoreCase)
                && !connection.Rows("PRAGMA main.index_list(" + SQLiteName(tableName) + ")", row => row.GetString(3), transaction).Contains("pk"))
            {
                key.IsIdentity = true;
                key.IsNullable = false;
            }
            return columns;
        }
    }
}
