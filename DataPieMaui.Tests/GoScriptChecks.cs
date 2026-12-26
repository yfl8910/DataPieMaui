using DataPieCore;
using DataPieMaui.Services.Shared;
using DBUtil;
using Microsoft.Data.SqlClient;

/// <summary>SQL Server scripts whose batches are separated by GO.</summary>
internal static class GoScriptChecks
{
    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }

    public static async Task Run(Func<string, Func<Task>, Task> test)
    {
        await test("Scripts are split at GO lines outside comments and quoted text", () =>
        {
            void Split(string sql, params string[] expected)
            {
                var parts = SqlServerScript.Parts(sql);
                string actual = string.Join("|", parts.Select(p => sql.Substring(p.Start, p.Length).Trim() + (p.Repeat == 1 ? "" : "*" + p.Repeat)));
                Check(actual == string.Join("|", expected), $"{sql} => {actual}");
                Check(parts.All(p => sql.Substring(p.TextStart, p.Text.Length) == p.Text), "A batch lost its place: " + sql);
            }
            Split("SELECT 1", "SELECT 1"); Split("", ""); Split("-- only a comment", "-- only a comment");
            Split("SELECT 1\r\nGO\r\nSELECT 2\r\nGO", "SELECT 1", "SELECT 2"); Split("SELECT 1\n  go -- next\n\nGo\nSELECT 2", "SELECT 1", "SELECT 2");
            Split("GO\n-- first\nSELECT 1\nGO 3\nGO\nSELECT 2\nGO 0", "SELECT 1*3"); Split("GO");
            Split("SELECT 1\nGO;\nSELECT 2", "SELECT 1\nGO;\nSELECT 2"); Split("SELECT 1 GO\nSELECT 2 AS\ngoods", "SELECT 1 GO\nSELECT 2 AS\ngoods");
            Split("SELECT '\nGO\n', [a]]\nGO\n], \"\nGO\n\"\nGO\nSELECT 2", "SELECT '\nGO\n', [a]]\nGO\n], \"\nGO\n\"", "SELECT 2");
            Split("/* /* */\nGO\n*/ SELECT 1 -- '\nGO\nSELECT 2", "SELECT 1 -- '", "SELECT 2"); Split("SELECT 1\nGO\nSELECT 'open\nGO\n", "SELECT 1", "SELECT 'open\nGO");
            return Task.CompletedTask;
        });
        await test("Risky statements are found in every batch of a script", () =>
        {
            string Risk(string sql) => string.Join("; ", SqlRisk.Analyze(sql, "SQLSERVER").Select(w => w.Kind + " " + w.Target));
            Check(Risk("CREATE PROC P AS DELETE FROM A\nGO\nDELETE FROM B\nGO\nDROP TABLE C") == "DeleteAll B; Drop TABLE C", "A batch after a procedure was not checked: " + Risk("CREATE PROC P AS DELETE FROM A\nGO\nDELETE FROM B"));
            Check(Risk("DELETE FROM B\nGO\nSELECT * FROM T WHERE Id=1") == "DeleteAll B" && Risk("DELETE FROM B\nGO\nDELETE FROM B") == "DeleteAll B", "Batches were mixed");
            Check(!SqlRisk.MayChange("SELECT 1\nGO\nSELECT 2\nGO", "SQLSERVER") && SqlRisk.MayChange("SELECT 1\nGO\nUPDATE T SET A=1 WHERE Id=1", "SQLSERVER"), "Reading or changing was recognized wrongly");
            return Task.CompletedTask;
        });
        if (Environment.GetEnvironmentVariable("DATAPIE_TEST_SQLSERVER") is { Length: > 0 } server) await test("GO scripts run batch by batch, stop at an error and show its place", () => { SqlServer(server); return Task.CompletedTask; });
    }

    private static void SqlServer(string server)
    {
        string name = "DataPieGo_" + Guid.NewGuid().ToString("N")[..8], cs = new SqlConnectionStringBuilder(server) { InitialCatalog = name }.ToString();
        using var master = new SqlConnection(server); master.Open();
        void Master(string sql) { using var command = new SqlCommand(sql, master); command.ExecuteNonQuery(); }
        Master($"CREATE DATABASE [{name}]");
        try
        {
            int Execute(string sql) { using var access = DbAccessFactory.Create(cs, "SQLSERVER"); return access.ExecuteSql(sql); }
            QueryBatchResult Query(string sql) => QueryBatch.Load(cs, "SQLSERVER", sql, 100, default);
            string Value(string sql) { var result = Query(sql); return result.Error?.Message ?? string.Join(",", result.Items.Select(item => item.Data.FormatCell(0, 0))); }
            Exception? Error(string sql, bool query) { if (query) try { return Query(sql).Error; } catch (Exception ex) { return ex; } try { Execute(sql); return null; } catch (Exception ex) { return ex; } }

            Check(Execute("CREATE TABLE T(A int)\nGO\nCREATE PROC P AS SELECT COUNT(*) FROM T\nGO\nINSERT T VALUES(1)\nGO 3\nINSERT T VALUES(2)\nGO\nEXEC P") == 4, "Changed rows were not added up");
            Check(Value("EXEC P\nGO\nSELECT MAX(A) FROM T\nGO\nCREATE TABLE #t(X int)\nGO\nINSERT #t VALUES(7)\nGO 2\nSELECT SUM(X) FROM #t") == "4,2,14", "Results or temporary tables were lost between batches: " + Value("EXEC P\nGO\nSELECT MAX(A) FROM T"));
            Check(Value("SELECT 1 A\nGO\nSELECT 2 B\nGO") == "1,2" && Query("SELECT 1 A\nGO 3").Items.Count == 3, "Independent batches were read wrongly");
            // The full result is found again by its number, also in repeated batches.
            var again = Query("CREATE TABLE #r(X int IDENTITY)\nGO\nINSERT #r DEFAULT VALUES; SELECT MAX(X) FROM #r\nGO 3\nSELECT 'last'");
            foreach (var (item, expected) in again.Items.Zip(new[] { "1", "2", "3", "last" }))
            {
                var full = QueryPreview.LoadFull(cs, "SQLSERVER", item.Sql, 100, null, default, item.Index);
                using (full.Archive) Check(full.Preview.FormatCell(0, 0) == expected, "Another result was loaded: " + full.Preview.FormatCell(0, 0));
            }
            try { QueryPreview.LoadFull(cs, "SQLSERVER", "SELECT 1\nGO\nDECLARE @a int", 100, null, default, 1).Archive.Dispose(); throw new Exception("A missing result was not reported"); } catch (QueryResultMissingException) { }

            foreach (bool query in new[] { false, true })
            {
                const string script = "-- a\r\nINSERT T VALUES(5)\r\nGO\r\n\r\nSELECT 1;\r\nSELECT 1/0 AS B;\r\nGO\r\nINSERT T VALUES(6)";
                var place = SqlErrorPlace.Find(Error(script, query)!, script, script, 0);
                Check(place is { Batch: 2, Statement: 0, Line: 6, WholeBatch: false, KeepsEarlier: true } && script.Replace("\r\n", "\n").Substring(place.Start!.Value, place.Length) == "SELECT 1/0 AS B;", "Wrong place of a batch: " + place);
                Check(Value("SELECT COUNT(*) FROM T WHERE A=5") == "1" && Value("SELECT COUNT(*) FROM T WHERE A=6") == "0", "Batches after an error ran, or earlier ones were lost");
                Execute("DELETE FROM T WHERE A=5");
                // A single-line batch, an error inside a procedure and one in its definition.
                const string inside = "SELECT 1\nGO\nEXEC('SELECT 1\n/0')";
                Check(SqlErrorPlace.Find(Error(inside, query)!, inside, inside, 0) is { Batch: 2, Line: 3, WholeBatch: true, Preview: not "" }, "The batch of dynamic SQL was not shown");
                const string definition = "SELECT 1\nGO\n\nCREATE PROC Bad AS\nSELECT 1\nSELEC 2 FROM";
                Check(SqlErrorPlace.Find(Error(definition, query)!, definition, definition, 0) is { Batch: 2, Line: 6, WholeBatch: false }, "The line in a definition was not shown: " + SqlErrorPlace.Find(Error(definition, query)!, definition, definition, 0));
                // A transaction lasts over several batches and does not survive an error.
                foreach (string open in new[] { "BEGIN TRAN; INSERT T VALUES(77)", "SET IMPLICIT_TRANSACTIONS ON; INSERT T VALUES(77)", "BEGIN TRAN\nGO\nINSERT T VALUES(77)" })
                    Check(Error(open, query) is DataPieCore.RefusedOperationException missing && missing.Message.Contains("without COMMIT") && Value("SET LOCK_TIMEOUT 2000; SELECT COUNT(*) FROM T WHERE A=77") == "0", "A missing COMMIT was not reported: " + open);
                Check(Error("BEGIN TRAN; INSERT T VALUES(77); ROLLBACK", query) == null, "A transaction that was rolled back was reported");
                Execute("BEGIN TRAN\nGO\nINSERT T VALUES(8)\nGO\nCOMMIT");
                Check(Error("BEGIN TRAN\nGO\nINSERT T VALUES(9)\nGO\nSELECT 1/0\nGO\nCOMMIT", query) is SqlException && Value("SET LOCK_TIMEOUT 2000; SELECT COUNT(*) FROM T WHERE A=9") == "0" && Value("SELECT COUNT(*) FROM T WHERE A=8") == "1", "A transaction over several batches was lost or left open");
                Execute("DELETE FROM T WHERE A=8");
            }
            using (var stop = new CancellationTokenSource(1500))
            {
                using var access = DbAccessFactory.Create(cs, "SQLSERVER");
                try { access.ExecuteSql("BEGIN TRAN\nGO\nINSERT T VALUES(10)\nGO\nWAITFOR DELAY '00:01:00'\nGO\nCOMMIT", stop.Token); throw new Exception("Not canceled"); } catch (OperationCanceledException) { }
                Check(Value("SET LOCK_TIMEOUT 2000; SELECT COUNT(*) FROM T WHERE A=10") == "0", "Canceling left a transaction");
            }
            var plan = QueryPlan.Explain(cs, "SQLSERVER", "SELECT * FROM T\nGO\nDELETE FROM T WHERE A=1");
            Check(plan.Count == 2 && Value("SELECT COUNT(*) FROM T WHERE A=1") == "3", "The plan of a script is wrong or ran it");
            string locked = ConnectionAccess.WithReadOnly(cs, "SQLSERVER", true);
            Check(QueryBatch.Load(locked, "SQLSERVER", "SELECT 1\nGO\nSELECT 2", 100, default).Items.Count == 2, "A read-only connection refused a script that reads");
            try { QueryBatch.Load(locked, "SQLSERVER", "SELECT 1\nGO\nDELETE FROM T", 100, default); throw new Exception("A read-only connection ran a change"); } catch (ReadOnlyConnectionException) { }
        }
        finally { SqlConnection.ClearAllPools(); Master($"ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{name}]"); }
    }
}
