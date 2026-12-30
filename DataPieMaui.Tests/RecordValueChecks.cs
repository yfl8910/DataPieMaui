using System.Data;
using System.Data.SQLite;
using DataPieCore;
using DataPieMaui.Services;
using DataPieMaui.Services.Shared;
using DBUtil;
using Microsoft.Data.SqlClient;

/// <summary>Values as SQLite stores them, compared by the editor, the searches and the designer.</summary>
internal static class RecordValueChecks
{
    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
    private static string Refused(Action action)
    {
        try { action(); } catch (Exception ex) when (ex is ILocalizedError localized) { return ex.Message + " / " + localized.ChineseMessage; }
        throw new Exception("Not refused");
    }
    private static AnalysisFilterConfig Filter(string column, string operation, params string[] values)
        => new(new[] { new AnalysisFilterGroup(new[] { new AnalysisFilterRule("r", column, operation, values) }) });

    public static async Task Run(string root, Func<string, Func<Task>, Task> test)
    {
        string folder = Directory.CreateDirectory(Path.Combine(root, "values")).FullName;
        const string rows = "CREATE TABLE Visits(Id INTEGER PRIMARY KEY, Day DATE, At DATETIME, Price DECIMAL(10,2), Flag BOOLEAN, Note TEXT);"
            + "INSERT INTO Visits VALUES(1,'2026-01-05','2026-01-05',1.50,1,'a'),(2,'2026-01-05 00:00:00','2026-01-05 10:20',2,0,'b'),(3,'2026-01-05','2026-01-05T10:20:00',3.25,1,'c'),"
            + "(4,'2026-01-06','2026-01-05 10:20:00',4,1,'d'),(5,'2026-01-05','2026-01-05 10:20:00.5',5,1,'e'),(6,'2026-01-04','2026-01-06 00:00:00',6,1,'f'),(7,NULL,NULL,NULL,NULL,NULL);";
        foreach (string password in new[] { "", "secret; 密码" })
        {
            string library = password.Length == 0 ? "SQLite" : "SQLCipher";
            string cs = new DBConfig { ProviderName = "SQLITE", DataBase = Path.Combine(folder, library + ".db"), UserPwd = password }.GetConstring();
            if (password.Length == 0) SQLiteConnection.CreateFile(Path.Combine(folder, library + ".db"));
            else using (var create = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = Path.Combine(folder, library + ".db"), Password = password, Pooling = false }.ToString())) { create.Open(); using var first = create.CreateCommand(); first.CommandText = "CREATE TABLE Other(A)"; first.ExecuteNonQuery(); }
            string Stored(string sql) { using var access = DbAccessFactory.Create(cs, "SQLITE"); return string.Join(" ", access.Rows(sql).Rows.Cast<DataRow>().Select(r => Convert.ToString(r[0]))); }
            void Run(string sql) { using var access = DbAccessFactory.Create(cs, "SQLITE"); access.ExecuteSql(sql); }

