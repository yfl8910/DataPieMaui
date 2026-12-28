using System.Data;
using System.Data.SQLite;
using System.Text;
using DataPieCore;
using DataPieMaui.Services;
using DBUtil;
using static TestDatabase;

/// <summary>Object names, table schemas and definitions.</summary>
internal static class SchemaChecks
{
    public static async Task Run(string root, Func<string, Func<Task>, Task> test)
    {
        await test("SQLite metadata and SQL Server output use their own identifier delimiters", () =>
        {
            string path = Path.Combine(root, "quoted-names.db");
            SQLiteConnection.CreateFile(path);
            Sql(path, "CREATE TABLE \"a]b\"\"c\" (\"f]x\"\"y\" TEXT);");
            var export = SQLiteSqlServerExporter.Generate(Connection(path));
            Check(export.Tables == 1 && export.Sql.Contains("CREATE TABLE [dbo].[a]]b\"c]") &&
                export.Sql.Contains("[f]]x\"y] NVARCHAR(255)"), "Incorrect table or column escaping");
            return Task.CompletedTask;
        });
        await test("Import targets distinguish SQL Server schemas and quote qualified names", () =>
        {
            var dbo = new TableStruct { Name = "Items", TableSchemaName = "dbo" };
            var archive = new TableStruct { Name = "Items", TableSchemaName = "arch]ive" };
            var candidates = new[] { dbo, archive };
            string key = DataPieMaui.Services.Shared.TableSelection.Key(archive, "SQLSERVER");
            Check(key == "[arch]]ive].[Items]" && ReferenceEquals(DataPieMaui.Services.Shared.TableSelection.Resolve(candidates, key, "SQLSERVER"), archive), "Schema-qualified selection failed");
            Check(DataPieMaui.Services.Shared.TableSelection.SelectAll(archive, "SQLSERVER") == "SELECT * FROM [arch]]ive].[Items]", "Template query did not qualify the target");
            archive.Columns.Add(new Column { Name = "Id", Type = "int", IsPrimaryKey = true });
            archive.Columns.Add(new Column { Name = "Items", Type = "nvarchar", MaxLength = 100 });
            Check(SqlWriter.WriteSelect(archive, "SQLSERVER", 1000) == "SELECT TOP 1000 [Id], [Items] FROM [arch]]ive].[Items]", "SQL query generation lost schema or changed column names");
            Check(SqlWriter.WriteUpdate(archive, "SQLSERVER").StartsWith("UPDATE [arch]]ive].[Items]")
                && SqlWriter.WriteDelete(archive, "SQLSERVER").StartsWith("DELETE FROM [arch]]ive].[Items]"), "Generated writes lost table schema");
            archive.Columns.Add(new Column { Name = "Code", Type = "nvarchar", MaxLength = 20, IsPrimaryKey = true });
            string where = "WHERE" + Environment.NewLine + "\t[Id] = {{Id}}" + Environment.NewLine + "\tAND [Code] = N'{{Code}}'";
            Check(SqlWriter.WriteDelete(archive, "SQLSERVER").EndsWith(where) && SqlWriter.WriteUpdate(archive, "SQLSERVER").EndsWith(where), "Key placeholders changed: " + SqlWriter.WriteDelete(archive, "SQLSERVER"));
            Check(SqlTemplate.Parameters(SqlWriter.WriteDelete(archive, "SQLSERVER")).SequenceEqual(["Id", "Code"]), "Saved SQL does not recognize the placeholders");
            try { DataPieMaui.Services.Shared.TableSelection.Resolve(candidates, "Items", "SQLSERVER"); throw new Exception("Expected ambiguous target rejection"); }
            catch (InvalidOperationException) { }
            return Task.CompletedTask;
        });
        await test("Schema display formats SQL Server lengths, precision and scale without altering SQLite types", () =>
        {
            Check(new Column { Type = "nvarchar", MaxLength = 100 }.DisplayType("SQLSERVER") == "nvarchar(50)", "Unicode byte length shown as character count");
            Check(new Column { Type = "nvarchar", MaxLength = -1 }.DisplayType("SQLSERVER") == "nvarchar(max)", "MAX length failed");
            Check(new Column { Type = "decimal", MaxLength = 17, Precision = 18, Scale = 4 }.DisplayType("SQLSERVER") == "decimal(18,4)", "Precision/scale ignored");
            Check(new Column { Type = "datetime2", MaxLength = 8, Scale = 3 }.DisplayType("SQLSERVER") == "datetime2(3)", "Temporal scale ignored");
            Check(new Column { Type = "NUMERIC(12,2)" }.DisplayType("SQLITE") == "NUMERIC(12,2)", "SQLite declared type changed");
            return Task.CompletedTask;
        });
        await test("SQLite schema details read defaults, generated fields and rowid identity on demand", () =>
        {
            string schemaPath = Path.Combine(root, "schema-details.db"); SQLiteConnection.CreateFile(schemaPath);
            using var access = (SQLiteDbAccess)DbAccessFactory.Create(Connection(schemaPath), "SQLITE");
            access.ExecuteSql("CREATE TABLE Details(Id INTEGER PRIMARY KEY, Label TEXT DEFAULT 'hello', Amount NUMERIC(12,2), Computed TEXT GENERATED ALWAYS AS (upper(Label)) STORED)");
            var columns = access.ReadSchemaColumns("Details");
            Check(columns.Count == 4 && columns.Single(c => c.Name == "Computed").IsComputed == true, "Generated column missing");
            Check(columns[0].IsIdentity && columns[0].IsPrimaryKey && !columns[0].IsNullable, "Rowid identity flags incorrect");
            Check(columns[1].DefaultLoaded && columns[1].Default == "'hello'", "Default was not loaded");
            Check(columns[2].DisplayType("SQLITE").Equals("NUMERIC(12,2)", StringComparison.OrdinalIgnoreCase), "Declared type lost precision");
            return Task.CompletedTask;
        });
        await test("Streaming SQL Server schema preserves table identity and column metadata", () =>
        {
            using var tables = new DataTable();
            tables.Columns.Add("Name", typeof(string)); tables.Columns.Add("Schema", typeof(string)); tables.Columns.Add("Id", typeof(int));
            tables.Rows.Add("Items", "dbo", 10); tables.Rows.Add("Items", "archive", 20); tables.Rows.Add("Empty", "dbo", 30);
            using var columns = new DataTable();
            columns.Columns.Add("TableId", typeof(int)); columns.Columns.Add("Name", typeof(string)); columns.Columns.Add("Type", typeof(string));
            columns.Columns.Add("Length", typeof(short)); columns.Columns.Add("Default", typeof(string));
            columns.Columns.Add("Nullable", typeof(bool)); columns.Columns.Add("Identity", typeof(bool)); columns.Columns.Add("PrimaryKey", typeof(int));
            columns.Columns.Add("Precision", typeof(byte)); columns.Columns.Add("Scale", typeof(byte)); columns.Columns.Add("Computed", typeof(bool)); columns.Columns.Add("Collation", typeof(string));
            columns.Rows.Add(10, "Id", "int", (short)4, DBNull.Value, false, true, 1, (byte)10, (byte)0, false);
            columns.Rows.Add(10, "Name", "nvarchar", (short)100, "(N'')", true, false, 0, (byte)0, (byte)0, false);
            columns.Rows.Add(20, "Notes", "nvarchar", (short)-1, DBNull.Value, true, false, 0, (byte)0, (byte)0, true);
            using var reader = new DataTableReader(new[] { tables, columns });
            var result = SqlServerDbAccess.ReadTableSchema(reader);
            Check(result.Count == 3 && result[0].Columns.Count == 2 && result[1].Columns.Count == 1
                && result[2].Columns.Count == 0 && result[1].TableSchemaName == "archive", "Table/schema grouping changed");
            var id = result[0].Columns[0]; var name = result[0].Columns[1];
            Check(id.Name == "Id" && id.IsIdentity && id.IsPrimaryKey && !id.IsNullable && id.Default == "", "Key metadata changed");
            Check(id.Precision == 10 && id.Scale == 0 && id.DefaultLoaded && result[1].Columns[0].IsComputed == true, "Detailed column metadata not loaded");
            Check(name.Name == "Name" && name.Type == "nvarchar" && name.MaxLength == 100 && name.Default == "(N'')"
                && name.IsNullable && !name.IsIdentity && !name.IsPrimaryKey && result[1].Columns[0].MaxLength == -1, "Column order, length or default changed");
            using var emptyTables = tables.Clone(); using var emptyColumns = columns.Clone();
            using var emptyReader = new DataTableReader(new[] { emptyTables, emptyColumns });
            Check(SqlServerDbAccess.ReadTableSchema(emptyReader).Count == 0, "Empty schema failed");
            return Task.CompletedTask;
        });
        await test("SQL Server connection summary preserves object identity without loading columns", () =>
        {
            using var tables = new DataTable(); tables.Columns.Add("Name", typeof(string)); tables.Columns.Add("Schema", typeof(string));
            tables.Rows.Add("Orders", "dbo"); tables.Rows.Add("Orders", "archive");
            using var definitions = new DataTable(); definitions.Columns.Add("Kind", typeof(string)); definitions.Columns.Add("Schema", typeof(string));
            definitions.Columns.Add("Name", typeof(string)); definitions.Columns.Add("Id", typeof(int)); definitions.Columns.Add("HasParameters", typeof(int));
            definitions.Rows.Add("View", "dbo", "Report", 10, 0); definitions.Rows.Add("Procedure", "dbo", "Run", 11, 1);
            using var reader = new DataTableReader(new[] { tables, definitions });
            var result = SqlServerDbAccess.ReadSchemaSummary(reader, "Example");
            Check(result.Name == "Example" && result.Tables.Count == 2 && result.Tables.All(t => !t.ColumnsLoaded && t.Columns.Count == 0)
                && result.Tables[1].TableSchemaName == "archive", "Summary loaded columns or lost schema identity");
            Check(result.DefinitionObjects.Count == 2 && result.DefinitionObjects.Single(o => o.Kind == "Procedure").HasParameters
                && result.DefinitionObjects.Single(o => o.Kind == "View").Name == "Report" && result.DefinitionObjects.Single(o => o.Kind == "Procedure").Name == "Run", "View or procedure summary changed");
            using var missing = new DataTableReader(tables);
            try { SqlServerDbAccess.ReadSchemaSummary(missing, "Example"); throw new Exception("Expected missing object list failure"); }
            catch (InvalidOperationException) { }
            Check(!SqlServerDbAccess.SummarySql.Contains("sys.columns", StringComparison.OrdinalIgnoreCase), "Connection summary unexpectedly reads columns");
            return Task.CompletedTask;
        });
        await test("Definitions are read on demand and preserve special names", () =>
        {
            var schemaPath = Path.Combine(root, "schema.db"); SQLiteConnection.CreateFile(schemaPath);
            Sql(schemaPath, "CREATE TABLE \"Odd'Name\" (Id INTEGER PRIMARY KEY, Amount DECIMAL(12,3) NOT NULL DEFAULT 0, Doubled AS (Amount*2) VIRTUAL); CREATE VIEW \"View'Name\" AS SELECT '<script>bad</script>' AS Text FROM \"Odd'Name\";");
            using var access = DbAccessFactory.Create(Connection(schemaPath), "SQLITE");
            var initialSchema = access.ShowDbSchema();
            Check(initialSchema.ViewDefinitions.Count == 0 && initialSchema.Procedures.Count == 0, "Initialization loaded definitions");
            var objects = initialSchema.DefinitionObjects;
            var view = objects.Single(o => o.Kind == "View");
            Check(access.ReadDefinition(view).Sql.Contains("<script>bad</script>"), "View definition changed");
            Sql(schemaPath, "DROP VIEW \"View'Name\"");
            try { access.ReadDefinition(view); throw new Exception("Missing object accepted"); }
            catch (InvalidOperationException) { }
            return Task.CompletedTask;
        });
    }
}
