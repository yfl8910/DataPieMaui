using DataPieCore;
using System;
using System.Collections.Generic;
using System.Data;
using Microsoft.Data.SqlClient;
using System.Linq;

namespace DBUtil
{
    public partial class SqlServerDbAccess : IDbAccess, IDefinitionReader
    {
        private IReadOnlyList<DefinitionObject> ListDefinitionObjects()
        {
            using var reader = GetDataReader("SELECT CASE o.type WHEN 'V' THEN 'View' ELSE 'Procedure' END, s.name, o.name, o.object_id, CASE WHEN o.type IN ('P','PC') AND EXISTS (SELECT 1 FROM sys.parameters p WHERE p.object_id=o.object_id AND p.parameter_id>0) THEN 1 ELSE 0 END FROM sys.objects o JOIN sys.schemas s ON s.schema_id=o.schema_id WHERE o.type IN ('V','P','PC') AND o.is_ms_shipped=0 ORDER BY s.name,o.name");
            var items = new List<DefinitionObject>();
            while (reader.Read()) items.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetInt32(3)) { HasParameters = reader.GetInt32(4) == 1 });
            return items;
        }

        public ObjectDefinition ReadDefinition(DefinitionObject item) => ReadDefinition(item, null);

        private ObjectDefinition ReadDefinition(DefinitionObject item, IDbTransaction transaction)
        {
            if (item.Kind is not ("View" or "Procedure")) throw new ArgumentException("Only views and procedures have definitions.");
            if (conn.State != ConnectionState.Open) conn.Open();
            using var command = conn.CreateCommand();
            command.Transaction = transaction;
            command.CommandTimeout = 30;
            command.CommandText = """
                SELECT m.definition, CONVERT(int,OBJECTPROPERTYEX(o.object_id,'IsEncrypted')), o.type,
                       m.uses_quoted_identifier,m.uses_ansi_nulls,o.create_date,o.modify_date,
                       HAS_PERMS_BY_NAME(QUOTENAME(s.name)+'.'+QUOTENAME(o.name),'OBJECT','ALTER'),
                       CASE WHEN EXISTS(SELECT 1 FROM sys.indexes i WHERE i.object_id=o.object_id AND i.index_id>0) THEN 1 ELSE 0 END,
                       CASE WHEN EXISTS(SELECT 1 FROM sys.crypt_properties c WHERE c.class=1 AND c.major_id=o.object_id) THEN 1 ELSE 0 END,
                       m.uses_native_compilation
                FROM sys.objects o JOIN sys.schemas s ON s.schema_id=o.schema_id
                LEFT JOIN sys.sql_modules m ON m.object_id=o.object_id
                WHERE o.object_id=@id AND s.name=@schema AND o.name=@name
                  AND ((@kind='View' AND o.type='V') OR (@kind='Procedure' AND o.type IN ('P','PC')))
                """;
            foreach (var entry in new (string Name, object Value)[] { ("@id", item.Id), ("@schema", item.Schema), ("@name", item.Name), ("@kind", item.Kind) })
            {
                var parameter = command.CreateParameter(); parameter.ParameterName = entry.Name; parameter.Value = entry.Value; command.Parameters.Add(parameter);
            }
            using var reader = command.ExecuteReader();
            if (!reader.Read()) throw new RefusedOperationException("Object no longer available. Reconnect to refresh the list or check permissions.", "对象已不存在或没有权限。请重新连接以刷新列表，或检查权限。");
            bool Flag(int column) => !reader.IsDBNull(column) && Convert.ToInt32(reader[column]) == 1;
            string sql = reader.IsDBNull(0) ? "" : reader.GetString(0);
            (string restriction, string chinese) = DataPieCore.ConnectionAccess.IsReadOnly(ConnectionString, DatabaseTypes.SqlServer) && sql.Length > 0 ? ("The database connection is read-only.", "此数据库连接为只读。") : sql.Length == 0 ? (Flag(1) ? ("The definition is encrypted.", "定义已加密，无法查看。") : reader.GetString(2).Trim() == "PC" ? ("CLR procedures do not have a T-SQL definition.", "CLR 存储过程没有 T-SQL 定义。") : ("Definition unavailable. Check VIEW DEFINITION permission.", "无法读取定义，请检查 VIEW DEFINITION 权限。")) :
                !Flag(7) ? ("ALTER permission is required to edit this object.", "编辑此对象需要 ALTER 权限。") :
                Flag(8) ? ("Indexed views are read-only here: ALTER VIEW would remove their indexes.", "索引视图不能在此编辑：ALTER VIEW 会删除其索引。") :
                Flag(9) ? ("Signed modules are read-only here: altering them removes their signatures.", "已签名的对象不能在此编辑：修改会删除其签名。") :
                Flag(10) ? ("Natively compiled modules are read-only here.", "本机编译的对象不能在此编辑。") : ("", "");
            return new ObjectDefinition(sql, sql.Length == 0 ? restriction : "")
            {
                CanEdit = restriction.Length == 0, EditRestriction = restriction, ChineseEditRestriction = chinese,
                QuotedIdentifier = Flag(3), AnsiNulls = Flag(4),
                Version = reader.GetDateTime(5).Ticks + ":" + reader.GetDateTime(6).Ticks
            };
        }

        public ObjectDefinition SaveDefinition(DefinitionObject item, ObjectDefinition original, string draft)
        {
            DataPieCore.ConnectionAccess.EnsureWritable(ConnectionString, DatabaseTypes.SqlServer);
            if (!original.CanEdit) throw new RefusedOperationException("This definition is read-only.", "此定义为只读。");
            string sql = DataPieCore.DefinitionSqlValidator.PrepareAlter(item, draft, original.QuotedIdentifier);
            if (conn.State != ConnectionState.Open) conn.Open();
            using var transaction = conn.BeginTransaction();
            try
            {
                // Serializes saves from this editor. External tools do not participate in this lock.
                using (var gate = conn.CreateCommand())
                {
                    gate.Transaction = transaction; gate.CommandTimeout = 30;
                    gate.CommandText = "DECLARE @r int; EXEC @r=sys.sp_getapplock @Resource=@resource,@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=10000; IF @r<0 THROW 50001,'Another definition save is in progress. Retry.',1;";
                    var parameter = gate.CreateParameter(); parameter.ParameterName = "@resource"; parameter.Value = "DataPie.Definition." + item.Id; gate.Parameters.Add(parameter);
                    gate.ExecuteNonQuery();
                }
                var current = ReadDefinition(item, transaction);
                EnsureUnchanged(original, current);
                if (!current.CanEdit) throw new DataPieCore.RefusedOperationException(current.EditRestriction, current.ChineseEditRestriction);
                using (var options = conn.CreateCommand())
                {
                    options.Transaction = transaction;
                    options.CommandText = "SET QUOTED_IDENTIFIER " + (current.QuotedIdentifier ? "ON" : "OFF") + "; SET ANSI_NULLS " + (current.AnsiNulls ? "ON" : "OFF") + ";";
                    options.ExecuteNonQuery();
                }
                using (var command = conn.CreateCommand())
                {
                    command.Transaction = transaction; command.CommandTimeout = 30;
                    command.CommandText = sql;
                    command.ExecuteNonQuery(); // ALTER only; never EXEC the procedure body.
                }
                var saved = ReadDefinition(item, transaction);
                if (string.IsNullOrEmpty(saved.Sql)) throw new RefusedOperationException("Saved definition could not be verified.", "无法核对保存后的定义，未保存任何更改。");
                transaction.Commit();
                return saved;
            }
            catch
            {
                try { transaction.Rollback(); } catch { /* Preserve the original failure. */ }
                throw;
            }
        }

        internal static void EnsureUnchanged(ObjectDefinition original, ObjectDefinition current)
        {
            if (original.Sql != current.Sql || original.Version != current.Version ||
                original.QuotedIdentifier != current.QuotedIdentifier || original.AnsiNulls != current.AnsiNulls)
                throw new RefusedOperationException("The database definition changed after it was opened. Close and reopen to review the latest version; your draft has not been saved.", "打开之后，数据库中的定义已被修改。请关闭后重新打开查看最新版本；您的草稿尚未保存。");
        }
        public DbSchema ShowDbSchema()
        {
            var objects = ListDefinitionObjects();
            DbSchema dbs = new DbSchema
            {
                Name = GetDbName(),
                Tables = ShowTables(),
                DefinitionObjects = objects,
                ViewNames = objects.Where(o => o.Kind == "View").Select(o => o.Name).ToList(),
                Procedures = objects.Where(o => o.Kind == "Procedure").Select(o => new Proc { Name = o.Name, SchemaName = o.Schema }).ToList()
            };
            return dbs;
        }

        // Login only needs object names. Read columns later for the selected table.
        internal const string SummarySql = @"SELECT name, SCHEMA_NAME(schema_id) FROM sys.tables;