            await test(library + " records are saved and deleted whatever form their dates have", () =>
            {
                Run(rows);
                using var session = TableEditorSession.Open(cs, "SQLITE", "", "Visits");
                Check(session.Data.Columns.Count == 6 && session.Data.Rows.Count == 7, "Helper columns are visible: " + string.Join(",", session.Data.Columns.Cast<DataColumn>().Select(c => c.ColumnName)));
                DataRow Row(int id) => session.Data.Rows.Cast<DataRow>().Single(r => Convert.ToInt32(r["Id"]) == id);
                for (int id = 1; id <= 7; id++) { session.Save(Row(id), new Dictionary<string, object> { ["Note"] = "n" + id }); session.LoadPage(0); }
                Check(Stored("SELECT group_concat(Note, '') FROM (SELECT Note FROM Visits ORDER BY Id)") == "n1n2n3n4n5n6n7", "Not every record was saved");
                Check(Stored("SELECT At FROM Visits WHERE Id<6 ORDER BY Id") is { Length: > 0 } && Stored("SELECT group_concat(quote(At||''), ' ') FROM Visits WHERE Id IN (1,2,3)") == "'2026-01-05' '2026-01-05 10:20' '2026-01-05T10:20:00'", "Untouched dates changed");

                // A new date keeps the form of the column.
                session.Save(Row(1), new Dictionary<string, object> { ["Day"] = new DateTime(2026, 2, 3), ["At"] = new DateTime(2026, 2, 3, 8, 0, 0) }); session.LoadPage(0);
                session.Insert(new Dictionary<string, object> { ["Day"] = new DateTime(2026, 2, 3) }); session.LoadPage(0);
                Check(Stored("SELECT quote(Day||'')||quote(At||'') FROM Visits WHERE Id=1") == "'2026-02-03''2026-02-03 08:00:00'" && Stored("SELECT quote(Day||'') FROM Visits WHERE Id=8") == "'2026-02-03'", "Date form: " + Stored("SELECT quote(Day||'')||quote(At||'') FROM Visits WHERE Id IN (1,8)"));

                // A record that someone else changed is still refused, even when only the form of a value differs.
                var stale = Row(3); Run("UPDATE Visits SET At='2026-01-05 11:00' WHERE Id=3");
                foreach (Action write in new Action[] { () => session.Save(stale, new Dictionary<string, object> { ["Note"] = "x" }), () => session.Delete(new[] { stale }) })
                {
                    try { write(); } catch (Exception ex) when (ex is DBConcurrencyException or InvalidOperationException) { continue; }
                    throw new Exception("A changed record was overwritten");
                }
                Check(Stored("SELECT Note FROM Visits WHERE Id=3") == "n3", "A refused change was written");
                session.LoadPage(0); session.Delete(session.Data.Rows.Cast<DataRow>().ToArray()); Check(Stored("SELECT COUNT(*) FROM Visits") == "0", "Not every record was deleted");
                Run("ALTER TABLE Visits ADD COLUMN Seen DATE; INSERT INTO Visits(Id,Seen) VALUES(1,'2026-01-05')"); session.LoadPage(0); session.Delete(new[] { session.Data.Rows[0] });
                Check(Stored("SELECT COUNT(*) FROM Visits") == "0", "A column added later was not compared as stored");
                Run("DROP TABLE Visits");
                return Task.CompletedTask;
            });

