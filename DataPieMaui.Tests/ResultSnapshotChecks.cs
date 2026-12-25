using System.Data;
using System.Data.SQLite;
using System.Text;
using DataPieCore;
using DataPieMaui.Services;
using DBUtil;
using static TestDatabase;

/// <summary>Results that stay available after the reader is closed.</summary>
internal static class ResultSnapshotChecks
{
    public static async Task Run(string root, Func<string, Func<Task>, Task> test)
    {
        await test("Result snapshot owns data and preserves typed sorting", () =>
        {
            using var source = new DataTable();
            source.Columns.Add("Number", typeof(int));
            source.Columns.Add("Date", typeof(DateTime));
            source.Columns.Add("Bytes", typeof(byte[]));
            byte[] bytes = [1, 2];
            source.Rows.Add(10, new DateTime(2026, 1, 1), bytes);
            source.Rows.Add(2, new DateTime(2025, 1, 1), new byte[] { 3 });
            source.Rows.Add(DBNull.Value, DBNull.Value, DBNull.Value);
            source.Rows.Add(99, DBNull.Value, DBNull.Value);
            QueryPreviewResult result;
            using (var reader = source.CreateDataReader()) result = QueryPreviewResult.Read(reader, 3);
            var snapshot = new QueryResultSnapshot(result, "Test database");
            source.Rows[0][0] = 99; bytes[0] = 9; source.Clear();
            Check(snapshot.RowCount == 3 && snapshot.FormatGridCell(0, 0) == "10", "Snapshot changed with source");
            Check(snapshot.FormatGridCell(0, 2) == "0102", "Binary snapshot was shared");
            Check(snapshot.Sort(0, false).SequenceEqual(new[] { 2, 1, 0 }), "Numeric/NULL ordering failed");
            Check(snapshot.Sort(1, true).SequenceEqual(new[] { 0, 1, 2 }), "Date ordering failed");
            Check(snapshot.Truncated && snapshot.Connection == "Test database", "Missing preview context");
            return Task.CompletedTask;
        });
        await test("Replacing a result notifies its view", () =>
        {
            using var source = new DataTable();
            source.Columns.Add("Text"); source.Rows.Add("value");
            using var reader = source.CreateDataReader();
            var snapshot = new QueryResultSnapshot(QueryPreviewResult.Read(reader, 1000), "Test");
            var session = new QueryResultSession(); int changes = 0;
            session.Changed += () => changes++;
            session.Set(snapshot); session.Set(null);
            Check(changes == 2 && session.Current == null, "Result reset not propagated");
            return Task.CompletedTask;
        });
    }
}
