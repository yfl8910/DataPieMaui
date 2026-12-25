using DataPieCore;
using DataPieMaui.Components.Pages;
using DataPieMaui.Services;
using DataPieMaui.Services.Shared;
using Microsoft.Data.SqlClient;

internal static class ServerToolsChecks
{
    public static async Task Run(string testRoot, Func<string, Func<Task>, Task> test)
    {
        string root = Path.Combine(testRoot, "server-tools"); Directory.CreateDirectory(root);
        await test("Backup paths and statements are safe", () =>
        {
            foreach (string path in new[] { @"D:\Backup\a.bak", @"\\server\share\a.BAK", "/var/opt/mssql/a.bak", @"D:\it's\a.bak" }) Check(SqlServerBackupPlan.ValidPath(path), "Refused: " + path);
            foreach (string? path in new[] { null, "", "a.bak", @"D:a.bak", @"D:\a.mdf", "D:\\a\n.bak", @" D:\a.bak", @"D:\" + new string('x', 260) + ".bak" }) Check(!SqlServerBackupPlan.ValidPath(path), "Accepted: " + path);
            var plan = new SqlServerBackupPlan("a]b/c", 1, true, null, @"D:\Backup\", true); string suggested = plan.SuggestedPath(new DateTime(2026, 1, 2, 3, 4, 5));
            Check(suggested == @"D:\Backup\a]b_c-20260102-030405.bak" && SqlServerBackupPlan.ValidPath(suggested), "Suggested path is wrong: " + suggested);
            Check((plan with { Folder = "/var/data" }).SuggestedPath(default).StartsWith("/var/data/a]b_c-"), "A Linux folder was joined wrongly");
            string sql = plan.Sql(@"D:\it's\a.bak"); Check(sql.Contains("[a]]b/c]") && sql.Contains("N'D:\\it''s\\a.bak'") && sql.Contains("COPY_ONLY") && sql.Contains("COMPRESSION") && !(plan with { Compress = false }).Sql("x").Contains("COMPRESSION"), "SQL is wrong: " + sql);
            return Task.CompletedTask;
        });

        if (Environment.GetEnvironmentVariable("DATAPIE_TEST_SQLSERVER") is not { Length: > 0 } server) return;
        string name = "DataPie]Tool'" + Guid.NewGuid().ToString("N")[..8], quoted = "[" + name.Replace("]", "]]") + "]", db = new SqlConnectionStringBuilder(server) { InitialCatalog = name }.ToString();
        object? Server(string sql, string? target = null) { using var connection = new SqlConnection(target ?? server); connection.Open(); using var command = connection.CreateCommand(); command.CommandTimeout = 120; command.CommandText = sql; return command.ExecuteScalar(); }
        Server("CREATE DATABASE " + quoted);
        try
        {
            Server("CREATE TABLE Big(Id int IDENTITY PRIMARY KEY, City nvarchar(20) NOT NULL, T char(2000) NOT NULL, Doc nvarchar(max)); INSERT INTO Big(City,T,Doc) SELECT TOP 20000 N'x', 'x', NULL FROM sys.all_objects a CROSS JOIN sys.all_objects b; CREATE INDEX IX ON Big(City) INCLUDE(T); CREATE TABLE Heap(Id int); INSERT INTO Heap VALUES(1),(2),(3); CREATE TABLE Empty(Id int PRIMARY KEY)", db);
            Server("CREATE SCHEMA [s.x]", db); Server("CREATE TABLE [s.x].Heap(Doc varchar(max)); INSERT INTO [s.x].Heap SELECT TOP 100 REPLICATE(CONVERT(varchar(max),'y'),20000) FROM sys.all_objects", db);

            await test("Table sizes match the server's own numbers", () =>
            {
                var space = SqlServerSpace.Read(db); TableSpace Of(string schema, string table) => space.Tables.Single(t => t.Schema == schema && t.Name == table);
                Check(space.Database == name && space.Tables.Count == 4 && space.FileMb > 50 && space.UnusedMb >= 0 && space.UnusedMb < space.FileMb, "Database size is wrong: " + space);
                var big = Of("dbo", "Big"); Check(big.Rows == 20000 && big.DataKb is > 38000 and < 60000 && big.IndexKb is > 38000 and < 60000, "Large table is wrong: " + big);
                using var connection = new SqlConnection(db); connection.Open(); using var command = new SqlCommand("EXEC sp_spaceused N'dbo.Big'", connection); using var reader = command.ExecuteReader(); reader.Read();
                long Kb(int i) => long.Parse(reader.GetString(i).Replace(" KB", "")); Check(Kb(3) + Kb(4) == big.TotalKb, $"Total differs from the server: {Kb(3) + Kb(4)} and {big.TotalKb}");
                Check(Of("dbo", "Heap") is { Rows: 3, IndexKb: 0 } && Of("dbo", "Empty") is { Rows: 0, TotalKb: 0 } && Of("s.x", "Heap") is { Rows: 100, DataKb: > 2000 }, "Small, empty or large-value tables are wrong");
                return Task.CompletedTask;
            });

            await test("A SQL Server backup can be restored and never replaces a file", () =>
            {
                var plan = SqlServerBackup.Prepare(db); Check(plan is { HistoryKnown: true, LastBackup: null, UsedMb: > 50 } && plan.Database == name && SqlServerBackupPlan.ValidPath(plan.SuggestedPath(DateTime.Now)), "Backup was not prepared: " + plan);
                string path = Path.Combine(root, "it's.bak"); var steps = new List<int>();
                var result = SqlServerBackup.Run(db, plan, path, steps.Add);
                Check(result is { Checked: true, SizeBytes: > 1000000 } && File.Exists(path) && steps[^1] == 100 && steps.Count > 5 && steps.SequenceEqual(steps.Order()), "Backup is wrong: " + result + string.Join(",", steps));
                Check(Convert.ToInt32(Server("SELECT COUNT(*) FROM msdb.dbo.backupset WHERE is_copy_only=1 AND database_name=N'" + name.Replace("'", "''") + "'")) == 1 && SqlServerBackup.Prepare(db).LastBackup != null && SqlServerLog.Read(db).LastBackup != null, "Backup is not known");
                long size = new FileInfo(path).Length; try { SqlServerBackup.Run(db, plan, path); throw new Exception("An existing file was accepted"); } catch (RefusedOperationException) { }
                Check(new FileInfo(path).Length == size, "The existing file was changed");
                try { SqlServerBackup.Run(db, plan, Path.Combine(root, "missing", "a.bak")); throw new Exception("A missing folder was accepted"); } catch (SqlException) { }

                string copy = "DataPieCopy" + Guid.NewGuid().ToString("N")[..8], text = path.Replace("'", "''");
                try
                {
                    string Logical(int type) => ((string)Server($"SELECT name FROM {quoted}.sys.database_files WHERE type={type}")!).Replace("'", "''");
                    Server($"RESTORE DATABASE {copy} FROM DISK=N'{text}' WITH MOVE N'{Logical(0)}' TO N'{Path.Combine(root, copy + ".mdf").Replace("'", "''")}', MOVE N'{Logical(1)}' TO N'{Path.Combine(root, copy + ".ldf").Replace("'", "''")}'");
                    Check(Convert.ToInt32(Server($"SELECT COUNT(*) FROM {copy}.dbo.Big")) == 20000, "Restored data differs");
                }
                finally { SqlConnection.ClearAllPools(); Server($"IF DB_ID('{copy}') IS NOT NULL BEGIN ALTER DATABASE {copy} SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE {copy} END"); }
                return Task.CompletedTask;
            });

            await test("Backup and table sizes work from the objects page", async () =>
            {
                var workspace = new WorkspaceController(new TableStructureChecks.NoDesktop(), Path.Combine(root, Guid.NewGuid() + ".store")); var context = workspace.Context;
                // Neither changes the database, so a read-only connection may use both.
                await context.Database.ConnectAsync(new DatabaseConnectionInfo("SQLSERVER", ConnectionAccess.WithReadOnly(db, "SQLSERVER", true), "tools"));
                string path = Path.Combine(root, "page.bak"), shown = ""; SqlServerBackupResult? result = null; bool accept = false; Action<ServerBackupForm>? edit = null;
                context.Dialogs.Changed += () =>
                {
                    if (context.Dialogs.Current is not { } dialog) return;
                    if (dialog.Form is ServerBackupForm { Result: null } form) { form.Path = "x"; Check(!form.Valid, "Invalid path was accepted"); form.Path = path; edit?.Invoke(form); context.Dialogs.Complete(accept); }
                    else if (dialog.Form is ServerBackupForm finished) { result = finished.Result; context.Dialogs.Complete(true); }
                    else if (dialog.Form is TableSpaceForm space) { space.Chosen = accept ? space.Space.Tables.Single(t => t.Schema == "s.x") : null; context.Dialogs.Complete(accept); }
                    else { shown = dialog.ChineseMessage!; context.Dialogs.Complete(true); }
                };
                static Task Within(Task task) => task.WaitAsync(TimeSpan.FromSeconds(30));
                await Within(context.ServerTools.BackupAsync()); Check(!File.Exists(path) && result == null, "Declining made a backup");
                Check(await context.ServerTools.ShowSpaceAsync() == null, "Closing chose a table");
                accept = true; await Within(context.ServerTools.BackupAsync()); Check(result?.Path == path && File.Exists(path) && context.State.ChineseStatus!.StartsWith("数据库已备份到服务器"), "Backup was not reported: " + shown + context.State.Status);
                await Within(context.ServerTools.BackupAsync()); Check(shown.Contains("已有这个文件"), "Existing file was not reported: " + shown);
                var page = new DataPieMaui.Services.Shared.ObjectBrowserSession(workspace); await Within(page.ShowSpaceAsync()); Check(context.ObjectBrowser.Selected is { Schema: "s.x", Name: "Heap" }, "The chosen table was not opened");
                path = Path.Combine(root, "canceled.bak"); result = null; shown = "";
                void CancelNow() { if (context.State.ChineseStatus?.StartsWith("正在备份数据库") == true && context.Operations.CanCancel) context.Operations.Cancel(); }
                context.Changed += CancelNow; await Within(context.ServerTools.BackupAsync()); context.Changed -= CancelNow;
                Check(result == null && context.State.ChineseStatus == "已取消备份。" && !context.State.Busy && File.Exists(path) == shown.Contains("不完整"), "Canceling is wrong: " + shown + context.State.ChineseStatus);
            });
        }
        finally { SqlConnection.ClearAllPools(); Server($"ALTER DATABASE {quoted} SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE {quoted}"); }
    }
    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
}
