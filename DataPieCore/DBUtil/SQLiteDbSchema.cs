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
                var script = DataPieCore.SQLiteProcedureScripts.ReadDefinition(ConnectionString, item.Name);
                return DataPieCore.ConnectionAccess.IsReadOnly(ConnectionString, DatabaseTypes.SQLite) ? script with { CanEdit = false, EditRestriction = "The database connection is read-only.", ChineseEditRestriction = "此数据库连接为只读。" } : script;
            }
            if (item.Kind != "View" || item.Schema != "main") throw new ArgumentException("Unsupported definition object.");
            conn.EnsureOpen();
            string sql = conn.Scalar("SELECT sql FROM main.sqlite_schema WHERE type='view' AND name=@name", null, ("@name", item.Name)) as string ?? throw new RefusedOperationException("View no longer available. Reconnect to refresh the list.", "视图已不存在，请重新连接以刷新列表。");
            string version = Convert.ToString(conn.Scalar("PRAGMA main.schema_version"));
            return new(sql) { CanEdit = !new SQLiteConnectionStringBuilder(ConnectionString).ReadOnly, Version = version, EditRestriction = "The database connection is read-only.", ChineseEditRestriction = "此数据库连接为只读。" };
        }

        public ObjectDefinition SaveDefinition(DefinitionObject item, ObjectDefinition original, string draft)
        {
            DataPieCore.ConnectionAccess.EnsureWritable(ConnectionString, DatabaseTypes.SQLite);
            DataPieCore.SQLiteDefinitionValidator.Prepare(item, draft);
            if (item.Kind == "Procedure") return DataPieCore.SQLiteProcedureScripts.SaveDefinition(ConnectionString, item.Name, original, draft);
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

        public DbSchema ShowDbSchema()
        {
            conn.EnsureOpen();
            var tables = new List<TableStruct>();
            var objects = new List<DefinitionObject>();
            foreach (var (name, type) in conn.Rows("SELECT name, type FROM main.sqlite_master WHERE type IN ('table','view') AND name NOT GLOB 'sqlite_*'", row => (row.GetString(0), row.GetString(1))))
            {
                if (type == "table") tables.Add(new TableStruct { Name = name, ColumnsLoaded = false });
                else objects.Add(new("View", "main", name));
            }
            objects.AddRange(GetProcs().Select(procedure => new DefinitionObject("Procedure", "", procedure.Name) { HasParameters = procedure.HasParameters }));
            return new DbSchema { Name = conn.Database, Tables = tables, DefinitionObjects = objects };
        }

        internal TableStruct ReadTable(string name)
        {
            using var connection = SQLiteConnections.Create(ConnectionString);
            connection.Open();
            return connection.Scalar("SELECT 1 FROM main.sqlite_master WHERE type = 'table' AND name = @name", null, ("@name", name)) == null ? null : new TableStruct { Name = name, Columns = ReadSchemaColumns(connection, name) };
        }

        /// <summary>The scripts of converted procedures beside the file.</summary>
        public List<Proc> GetProcs() => SQLiteProcedureScripts.List(ConnectionString);

        public List<Column> ReadSchemaColumns(string tableName)
        {
            using var connection = SQLiteConnections.Create(ConnectionString);
            connection.Open();
            return ReadSchemaColumns(connection, tableName);
        }

        private static List<Column> ReadSchemaColumns(IDbConnection connection, string tableName, IDbTransaction transaction = null)
        {
            // Hidden columns of virtual tables cannot be queried like fields.
            var columns = connection.Rows("PRAGMA main.table_xinfo(" + SQLiteName(tableName) + ")", row => (Hidden: Convert.ToInt32(row[6]), Column: new Column
            {
                Name = row.GetString(1), Type = row.GetString(2),
                IsNullable = Convert.ToInt32(row[3]) == 0,
                Default = row.IsDBNull(4) ? "" : row[4].ToString(), DefaultLoaded = true,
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