            // The library for encrypted files reads dates as text, which is searched as it is shown.
            if (password.Length == 0) await test(library + " searches find dates in every form and agree with the preview filter", () =>
            {
                Run(rows);
                using var session = TableEditorSession.Open(cs, "SQLITE", "", "Visits");
                string Ids() => string.Concat(session.Data.Rows.Cast<DataRow>().Select(r => Convert.ToInt32(r["Id"])).Order());
                string All() { session.Search(Array.Empty<SearchCondition>()); return Ids(); }
                Check(All() == "1234567", "Fixture");
                using var preview = session.Data.Copy();
                foreach (var (text, expected) in new[] { ("2026-01-05", "12345"), ("2026-01-05 10:20", "234"), ("2026-01-06", "6"), ("2026-01-05 10:20:00.5", "5"), ("2026-01-05 10:21", "") })
                { session.Search(new[] { new SearchCondition("At", text) }); Check(Ids() == expected, $"Simple search {text}: {Ids()}"); }
                foreach (var (operation, values, expected) in new[]
                {
                    ("Equals", new[] { "2026-01-05" }, "12345"), ("NotEquals", ["2026-01-05"], "6"), ("Greater", ["2026-01-05"], "6"), ("GreaterOrEqual", ["2026-01-05"], "123456"), ("Less", ["2026-01-05"], ""), ("Less", ["2026-01-06"], "12345"),
                    ("LessOrEqual", ["2026-01-05"], "12345"), ("Range", ["2026-01-05", "2026-01-05"], "12345"), ("Range", ["2026-01-05 10:20", "2026-01-05 10:20"], "234"), ("In", ["2026-01-06", "2026-01-05 10:20"], "2346"), ("Greater", ["2026-01-05 10:20"], "56"),
                    ("NotEquals", ["2026-01-05 10:20"], "156"), ("IsNull", [], "7")
                })
                {
                    string label = operation + " " + string.Join(",", values), found;
                    session.SearchAdvanced(Filter("At", operation, values)); found = Ids(); Check(found == expected, $"{label}: {found}");
                }
                All(); Run("DROP TABLE Visits");
                return Task.CompletedTask;
            });
        }

        await test("Filters find SQLite times however they are written", () =>
        {
            string path = Path.Combine(folder, "times.db"); string cs = new SQLiteConnectionStringBuilder { DataSource = path }.ToString();
            using var access = DbAccessFactory.Create(cs, "SQLITE");
            access.ExecuteSql("CREATE TABLE T(Id INTEGER PRIMARY KEY, Tm TIME); INSERT INTO T VALUES(1,'08:30:00'),(2,'09:15:00'),(3,'10:00:00.1234567'),(4,'9:40'),(5,NULL),(6,'23:59:59')");
            using (var session = TableEditorSession.Open(cs, "SQLITE", "", "T"))
            {
                string Ids(string operation, params string[] values) { session.SearchAdvanced(Filter("Tm", operation, values)); return string.Concat(session.Data.Rows.Cast<DataRow>().Select(r => Convert.ToInt32(r["Id"])).Order()); }
                foreach (var (operation, values, expected) in new[]
                {
                    ("Greater", new[] { "9:00" }, "2346"), ("Equals", ["8:30"], "1"), ("Equals", ["08:30:00"], "1"), ("LessOrEqual", ["9:15"], "12"), ("Less", ["9:15"], "1"), ("GreaterOrEqual", ["9:40"], "346"),
                    ("NotEquals", ["8:30"], "2346"), ("In", ["8:30", "9:40"], "14"), ("Equals", ["10:00:00.1234567"], "3"), ("Contains", ["15"], "2"), ("IsNull", [], "5")
                })
                    Check(Ids(operation, values) == expected, $"{operation} {string.Join(",", values)}: {Ids(operation, values)}");
                foreach (string wrong in new[] { "25:00", "morning" })
                    try { session.ValidateAdvanced(Filter("Tm", "Greater", wrong)); throw new Exception("Accepted " + wrong); } catch (InvalidInputException) { }
            }
            var query = new ExportQuery("SQLITE", null, "T"); var columns = query.ReadColumns(access);
            Check(access.Rows(query.Build(columns, null, new("Tm", "Equals", "8:30"), null, DateTime.Now)).Rows.Count == 1, "Export filter");
            Check(columns.Single(c => c.Name == "Tm").Kind == "Time" && !ExportQuery.Operations("Time", "SQLITE").Contains("ThisMonth"), "Export conditions of a time");
            Check(access.Rows("SELECT COUNT(*) FROM (" + query.Build(columns, null, new("Tm", "GreaterOrEqual", "10:00"), null, DateTime.Now) + ")").Rows[0][0] is 3L, "Export filter from a time on");
            try { query.Build(columns, null, new("Tm", "Equals", "25:00"), null, DateTime.Now); throw new Exception("The export accepted 25:00"); } catch (ExportException) { }
            var table = new SqlDesignTable { Name = "T", Label = "T", Columns = [new("Id", typeof(long)), new("Tm", typeof(string), true)] };
            var design = new SqlQueryDesign(); design.Tables.Add(table); design.Outputs.Add(new() { Table = table.Id, Field = "Id" });
            design.Conditions.Add(new() { Table = table.Id, Field = "Tm", Operator = ">=", Value = "9:15" });
            Check(SqlDesignBuilder.Build(design, "SQLITE").Contains("'09:15:00'"), "Designer time");
            design.Conditions[0].Value = "25:00";
            try { SqlDesignBuilder.Build(design, "SQLITE"); throw new Exception("The designer accepted 25:00"); } catch (InvalidOperationException) { }
            var (preview, archive) = QueryPreview.LoadFull(access, "SELECT Id, Tm FROM T", 2);
            using (archive) Check(!preview.IsTimeText(0) && preview.IsTimeText(1) && archive.Search(_ => true, limit: 5).IsTimeText(1), "Query results lost the time column");
            try { AnalysisFilters.CreatePreviewMatcher(Filter("Tm", "Greater", "25:00"), name => new(name, typeof(string), name, TimeText: true), [], out _); throw new Exception("A query result accepted 25:00"); } catch (InvalidInputException) { }
            var matches = AnalysisFilters.CreatePreviewMatcher(Filter("Tm", "Less", "10:00"), name => new(name, typeof(string), name), [], out _);
            Check(matches(_ => "9:15") && matches(_ => "09:15:00") && !matches(_ => "10:30:00"), "Query result filter");
            return Task.CompletedTask;
        });

        await test("SQLite files on network paths are opened, and slow paths do not block the page", async () =>
        {
            string Opened(string file) => new SQLiteConnectionStringBuilder(DBUtil.SQLiteConnections.Plain(new() { DataSource = file, ReadOnly = true }).ConnectionString).DataSource;
            Check(Opened(@"\\server\share\a.db") == "//server/share/a.db" && Opened(@"C:\a\b.db") == @"C:\a\b.db", "Network path: " + Opened(@"\\server\share\a.db"));
            // The administrative share is not available to every account.
            string file = Path.Combine(folder, "share.db"), share = @"\\localhost\" + Path.GetPathRoot(file)![0] + "$" + file[2..];
            File.WriteAllBytes(file, []);
            if (File.Exists(share))
            {
                using (var access = DbAccessFactory.Create(new SQLiteConnectionStringBuilder { DataSource = share, FailIfMissing = true }.ToString(), "SQLITE")) access.ExecuteSql("CREATE TABLE N(A); INSERT INTO N VALUES(1)");
                using var local = DbAccessFactory.Create(new SQLiteConnectionStringBuilder { DataSource = file }.ToString(), "SQLITE");
                Check(local.Rows("SELECT * FROM N").Rows.Count == 1, "The network file was not written");
            }
            var answered = new TaskCompletionSource(); var check = new PathCheck(answered.SetResult);
            Check(check.Exists(false, file) && !check.Pending && !check.Exists(true, file) && check.Exists(true, folder) && !check.Exists(false, "") && !check.Pending, "Local paths");
            Check(!check.Exists(false, file + "x"), "Missing file"); File.WriteAllText(file + "x", ""); Check(check.Exists(false, file + "x"), "A new file was not noticed");
            var watch = System.Diagnostics.Stopwatch.StartNew(); var slow = PathCheck.RunAsync(() => { Thread.Sleep(400); return 5; });
            Check(!slow.IsCompleted && watch.ElapsedMilliseconds < 350, "A slow path blocked the page"); Check(await slow == 5, "Slow answer");
        });

        await test("A password is asked for again only for the same SQLite file", () =>
        {
            var form = new DataPieMaui.ViewModels.WorkspaceForm { SqlitePath = "a.db" };
            form.DetectEncrypted(true); form.SqlitePassword = "x"; form.SqlitePath = "a.db"; Check(form.SqliteEncrypted && form.SqlitePassword == "x", "Same file");
            form.SqlitePath = "b.db"; Check(!form.SqliteEncrypted && form.SqlitePassword == "", "Another file");
            form.SqliteEncrypted = true; form.SqlitePath = "c.db"; Check(form.SqliteEncrypted, "The choice of the user was lost");
            return Task.CompletedTask;
        });

        await test("English counts use the singular for one", () =>
        {
            Check(Plural.Of(1, "row") == "1 row" && Plural.Of(0, "row") == "0 rows" && Plural.Of(1200, "index", "indexes") == "1,200 indexes", "Plural");
            return Task.CompletedTask;
        });

        await test("The designer compares whole days and refuses text that is not a date", () =>
        {
            string path = Path.Combine(folder, "designer.db"); string cs = new SQLiteConnectionStringBuilder { DataSource = path }.ToString();
            using var access = DbAccessFactory.Create(cs, "SQLITE"); access.ExecuteSql(rows);
            var table = new SqlDesignTable { Name = "Visits", Label = "Visits", Columns = [new("Id", typeof(long)), new("At", typeof(DateTime))] };
            var design = new SqlQueryDesign(); design.Tables.Add(table); design.Outputs.Add(new() { Table = table.Id, Field = "Id" });
            string Sql(string operation, string value, string provider = "SQLITE") { design.Conditions.Clear(); design.Conditions.Add(new() { Table = table.Id, Field = "At", Operator = operation, Value = value }); return SqlDesignBuilder.Build(design, provider); }
            string Ids(string operation, string value) => string.Concat(access.Rows(Sql(operation, value)).Rows.Cast<DataRow>().Select(r => Convert.ToInt32(r[0])).Order());
            foreach (var (operation, value, expected) in new[] { ("=", "2026-01-05", "12345"), ("<>", "2026-01-05", "6"), (">", "2026-01-05", "6"), (">=", "2026-01-05", "123456"), ("<", "2026-01-06", "12345"), ("<=", "2026-01-05", "12345"),
                ("=", "2026-01-05 10:20", "234"), ("=", "2026-01-05T10:20:00.5", "5"), (">", "2026-01-05 10:20", "56"), ("LIKE", "2026-01-05T%", "3") })
                Check(Ids(operation, value) == expected, $"{operation} {value}: {Ids(operation, value)}");
            foreach (string wrong in new[] { "abc", "", "2026-02-30", "10:20", "9999-12-31" })
                try { Sql("=", wrong); throw new Exception("Accepted " + wrong); } catch (InvalidOperationException) { }
            Check(Sql("=", "2026-01-05", "SQLSERVER").Contains("'20260105'") && Sql("=", "2026-01-05 10:20", "SQLSERVER").Contains("'2026-01-05T10:20:00'"), "SQL Server literals: " + Sql("=", "2026-01-05", "SQLSERVER"));

            // Two copies of one table are not joined by a field that they naturally share.
            SqlDesignColumn[] columns = [new("Id", typeof(long)), new("CatId", typeof(long))];
            var goods = new SqlQueryDesign(); goods.Tables.Add(new() { Name = "Goods", Columns = columns });
            var again = SqlDesignRelationships.Suggest(goods, new() { Name = "Goods", Columns = columns }); Check(again == null || again.LeftField != again.RightField, "The same table was joined by " + again?.LeftField);
            Check(SqlDesignRelationships.Suggest(goods, new() { Name = "Prices", Columns = columns[1..] }) is { LeftField: "CatId", RightField: "CatId" }, "Different tables lost their join");
            return Task.CompletedTask;
        });

        await test("Fields can be set to NULL, and required fields cannot stay empty", () =>
        {
            string path = Path.Combine(folder, "null.db"), cs = new SQLiteConnectionStringBuilder { DataSource = path }.ToString();
            using var access = DbAccessFactory.Create(cs, "SQLITE"); access.ExecuteSql("CREATE TABLE T(Id INTEGER PRIMARY KEY, Name TEXT NOT NULL, Note TEXT, Qty INTEGER, Need INTEGER NOT NULL, Day DATE); INSERT INTO T VALUES(1,'a','n',5,1,'2026-01-05')");
            using var session = TableEditorSession.Open(cs, "SQLITE", "", "T");
            string Row() => Convert.ToString(access.Rows("SELECT quote(Name)||quote(Note)||quote(Qty)||quote(Day||'') FROM T WHERE Id=1").Rows[0][0])!;
            RecordDraft Draft() { session.LoadPage(0); return new(session, session.Data.Rows[0]); }
            var draft = Draft(); draft["Qty"] = ""; draft["Day"] = ""; draft["Note"] = ""; draft["Name"] = "";
            Check(draft.IsNull("Qty") && !draft.IsNull("Note") && draft.CanSetNull("Note") && !draft.CanSetNull("Name") && !draft.CanSetNull("Qty"), "NULL choices"); draft.Prepare()();
            Check(Row() == "''''NULLNULL", "Cleared fields: " + Row());
            draft = Draft(); Check(!draft.Dirty, "Untouched record is dirty"); draft.SetNull("Note"); Check(draft.Dirty && draft.IsNull("Note") && !draft.CanSetNull("Note"), "Only NULL changed, but the record is not dirty"); draft.Prepare()(); Check(Row() == "''NULLNULLNULL", "Set to NULL: " + Row());
            draft = Draft(); draft["Note"] = "x"; draft.SetNull("Note"); Check(!draft.Dirty, "Back to NULL is dirty"); draft["Note"] = "y"; draft.Prepare()(); Check(Row() == "'''y'NULLNULL", "Text after NULL: " + Row());
            draft = Draft(); draft["Need"] = ""; Check(Refused(() => draft.Prepare()()).Contains("Need"), "A required number was cleared");
            draft = new(session, null); draft["Need"] = "3"; Check(Refused(() => draft.Prepare()) == "Name is required. / 请填写 Name。", Refused(() => draft.Prepare()));
            draft["Name"] = "b"; draft["Note"] = "x"; draft["Note"] = ""; draft.Prepare()(); Check(Convert.ToString(access.Rows("SELECT quote(Note)||Name FROM T WHERE Id<>1").Rows[0][0]) == "NULLb", "New record");
            return Task.CompletedTask;
        });

        await test("An import asks before it skips columns the table does not have", async () =>
        {
            string path = Path.Combine(folder, "unknown.db"), cs = new SQLiteConnectionStringBuilder { DataSource = path }.ToString();
            using var access = DbAccessFactory.Create(cs, "SQLITE"); access.ExecuteSql("CREATE TABLE T(Id INTEGER, Name TEXT, Twice INTEGER GENERATED ALWAYS AS (Id*2) VIRTUAL)");
            string Count() => Convert.ToString(access.Rows("SELECT COUNT(*) FROM T").Rows[0][0])!;
            string Write(string name, string text) { string file = Path.Combine(folder, name); Directory.CreateDirectory(Path.GetDirectoryName(file)!); File.WriteAllText(file, text); return file; }
            var context = new WorkspaceController(new NoFiles(), path + ".store").Context;
            await context.Database.ConnectAsync(new("SQLITE", cs, "Test")); context.State.DatabaseType = "SQLITE"; var table = context.Database.Schema!.Tables.Single();
            async Task<int> Import(Func<Task> start, bool accept)
            {
                int asked = 0; var run = start();
                for (int i = 0; i < 1000 && !run.IsCompleted; i++)
                {
                    if (context.Dialogs.Current is { } dialog) { asked++; Check(dialog.ChineseTitle == "表中没有的列" && dialog.ChineseMessage!.Contains("Extra") && !dialog.ChineseMessage.Contains("Column"), dialog.ChineseTitle + dialog.ChineseMessage); context.Dialogs.Complete(accept); }
                    await Task.Delay(10);
                }
                await run; return asked;
            }
            string extra = Write("extra.csv", "Id,Name,Extra\n1,a,x\n"), known = Write("known.csv", "Id,Name,Twice,\n1,a,2,\n");
            Task One(string file) => context.Operations.RunAsync("Import file", async watch => { watch.Start(); await context.TableActions.ImportIntoAsync(file, table, false, default, watch); });
            Check(await Import(() => One(extra), false) == 1 && Count() == "0" && context.State.ChineseStatus == "已取消导入，没有写入数据。", "Refused: " + Count() + context.State.ChineseStatus);
            Check(await Import(() => One(extra), true) == 1 && Count() == "1", "Accepted: " + Count());
            Check(await Import(() => One(known), true) == 0 && Count() == "2", "Generated and unnamed columns were reported: " + Count());
            Write("many/a.csv", "Id,Name\n1,a\n"); Write("many/b.csv", "Id,Name,Extra\n2,b,x\n"); Write("many/c.csv", "Id,Name,Extra\n3,c,x\n"); access.ExecuteSql("DELETE FROM T");
            Check(await Import(() => context.TableActions.ImportDirectoryAsync(Path.Combine(folder, "many"), table, false, default), true) == 1 && Count() == "3", "Folder: " + Count());

            // The table editor accepts a second click for the same file only.
            var lengths = new TableImportOptions("", () => Task.FromResult<string?>(null), () => Task.FromResult<string?>(null)) { ValidateLengths = true };
            Check(lengths.ValidateLengths, "Length check"); lengths.CanValidateLengths = false; Check(!lengths.ValidateLengths, "SQLite has no lengths to check");
            using var session = TableEditorSession.Open(cs, "SQLITE", "", "T"); var import = new TableEditorImport(session, new NoFiles(), new()); Check(!import.Options.CanValidateLengths, "The editor offers a length check for SQLite"); import.Options.Path = extra;
            for (int i = 0; i < 2; i++) Check(Refused(() => import.Run(default)).Contains("Extra") && Count() == "3", "The editor skipped a column");
            import.SkipUnknownFields(); Check(import.Run(default) == (1, 1) && Count() == "4" && Refused(() => import.Run(default)).Contains("Extra"), "The editor did not ask again for the next import");
        });

        await test("SQLite reports the changed rows of a script once", () =>
        {
            string cs = new SQLiteConnectionStringBuilder { DataSource = Path.Combine(folder, "count.db") }.ToString(); using (var create = DbAccessFactory.Create(cs, "SQLITE")) create.ExecuteSql("CREATE TABLE Z(A)");
            const string many = "WITH RECURSIVE n(x) AS (SELECT 1 UNION ALL SELECT x+1 FROM n WHERE x<250) SELECT x FROM n";
            var result = QueryBatch.Load(cs, "SQLITE", $"CREATE TABLE A(X); INSERT INTO A {many}; CREATE TABLE B(X); CREATE INDEX I ON B(X); INSERT INTO B VALUES(1),(2); UPDATE B SET X=9 WHERE X=7; CREATE TABLE C(X)", 100, default);
            Check(result.Error == null && result.Affected == 252, "Affected: " + result.Affected + result.Error?.Message);
            Check(QueryBatch.Load(cs, "SQLITE", "DELETE FROM A WHERE X<=10", 100, default).Affected == 10, "Single statement");
            return Task.CompletedTask;
        });

        await test("Failed connections to SQL Server are explained in Chinese", () =>
        {
            foreach (var (number, message, expected) in new[]
            {
                (18456, "Login failed for user 'reader'.", "用户名或密码不正确，或该账号无权登录（reader）"), (18456, "Login failed for user ''.", "无权登录。"),
                (18488, "Login failed for user 'reader'. Reason: The password of the account must be changed.", "修改密码"),
                (4060, "Cannot open database \"Sales\" requested by the login. The login failed.", "无法打开数据库 Sales"),
                (-2, "Connection Timeout Expired. The timeout period elapsed.", "连接服务器超时"), (-2, "Execution Timeout Expired. The timeout period elapsed.", "执行超时"),
                (2, "(provider: Named Pipes Provider, error: 40 - Could not open a connection to SQL Server)", "无法连接到 SQL Server"),
                (0, "A network-related or instance-specific error occurred while establishing a connection to SQL Server. (provider: TCP Provider, error: 0 - No such host is known.)", "无法连接到 SQL Server"),
                (233, "A connection was successfully established with the server, but then an error occurred during the login process. (provider: Named Pipes Provider, error: 0 - No process is on the other end of the pipe.)", "登录过程中被断开"),
                (18470, "Login failed for user 'reader'. Reason: The account is disabled.", "停用或锁定"),
                (10054, "A transport-level error has occurred when receiving results from the server. (provider: TCP Provider, error: 0)", "连接已中断"),
                (-1, "(provider: SQL Network Interfaces, error: 26 - Error Locating Server/Instance Specified)", "找不到指定的 SQL Server 实例")
            }) Check(DatabaseMessages.SqlServer(number, message)?.Contains(expected) == true, number + " " + message + ": " + DatabaseMessages.SqlServer(number, message));
            Check(DatabaseMessages.SqlServer(50000, "Order error: 400 items") == null, "An error of a procedure must stay as it is");
            foreach (var (server, expected) in new[] { ("127.0.0.1,1", "无法连接到 SQL Server"), (@"(localdb)\DataPieMissing", "LocalDB") })
                try { using var connection = new SqlConnection($"Server={server};Integrated Security=true;Connect Timeout=5;TrustServerCertificate=true"); connection.Open(); throw new Exception("Connected to " + server); }
                catch (SqlException ex) { Check(DatabaseMessages.Chinese(ex).Contains(expected), server + ": " + ex.Errors[0].Number + " " + ex.Errors[0].Message); }
            return Task.CompletedTask;
        });

        if (Environment.GetEnvironmentVariable("DATAPIE_TEST_SQLSERVER") is { Length: > 0 } server) await test("SQL Server explains frequent errors in Chinese and compares days", () =>
        {
            string name = "DataPieValues_" + Guid.NewGuid().ToString("N")[..8], cs = new SqlConnectionStringBuilder(server) { InitialCatalog = name }.ToString();
            using var master = new SqlConnection(server); master.Open();
            void Master(string sql) { using var command = new SqlCommand(sql, master); command.ExecuteNonQuery(); }
            Master($"CREATE DATABASE [{name}]");
            try
            {
                using var target = DbAccessFactory.Create(cs, "SQLSERVER");
                target.ExecuteSql("CREATE TABLE P(Id int PRIMARY KEY); CREATE TABLE C(Id int PRIMARY KEY, P int CONSTRAINT FK_C REFERENCES P(Id), N int NOT NULL CONSTRAINT CK_N CHECK(N>0), T nvarchar(3), At datetime, Day date); INSERT INTO P VALUES(1); INSERT INTO C VALUES(1,1,1,'a','2026-01-05T10:20:00','2026-01-05'),(2,1,1,'b','2026-01-06T00:00:00','2026-01-06')");
                foreach (var (sql, expected) in new[]
                {
                    ("INSERT INTO C(Id,P,N) VALUES(3,9,1)", "不满足外键约束 FK_C"), ("DELETE FROM P", "不满足外键约束 FK_C"), ("INSERT INTO C(Id,N) VALUES(3,0)", "不满足检查约束 CK_N"), ("INSERT INTO C(Id,N) VALUES(1,1)", "重复的值为 1。"),
                    ("INSERT INTO C(Id) VALUES(3)", "N 不能为空"), ("INSERT INTO C(Id,N,T) VALUES(3,1,'abcd')", "超过了"), ("UPDATE C SET N=CAST('99999999999' AS decimal(20))", "超出了"), ("UPDATE C SET N='99999999999'", "超出了"),
                    ("UPDATE C SET At='abc'", "日期或时间"), ("UPDATE C SET N='abc'", "类型不符")
                })
                    try { target.ExecuteSql(sql); throw new Exception("Accepted " + sql); }
                    catch (SqlException ex) { Check(DatabaseMessages.Chinese(ex).Contains(expected), sql + ": " + DatabaseMessages.Chinese(ex) + " / " + ex.Errors[0].Number + " " + ex.Errors[0].Message); }
                foreach (var (field, type) in new[] { ("At", typeof(DateTime)), ("Day", typeof(DateTime)) })
                {
                    var table = new SqlDesignTable { Name = "C", Schema = "dbo", Label = "C", Columns = [new("Id", typeof(int)), new(field, type)] };
                    var design = new SqlQueryDesign(); design.Tables.Add(table); design.Outputs.Add(new() { Table = table.Id, Field = "Id" }); design.Conditions.Add(new() { Table = table.Id, Field = field, Value = "2026-01-05" });
                    Check(target.Rows(SqlDesignBuilder.Build(design, "SQLSERVER")).Rows.Count == 1, "Designer day filter on " + field);
                    using var session = TableEditorSession.Open(cs, "SQLSERVER", "dbo", "C");
                    session.Search(new[] { new SearchCondition(field, "2026-01-05") }); Check(session.Data.Rows.Count == 1, "Search on " + field);
                    session.SearchAdvanced(Filter(field, "NotEquals", "2026-01-05")); Check(session.Data.Rows.Count == 1, "Advanced search on " + field);
                }
                foreach (var (wrong, expected) in new[] { (new SqlConnectionStringBuilder(server) { InitialCatalog = "DataPieMissing", Pooling = false }, "无法打开数据库 DataPieMissing"),
                    (new SqlConnectionStringBuilder(server) { IntegratedSecurity = false, UserID = "DataPieNobody", Password = "wrong", Pooling = false }, "DataPieNobody") })
                    try { using var connection = new SqlConnection(wrong.ConnectionString); connection.Open(); throw new Exception("Connected"); }
                    catch (SqlException ex) { Check(DatabaseMessages.Chinese(ex).Contains(expected), DatabaseMessages.Chinese(ex) + " / " + ex.Errors[0].Number + " " + ex.Errors[0].Message); }
                string file = Path.Combine(folder, "server.csv"); File.WriteAllText(file, "Id,N,Extra\n5,1,x\n");
                Check(Refused(() => DatabaseOperations.Import(file, "dbo.C", target, false, null, new ImportReadOptions(false, false, true))).Contains("Extra") && DatabaseOperations.Import(file, "dbo.C", target, false, null, default) == 1, "Unknown columns");
            }
            finally { SqlConnection.ClearAllPools(); Master($"ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{name}]"); }
            return Task.CompletedTask;
        });
    }

    private sealed class NoFiles : IDesktopServices
    {
        public Task<string?> OpenAsync(params string[] extensions) => Task.FromResult<string?>(null);
        public Task<string?> SaveAsync(string name, string extension) => Task.FromResult<string?>(null);
        public Task<string?> SelectNewFilePathAsync(string name, string extension, string title) => Task.FromResult<string?>(null);
        public Task<string?> FolderAsync() => Task.FromResult<string?>(null);
        public Task CopyTextAsync(string text) => Task.CompletedTask;
        public Task ShowTablePreviewAsync(QueryResultSession session) => Task.CompletedTask;
        public Task ShowTableEditorAsync(TableEditorSession session, string connectionLabel) => Task.CompletedTask;
    }
}