SELECT CASE o.type WHEN 'V' THEN 'View' ELSE 'Procedure' END, s.name, o.name, o.object_id,
CASE WHEN o.type IN ('P','PC') AND EXISTS (SELECT 1 FROM sys.parameters p WHERE p.object_id=o.object_id AND p.parameter_id>0) THEN 1 ELSE 0 END
FROM sys.objects o JOIN sys.schemas s ON s.schema_id=o.schema_id
WHERE o.type IN ('V','P','PC') AND o.is_ms_shipped=0 ORDER BY s.name,o.name";
        public DbSchema ShowDbSchemaSummary()
        {
            if (conn.State != ConnectionState.Open) conn.Open();
            using var command = conn.CreateCommand();
            command.CommandText = SummarySql; command.CommandTimeout = 30;
            using var reader = command.ExecuteReader();
            return ReadSchemaSummary(reader, GetDbName());
        }
        internal static DbSchema ReadSchemaSummary(IDataReader reader, string database)
        {
            var tables = new List<TableStruct>();
            while (reader.Read()) tables.Add(new TableStruct { Name = reader.GetString(0), TableSchemaName = reader.GetString(1), ColumnsLoaded = false });
            if (!reader.NextResult()) throw new InvalidOperationException("The definition object result set is missing.");
            var objects = new List<DefinitionObject>();
            while (reader.Read()) objects.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetInt32(3)) { HasParameters = reader.GetInt32(4) == 1 });
            return new DbSchema { Name = database, Tables = tables, DefinitionObjects = objects,
                ViewNames = objects.Where(o => o.Kind == "View").Select(o => o.Name).ToList(),
                Procedures = objects.Where(o => o.Kind == "Procedure").Select(o => new Proc { Name = o.Name, SchemaName = o.Schema }).ToList() };
        }

        /// <summary>
        /// 获得所有表
        /// </summary>
        /// <returns></returns>
        public List<TableStruct> ShowTables() => ShowTables(default);

        internal List<TableStruct> ShowTables(System.Threading.CancellationToken cancellation)
        {
            // Read both result sets on one connection and construct models directly.
            const string sql = @"SELECT name, SCHEMA_NAME(schema_id), object_id FROM sys.tables;
WITH PrimaryKeyColumns AS (
    SELECT ic.object_id, ic.column_id
    FROM sys.indexes i
    JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id
    WHERE i.is_primary_key = 1 AND ic.key_ordinal > 0
)
SELECT c.object_id, c.name, ty.name, c.max_length,
OBJECT_DEFINITION(c.default_object_id), c.is_nullable, c.is_identity,
CASE WHEN pk.column_id IS NULL THEN 0 ELSE 1 END, c.precision, c.scale, c.is_computed, c.collation_name
FROM sys.tables t
JOIN sys.columns c ON c.object_id = t.object_id
JOIN sys.types ty ON ty.user_type_id = CASE WHEN c.system_type_id = 240 THEN c.user_type_id ELSE c.system_type_id END
LEFT JOIN PrimaryKeyColumns pk ON pk.object_id = c.object_id AND pk.column_id = c.column_id
ORDER BY c.object_id, c.column_id";
            using var reader = GetDataReader(sql, cancellation);
            return ReadTableSchema(reader);
        }

        public TableStruct ReadTable(string schema, string name)
        {
            // Searching by object id stays fast in databases with thousands of tables.
            const string sql = @"DECLARE @id int = (SELECT t.object_id FROM sys.tables t JOIN sys.schemas s ON s.schema_id=t.schema_id WHERE s.name=@schema AND t.name=@name);
SELECT t.name, SCHEMA_NAME(t.schema_id), t.object_id FROM sys.tables t WHERE t.object_id=@id;
SELECT c.object_id,c.name,ty.name,c.max_length,OBJECT_DEFINITION(c.default_object_id),c.is_nullable,c.is_identity,
CASE WHEN pk.column_id IS NULL THEN 0 ELSE 1 END,c.precision,c.scale,c.is_computed,c.collation_name
FROM sys.columns c
JOIN sys.types ty ON ty.user_type_id=CASE WHEN c.system_type_id=240 THEN c.user_type_id ELSE c.system_type_id END
LEFT JOIN (SELECT ic.column_id FROM sys.indexes i JOIN sys.index_columns ic ON ic.object_id=i.object_id AND ic.index_id=i.index_id
 WHERE i.object_id=@id AND i.is_primary_key=1 AND ic.key_ordinal>0) pk ON pk.column_id=c.column_id
WHERE c.object_id=@id ORDER BY c.column_id";

            if (conn.State != ConnectionState.Open) conn.Open();
            using var command = (SqlCommand)conn.CreateCommand();
            command.CommandText = sql; command.CommandTimeout = 30;
            command.Parameters.AddWithValue("@schema", schema); command.Parameters.AddWithValue("@name", name);
            using var reader = command.ExecuteReader();
            return ReadTableSchema(reader).SingleOrDefault() ?? throw new RefusedOperationException("The selected table is no longer available. Refresh the schema.", "所选的表已不存在，请刷新列表。");
        }

        internal static List<TableStruct> ReadTableSchema(IDataReader reader)
        {
            var tables = new List<TableStruct>();
            var tablesById = new Dictionary<int, TableStruct>();

            while (reader.Read())
            {
                int tableId = reader.GetInt32(2);
                var table = new TableStruct
                {
                    Name = reader.GetString(0),
                    TableSchemaName = reader.GetValue(1).ToString(),
                    Columns = new List<Column>()
                };
                tables.Add(table);
                tablesById.Add(tableId, table);
            }

            if (!reader.NextResult())
                throw new InvalidOperationException("The column metadata result set is missing.");
            while (reader.Read())
            {
                if (!tablesById.TryGetValue(reader.GetInt32(0), out var table)) continue;
                table.Columns.Add(new Column
                {
                    Name = reader.GetString(1),
                    Type = reader.GetString(2),
                    MaxLength = Convert.ToInt32(reader.GetValue(3)),
                    Default = reader.IsDBNull(4) ? "" : reader.GetString(4),
                    IsNullable = reader.GetBoolean(5),
                    IsIdentity = reader.GetBoolean(6),
                    IsPrimaryKey = reader.GetInt32(7) == 1,
                    DefaultLoaded = true,
                    Precision = reader.FieldCount > 8 ? Convert.ToInt32(reader.GetValue(8)) : null,
                    Scale = reader.FieldCount > 9 ? Convert.ToInt32(reader.GetValue(9)) : null,
                    IsComputed = reader.FieldCount > 10 ? reader.GetBoolean(10) : null,
                    IsCaseSensitive = reader.FieldCount > 11 && IsCaseSensitive(reader.GetValue(11))
                });
            }
            return tables;
        }

        // Foreign keys are only needed when exporting the schema to SQLite.
        public void LoadForeignKeys(IEnumerable<TableStruct> tables, System.Threading.CancellationToken cancellation = default)
        {
            ArgumentNullException.ThrowIfNull(tables);
            const string sql = @"SELECT SCHEMA_NAME(pt.schema_id), fk.object_id, rt.name,
pc.name, rc.name, fk.delete_referential_action_desc, fk.update_referential_action_desc, pt.name
FROM sys.foreign_keys fk
JOIN sys.foreign_key_columns fc ON fc.constraint_object_id = fk.object_id
JOIN sys.tables pt ON pt.object_id = fk.parent_object_id
JOIN sys.tables rt ON rt.object_id = fk.referenced_object_id
JOIN sys.columns pc ON pc.object_id = fc.parent_object_id AND pc.column_id = fc.parent_column_id
JOIN sys.columns rc ON rc.object_id = fc.referenced_object_id AND rc.column_id = fc.referenced_column_id
WHERE fk.is_disabled = 0
ORDER BY fk.object_id, fc.constraint_column_id";
            using var reader = GetDataReader(sql, cancellation);
            var keys = new List<(string Schema, string Table, ForeignKeySchema Key)>();
            int previousId = -1;
            ForeignKeySchema key = null;
            while (reader.Read())
            {
                int id = reader.GetInt32(1);
                if (id != previousId)
                {
                    key = new ForeignKeySchema
                    {
                        ReferencedTableName = reader.GetString(2),
                        OnDelete = reader.GetString(5).Replace('_', ' '),
                        OnUpdate = reader.GetString(6).Replace('_', ' ')
                    };
                    keys.Add((reader.GetString(0), reader.GetString(7), key));
                    previousId = id;
                }
                key.ColumnNames.Add(reader.GetString(3));
                key.ReferencedColumnNames.Add(reader.GetString(4));
            }

            var byTable = keys.ToLookup(item => (item.Schema, item.Table), item => item.Key);
            foreach (var table in tables)
                table.ForeignKeys = byTable[(table.TableSchemaName, table.Name)].ToList();
        }

        // Included columns only speed up SQL Server and are left out.
        public void LoadIndexes(IEnumerable<TableStruct> tables, System.Threading.CancellationToken cancellation = default)
        {
            ArgumentNullException.ThrowIfNull(tables);
            const string sql = @"SELECT SCHEMA_NAME(t.schema_id), t.name, i.name, i.type_desc, i.is_unique, i.filter_definition, c.name, ic.is_descending_key
FROM sys.indexes i
JOIN sys.tables t ON t.object_id = i.object_id
LEFT JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.key_ordinal > 0
LEFT JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
WHERE i.index_id > 0 AND i.is_primary_key = 0 AND i.is_hypothetical = 0 AND i.is_disabled = 0
ORDER BY i.object_id, i.index_id, ic.key_ordinal";
            using var reader = GetDataReader(sql, cancellation);
            var indexes = new Dictionary<(string Schema, string Table, string Name), IndexSchema>();
            while (reader.Read())
            {
                var key = (reader.GetString(0), reader.GetString(1), reader.GetString(2));
                if (!indexes.TryGetValue(key, out var index))
                    indexes.Add(key, index = new IndexSchema
                    {
                        Name = key.Item3,
                        Type = reader.GetString(3),
                        IsUnique = reader.GetBoolean(4),
                        Filter = reader.IsDBNull(5) ? null : reader.GetString(5)
                    });
                if (!reader.IsDBNull(6)) index.Columns.Add((reader.GetString(6), reader.GetBoolean(7)));
            }
            var byTable = indexes.ToLookup(item => (item.Key.Schema, item.Key.Table), item => item.Value);
            foreach (var table in tables)
                table.Indexes = byTable[(table.TableSchemaName, table.Name)].ToList();
        }

        public List<ViewSchema> ReadViewDefinitions(System.Threading.CancellationToken cancellation = default)
        {
            const string sql = @"SELECT s.name AS SchemaName, v.name AS ViewName, m.definition
FROM sys.views v
JOIN sys.schemas s ON s.schema_id = v.schema_id
LEFT JOIN sys.sql_modules m ON m.object_id = v.object_id
WHERE v.is_ms_shipped = 0
ORDER BY s.name, v.name;
SELECT SCHEMA_NAME(v.schema_id), v.name, c.name, ty.name, c.max_length, c.scale, c.collation_name
FROM sys.views v
JOIN sys.columns c ON c.object_id = v.object_id
JOIN sys.types ty ON ty.user_type_id = CASE WHEN c.system_type_id = 240 THEN c.user_type_id ELSE c.system_type_id END
WHERE v.is_ms_shipped = 0
ORDER BY c.object_id, c.column_id";
            using var reader = GetDataReader(sql, cancellation);
            var views = new List<ViewSchema>();

            while (reader.Read())
                views.Add(new ViewSchema
                {
                    SchemaName = reader.GetString(0),
                    ViewName = reader.GetString(1),
                    ViewSQL = reader.IsDBNull(2) ? null : reader.GetString(2)
                });
            var columns = views.ToDictionary(view => (view.SchemaName, view.ViewName), view => view.Columns);
            reader.NextResult();
            while (reader.Read())
                if (columns.TryGetValue((reader.GetString(0), reader.GetString(1)), out var list))
                    list.Add(new Column
                    {
                        Name = reader.GetString(2),
                        Type = reader.GetString(3),
                        MaxLength = Convert.ToInt32(reader.GetValue(4)),
                        Scale = Convert.ToInt32(reader.GetValue(5)),
                        IsCaseSensitive = IsCaseSensitive(reader.GetValue(6))
                    });
            return views;
        }

        // For example Chinese_PRC_CI_AS, Latin1_General_CS_AS or Latin1_General_BIN2. Numbers and dates have no collation.
        private static bool IsCaseSensitive(object collation) => collation is string name && !name.Contains("_CI", StringComparison.OrdinalIgnoreCase);

        /// <summary>Whether the database distinguishes upper and lower case unless a column says otherwise.</summary>
        public bool ReadCaseSensitivity(System.Threading.CancellationToken cancellation = default)
        {
            using var reader = GetDataReader("SELECT CONVERT(nvarchar(128), DATABASEPROPERTYEX(DB_NAME(), 'Collation'))", cancellation);
            return reader.Read() && IsCaseSensitive(reader.GetValue(0));
        }

        /// <summary>The names of the active triggers, with the table or view that they belong to.</summary>
        public List<string> ReadTriggers(System.Threading.CancellationToken cancellation = default)
        {
            const string sql = @"SELECT SCHEMA_NAME(o.schema_id) + '.' + o.name + '.' + t.name
FROM sys.triggers t
JOIN sys.objects o ON o.object_id = t.parent_id
WHERE t.is_ms_shipped = 0 AND t.is_disabled = 0
ORDER BY 1";
            using var reader = GetDataReader(sql, cancellation);
            var triggers = new List<string>();
            while (reader.Read()) triggers.Add(reader.GetString(0));
            return triggers;
        }

        private string GetDbName() => new SqlConnectionStringBuilder(ConnectionString).InitialCatalog;

        /// <summary>
        /// 获取当前数据库的用户自定义存储过程
        /// </summary>
        /// <returns></returns>
        public List<Proc> ReadProcedureDefinitions(System.Threading.CancellationToken cancellation = default)
        {
            const string sql = @"SELECT s.name, p.name, m.definition
FROM sys.procedures p
JOIN sys.schemas s ON s.schema_id = p.schema_id
LEFT JOIN sys.sql_modules m ON m.object_id = p.object_id
WHERE p.is_ms_shipped = 0 ORDER BY s.name, p.name";
            using var reader = GetDataReader(sql, cancellation);
            var procedures = new List<Proc>();

            while (reader.Read())
                procedures.Add(new Proc
                {
                    SchemaName = reader.GetString(0),
                    Name = reader.GetString(1),
                    CreateSql = reader.IsDBNull(2) ? null : reader.GetString(2)
                });
            return procedures;
        }

        public List<Proc> GetProcs()
        {
            const string sql = @"SELECT ROUTINE_NAME
FROM INFORMATION_SCHEMA.ROUTINES
WHERE ROUTINE_TYPE = 'PROCEDURE'";
            using var reader = GetDataReader(sql);
            var procedures = new List<Proc>();

            while (reader.Read())
                procedures.Add(new Proc
                {
                    Name = reader.GetString(0)
                });
            return procedures;
        }

        /// <summary>
        /// 获取当前数据库列表
        /// </summary>
        /// <returns></returns>
        public List<string> GetDataBaseInfo()
        {
            const string sql = "SELECT name FROM sys.databases WHERE name NOT IN ('master', 'tempdb', 'model', 'msdb', 'ReportServer', 'ReportServerTempDB')";
            using var reader = GetDataReader(sql);
            var databases = new List<string>();

            while (reader.Read())
                databases.Add(reader.GetString(0));
            return databases;
        }

    }
}
