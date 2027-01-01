using DataPie.SQLite.Procedures;
using System.Data;
using System.Data.SQLite;
using System.Text;
using DataPieCore;
using DataPieMaui.Services;
using DataPieMaui.Services.Shared;
using DBUtil;
using static TestDatabase;

/// <summary>Conversion between SQL Server and SQLite.</summary>
internal static class ConversionChecks
{
    /// <summary>Creates a database with an empty table Items and a procedure that adds a row to it.</summary>
    internal static SQLiteMigrationResult CreateConverted(string path) => SqlServerToSQLite.CreateSQLiteDatabase(new DbSchema
    {
        Name = "Converted",
        Tables = new() { new TableStruct { Name = "Items", TableSchemaName = "dbo", Columns = new List<Column> { new Column { Name = "Id", Type = "int", Default = "", IsPrimaryKey = true }, new Column { Name = "Name", Type = "nvarchar", Default = "", MaxLength = 100, IsNullable = true } } } },
        Procedures = new() { new Proc { Name = "AddItem", SchemaName = "dbo", CreateSql = "CREATE PROCEDURE dbo.AddItem AS BEGIN INSERT INTO dbo.Items (Id, Name) VALUES (1, N'created'); END" } }
    }, path, null, true);

    public static async Task Run(string root, Func<string, Func<Task>, Task> test)
    {
        const string quoteBody = "@qty int, @total int = 9 OUT AS IF @qty = 0 RETURN 7; SET @total = @qty * 125; SELECT @total; RETURN 0";
        if (TestServer.Connection() is { } connectionString)
            await test("SQL Server and SQLite agree on output, result and explicit status", () =>
            {
                using var server = new Microsoft.Data.SqlClient.SqlConnection(connectionString);
                server.Open();
                using var create = server.CreateCommand();
                create.CommandText = "CREATE PROCEDURE #Quote " + quoteBody;
                create.ExecuteNonQuery();
                using var db = new SQLiteConnection("Data Source=:memory:");
                db.Open();
                SQLiteProcedureScripts.Export(db, new DbSchema
                {
                    Tables = [], Procedures = [new Proc { Name = "Quote", SchemaName = "dbo", CreateSql = "CREATE PROC dbo.Quote " + quoteBody }]
                });
                foreach (int qty in new[] { 0, 3 })
                {
                    using var cmd = server.CreateCommand();
                    cmd.CommandText = "EXEC @code = #Quote @qty, @total OUTPUT";
                    cmd.Parameters.AddWithValue("@qty", qty);
                    var code = cmd.Parameters.Add("@code", SqlDbType.Int);
                    code.Direction = ParameterDirection.Output;
                    var total = cmd.Parameters.AddWithValue("@total", 9);
                    total.Direction = ParameterDirection.InputOutput;
                    object? cell = cmd.ExecuteScalar();
                    int? sqliteCell = null;
                    var result = SQLiteProcedures.Execute(db, "Quote", new { qty }, r => { if (r.Read()) sqliteCell = r.GetInt32(0); });
                    Check(Equals(cell, sqliteCell) && Equals(code.Value, result.ReturnCode) &&
                        Convert.ToInt32(result.OutputParameters["total"]) == (int)total.Value, "Quote differs");
                }
                return Task.CompletedTask;
            });
        await test("Converted policy UPDATE uses compact substr and executes correctly in SQLite", () =>
        {
            const string source = "UPDATE [dbo].[客户费用余额] SET [Policy reason] =a.[政策原因], [政策描述]=SUBSTRING(a.[政策原因], 1,60) from 客户费用政策 a where [客户费用余额].政策编码=a.[政策编码]";
            var sql = SQLiteViewMigration.ConvertQuery(SQLiteViewMigration.Tokenize(source), new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "dbo.客户费用余额", "dbo.客户费用政策" }, true);
            Check(sql.Contains("substr(") && !sql.Contains("CASE WHEN") && !sql.Contains("9223372036854775808"), "Constant substring was not simplified");
            using var db = new SQLiteConnection("Data Source=:memory:"); db.Open();
            using var create = new SQLiteCommand("CREATE TABLE 客户费用余额(政策编码 INTEGER, [Policy reason] TEXT, 政策描述 TEXT); CREATE TABLE 客户费用政策(政策编码 INTEGER, 政策原因 TEXT); INSERT INTO 客户费用余额 VALUES(1,'old','old'),(2,'old','old'),(3,'old','old'),(4,'keep','keep'); INSERT INTO 客户费用政策 VALUES(1,'short'),(2,@long),(3,NULL)",db);
            var longText = new string('政',70); create.Parameters.AddWithValue("@long",longText); create.ExecuteNonQuery();
            using var update = new SQLiteCommand(sql,db); update.ExecuteNonQuery();
            using var reader = new SQLiteCommand("SELECT [Policy reason],政策描述 FROM 客户费用余额 ORDER BY 政策编码",db).ExecuteReader();
            Check(reader.Read() && reader.GetString(1)=="short", "Short substring result differs");
            Check(reader.Read() && reader.GetString(0)==longText && reader.GetString(1)==longText.Substring(0,60), "Policy truncation differs");
            Check(reader.Read() && reader.IsDBNull(0) && reader.IsDBNull(1), "NULL propagation differs");
            Check(reader.Read() && reader.GetString(1)=="keep", "Unmatched row was updated");
            return Task.CompletedTask;
        });
        await test("Payment policy UPDATE retains its source, target and WHERE clause", () =>
        {
            const string source = "UPDATE [dbo].[客户费用兑付明细] SET [Policy reason] =SUBSTRING(a.[政策原因], 1,100) from 客户费用政策 a where [客户费用兑付明细].政策编码=a.政策编码";
            var sql=SQLiteViewMigration.ConvertQuery(SQLiteViewMigration.Tokenize(source),new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "dbo.客户费用兑付明细", "dbo.客户费用政策" },true);
            Check(sql.Contains("[Policy reason]") && sql.Contains("substr(") && sql.Contains("100") && sql.Contains("客户费用政策") && sql.Contains("where",StringComparison.OrdinalIgnoreCase),"UPDATE lost its source or condition");
            Check(!sql.Contains("兑付归属年份") && !sql.Contains("政策期间"),"Another statement was substituted");
            using var db=new SQLiteConnection("Data Source=:memory:"); db.Open();
            using var create=new SQLiteCommand("CREATE TABLE 客户费用兑付明细(政策编码 INTEGER,[Policy reason] TEXT); CREATE TABLE 客户费用政策(政策编码 INTEGER,政策原因 TEXT); INSERT INTO 客户费用兑付明细 VALUES(1,'old'),(2,'keep'),(3,'old'); INSERT INTO 客户费用政策 VALUES(1,@reason),(3,NULL)",db);
            var reason=new string('政',120); create.Parameters.AddWithValue("@reason",reason); create.ExecuteNonQuery();
            using var update=new SQLiteCommand(sql,db); update.ExecuteNonQuery();
            using var result=new SQLiteCommand("SELECT [Policy reason] FROM 客户费用兑付明细 ORDER BY 政策编码",db).ExecuteReader();
            Check(result.Read() && result.GetString(0)==reason.Substring(0,100),"100-character update failed");
            Check(result.Read() && result.GetString(0)=="keep","WHERE clause was lost");
            Check(result.Read() && result.IsDBNull(0),"NULL propagation failed");
            return Task.CompletedTask;
        });
        await test("SQLite LEFT conversion simplifies constant lengths and preserves boundary behavior", () =>
        {
            string ConvertSql(string source,bool writes=false) => SQLiteViewMigration.ConvertQuery(SQLiteViewMigration.Tokenize(source),new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "dbo.客户费用兑付明细" },writes);
            var sql=ConvertSql("UPDATE [dbo].[客户费用兑付明细] SET 兑付归属年份 =LEFT(政策期间, 4)",true);
            Check(sql.Contains("substr(") && !sql.Contains("CASE WHEN"),"Constant LEFT was not simplified");
            using var db=new SQLiteConnection("Data Source=:memory:"); db.Open();
            using var create=new SQLiteCommand("CREATE TABLE 客户费用兑付明细(政策期间 TEXT,兑付归属年份 TEXT); INSERT INTO 客户费用兑付明细(政策期间) VALUES('2026-10'),('20'),(''),(NULL)",db); create.ExecuteNonQuery();
            using var update=new SQLiteCommand(sql,db); update.ExecuteNonQuery();
            using(var result=new SQLiteCommand("SELECT 兑付归属年份 FROM 客户费用兑付明细 ORDER BY rowid",db).ExecuteReader())
            {
                Check(result.Read() && result.GetString(0)=="2026","Year extraction failed");
                Check(result.Read() && result.GetString(0)=="20","Short input failed");
                Check(result.Read() && result.GetString(0)=="","Empty input failed");
                Check(result.Read() && result.IsDBNull(0),"NULL input failed");
            }
            using var zero=new SQLiteCommand(ConvertSql("SELECT LEFT('abcdef',0)"),db); Check(Convert.ToString(zero.ExecuteScalar())=="","Zero length failed");
            var dynamicSql=ConvertSql("SELECT LEFT('abcdef',@length)"); Check(dynamicSql.Contains("CASE WHEN"),"Dynamic LEFT lost guards");
            using var dynamic=new SQLiteCommand(dynamicSql,db); dynamic.Parameters.AddWithValue("@length",DBNull.Value); Check(dynamic.ExecuteScalar()==DBNull.Value,"NULL length failed");
            dynamic.Parameters["@length"].Value=-1; try { dynamic.ExecuteScalar(); throw new Exception("Expected negative-length failure"); } catch(SQLiteException) { }
            return Task.CompletedTask;
        });
        await test("Converted YEAR MONTH arithmetic preserves YYYYMM and NULL dates", () =>
        {
            var sql=SQLiteViewMigration.ConvertQuery(SQLiteViewMigration.Tokenize("UPDATE [dbo].[客户费用计提明细] SET [入账年月] = YEAR([入账日期])*100+MONTH([入账日期])"),new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "dbo.客户费用计提明细" },true);
            Check(sql.Contains("* 100 +") && !sql.Contains("\\*"),"Arithmetic tokens changed");
            using var db=new SQLiteConnection("Data Source=:memory:"); db.Open();
            using var create=new SQLiteCommand("CREATE TABLE 客户费用计提明细(入账日期 TEXT,入账年月 INTEGER); INSERT INTO 客户费用计提明细(入账日期) VALUES('2026-10-13'),('2026-01-02 10:30:00'),('2025-12-31T23:59:59.1234567'),(NULL)",db); create.ExecuteNonQuery();
            using var update=new SQLiteCommand(sql,db); update.ExecuteNonQuery();
            using(var result=new SQLiteCommand("SELECT 入账年月 FROM 客户费用计提明细 ORDER BY rowid",db).ExecuteReader())
            {
                foreach(var expected in new[] {202610,202601,202512}) Check(result.Read() && Convert.ToInt32(result[0])==expected,"YEAR MONTH result differs");
                Check(result.Read() && result.IsDBNull(0),"NULL date changed");
            }
            return Task.CompletedTask;
        });
        await test("SQLite date extraction generates compact SQL and uses native NULL behavior", () =>
        {
            var sql=SQLiteViewMigration.ConvertQuery(SQLiteViewMigration.Tokenize("SELECT YEAR(@date), MONTH(@date), DAY(@date)"),new HashSet<string>());
            Check(!sql.Contains("CASE WHEN") && !sql.Contains("9223372036854775808"),"Date functions retain error scaffolding");
            using var db=new SQLiteConnection("Data Source=:memory:"); db.Open();
            using var cmd=new SQLiteCommand(sql,db); cmd.Parameters.AddWithValue("@date","2026-10-13");
            using(var result=cmd.ExecuteReader()) Check(result.Read() && Convert.ToInt32(result[0])==2026 && Convert.ToInt32(result[1])==10 && Convert.ToInt32(result[2])==13,"Date extraction differs");
            foreach(var value in new object[] { DBNull.Value, "not a date" })
            {
                cmd.Parameters["@date"].Value=value;
                using var result=cmd.ExecuteReader(); Check(result.Read() && result.IsDBNull(0) && result.IsDBNull(1) && result.IsDBNull(2),"Native NULL date behavior differs");
            }
            return Task.CompletedTask;
        });
        await test("SQLite customer code suffix conversion is compact and handles short or blank codes", () =>
        {
            var sql=SQLiteViewMigration.ConvertQuery(SQLiteViewMigration.Tokenize("UPDATE [dbo].[基本信息] SET [客户编码2] = substring([客户编码],4,len([客户编码])-3)"),new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "dbo.基本信息" },true);
            Check(sql.Contains("substr(rtrim(") && !sql.Contains("CASE WHEN") && !sql.Contains("9223372036854775808"),"Suffix extraction did not simplify");
            using var db=new SQLiteConnection("Data Source=:memory:"); db.Open();
            using var create=new SQLiteCommand("CREATE TABLE 基本信息(客户编码 TEXT,客户编码2 TEXT); INSERT INTO 基本信息(客户编码) VALUES('ABC123'),('ABC123   '),('ABC'),('AB'),(''),(NULL)",db); create.ExecuteNonQuery();
            using var update=new SQLiteCommand(sql,db); update.ExecuteNonQuery();
            using var result=new SQLiteCommand("SELECT 客户编码2 FROM 基本信息 ORDER BY rowid",db).ExecuteReader();
            foreach(var expected in new[] {"123","123","","",""}) Check(result.Read() && result.GetString(0)==expected,"Suffix output differs");
            Check(result.Read() && result.IsDBNull(0),"Suffix NULL was lost");
            var different=SQLiteViewMigration.ConvertQuery(SQLiteViewMigration.Tokenize("SELECT SUBSTRING(@code,4,LEN(@other)-3)"),new HashSet<string>());
            Check(different.Contains("CASE WHEN"),"Different source expression was incorrectly simplified");
            return Task.CompletedTask;
        });
        await test("SQLite substring conversion retains dynamic and nonpositive-start semantics", () =>
        {
            using var db = new SQLiteConnection("Data Source=:memory:"); db.Open();
            string ConvertSql(string sql) => SQLiteViewMigration.ConvertQuery(SQLiteViewMigration.Tokenize(sql), new HashSet<string>());
            using var zero = new SQLiteCommand(ConvertSql("SELECT SUBSTRING('abcdef',1,0)"),db);
            Check(Convert.ToString(zero.ExecuteScalar())=="", "Zero length differs");
            using var startZero = new SQLiteCommand(ConvertSql("SELECT SUBSTRING('abcdef',0,3)"),db);
            Check(Convert.ToString(startZero.ExecuteScalar())=="ab", "Nonpositive start lost compatibility");
            var dynamicSql=ConvertSql("SELECT SUBSTRING(@text,@start,@length)");
            Check(dynamicSql.Contains("CASE WHEN"), "Dynamic arguments lost guards");
            using var dynamic = new SQLiteCommand(dynamicSql,db);
            dynamic.Parameters.AddWithValue("@text","abcdef"); dynamic.Parameters.AddWithValue("@start",2); dynamic.Parameters.AddWithValue("@length",3);
            Check(Convert.ToString(dynamic.ExecuteScalar())=="bcd", "Dynamic substring differs");
            dynamic.Parameters["@length"].Value=DBNull.Value;
            Check(dynamic.ExecuteScalar()==DBNull.Value, "Dynamic NULL did not propagate");
            dynamic.Parameters["@length"].Value=-1;
            try { dynamic.ExecuteScalar(); throw new Exception("Expected negative-length error"); } catch(SQLiteException) { }
            return Task.CompletedTask;
        });
        await test("SQLite procedure conversion and execution", () =>
        {
            var converted = Path.Combine(root, "converted.db");
            var result = CreateConverted(converted);
            Check(result.Issues.Count == 0, "Conversion warnings: " + string.Join(";", result.Issues));
            using var access = DbAccessFactory.Create(Connection(converted), "SQLITE");
            var procedureObject = access.ShowDbSchema().DefinitionObjects.Single(o => o.Kind == "Procedure");
            var detail = access.ReadDefinition(procedureObject);
            Check(detail.Sql.Contains("INSERT") && detail.Notice == "", "Procedure script detail missing");
            Check(Count(converted, "Items") == 0, "Browsing executed a procedure");
            access.RunProcedure(procedureObject.Name);
            Check(Count(converted, "Items") == 1, "Procedure did not insert");
            return Task.CompletedTask;
        });
        await test("Converted procedures are saved in the database with their source and what was left out", () =>
        {
            var path=Path.Combine(Directory.CreateDirectory(Path.Combine(root,"saved-procedures")).FullName,"数据.db"); SQLiteConnection.CreateFile(path);
            using var db=new SQLiteConnection(Connection(path)); db.Open();
            Proc Procedure(string schema, string name, string sql)=>new() { Name=name,SchemaName=schema,CreateSql=$"CREATE PROC [{schema}].[{name}] AS {sql}" };
            var issues=SQLiteProcedureScripts.Export(db,new DbSchema { Tables=new(),Procedures=new()
            {
                Procedure("dbo","成功","SELECT 1;"), Procedure("dbo","部分","BEGIN SELECT 1; SELECT * FROM MissingTable; END"), Procedure("dbo","失败","SELECT * FROM MissingTable;"),
                // Names that cannot be file names, and the same name in two schemas.
                Procedure("dbo","A/B?","SELECT 2;"), Procedure("dbo","Same","SELECT 3;"), Procedure("sales","Same","SELECT 4;")
            } });
            var saved=SQLiteProcedures.List(db);
            Check(saved.Select(p=>p.Name).ToHashSet().SetEquals(["成功","部分","A/B?","dbo.Same","sales.Same"]) && !Directory.Exists(Path.Combine(root,"saved-procedures","StoredProcedures")),"Saved: "+string.Join(", ",saved));
            Check(saved.Single(p=>p.Name=="成功") is { Note:null,Source:"dbo.成功" } && saved.Single(p=>p.Name=="部分").Note!.Contains("MissingTable") && issues.Count==2 && issues.Any(i=>i.ToString().StartsWith("dbo.失败: not converted")),"Notes: "+string.Join(" / ",issues));
            Check(SQLiteProcedureScripts.List(db).Single(p=>p.Name=="部分").ScriptWarning!.Contains("MissingTable") && SQLiteProcedureScripts.ReadDefinition(db,"部分").ChineseNotice.Contains("转换说明"),"The missing part is not reported");
            var reverse=SQLiteSqlServerExporter.Generate(Connection(path));
            Check(reverse.Tables==0 && reverse.Procedures==4 && reverse.Sql.Contains("CREATE OR ALTER PROCEDURE [dbo].[成功]") && !reverse.Sql.Contains("CREATE OR ALTER PROCEDURE [dbo].[部分]") && !reverse.Sql.Contains("CREATE TABLE"),"Reverse export: "+reverse.Sql);
            SQLiteProcedures.Alter(db,"成功",SQLiteProcedures.Load(db,"成功").Definition+"\nSELECT 2;");
            Check(SQLiteSqlServerExporter.Generate(Connection(path)).Sql.Contains("SELECT 2"),"Reverse export discarded SQLite edits");
            // Without its unsupported part, the procedure is complete.
            SQLiteProcedures.Alter(db,"部分","AS SELECT 1;"); Check(SQLiteProcedures.List(db).Single(p=>p.Name=="部分") is { Note:null,Source:"dbo.部分" },"The note stays");
            foreach (var schema in new[] { new DbSchema { Tables=new() { new TableStruct { Name="_DATAPIE_procedures",TableSchemaName="dbo",Columns=new List<Column> { new() { Name="Id",Type="int",Default="" } } } } }, new DbSchema { ViewDefinitions=new() { new ViewSchema { SchemaName="dbo",ViewName="_datapie_procedure_history" } } } })
                try { SqlServerToSQLite.CreateSQLiteDatabase(schema,path+"2",null,true); throw new Exception("A reserved name was accepted"); }
                catch (RefusedOperationException ex) when (ex.ChineseMessage.Contains("改名")) { Check(!File.Exists(path+"2"),"A file was created"); }
            return Task.CompletedTask;
        });
        await test("Converted procedure parameters, local variables and IF SET assignments keep their values", () =>
        {
            var directory = Path.Combine(root, "procedure-variables"); Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, "variables.db"); SQLiteConnection.CreateFile(path);
            Proc Procedure(string name, string sql) => new() { Name = name, SchemaName = "dbo", CreateSql = $"CREATE PROC dbo.{name} {sql}" };
            var schema = new DbSchema
            {
                Tables = new(),
                Procedures = new()
                {
                    // The previous month, as reports often compute it: no semicolons between the statements.
                    Procedure("LastMonth", "AS BEGIN SET NOCOUNT ON DECLARE @y int = YEAR(GETDATE()) DECLARE @m int = MONTH(GETDATE()) - 1 IF @m = 0 SET @y = @y - 1 IF @m = 0 SET @m = 12 SELECT @y * 100 + @m END"),
                    Procedure("Defaults", "@id int, @name nvarchar(50) = N'a''b', @unused int = 5 AS DECLARE @next int = @id + 2, @rate decimal(9, 2) = -1.5; SELECT @next, @name, @rate"),
                    Procedure("Partial", "@id int, @out int OUTPUT AS DECLARE @a int; SET @a = 3; SELECT @a; SELECT @id; SET @out = 1"),
                    Procedure("Refused", "@id int = GETDATE() AS SELECT @id"),
                    Procedure("Quote", quoteBody),
                    Procedure("OnlyOut", "@value int OUTPUT AS SET @value = 42; RETURN @value"),
                    Procedure("BadStatus", "AS SELECT 1; RETURN dbo.Unknown(1)")
                }
            };
            using var db = new SQLiteConnection(Connection(path)); db.Open();
            var errors = SQLiteProcedureScripts.Export(db, schema);
            Check(errors.Count == 2 && errors[0].ToString() == "dbo.Refused: not converted; Only literal parameter defaults are supported." &&
                errors[1].ToString().Contains("Unsupported RETURN expression"), "Unexpected conversion messages: " + string.Join(" / ", errors));
            var quote = SQLiteProcedures.Execute(db, "Quote", new { qty = 3 });
            Check(quote is { ReturnCode: 0, HasReturnCode: true } && Equals(quote.OutputParameters["total"], 375L), "Converted quote");
            var early = SQLiteProcedures.Execute(db, "Quote", new { qty = 0 });
            Check(early.ReturnCode == 7 && Equals(early.OutputParameters["total"], 9L), "Early return or default lost");
            Check(SQLiteProcedures.Execute(db, "Quote", new { qty = 0, total = (int?)null }).OutputParameters["total"] == null, "Explicit NULL");
            Check(SQLiteProcedures.Execute(db, "OnlyOut").ReturnCode == 42, "Variable return");
            var reverse = SQLiteProcedureScripts.SqlServerDefinitions(db, new List<MigrationIssue>());
            Check(reverse.Any(sql => sql.Contains("@value BIGINT OUTPUT") && sql.Contains("RETURN ( @value )")), "Reverse output lost: " + string.Join(" / ", reverse));
            using (var access = (SQLiteDbAccess)DbAccessFactory.Create(Connection(path), "SQLITE"))
            using (var messages = new ProcedureOutput())
            {
                Check(!access.GetProcs().Single(p => p.Name == "OnlyOut").HasParameters, "Output-only procedure not eligible for batch");
                access.RunProcedure("OnlyOut", output: messages);
                Check(messages.Messages.SequenceEqual(["RETURN 42", "@value = 42"]), "Batch result lost");
                SQLiteProcedures.Create(db, "Zero", "AS RETURN 0;");
                SQLiteProcedures.Create(db, "Silent", "AS RETURN;");
                using var statuses = new ProcedureOutput();
                access.RunProcedure("Silent", output: statuses);
                Check(statuses.IsEmpty, "A bare return was assigned a code");
                access.RunProcedure("Zero", output: statuses);
                Check(statuses.Messages.Single() == "RETURN 0", "Explicit zero was hidden");
            }
            string Run(string name, DateTime now, params IDataParameter[] supplied)
            {
                var script = SQLiteProcedureScripts.Load(db, name);
                string? row = null; using var transaction = db.BeginTransaction();
                SQLiteProcedureScripts.RunAt(db, transaction, script.Definition, supplied, now, reader => { if (reader.Read()) row ??= string.Join("|", Enumerable.Range(0, reader.FieldCount).Select(i => Convert.ToString(reader[i], System.Globalization.CultureInfo.InvariantCulture))); });
                return row ?? throw new Exception("No row from " + name);
            }
            void Refused(string message, Action action)
            {
                try { action(); } catch (ArgumentException ex) when (ex.Message == message) { return; }
                throw new Exception("Not refused: " + message);
            }
            Check(Run("LastMonth", new DateTime(2026, 1, 31)) == "202512" && Run("LastMonth", new DateTime(2026, 12, 1)) == "202611", "The previous month differs");
            var day = new DateTime(2026, 5, 1);
            Check(Run("Defaults", day, new SQLiteParameter("ID", 7L)) == "9|a'b|-1.5", "Defaults or initial values differ: " + Run("Defaults", day, new SQLiteParameter("ID", 7L)));
            Check(Run("Defaults", day, new SQLiteParameter("@id", DBNull.Value), new SQLiteParameter("@name", "x")) == "|x|-1.5", "NULL was not passed on");
            Check(!SQLiteProcedureScripts.Load(db, "Defaults").Parameters.Any(p => p.Name == "@unused"), "An unused parameter is still asked for");
            Refused("Required parameter: @id", () => Run("Defaults", day));
            Refused("Unknown or non-input parameter: @other", () => Run("Defaults", day, new SQLiteParameter("@other", 1)));
            Check(Run("Partial", day, new SQLiteParameter("@id", 4L)) == "3", "A supported statement was lost");
            return Task.CompletedTask;
        });
        await test("Conversion creates indexes and unique constraints and reports those that differ", () =>
        {
            var path = Path.Combine(root, "indexes.db");
            IndexSchema Index(string name, bool unique, string? filter, params string[] columns) => new()
                { Name = name, IsUnique = unique, Filter = filter, Columns = columns.Select(c => (c.TrimStart('-'), c.StartsWith('-'))).ToList() };
            Column Field(string name, string type, bool key = false) => new() { Name = name, Type = type, Default = "", IsPrimaryKey = key, IsNullable = !key };
            var parent = new TableStruct { Name = "Parent", TableSchemaName = "dbo", Columns = new List<Column> { Field("Id", "int", true), Field("Code]\"x", "nvarchar"), Field("Price", "decimal"), Field("Active", "bit") }, Indexes = new()
            {
                Index("UQ_Code", true, null, "Code]\"x"), Index("IX_Same", false, null, "Price", "-Id"), Index("Child", false, null, "Price"), Index("sqlite_x", false, null, "Id"),
                Index("UQ_Price", true, null, "Price"), Index("UX_Active", true, "([Active]=(1) AND [Code]]\"x] IS NOT NULL)", "Active"), Index("UX_Text", true, "([Code]]\"x]=N'a')", "Active"),
                new IndexSchema { Name = "CS", Type = "NONCLUSTERED COLUMNSTORE" }
            } };
            var child = new TableStruct { Name = "Child", TableSchemaName = "dbo", Columns = new List<Column> { Field("Id", "int", true), Field("Code", "nvarchar") }, Indexes = new() { Index("ix_same", false, null, "Code") },
                ForeignKeys = new() { new ForeignKeySchema { ReferencedTableName = "Parent", ColumnNames = new() { "Code" }, ReferencedColumnNames = new() { "Code]\"x" }, OnDelete = "NO ACTION", OnUpdate = "NO ACTION" } } };
            var schema = new DbSchema { Name = "Indexes", Tables = new() { parent, child } };
            SqlServerToSQLite.CreateSQLiteDatabase(schema, path, null, true);
            using (var db = new SQLiteConnection(Connection(path)))
            {
                db.Open();
                // Two prices that SQL Server tells apart and SQLite does not.
                using var fill = new SQLiteCommand("INSERT INTO Parent VALUES(1,'a',1234567890123456789.01,1),(2,'b',1234567890123456789.02,0),(3,NULL,1,0),(4,NULL,2,1)", db); fill.ExecuteNonQuery();
            }
            using (var stop = new CancellationTokenSource())
            {
                try { SqlServerToSQLite.CreateIndexes(schema, path, null, new(), _ => stop.Cancel(), stop.Token); throw new Exception("Not canceled"); }
                catch (OperationCanceledException) { }
            }
            var errors = new List<MigrationIssue>(); var steps = new List<string>();
            int created = SqlServerToSQLite.CreateIndexes(schema, path, null, errors, steps.Add);
            Check(created == 8 && steps.Count == 8, $"{created} indexes were created in {steps.Count} steps");
            Check(errors.Select(error => error.ToString()).SequenceEqual([
                "dbo.Parent.UQ_Price: different; values are no longer unique after conversion; created as a non-unique index.",
                "dbo.Parent.UX_Text: different; condition ([Code]]\"x]=N'a') is not supported; created without it as a non-unique index.",
                "dbo.Parent.CS: not converted; NONCLUSTERED COLUMNSTORE indexes are not supported by SQLite."]), "Index messages differ: " + string.Join(" / ", errors));
            using var check = new SQLiteConnection(Connection(path)); check.Open();
            var found = new List<string>();
            using (var reader = new SQLiteCommand("SELECT name || ':' || (sql LIKE 'CREATE UNIQUE%') || ':' || (sql LIKE '% WHERE %') FROM sqlite_master WHERE type='index' AND sql IS NOT NULL ORDER BY name COLLATE NOCASE", check).ExecuteReader())
                while (reader.Read()) found.Add(reader.GetString(0));
            Check(found.SequenceEqual(["Child_ix_same:0:0", "IX_Same:0:0", "Parent_Child:0:0", "Parent_sqlite_x:0:0", "UQ_Code:1:0", "UQ_Price:0:0", "UX_Active:1:1", "UX_Text:0:0"]), "Indexes differ: " + string.Join(", ", found));
            void Run(string sql, bool accepted)
            {
                bool done = true;
                try { using var command = new SQLiteCommand("PRAGMA foreign_keys=ON; " + sql, check); command.ExecuteNonQuery(); } catch (SQLiteException) { done = false; }
                Check(done == accepted, (accepted ? "Refused: " : "Accepted: ") + sql);
            }
            Run("INSERT INTO Parent VALUES(5,'a',3,0)", false); Run("INSERT INTO Parent VALUES(5,'c',3,1)", false); Run("INSERT INTO Parent VALUES(5,'c',3,0)", true);
            Run("INSERT INTO Child VALUES(1,'c')", true); Run("INSERT INTO Child VALUES(2,'none')", false);
            return Task.CompletedTask;
        });
        await test("Procedure options, enclosed parameters and SET assignments are converted, and default values are kept", () =>
        {
            var directory = Path.Combine(root, "procedure-set"); Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, "set.db");
            Column Field(string name, string type, string value) => new() { Name = name, Type = type, Default = value, IsNullable = true };
            Proc Procedure(string name, string sql) => new() { Name = name, SchemaName = "dbo", CreateSql = $"CREATE PROC dbo.{name} {sql}" };
            var schema = new DbSchema
            {
                Name = "Set",
                Tables = new() { new TableStruct { Name = "T", TableSchemaName = "dbo", Columns = new List<Column>
                {
                    Field("Id", "int", ""), Field("A", "nvarchar", "(N'待审核')"), Field("B", "nvarchar", "(N'it''s (5) ok')"), Field("C", "varchar", "('GETDATE')"), Field("D", "int", "((-1))"),
                    Field("E", "datetime", "(getdate())"), Field("F", "nvarchar", "(NULL)"), Field("G", "uniqueidentifier", "(newid())"), Field("H", "int", "((1)+(2))"), Field("I", "nvarchar", "(N'5')"),
                    Field("U", "datetime2", "(getutcdate())"), Field("Tm", "time", "(getdate())"), Field("Dy", "date", "(sysdatetime())"), Field("Dc", "datetime", "(CONVERT([date],getdate()))"), Field("Later", "datetime", "(dateadd(day,(7),getdate()))")
                } } },
                Procedures = new()
                {
                    Procedure("Options", "(@id int, @n int = 2) WITH RECOMPILE, EXECUTE AS 'dbo' AS SET NOCOUNT ON BEGIN SELECT @id, @n SET NOCOUNT OFF END"),
                    Procedure("Simple", "AS DECLARE @a int, @t nvarchar(20) SET @a = 3 SET @t = N'x;y' SELECT @a, @t"),
                    // A variable that changes between two queries has two values.
                    Procedure("Changed", "@id int AS SELECT @id AS V; SET @id = @id + 1; SELECT @id AS V; SET @id = 9; UPDATE T SET D = @id; SELECT @id AS V"),
                    // The assignments run in the order in which they were written.
                    Procedure("LastMonth", "AS DECLARE @y int, @m int; SET @y = YEAR(GETDATE()); SET @m = MONTH(GETDATE()) - 1; IF @m = 0 SET @y = @y - 1; DECLARE @old int = @y; IF @m = 0 SET @m = 12; SET @y = @y + 1; SELECT @old, @m, @y"),
                    Procedure("Computed", "@id int AS DECLARE @a int = 1, @b int; SET @a = @id * 2; SELECT @a; SET @b = @a; SELECT @b; SELECT @id; SET @a = 5; SELECT @a"),
                    // Without semicolons: CASE is part of the query, IF starts a statement.
                    Procedure("Case", "@id int AS SELECT CASE WHEN @id > 3 THEN 1 ELSE 0 END SET @id = 9 SELECT @id IF @id > 1 SET @id = 0; SELECT @id"),
                    Procedure("Option", "WITH SCHEMABINDING AS SELECT 1")
                }
            };
            var result = SqlServerToSQLite.CreateSQLiteDatabase(schema, path, null, true);
            string[] defaults = Messages(MigrationKind.Default), procedures = Messages(MigrationKind.Procedure);
            string[] Messages(MigrationKind kind) => result.Issues.Where(issue => issue.Kind == kind).Select(issue => issue.ToString()).ToArray();
            Check(defaults.SequenceEqual(["dbo.T.G: left out; default value (newid()) is not supported; created without it.", "dbo.T.H: left out; default value ((1)+(2)) is not supported; created without it.", "dbo.T.Later: left out; default value (dateadd(day,(7),getdate())) is not supported; created without it."]), "Default messages differ: " + string.Join(" / ", defaults));
            Check(procedures.Length == 1 && procedures[0] == "dbo.Option: not converted; Unsupported procedure option: SCHEMABINDING", "Procedure messages differ: " + string.Join(" / ", procedures));
            using var db = new SQLiteConnection(Connection(path)); db.Open();
            string Rows(string sql, params IDataParameter[] parameters)
            {
                using var command = new SQLiteCommand(sql, db); command.Parameters.AddRange(parameters.Cast<SQLiteParameter>().ToArray());
                using var reader = command.ExecuteReader(); var rows = new List<string>();
                do while (reader.Read()) rows.Add(string.Join("|", Enumerable.Range(0, reader.FieldCount).Select(i => Convert.ToString(reader[i])))); while (reader.NextResult());
                return string.Join(" ", rows);
            }
            string Run(string name, params IDataParameter[] supplied)
            {
                var script = SQLiteProcedureScripts.Load(db, name);
                var rows = new List<string>();
                using var transaction = db.BeginTransaction();
                SQLiteProcedureScripts.RunAt(db, transaction, script.Definition, supplied, new DateTime(2026, 1, 15),
                    reader => { while (reader.Read()) rows.Add(string.Join("|", Enumerable.Range(0, reader.FieldCount).Select(i => Convert.ToString(reader[i])))); });
                transaction.Commit();
                return string.Join(" ", rows);
            }
            Rows("INSERT INTO T(Id) VALUES(1)");
            Check(Rows("SELECT A,B,C,D,F IS NULL,length(E),I FROM T") == "待审核|it's (5) ok|GETDATE|-1|1|19|5", "Default values differ: " + Rows("SELECT A,B,C,D,F IS NULL,length(E),I FROM T"));
            // SQL Server times are local, and copied dates end with 00:00:00.
            string today = DateTime.Today.ToString("yyyy-MM-dd");
            Check(Rows("SELECT ABS(strftime('%s',E) - strftime('%s','now','localtime')) < 5, ABS(strftime('%s',U) - strftime('%s','now')) < 5, length(Tm) FROM T") == "1|1|8" && Rows("SELECT Dy || '/' || Dc FROM T") is var days && (days == $"{today} 00:00:00/{today} 00:00:00" || DateTime.Now.TimeOfDay.TotalMinutes < 1), "The time of the default values differs: " + Rows("SELECT E || '/' || U || '/' || Tm || '/' || Dy || '/' || Dc FROM T"));
            Check(Run("Options", new SQLiteParameter("@id", 7L)) == "7|2" && Run("Simple") == "3|x;y", "Options or simple assignments differ");
            Check(Run("Changed", new SQLiteParameter("@id", 4L)) == "4 5 9" && Rows("SELECT D FROM T") == "9", "A changed variable has the wrong value: " + Run("Changed", new SQLiteParameter("@id", 4L)));
            Check(Run("LastMonth") == "2025|12|2026", "Assignments ran in the wrong order: " + Run("LastMonth"));
            Check(Run("Computed", new SQLiteParameter("@id", 4L)) == "8 8 4 5", "A computed value differs: " + Run("Computed", new SQLiteParameter("@id", 4L)));
            Check(Run("Case", new SQLiteParameter("@id", 4L)) == "1 9 0", "Statements were separated wrongly: " + Run("Case", new SQLiteParameter("@id", 4L)));
            var exported = SQLiteSqlServerExporter.Generate(Connection(path));
            Check(exported.Procedures == 6 && exported.Sql.Contains("[Case]") && exported.Sql.Contains("[Computed]"),
                $"Reverse conversion count {exported.Procedures}: " + string.Join(" / ", exported.Issues));
            return Task.CompletedTask;
        });
        await test("IF, RETURN and values from queries run as in SQL Server", () =>
        {
            var directory = Path.Combine(root, "procedure-flow"); Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, "flow.db");
            Column Field(string name, string type, int length = 0, int? scale = null, bool key = false) => new() { Name = name, Type = type, MaxLength = length, Scale = scale, IsNullable = !key, IsPrimaryKey = key, Default = "" };
            Proc Procedure(string name, string sql) => new() { Name = name, SchemaName = "dbo", CreateSql = $"CREATE PROC dbo.{name} {sql}" };
            var schema = new DbSchema
            {
                Name = "Flow",
                Tables = [new() { Name = "T", TableSchemaName = "dbo", Columns = [Field("Id", "int", key: true), Field("S", "nvarchar", 40), Field("P", "decimal", 0, 2), Field("D", "datetime")] },
                    new() { Name = "L", TableSchemaName = "dbo", Columns = [Field("K", "nvarchar", 40), Field("N", "decimal", 0, 2), Field("D", "datetime")] }],
                Procedures =
                [
                    Procedure("Upsert", "@id int, @s nvarchar(40) AS SET NOCOUNT ON IF EXISTS (SELECT 1 FROM T WHERE Id = @id) UPDATE T SET S = @s WHERE Id = @id ELSE BEGIN INSERT INTO T(Id, S) VALUES(@id, @s) PRINT 'new' INSERT INTO L(K) SELECT 'new' END"),
                    // Without a row, the variables keep their values. The int variable cuts 12.75, and Chinese characters take two bytes.
                    Procedure("Read", "@id int AS DECLARE @p int = 5, @d datetime, @s varchar(4) = 'none'; SELECT @p = P, @d = D, @s = S FROM T WHERE Id = @id; INSERT INTO L(K, N, D) VALUES(@s, @p, @d); IF @d = '20260105' SET @p += 1; ELSE IF @p > 4 SET @p = (SELECT COUNT(*) FROM T); INSERT INTO L(N) SELECT @p"),
                    Procedure("Stop", "@id int = NULL AS IF @id IS NULL BEGIN INSERT INTO L(K) VALUES('stop'); RETURN; END; IF @id > 1.5 DELETE FROM T WHERE Id = @id; INSERT INTO L(K) VALUES(CASE WHEN @id > 1 THEN 'big' ELSE 'small' END)"),
                    Procedure("Total", "AS DECLARE @t decimal(9, 2) = 0; SELECT @t = @t + P FROM T; INSERT INTO L(N) VALUES(@t); INSERT INTO L(K) VALUES('end')"),
                    // Nothing of an IF that is not converted completely is run, nor what follows.
                    Procedure("Loop", "@id int AS INSERT INTO L(K) VALUES('start'); IF @id = 1 BEGIN DELETE FROM T; WHILE @id < 3 SET @id = @id + 1; END INSERT INTO L(K) VALUES('end')"),
                    Procedure("Temp", "@id int AS IF OBJECT_ID('tempdb..#t') IS NOT NULL DROP TABLE #t; DELETE FROM T")
                ]
            };
            var result = SqlServerToSQLite.CreateSQLiteDatabase(schema, path, null, true);
            string messages = string.Join(" / ", result.Issues.Where(issue => issue.Kind == MigrationKind.Procedure));
            Check(result.Issues.Count(issue => issue.Kind == MigrationKind.Procedure) == 3 && messages.Contains("dbo.Total: partly converted; Adding up the rows") && messages.Contains("dbo.Loop: partly converted; Control flow") && messages.Contains("dbo.Temp: not converted"), "Messages differ: " + messages);
            using var access = DbAccessFactory.Create(Connection(path), "SQLITE");
            string Rows(string sql)
            {
                using var db = new SQLiteConnection(Connection(path)); db.Open();
                using var command = new SQLiteCommand(sql, db); using var reader = command.ExecuteReader(); var rows = new List<string>();
                do while (reader.Read()) rows.Add(string.Join("|", Enumerable.Range(0, reader.FieldCount).Select(i => Convert.ToString(reader[i], System.Globalization.CultureInfo.InvariantCulture)))); while (reader.NextResult());
                return string.Join(" ", rows);
            }
            void Run(string name, string expected, params IDataParameter[] supplied)
            {
                Rows("DELETE FROM T; DELETE FROM L; INSERT INTO T VALUES(1, '中文字', 12.75, '2026-01-05 00:00:00'), (2, 'b', 2, NULL)");
                ((SQLiteDbAccess)access).RunProcedure(name, supplied);
                string found = Rows("SELECT Id || S FROM T ORDER BY Id; SELECT '/' || IFNULL(K, '') || IFNULL(N, '') || IFNULL(',' || D, '') FROM L ORDER BY rowid");
                Check(found == expected, $"{name} differs: {found}");
            }
            SQLiteParameter Id(object value) => new("@id", value);
            Run("Upsert", "1中文字 2x", Id(2L), new SQLiteParameter("@s", "x")); Run("Upsert", "1中文字 2b 3x /new", Id(3L), new SQLiteParameter("@s", "x"));
            Run("Read", "1中文字 2b /中文12,2026-01-05 00:00:00 /13", Id(1L)); Run("Read", "1中文字 2b /b2 /2", Id(2L)); Run("Read", "1中文字 2b /none5 /2", Id(9L));
            Run("Stop", "1中文字 2b /stop"); Run("Stop", "1中文字 /big", Id(2L)); Run("Stop", "1中文字 2b /small", Id(1L));
            foreach (var partial in new[] { "Total", "Loop" })
            {
                try { Run(partial, ""); throw new Exception("Partial write was allowed"); }
                catch (InvalidInputException error) when (error.Message.Contains("Writes blocked")) { }
                Check(Rows("SELECT COUNT(*) FROM L; SELECT COUNT(*) FROM T") == "0 2", "Partial procedure changed rows");
            }

            // The script can be edited, but only with complete IF statements.
            var target = access.ShowDbSchema().DefinitionObjects.Single(item => item.Kind == "Procedure" && item.Name == "Stop");
            string sql = access.ReadDefinition(target).Sql;
            Check(SQLiteDefinitionValidator.Prepare(target, sql) == sql, "A converted script cannot be saved");
            foreach (string wrong in new[] { "IF 1 = 1; SELECT 1", "ELSE; SELECT 1", "IF 1 = 1; ELSE; ELSE; END IF", "SET @a; SELECT 1", "SET (@a, b) = SELECT 1, 2", "END IF; SELECT 1", "IF; SELECT 1; END IF", "CREATE TABLE X(A)" })
                try { SQLiteDefinitionValidator.Prepare(target, wrong); throw new Exception("Accepted: " + wrong); } catch (InvalidInputException) { }
            var reversed = SQLiteSqlServerExporter.Generate(Connection(path));
            Check(reversed.Sql.Contains("[Stop]") && reversed.Sql.Contains("RETURN;") && reversed.Sql.Contains("IF (CASE WHEN") &&
                reversed.Issues.Any(i => i.Name == "Read" && i.Outcome == MigrationOutcome.Skipped),
                "Reverse flow conversion: " + string.Join(" / ", reversed.Issues));
            return Task.CompletedTask;
        });
        await test("Dates, text functions and + return the same values as SQL Server", () =>
        {
            // The expected values were read from SQL Server.
            var directory = Path.Combine(root, "expressions"); Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, "expressions.db");
            Column Field(string name, string type, int length = 0, int? scale = null) => new() { Name = name, Type = type, MaxLength = length, Scale = scale, IsNullable = true };
            (string Sql, string Expected)[] queries =
            [
                ("C + '-' + V", "中 文-x-1"), ("C + NULL", ""), ("N'（' + CAST(A AS nvarchar(10)) + N'）'", "（5）"), ("A + B * 2 - (P + 1)", "11.5"), ("RIGHT('000' + CONVERT(varchar(10), A), 3)", "005"),
                ("SUBSTRING(V, CHARINDEX('-', V) + 1, LEN(V))", "1"), ("CHARINDEX('X', V)", "1"), ("CHARINDEX('x', V, 2)", "0"), ("CONCAT(C, NULL, '/', P)", "中 文/12.50"), ("REPLICATE('ab', 2) + SPACE(1) + 'c'", "abab c"),
                ("CONVERT(varchar(7), Dt, 120)", "2026-01"), ("CONVERT(char(8), Dt, 112)", "20260131"), ("CONVERT(varchar(19), Dt, 120)", "2026-01-31 10:20:30"), ("CONVERT(varchar(10), Da, 111)", "2024/02/29"), ("FORMAT(Dt, 'yyyy年MM月')", "2026年01月"),
                ("DATEADD(month, 1, Dt)", "2026-02-28 10:20:30.12"), ("DATEADD(year, -1, Da)", "2023-02-28 00:00:00"), ("DATEADD(hour, 14, Dt)", "2026-02-01 00:20:30.12"), ("Dt - 1", "2026-01-30 10:20:30.12"), ("EOMONTH(Dt, 1)", "2026-02-28 00:00:00"),
                ("DATEADD(month, DATEDIFF(month, 0, Dt), 0)", "2026-01-01 00:00:00"), ("CAST(Dt AS date)", "2026-01-31 00:00:00"), ("DATEDIFF(year, '2025-12-31', Dt)", "1"), ("DATEDIFF(day, Da, Dt)", "702"), ("DATEDIFF(hour, '20260131', Dt)", "10"),
                ("DATEDIFF(week, '2026-01-24', Dt)", "1"), ("DATEPART(weekday, Dt)", "7"), ("DATEPART(week, Dt)", "5"), ("DATEPART(quarter, Dt)", "1"), ("CASE WHEN Da = '20240229' THEN 'same' ELSE 'other' END", "same"), ("CASE WHEN Dt BETWEEN '2026/1/1' AND '2026-01-31' THEN 1 ELSE 0 END", "0"),
                ("CAST(M AS int)", "4"), ("CAST(P AS int)", "12"), ("P / 5", "2.5"), ("A / 2", "2"), ("CAST(25.025 AS decimal(10,2))", "25.03"), ("ISNULL(A, '')", "5"), ("ISNULL(NULLIF(A, 5), '')", "0"), ("AVG(A)", "5"), ("(SELECT COUNT(*) FROM dbo.T) + 1", "2"), ("(SELECT TOP 1 A FROM dbo.T ORDER BY A)", "5"),
                ("CASE WHEN DATEDIFF(minute, GETDATE(), CURRENT_TIMESTAMP) IN (0, 1) AND Dt < DATEADD(day, 1, GETDATE()) THEN 1 END", "1")
            ];
            string[] refused = ["A + C", "C + B", "x.Missing + 1", "CONVERT(varchar(20), Dt)", "CONVERT(varchar(20), Dt, 100)", "C COLLATE Chinese_PRC_CI_AS", "DATEADD(millisecond, 1, Dt)", "Dt - Da", "CASE WHEN A = 1 THEN A ELSE 'x' END", "Da + 1"];
            ViewSchema View(string name, string select) => new() { SchemaName = "dbo", ViewName = name, ViewSQL = $"CREATE VIEW dbo.{name} AS SELECT {select} FROM dbo.T AS x WITH (NOLOCK)" };
            var schema = new DbSchema
            {
                Name = "Expressions",
                Tables = [new() { Name = "T", TableSchemaName = "dbo", Columns = [Field("A", "int"), Field("B", "bigint"), Field("C", "nvarchar", 40), Field("V", "varchar", 20), Field("Dt", "datetime"), Field("Da", "date"), Field("P", "decimal", 0, 2), Field("M", "money")] },
                    new() { Name = "W", TableSchemaName = "dbo", Columns = [Field("A", "int"), Field("C", "nvarchar", 40), Field("Dt", "datetime"), Field("Da", "date")] }],
                ViewDefinitions = [.. queries.Select((query, index) => View("V" + index, "Value = " + query.Sql)), .. refused.Select((sql, index) => View("R" + index, sql + " AS Value"))],
                Procedures = [new() { Name = "Write", SchemaName = "dbo", CreateSql = "CREATE PROC dbo.Write @c nvarchar(20), @d datetime AS INSERT INTO W(A, C, Dt, Da) SELECT A + 1.9, @c + '/' + V, @d, @d FROM T; UPDATE W SET W.C = C + N'号', Da = DATEADD(day, 1, @d) WHERE Dt = @d; SELECT A, C, Dt, Da FROM W" },
                    new() { Name = "Now", SchemaName = "dbo", CreateSql = "CREATE PROC dbo.Now AS SELECT GETDATE() AS D" }]
            };
            var result = SqlServerToSQLite.CreateSQLiteDatabase(schema, path, null, true);
            Check(result.Issues.Where(issue => issue.Kind != MigrationKind.View).Count() == 0, "Procedures were not converted: " + string.Join(" / ", result.Issues));
            Check(result.Issues.Select(issue => issue.Name).SequenceEqual(refused.Select((_, index) => "dbo.R" + index)), "Wrong views were skipped: " + string.Join(" / ", result.Issues));
            Check(result.Issues.SelectMany(issue => issue.Reasons).All(reason => MigrationMessages.Chinese(reason) != MigrationMessages.English(reason)), "A reason has no Chinese text: " + string.Join(" / ", result.Issues.SelectMany(issue => issue.Reasons).Select(MigrationMessages.Chinese)));
            using var db = new SQLiteConnection(Connection(path)); db.Open();
            string Read(string sql, params IDataParameter[] parameters)
            {
                using var command = new SQLiteCommand(sql, db); command.Parameters.AddRange(parameters.Cast<SQLiteParameter>().ToArray());
                using var reader = command.ExecuteReader(); while (!reader.Read()) if (!reader.NextResult()) return "no rows";
                return string.Join("|", Enumerable.Range(0, reader.FieldCount).Select(i => reader.GetFieldType(i) == typeof(DateTime) ? reader.GetString(i) : Convert.ToString(reader[i], System.Globalization.CultureInfo.InvariantCulture)));
            }
            Read("INSERT INTO T VALUES(5, 10, '中 文', 'x-1', '2026-01-31 10:20:30.12', '2024-02-29 00:00:00', 12.5, 3.5)");
            for (int i = 0; i < queries.Length; i++) { string value = Read($"SELECT Value FROM V{i}"); Check(value == queries[i].Expected, $"{queries[i].Sql} returned {value} instead of {queries[i].Expected}"); }
            var script = SQLiteProcedureScripts.Load(db, "Write");
            string written = "";
            script.Execute(db, new Dictionary<string, object?> { ["c"] = "甲", ["d"] = new DateTime(2026, 5, 6, 7, 8, 9) },
                reader =>
                {
                    if (reader.Read()) written = string.Join("|", Enumerable.Range(0, reader.FieldCount).Select(i =>
                        reader.GetFieldType(i) == typeof(DateTime) ? reader.GetString(i) : Convert.ToString(reader[i], System.Globalization.CultureInfo.InvariantCulture)));
                });
            Check(written == "6|甲/x-1号|2026-05-06 07:08:09|2026-05-07 00:00:00", "The procedure wrote other values: " + written);
            Check(SQLiteSqlServerExporter.Generate(Connection(path)).Sql.Contains("GETDATE()"), "GETDATE cannot be turned back");
            return Task.CompletedTask;
        });
        await test("Comparisons ignore the case and char spaces as in SQL Server", () =>
        {
            // The expected values were read from SQL Server.
            var directory = Path.Combine(root, "comparisons"); Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, "comparisons.db");
            Column Field(string name, string type, int length = 0, int? scale = null, bool sensitive = false) => new() { Name = name, Type = type, MaxLength = length, Scale = scale, IsNullable = true, IsCaseSensitive = sensitive };
            (string Where, string Expected)[] conditions =
            [
                ("V = 'ABC'", "1,2"), ("'ABC' = V", "1,2"), ("LEFT(V, 1) = 'A'", "1,2"), ("LEFT(V, 1) IN ('A', 'B')", "1,2,3"), ("V IN (SELECT K FROM U)", "1,2"), ("LEFT(V, 3) IN (SELECT K FROM U)", "1,2"),
                ("V <> 'abc'", "3"), ("CASE LEFT(V, 1) WHEN 'A' THEN 1 ELSE 0 END = 1", "1,2"), ("NULLIF(LEFT(V, 3), 'ABC') IS NULL", "1,2"), ("L1 = 'A'", "1,2"),
                ("Cs = 'ABC'", "2"), ("LEFT(Cs, 1) = 'A'", "2"),
                ("Ch = 'AB'", "1,2"), ("Ch IN ('ab', 'x')", "1,2"), ("Ch = N'中'", "3"), ("Ch = C2", "1,2,3"), ("Ch IN (SELECT C2 FROM T)", "1,2,3"), ("Ch LIKE '%b'", "1,2"), ("Ch = K2", "1,2"),
                ("Num > 5", "1,2"), ("Num = 7", "1"), ("Num IN (SELECT Id + 6 FROM T)", "1"), ("Bt = 'true'", "1"), ("Tm > '09:00'", "2"), ("G = '11111111-2222-3333-4444-555555555555'", "1"),
                ("V LIKE '%[_]%'", "3"), ("V LIKE 'b!_%' ESCAPE '!'", "3"), ("V NOT LIKE 'A%'", "3")
            ];
            (string Sql, string Expected)[] values =
            [
                ("SELECT COUNT(DISTINCT V) FROM T", "2"), ("SELECT COUNT(DISTINCT LEFT(V, 1)) FROM T", "2"), ("SELECT COUNT(*) FROM (SELECT DISTINCT LEFT(V, 1) L FROM T) x", "2"),
                ("SELECT COUNT(*) FROM (SELECT LEFT(V, 1) L FROM T GROUP BY LEFT(V, 1)) x", "2"), ("SELECT TOP 1 V FROM T ORDER BY LTRIM(V) DESC", "b_c"),
                ("SELECT AVG(DISTINCT A) FROM T", "3"), ("SELECT AVG(M) FROM T", "1.6111"), ("SELECT SUM(M / 3) FROM T", "1.611"), ("SELECT AVG(M) OVER (PARTITION BY Id) FROM T WHERE Id = 1", "1.5"),
                ("SELECT REPLACE(V, 'b', 'x') FROM T WHERE Id = 2", "AxC"), ("SELECT REPLACE(V, 'BC', '') FROM T WHERE Id = 2", "A")
            ];
            var schema = new DbSchema
            {
                Name = "Comparisons",
                Tables = [new() { Name = "T", TableSchemaName = "dbo", Columns = [Field("Id", "int"), Field("V", "varchar", 20), Field("Cs", "varchar", 20, sensitive: true), Field("Ch", "char", 5), Field("C2", "char", 3), Field("K2", "varchar", 5), Field("Num", "varchar", 9), Field("Bt", "bit"), Field("Tm", "time"), Field("G", "uniqueidentifier"), Field("M", "money"), Field("A", "int"), Field("P", "decimal", 0, 2)] },
                    new() { Name = "U", TableSchemaName = "dbo", Columns = [Field("K", "varchar", 20)] }, new() { Name = "L", TableSchemaName = "dbo", Columns = [Field("K", "varchar", 30), Field("N", "decimal", 0, 2), Field("D", "datetime"), Field("C", "char", 5), Field("M", "money")] }],
                ViewDefinitions = [new() { SchemaName = "dbo", ViewName = "Base", ViewSQL = "CREATE VIEW dbo.Base AS SELECT *, LEFT(V, 1) AS L1 FROM T", Columns = [Field("L1", "varchar", 1)] },
                    .. conditions.Select((condition, index) => new ViewSchema { SchemaName = "dbo", ViewName = "C" + index, ViewSQL = condition.Where.StartsWith("L1") ? $"CREATE VIEW dbo.C{index} AS SELECT 1 AS Id FROM dbo.Base WHERE {condition.Where}" : $"CREATE VIEW dbo.C{index} AS SELECT Id FROM dbo.T WHERE {condition.Where}" }),
                    .. values.Select((value, index) => new ViewSchema { SchemaName = "dbo", ViewName = "V" + index, ViewSQL = $"CREATE VIEW dbo.V{index} (Value) AS {value.Sql}" }),
                    new() { SchemaName = "dbo", ViewName = "Range", ViewSQL = "CREATE VIEW dbo.Range AS SELECT Id FROM T WHERE V LIKE '[a-c]%'" }],
                Procedures =
                [
                    new() { Name = "Limits", SchemaName = "dbo", CreateSql = "CREATE PROC dbo.Limits @s varchar(3), @c char(4), @p decimal(10, 1), @d date AS DECLARE @t varchar(2); SET @t = 'xyz'; INSERT INTO L(K, N, D, C, M) VALUES(@s + @c + '|' + @t, @p, @d, 'q', @p / 7); INSERT INTO L(N) VALUES('12.345')" },
                    new() { Name = "Codes", SchemaName = "dbo", CreateSql = "CREATE PROC dbo.Codes @c char(5), @d char(2), @v varchar(5), @n int AS DELETE FROM L WHERE K = 'n'; IF @n = 1 INSERT INTO L(K) SELECT 'n' FROM T WHERE Ch = @c; IF @n = 2 INSERT INTO L(K) SELECT 'n' FROM T WHERE Ch = @d; IF @n = 3 INSERT INTO L(K) SELECT 'n' FROM T WHERE Ch = @v; IF @n = 4 INSERT INTO L(K) SELECT 'n' FROM T WHERE K2 = @c; IF @n = 5 INSERT INTO L(K) SELECT 'n' FROM T WHERE Ch IN (@c, @v); IF @n = 6 AND @c = 'AB' AND @c = @d INSERT INTO L(K) SELECT 'n' FROM U" },
                    new() { Name = "Same", SchemaName = "dbo", CreateSql = "CREATE PROC dbo.Same @s varchar(10) AS IF @s = 'abc' INSERT INTO L(K) VALUES('same') ELSE INSERT INTO L(K) VALUES('other')" }
                ]
            };
            var result = SqlServerToSQLite.CreateSQLiteDatabase(schema, path, null, true);
            Check(string.Join(" / ", result.Issues.Select(issue => issue.Name + " " + issue.Outcome)) == "dbo.Range Skipped / dbo.V10 Review", "Messages differ: " + string.Join(" / ", result.Issues));
            Check(result.Issues.SelectMany(issue => issue.Reasons).All(reason => MigrationMessages.Chinese(reason) != MigrationMessages.English(reason)), "A reason has no Chinese text");
            Check(MigrationMessages.Chinese(result.Issues[0].Reasons[0]).EndsWith("：'[a-c]%'") && MigrationMessages.Chinese("SQLite Error 1: 'no such table: X'.") == "找不到表 X", "A quote is missing or left over: " + MigrationMessages.Chinese(result.Issues[0].Reasons[0]));
            using var access = (SQLiteDbAccess)DbAccessFactory.Create(Connection(path), "SQLITE");
            string Read(string sql, string separator = ",")
            {
                using var db = new SQLiteConnection(Connection(path)); db.Open(); using var command = new SQLiteCommand(sql, db);
                using var reader = command.ExecuteReader(); var rows = new List<string>();
                while (reader.Read()) rows.Add(string.Join("|", Enumerable.Range(0, reader.FieldCount).Select(i => Convert.ToString(reader[i], System.Globalization.CultureInfo.InvariantCulture))));
                return string.Join(separator, rows);
            }
            string guid = Convert.ToHexString(new Guid("11111111-2222-3333-4444-555555555555").ToByteArray());
            Read($"INSERT INTO T VALUES(1,'abc','abc','ab   ','ab ','ab','007',1,'08:00:00',X'{guid}',1.5,5,1), (2,'ABC','ABC','AB   ','AB ','ab','12',0,'10:20:30',NULL,2.3333,5,1), (3,'b_c','x','中   ','中 ','x','5',NULL,NULL,NULL,1,2,1); INSERT INTO U VALUES('Abc'), (NULL)");
            for (int i = 0; i < conditions.Length; i++) { string found = Read($"SELECT Id FROM C{i} ORDER BY Id"), expected = conditions[i].Where.StartsWith("L1") ? "1,1" : conditions[i].Expected; Check(found == expected, $"{conditions[i].Where} found {found} instead of {expected}"); }
            for (int i = 0; i < values.Length; i++) { string found = Read($"SELECT * FROM V{i}"); Check(found == values[i].Expected, $"{values[i].Sql} returned {found} instead of {values[i].Expected}"); }
            access.RunProcedure("Limits", [new SQLiteParameter("@s", "abcdef"), new SQLiteParameter("@c", "中"), new SQLiteParameter("@p", 1.25m), new SQLiteParameter("@d", new DateTime(2026, 1, 2, 3, 4, 5))]);
            string limits = Read("SELECT K, N || '', strftime('%Y-%m-%d %H:%M:%S', D), C || '|', M || '' FROM L", ";");
            Check(limits == "abc中  |xy|1.3|2026-01-02 00:00:00|q    ||0.1857;|12.35|||", "The declared types were not used: " + limits);
            for (int i = 1; i <= 6; i++)
            {
                access.RunProcedure("Codes", [new SQLiteParameter("@c", "ab"), new SQLiteParameter("@d", "ab"), new SQLiteParameter("@v", "ab"), new SQLiteParameter("@n", i)]);
                Check(Read("SELECT COUNT(*) FROM L WHERE K = 'n'") == "2", $"char variables are compared wrongly in condition {i}: " + Read("SELECT COUNT(*) FROM L WHERE K = 'n'"));
            }
            access.RunProcedure("Same", [new SQLiteParameter("@s", "ABC")]);
            Check(Read("SELECT K FROM L WHERE K IN ('same','other')") == "same", "IF distinguishes upper and lower case");
            var back = SQLiteSqlServerExporter.Generate(Connection(path));
            Check(!back.Sql.Contains("NOCASE") && back.Sql.Contains("CREATE VIEW [dbo].[C2]"), "The collation was written into the SQL Server script");
            return Task.CompletedTask;
        });
        await test("Editing and imports fill char columns and check lengths in converted databases", () =>
        {
            var directory = Path.Combine(root, "char-columns"); Directory.CreateDirectory(directory);
            string path = Path.Combine(directory, "converted.db"), plain = Path.Combine(directory, "plain.db");
            Column Field(string name, string type, int length = 0) => new() { Name = name, Type = type, MaxLength = length, IsNullable = true };
            var key = Field("Code", "char", 6); key.IsPrimaryKey = true; key.IsNullable = false;
            var id = Field("Id", "int"); id.IsPrimaryKey = true; id.IsNullable = false;
            var initial = Field("State", "char", 3); initial.Default = "('x')";
            var reference = new ForeignKeySchema { ReferencedTableName = "Items" };
            reference.ColumnNames.Add("Code"); reference.ReferencedColumnNames.Add("Code");
            var schema = new DbSchema
            {
                Name = "Chars",
                Tables = [new() { Name = "Items", TableSchemaName = "dbo", Columns = [key] },
                    new() { Name = "Orders", TableSchemaName = "dbo", Columns = [id, Field("Code", "char", 6), Field("Wide", "nchar", 8), Field("V", "varchar", 6), initial], ForeignKeys = [reference] }]
            };
            SqlServerToSQLite.CreateSQLiteDatabase(schema, path, null, true);
            object? Scalar(string file, string sql)
            {
                using var access = DbAccessFactory.Create(Connection(file), "SQLITE"); access.conn.Open();
                using var command = access.conn.CreateCommand(); command.CommandText = sql; return command.ExecuteScalar();
            }
            const string rows = "SELECT group_concat(Id || ':' || ifnull(Code, 'NULL') || ':' || ifnull(Wide, 'NULL') || ':' || ifnull(V, 'NULL') || ':' || ifnull(State, 'NULL'), ';') FROM (SELECT * FROM Orders ORDER BY Id)";
            void Same(string file, string expected, string message) { string? found = Convert.ToString(Scalar(file, rows)); Check(found == expected, message + ": " + found); }

            void Fill(string file)
            {
                Scalar(file, "DELETE FROM Orders");
                using (var items = TableEditorSession.Open(Connection(file), "SQLITE", "", "Items")) items.Insert(new Dictionary<string, object> { ["Code"] = "中b" });
                using (var orders = TableEditorSession.Open(Connection(file), "SQLITE", "", "Orders"))
                {
                    orders.Insert(new Dictionary<string, object> { ["Code"] = "A1", ["Wide"] = "中", ["V"] = "v" });
                    orders.Insert(new Dictionary<string, object> { ["Code"] = DBNull.Value, ["State"] = "" });
                }
                using (var orders = TableEditorSession.Open(Connection(file), "SQLITE", "", "Orders"))
                    orders.Save(orders.Data.Rows[1], new Dictionary<string, object> { ["Code"] = "b2", ["V"] = "w" });
                using var data = new System.Data.DataTable(); data.Columns.Add("Code", typeof(object)); data.Columns.Add("V", typeof(object));
                data.Rows.Add("A1", "v"); data.Rows.Add(1001d, 5d); data.Rows.Add(1001L, "v"); data.Rows.Add("中b", "v"); data.Rows.Add(DBNull.Value, "v");
                using var reader = data.CreateDataReader();
                using var access = (SQLiteDbAccess)DbAccessFactory.Create(Connection(file), "SQLITE"); access.BulkInsert("Orders", reader);
            }
            const string filled = "1:A1    :中   :v:x  ;2:b2    :NULL:w:   ;3:A1    :NULL:v:x  ;4:1001  :NULL:5:x  ;5:1001  :NULL:v:x  ;6:中b   :NULL:v:x  ;7:NULL:NULL:v:x  ";
            Scalar(path, "INSERT INTO Items VALUES('A1    '),('B2    '),('1001  ')");
            Fill(path);
            Same(path, filled, "Values were not filled");
            using (var orders = TableEditorSession.Open(Connection(path), "SQLITE", "", "Orders"))
            {
                try { orders.Save(orders.Data.Rows[0], new Dictionary<string, object> { ["Code"] = "zz" }); throw new Exception("A missing reference was accepted"); }
                catch (Exception ex) when (ex.Message.Contains("FOREIGN KEY")) { }
                orders.Save(orders.Data.Rows[0], new Dictionary<string, object> { ["V"] = "u" });
                Check(Convert.ToString(Scalar(path, "SELECT Code || V FROM Orders WHERE Id=1")) == "A1    u", "Another column changed");
            }
            // The declared lengths are those of SQL Server, and longer texts are refused as there.
            string definition = Convert.ToString(Scalar(path, "SELECT sql FROM sqlite_master WHERE name='Orders'"))!;
            Check(definition.Contains("nchar(4)") && definition.Contains("char(6)"), "Lengths differ: " + definition);
            string? Refused(string column, string value, bool import)
            {
                try
                {
                    if (!import)
                    {
                        using var orders = TableEditorSession.Open(Connection(path), "SQLITE", "", "Orders");
                        orders.Save(orders.Data.Rows[0], new Dictionary<string, object> { [column] = value });
                        return null;
                    }
                    using var data = new System.Data.DataTable(); data.Columns.Add(column); data.Rows.Add(value); using var reader = data.CreateDataReader();
                    using var access = (SQLiteDbAccess)DbAccessFactory.Create(Connection(path), "SQLITE"); access.BulkInsert("Orders", reader); return null;
                }
                catch (RefusedOperationException ex) { return ex.ChineseMessage; }
            }
            foreach (bool import in new[] { false, true })
            {
                foreach (var (column, value, length, most) in new[] { ("V", "1234567", 7, 6), ("V", "中文中文", 8, 6), ("Wide", "12345", 5, 4), ("State", "abcd", 4, 3) })
                    Check(Refused(column, value, import)?.Contains($"长度为 {length}，超过上限 {most}") == true, $"{column} accepted {value}, import {import}: " + Refused(column, value, import));
                foreach (var (column, value, stored) in new[] { ("V", "123456", "123456"), ("V", "中文中", "中文中"), ("V", "éééééé", "éééééé"), ("V", "123456   ", "123456"), ("Wide", "中文中文", "中文中文"), ("State", "ab    ", "ab ") })
                {
                    string? refused = Refused(column, value, import), found = Convert.ToString(Scalar(path, $"SELECT {column} FROM Orders ORDER BY Id" + (import ? " DESC" : "")));
                    Check(refused == null && found == stored, $"{column} stored '{value}' as '{found}', import {import}: {refused}");
                }
            }
            // A backup and a compacted file are still known as converted.
            SQLiteCompaction.Run(Connection(path));
            string backup = SQLiteBackup.Create(Connection(path), new DateTime(2026, 1, 1)); SQLiteBackup.Restore(Connection(path), backup);
            Scalar(path, "DELETE FROM Orders"); Scalar(path, "DELETE FROM Items WHERE Code LIKE '中%'"); Fill(path);
            Same(path, filled, "The mark was lost");

            // Other databases keep what was entered.
            SQLiteConnection.CreateFile(plain);
            using (var created = new SQLiteConnection(Connection(plain)))
            {
                created.Open();
                using var command = new SQLiteCommand("CREATE TABLE Items(Code char(6) PRIMARY KEY); CREATE TABLE Orders(Id INTEGER PRIMARY KEY, Code char(6) REFERENCES Items(Code), Wide nchar(8), V varchar(6), State char(3) DEFAULT 'x'); INSERT INTO Items VALUES('A1'),('b2'),('1001')", created);
                command.ExecuteNonQuery();
            }
            using (var items = TableEditorSession.Open(Connection(plain), "SQLITE", "", "Items")) items.Insert(new Dictionary<string, object> { ["Code"] = "longer than six" });
            Fill(plain);
            Same(plain, "1:A1:中:v:x;2:b2:NULL:w:;3:A1:NULL:v:x;4:1001:NULL:5:x;5:1001:NULL:v:x;6:中b:NULL:v:x;7:NULL:NULL:v:x", "An ordinary database was changed");
            return Task.CompletedTask;
        });
        await test("+ uses the column types of views, subqueries, WITH and UNION", () =>
        {
            var directory = Path.Combine(root, "nested-types"); Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, "nested.db");
            Column Field(string name, string type, int length = 0) => new() { Name = name, Type = type, MaxLength = length };
            (string Sql, string Expected)[] queries =
            [
                ("SELECT A + 1, C + C, CONVERT(varchar(10), D, 120) FROM dbo.Base", "6|xx|2026-01-31"),
                ("SELECT s.N + 1, s.C + '-', DATEADD(day, 1, s.D) FROM (SELECT A AS N, C, D FROM dbo.T) s", "6|x-|2026-02-01 00:00:00"),
                ("SELECT N + 1, X + X FROM (SELECT * FROM (SELECT LEN(C) N, X = LEFT(C, 1) FROM T) a) b", "2|xx"),
                ("SELECT q.V + q.V FROM (SELECT A AS V FROM T UNION ALL SELECT 2.5) q WHERE q.V > 3", "10"),
                // U has a column A with text and T one with numbers: each query uses its own table.
                ("SELECT A + 1, (SELECT A + 'y' FROM U) FROM T", "6|ay"),
                ("SELECT A + 1 FROM T WHERE EXISTS (SELECT 1 FROM U WHERE U.B + T.A = 12 AND A + C = 'ax')", "6"),
                ("WITH c (N, W) AS (SELECT A, C FROM T), d AS (SELECT N + 1 AS M, W FROM c) SELECT M + 1, W + '' FROM d", "7|x"),
                ("WITH r AS (SELECT 1 AS I UNION ALL SELECT I + 1 FROM r WHERE I < 3) SELECT MAX(I) + 1 FROM r", "4")
            ];
            string[] refused = ["SELECT q.V + q.V FROM (SELECT A AS V FROM T UNION ALL SELECT 'a') q", "SELECT A + A FROM T, U", "SELECT Missing + 1 FROM dbo.Unknown"];
            var schema = new DbSchema
            {
                Name = "Nested",
                Tables = [new() { Name = "T", TableSchemaName = "dbo", Columns = [Field("A", "int"), Field("C", "nvarchar", 40), Field("D", "datetime")] }, new() { Name = "U", TableSchemaName = "dbo", Columns = [Field("A", "nvarchar", 40), Field("B", "int")] }],
                ViewDefinitions = [new() { SchemaName = "dbo", ViewName = "Base", ViewSQL = "CREATE VIEW dbo.Base AS SELECT A, C, D FROM T", Columns = [Field("A", "int"), Field("C", "nvarchar", 40), Field("D", "datetime")] },
                    new() { SchemaName = "dbo", ViewName = "Unknown", ViewSQL = "CREATE VIEW dbo.Unknown AS SELECT A AS Missing FROM T" },
                    .. queries.Select(query => query.Sql).Concat(refused).Select((sql, index) => new ViewSchema { SchemaName = "dbo", ViewName = "V" + index, ViewSQL = $"CREATE VIEW dbo.V{index} AS {sql}" })],
                Triggers = ["dbo.T.Added"]
            };
            var result = SqlServerToSQLite.CreateSQLiteDatabase(schema, path, null, true);
            Check(result.Issues.Select(issue => issue.Name).SequenceEqual(["dbo.V8", "dbo.V9", "dbo.V10", "dbo.T.Added"]) && result.Issues[^1].Kind == MigrationKind.Trigger, "Wrong objects were skipped: " + string.Join(" / ", result.Issues));
            Check(MigrationMessages.Chinese(result.Issues[^1].Reasons[0]).Contains("触发器"), "The trigger message is not translated");
            using var db = new SQLiteConnection(Connection(path)); db.Open();
            using (var fill = new SQLiteCommand("INSERT INTO T VALUES(5,'x','2026-01-31 00:00:00'); INSERT INTO U VALUES('a',7)", db)) fill.ExecuteNonQuery();
            for (int i = 0; i < queries.Length; i++)
            {
                using var command = new SQLiteCommand($"SELECT * FROM V{i}", db); using var reader = command.ExecuteReader(); reader.Read();
                string value = string.Join("|", Enumerable.Range(0, reader.FieldCount).Select(column => Convert.ToString(reader[column], System.Globalization.CultureInfo.InvariantCulture)));
                Check(value == queries[i].Expected, $"{queries[i].Sql} returned {value} instead of {queries[i].Expected}");
            }
            return Task.CompletedTask;
        });
        await test("Migration results are grouped, and explained in Chinese", async () =>
        {
            MigrationIssue Issue(MigrationKind kind, string name, MigrationOutcome outcome, params string[] reasons) => new(kind, name, outcome, reasons);
            var report = new MigrationReport(new TableStructureChecks.NoDesktop(), "Done", "完成", "Summary", "摘要", Path.Combine(root, "missing-report.db"),
            [
                Issue(MigrationKind.Procedure, "dbo.P", MigrationOutcome.Partial, "SELECT INTO is not supported.", "Output parameter @o is unavailable; statements using it are skipped.") with { SkippedParts = 2 },
                Issue(MigrationKind.View, "dbo.V", MigrationOutcome.Skipped, "SQL logic error\r\nno such function: GETDATE"),
                Issue(MigrationKind.View, "dbo.W", MigrationOutcome.Skipped, "SQLite Error 1: 'no such table: 订单'."),
                Issue(MigrationKind.Default, "dbo.T.G", MigrationOutcome.Omitted, "default value (newid()) is not supported; created without it."),
                Issue(MigrationKind.Procedure, "dbo.R", MigrationOutcome.Review, "depends on dbo.A, which is not included."), Issue(MigrationKind.Procedure, "dbo.R", MigrationOutcome.Review, "depends on dbo.B, which is not included."),
                Issue(MigrationKind.Index, "dbo.T.I", MigrationOutcome.Skipped, "something new")
            ]);
            string chinese = report.Details((_, text) => text).ReplaceLineEndings("\n"), expected = """
                默认值	dbo.T.G	未保留	不支持默认值 (newid())，建表时没有加上
                索引	dbo.T.I	未转换	something new
                视图	dbo.V	未转换	SQLite 没有函数 GETDATE
                视图	dbo.W	未转换	找不到表 订单
                存储过程	dbo.P	部分转换	跳过 2 条语句：不支持 SELECT INTO；不支持输出参数 @o，用到它的语句已跳过
                存储过程	dbo.R	请检查	依赖 dbo.A，但脚本里没有，请先单独创建；依赖 dbo.B，但脚本里没有，请先单独创建
                """.ReplaceLineEndings("\n");
            Check(chinese == expected, "Chinese details differ:\n" + chinese);
            Check(report.Count == 6 && report.Details((text, _) => text).Contains("Views\tdbo.V\tNot converted\tSQL logic error no such function: GETDATE"), "English details differ: " + report.Details((text, _) => text));
            Check(await report.CopyAsync((_, text) => text) && report.Error == null, "The details were not copied");
            await report.OpenFolderAsync();
            Check(report.Error is ILocalizedError { ChineseMessage: var moved } && moved.StartsWith("文件已被移动或删除"), "A missing file was not reported");
        });
        await test("SQLite SQL Server export writes schema only and keeps source data intact", () =>
        {
            var path=Path.Combine(root,"reverse-schema.db"); SQLiteConnection.CreateFile(path);
            Sql(path,"CREATE TABLE Parent(Id INTEGER PRIMARY KEY AUTOINCREMENT,Name TEXT NOT NULL,Amount REAL); CREATE TABLE Child(ParentId INTEGER,Label TEXT DEFAULT 'x',FOREIGN KEY(ParentId) REFERENCES Parent(Id)); INSERT INTO Parent(Name,Amount) VALUES('keep',1.5); CREATE VIEW ParentNames AS SELECT Name FROM Parent");
            var export=SQLiteSqlServerExporter.Generate(Connection(path));
            Check(export.Tables==2 && export.Procedures==0,"Wrong exported object counts");
            Check(export.Sql.Contains("CREATE TABLE [dbo].[Parent]") && export.Sql.Contains("[Id] BIGINT IDENTITY(1,1) NOT NULL") && export.Sql.Contains("[Name] NVARCHAR(255) NOT NULL"),"SQL Server table structure missing");
            Check(export.Sql.Contains("REFERENCES [dbo].[Parent] ([Id])") && !export.Sql.Contains("CREATE TABLE [dbo].[sqlite_sequence]"),"FK or internal table filtering wrong");
            Check(!export.Sql.Contains("INSERT INTO") && !export.Sql.Contains("'keep'") && Count(path,"Parent")==1,"Reverse export copied or changed data");
            Check(export.Issues.Any(w=>w.ToString().Contains("default omitted")) && export.Issues.Any(w=>w.Kind==MigrationKind.Default) && export.Views==1 && export.Sql.Contains("CREATE VIEW [dbo].[ParentNames] ([Name]) AS"),"Omitted defaults not reported, or the view is missing");
            return Task.CompletedTask;
        });
        await test("The SQL Server script includes indexes and views, and lists what it leaves out", () =>
        {
            var path = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "reverse-indexes")).FullName, "indexes.db"); SQLiteConnection.CreateFile(path);
            Sql(path, """
                CREATE TABLE T(Id INTEGER PRIMARY KEY, Code TEXT NOT NULL UNIQUE, Name TEXT, Kind INTEGER, Price NUMERIC, Day DATETIME, Note TEXT, UNIQUE(Name, Kind));
                CREATE TABLE Child(Code TEXT REFERENCES T(Code), Name TEXT, Kind INTEGER, FOREIGN KEY(Name, Kind) REFERENCES T(Name, Kind));
                CREATE TABLE LongKey(Code TEXT PRIMARY KEY);
                INSERT INTO LongKey VALUES(printf('%.300c', 'x')); INSERT INTO T(Id, Code, Note) VALUES(1, 'a', printf('%.300c', 'x'));
                CREATE INDEX I1 ON T(Kind DESC, Name) WHERE Kind > 1 AND Name = 'it''s';
                CREATE UNIQUE INDEX I2 ON T(Kind) WHERE Kind = 1 OR Id = 2;
                CREATE INDEX I3 ON T(lower(Name)); CREATE INDEX I4 ON T(Note);
                CREATE VIEW B AS SELECT Kind, count(*) AS n, avg(Id) FROM T GROUP BY Kind ORDER BY n; CREATE VIEW A AS SELECT * FROM B WHERE n > 1;
                CREATE VIEW Bad1 AS SELECT group_concat(Name) x FROM T; CREATE VIEW Bad2 AS SELECT * FROM Bad1; CREATE VIEW Bad3 AS SELECT Kind, Name FROM T GROUP BY Kind; CREATE VIEW Bad4 AS SELECT Price / 2 FROM T;
                CREATE TRIGGER Tr AFTER DELETE ON T BEGIN SELECT 1; END
                """);
            var export = SQLiteSqlServerExporter.Generate(Connection(path));
            string sql = export.Sql.ReplaceLineEndings("\n");
            foreach (string part in new[]
            {
                "INDEX [I1] ON [dbo].[T] ([Kind] DESC, [Name]) WHERE [Kind] > 1 AND [Name] = N'it''s';", "CREATE INDEX [I2] ON [dbo].[T] ([Kind]);",
                "CREATE UNIQUE INDEX [UQ_T_Code] ON [dbo].[T] ([Code]);", "CREATE UNIQUE INDEX [UQ_T_Name_Kind] ON [dbo].[T] ([Name], [Kind]) WHERE [Name] IS NOT NULL AND [Kind] IS NOT NULL;",
                "ADD FOREIGN KEY ([Code]) REFERENCES [dbo].[T] ([Code]);", "CREATE VIEW [dbo].[A] ([Kind], [n], [avg(Id)]) AS\nSELECT [B].[Kind], [B].[n], [B].[avg(Id)]\nFROM [dbo].[B]\nWHERE [B].[n] > 1;",
                "SELECT [T].[Kind], COUNT_BIG(*), AVG(CAST([T].[Id] AS FLOAT))\nFROM [dbo].[T]\nGROUP BY [T].[Kind];"
            }) Check(sql.Contains(part), "Missing: " + part + "\n" + sql);
            Check(sql.IndexOf("VIEW [dbo].[B]") < sql.IndexOf("VIEW [dbo].[A]") && !sql.Contains("([Name], [Kind]) REFERENCES"), "Views are in the wrong order, or a foreign key without a usable key was written");
            Check(export is { Tables: 3, Indexes: 4, Views: 2 }, "Wrong counts");
            var issues = export.Issues.Where(issue => issue.Outcome != MigrationOutcome.Review).Select(issue => issue.Name + ": " + string.Join("; ", issue.Reasons.Select(MigrationMessages.Chinese))).ToArray();
            string[] expected =
            [
                "LongKey: 没有带上主键，SQL Server 不能给长文本或二进制列建索引", "I2: 不支持条件 Kind = 1 OR Id = 2，已去掉条件，建成普通索引", "I3: 索引用到了表达式，在 SQL Server 中需要先建计算列",
                "I4: SQL Server 不能给长文本或二进制列建索引", "Child: 引用 T 的外键需要手动转换", "B: 已去掉 ORDER BY，SQL Server 视图不保证顺序，请在查询视图时排序", "Bad1: 视图不支持这种写法：group_concat()",
                "Bad2: 用到的 Bad1 不在脚本里", "Bad3: [T].[Name] 既没有分组，也没有汇总", "Bad4: 小数相除的结果取决于 SQLite 保存的格式，请先将一边乘以 1.0", "Tr: 请手动改写为 SQL Server 写法"
            ];
            Check(issues.SequenceEqual(expected), "Wrong issues: " + string.Join("\n", issues));
            return Task.CompletedTask;
        });
        await test("SQLite text inference respects UTF-16 boundaries, blanks and the 1000-row sample", () =>
        {
            var path=Path.Combine(root,"reverse-text.db");SQLiteConnection.CreateFile(path);
            Sql(path,"CREATE TABLE Sample(Id INTEGER PRIMARY KEY,Exact TEXT,Long TEXT,Emoji TEXT,Blank TEXT,Mixed TEXT,Later TEXT); CREATE TABLE Empty(Value TEXT)");
            using(var db=new SQLiteConnection(Connection(path)))
            {
                db.Open();using var transaction=db.BeginTransaction();
                using var cmd=new SQLiteCommand("INSERT INTO Sample VALUES(@id,@exact,@long,@emoji,@blank,@mixed,@later)",db,transaction);
                foreach(var name in new[]{"id","exact","long","emoji","blank","mixed","later"})cmd.Parameters.Add(new SQLiteParameter("@"+name));
                for(int row=1;row<=1001;row++)
                {
                    cmd.Parameters["@id"].Value=row;
                    cmd.Parameters["@exact"].Value=new string('x',254)+" ";
                    cmd.Parameters["@long"].Value=new string('x',256);
                    cmd.Parameters["@emoji"].Value=string.Concat(Enumerable.Repeat("😀",128));
                    cmd.Parameters["@blank"].Value=row%3==0?DBNull.Value:row%3==1?"":new string(' ',300);
                    cmd.Parameters["@mixed"].Value=row%2==0?(object)123:"abc";
                    cmd.Parameters["@later"].Value=row==1001?new string('x',256):"";
                    cmd.ExecuteNonQuery();
                }
                transaction.Commit();
            }
            var before=File.ReadAllBytes(path);var export=SQLiteSqlServerExporter.Generate(Connection(path));
            Check(export.Sql.Contains("[Exact] NVARCHAR(255)") && export.Sql.Contains("[Long] NVARCHAR(MAX)") && export.Sql.Contains("[Emoji] NVARCHAR(MAX)"),"UTF-16 or 255 boundary incorrect");
            Check(export.Sql.Contains("[Blank] NVARCHAR(255)") && export.Sql.Contains("[Mixed] NVARCHAR(255)") && export.Sql.Contains("[Later] NVARCHAR(255)") && export.Sql.Contains("[Value] NVARCHAR(255)"),"Blank, mixed, empty table or sample boundary incorrect");
            Check(export.Sql.Contains("first 1000") && before.SequenceEqual(File.ReadAllBytes(path)),"Sampling note missing or source changed");
            return Task.CompletedTask;
        });
        await test("Standalone SQLite procedure translation uses current bodies and skips unsupported syntax", () =>
        {
            var directory=Path.Combine(root,"standalone");Directory.CreateDirectory(directory);
            var path=Path.Combine(directory,"standalone.db");SQLiteConnection.CreateFile(path);
            Sql(path,"CREATE TABLE Info(Id INTEGER,Code TEXT); INSERT INTO Info VALUES(1,'keep')");
            using (var db=new SQLiteConnection(Connection(path)))
            {
                db.Open();
                SQLiteProcedures.Create(db,"字符串","AS UPDATE \"Info\" SET Code=substr(rtrim(Code,' '),4); SELECT CAST(strftime('%Y','2026-10-13') AS INTEGER); INSERT INTO Info(Id,Code) VALUES(2,'new'); SELECT AVG(Id), avg(DISTINCT Id + 1) FROM Info;");
                SQLiteProcedures.Create(db,"不支持","AS SELECT Code FROM Info LIMIT 1;");
            }
            SQLiteConnection.ClearAllPools();
            var before=File.ReadAllBytes(path);
            var export=SQLiteSqlServerExporter.Generate(Connection(path));
            Check(export.Procedures==1 && export.Sql.Contains("SUBSTRING(RTRIM(Code), 4, 2147483647)") && export.Sql.Contains("DATEPART(YEAR") && export.Sql.Contains("AVG(CAST(Id AS FLOAT)) , AVG(DISTINCT CAST(Id + 1 AS FLOAT))") && export.Sql.Contains("INSERT INTO Info"),"Common functions/insert not translated");
            Check(export.Issues.Any(w=>w.ToString().Contains("不支持: not converted")),"Unsupported body was not reported");
            Check(before.SequenceEqual(File.ReadAllBytes(path)) && Count(path,"Info")==1,"Source database changed or script executed");
            return Task.CompletedTask;
        });
        await test("SQLite joined updates retain targets, filters and subqueries during SQL Server export", () =>
        {
            var path = Path.Combine(root, "joined-update.db");
            SQLiteConnection.CreateFile(path);
            Sql(path, "CREATE TABLE Ledger(Id INTEGER, Category TEXT, [Check Code] TEXT); CREATE TABLE Map(K INTEGER, Credit TEXT, Debit TEXT);");
            using (var db = new SQLiteConnection(Connection(path)))
            {
                db.Open();
                SQLiteProcedures.Create(db, "MapCodes", """
                    AS
                    UPDATE "Ledger" SET Category=a.Debit, [Check Code]=a.Credit FROM Map a
                    WHERE [Ledger].Id=a.K AND a.Credit IS NOT NULL;
                    UPDATE Ledger AS t SET [Check Code]=a.Debit FROM Map AS a
                    WHERE (t.Id=a.K AND [Check Code] IS NULL);
                    UPDATE Ledger SET Category=(SELECT MAX(Debit) FROM Map WHERE K=Ledger.Id);
                    """);
                SQLiteProcedures.Create(db, "Complex", "AS\nUPDATE Ledger SET Category=a.Debit FROM Map a JOIN Map b ON a.K=b.K WHERE Ledger.Id=a.K;");
                SQLiteProcedures.Create(db, "Self", "AS UPDATE Ledger SET Category=a.Category FROM Ledger a WHERE Ledger.Id=a.Id;");
            }
            var export = SQLiteSqlServerExporter.Generate(Connection(path));
            var sql = export.Sql;
            Check(export.Procedures == 1 && sql.Contains("UPDATE [Ledger] SET Category = a . Debit , [Check Code] = a . Credit FROM [Ledger] INNER JOIN Map a ON [Ledger] . Id = a . K AND a . Credit IS NOT NULL")
                && sql.Contains("UPDATE t SET [Check Code] = a . Debit FROM Ledger AS t INNER JOIN Map AS a ON ( t . Id = a . K AND [Check Code] IS NULL )")
                && sql.Contains("SELECT MAX(Debit) FROM Map WHERE K = Ledger . Id"), "Joined or nested update changed: " + sql);
            Check(export.Issues.Single(i => i.Name == "MapCodes").Reasons.Count == 3 &&
                export.Issues.Single(i => i.Name == "Complex").Reasons.Any(r => MigrationMessages.Chinese(r).StartsWith("第 2 行")) &&
                export.Issues.Any(i => i.Name == "Self" && i.Outcome == MigrationOutcome.Skipped), "Wrong update diagnostics");
            return Task.CompletedTask;
        });
        await test("Independent conversions keep their schemas and cancellation separate", async () =>
        {
            DbSchema Schema(string name) => new()
            {
                Tables = new() { new TableStruct { Name = name, TableSchemaName = "dbo",
                    Columns = new List<Column> { new Column { Name = "Id", Type = "int", Default = "", IsPrimaryKey = true } } } }
            };
            string FileIn(string folder) => Path.Combine(Directory.CreateDirectory(Path.Combine(root, folder)).FullName, "output.db");
            string first = FileIn("migration-one"), second = FileIn("migration-two"), canceled = FileIn("migration-canceled");
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();
            await Task.WhenAll(Task.Run(() => SqlServerToSQLite.CreateSQLiteDatabase(Schema("First"), first, null, true)),
                Task.Run(() => SqlServerToSQLite.CreateSQLiteDatabase(Schema("Second"), second, null, true)),
                Task.Run(() =>
                {
                    try
                    {
                        SqlServerToSQLite.CreateSQLiteDatabase(Schema("Canceled"), canceled, null, true, cancellation.Token);
                        throw new Exception("Expected cancellation");
                    }
                    catch (OperationCanceledException ex) when (ex.CancellationToken == cancellation.Token) { }
                }));
            string[] TableNames(string path)
            {
                using var access = DbAccessFactory.Create(Connection(path), "SQLITE");
                return access.ShowDbSchema().Tables.Select(table => table.Name).ToArray();
            }
            Check(TableNames(first).SequenceEqual(new[] { "First" }) && TableNames(second).SequenceEqual(new[] { "Second" }),
                "Parallel conversions mixed source schemas");
            Check(!File.Exists(canceled), "A canceled migration created an output file");
        });
        await test("Migration publication isolates scripts and preserves old output on cancellation and replacement failure", () =>
        {
            string directory = Directory.CreateDirectory(Path.Combine(root, "migration-publication")).FullName;
            string first = Path.Combine(directory, "first.db"), second = Path.Combine(directory, "second.db");
            DbSchema Schema(int value) => new()
            {
                Tables = new() { new TableStruct { Name = "Items", TableSchemaName = "dbo",
                    Columns = new List<Column> { new Column { Name = "Id", Type = "int", Default = "", IsPrimaryKey = true } } } },
                Procedures = new() { new Proc { Name = "AddItem", SchemaName = "dbo",
                    CreateSql = $"CREATE PROCEDURE dbo.AddItem AS BEGIN INSERT INTO dbo.Items (Id) VALUES ({value}); END" } }
            };
            SQLiteMigrationOutput Stage(string path, int value)
            {
                var output = new SQLiteMigrationOutput(path);
                SqlServerToSQLite.CreateSQLiteDatabase(Schema(value), output.DatabasePath, null, true);
                Sql(output.DatabasePath, $"INSERT INTO Items VALUES({value * 10})");
                SQLiteConnection.ClearAllPools();
                return output;
            }
            using (var output = Stage(first, 1)) output.Publish(default);
            using (var output = Stage(second, 2)) output.Publish(default);
            // A folder of DataPie 3.1 at the destination does not belong to the new file, even if that has no procedures.
            LegacyProcedures.Write(first, ("Old", "\"Source\":\"dbo.Old\"", "SELECT 1;"));
            using (var db = DbAccessFactory.Create(Connection(first), "SQLITE")) Check(db.ShowDbSchema() is { ProceduresInFiles: 0 } shown && shown.DefinitionObjects.Single().Name == "AddItem" && shown.Tables.Single().Name == "Items", "Old files were used");
            using (var output = Stage(first, 3))
            using (var cancellation = new CancellationTokenSource())
            {
                cancellation.Cancel();
                try { output.Publish(cancellation.Token); throw new Exception("Expected cancellation"); }
                catch (OperationCanceledException) { }
            }
            using (var output = Stage(first, 3))
            using (var lockedTarget = new FileStream(first, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                try { output.Publish(default); throw new Exception("Expected locked database replacement to fail"); }
                catch (RefusedOperationException ex) when (ex.ChineseMessage.Contains("目标文件正在使用")) { }
            }
            using (var db = DbAccessFactory.Create(Connection(first), "SQLITE"))
            {
                Check(Convert.ToInt64(db.Rows("SELECT Id FROM Items").Rows[0][0]) == 10, "The original database was replaced");
                db.RunProcedure("AddItem");
                Check(Convert.ToInt64(db.Rows("SELECT MIN(Id) FROM Items").Rows[0][0]) == 1, "The original procedures were not restored");
            }
            using (var db = DbAccessFactory.Create(Connection(second), "SQLITE"))
            {
                db.RunProcedure("AddItem");
                Check(Convert.ToInt64(db.Rows("SELECT MIN(Id) FROM Items").Rows[0][0]) == 2, "Another database's procedure was overwritten");
            }
            Check(File.Exists(Path.Combine(directory, "StoredProcedures", "first.db", "Old.txt"))
                && !Directory.EnumerateDirectories(directory, ".dp-*").Any(), "Publication affected unrelated files or left a staging directory");
            return Task.CompletedTask;
        });
    }
}
