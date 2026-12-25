#nullable enable
using System;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using DBUtil;
using Microsoft.Data.SqlClient;

namespace DataPieCore;

/// <summary>One DELETE or UPDATE of a single table, split into the parts needed to run it in batches.</summary>
public sealed record BatchedStatement(bool IsDelete, string Table, string Assignments, string Condition, bool HasSubquery, IReadOnlyList<string> AssignedColumns)
{
    /// <summary>Whether the SQL starts with DELETE or UPDATE, so that batches can be offered. <see cref="Parse"/> decides whether it is supported.</summary>
    public static bool CanOffer(string sql)
    {
        try { return SQLiteTableSql.Tokenize(sql ?? "", sqlServer: true) is [var first, ..] && (first.Is("DELETE") || first.Is("UPDATE")); }
        catch (FormatException) { return false; }
    }

    public static BatchedStatement Parse(string sql)
    {
        List<SQLiteTableSql.Token> tokens;
        try { tokens = SQLiteTableSql.Tokenize(sql ?? "", sqlServer: true); }
        catch (FormatException) { throw new RefusedOperationException("The SQL has an unclosed quote, bracket, or comment.", "SQL 中有未结束的引号、方括号或注释。"); }
        while (tokens.Count > 0 && tokens[^1].Text == ";") tokens.RemoveAt(tokens.Count - 1);
        if (tokens.Count == 0 || !tokens[0].Is("DELETE") && !tokens[0].Is("UPDATE"))
            throw new RefusedOperationException("Only one DELETE or UPDATE statement can run in batches. Select just that statement.", "分批执行只支持一条 DELETE 或 UPDATE 语句，可以只选中这一条再执行。");
        bool delete = tokens[0].Is("DELETE");
        if (tokens.Any(t => t.Text == "@")) throw new RefusedOperationException("Variables cannot be used in batches. Write the values in the statement.", "分批执行不支持变量，请直接写上具体的值。");

        int i = delete && tokens.Count > 1 && tokens[1].Is("FROM") ? 2 : 1;
        if (i < tokens.Count && tokens[i].Is("TOP")) throw Unsupported("TOP");
        int first = i;
        if (i < tokens.Count && tokens[i].Text != "(") i++;
        while (i < tokens.Count && i > first && tokens[i].Start == tokens[i - 1].End && (tokens[i - 1].Text[^1] == '.' || tokens[i].Text[0] == '.')) i++;
        if (i == first || tokens[first].Text[0] == '#') throw new RefusedOperationException("Name one table after DELETE or UPDATE. Temporary tables are not supported.", "请在 DELETE 或 UPDATE 后写一张表的名称，不支持临时表。");
        string table = sql![tokens[first].Start..tokens[i - 1].End];

        // Clauses are only recognized outside parentheses, so a balanced statement cannot leave the place where its parts are inserted.
        int set = -1, where = -1, depth = 0;
        var commas = new List<int>();
        for (int n = i; n < tokens.Count; n++)
        {
            var token = tokens[n];
            if (token.Text == "(") depth++;
            else if (token.Text == ")") { if (--depth < 0) throw Parentheses(); }
            else if (token.Text == ";" || SqlRisk.StartsStatement(token) && depth == 0)
                throw new RefusedOperationException("The SQL contains more than one statement. Select just one DELETE or UPDATE.", "SQL 中不止一条语句，请只选中一条 DELETE 或 UPDATE 再执行。");
            else if (depth > 0) continue;
            else if (token.Is("FROM") || token.Is("JOIN")) throw Unsupported("FROM / JOIN");
            else if (token.Is("WITH") || token.Is("OUTPUT") || token.Is("OPTION") || token.Is("TOP")) throw Unsupported(token.Text.ToUpperInvariant());
            else if (token.Is("CURRENT") && n + 1 < tokens.Count && tokens[n + 1].Is("OF")) throw Unsupported("CURRENT OF");
            else if (token.Is("SET") && set < 0 && n == i) set = n;
            else if (token.Is("WHERE") && where < 0) where = n;
            else if (token.Text == "," && where < 0) commas.Add(n);
        }
        if (depth != 0) throw Parentheses();
        int end = where < 0 ? tokens.Count : where;
        if (delete ? i < tokens.Count && where != i : set != i || end <= set + 1)
            throw new RefusedOperationException("Batches support only DELETE FROM table WHERE … and UPDATE table SET … WHERE ….", "分批执行只支持 DELETE FROM 表 WHERE … 和 UPDATE 表 SET … WHERE … 这两种写法。");
        if (where >= 0 && where == tokens.Count - 1) throw new RefusedOperationException("The condition after WHERE is missing.", "WHERE 后面缺少条件。");
        if (delete && where < 0)
            throw new RefusedOperationException("This DELETE has no WHERE condition. To empty the whole table, use Clear Data on the Database Objects page, which is faster and uses little log.",
                "这条 DELETE 没有 WHERE 条件。要清空整张表，请使用“数据库对象”页的“清空数据”，更快，日志也很少。");

        var assigned = new List<string>();
        if (!delete)
        {
            if (tokens.Take(end).Any(t => t.Is("SELECT")))
                throw new RefusedOperationException("A query inside SET is not supported, because its result could change between batches.", "SET 中不支持子查询，因为每批执行后它的结果可能改变。");
            foreach (int start in commas.Prepend(set))
            {
                string name = "";
                for (int n = start + 1; n < end && (name == "" || tokens[n].Start == tokens[n - 1].End && (name[^1] == '.' || tokens[n].Text[0] == '.')); n++) name += tokens[n].Text;
                if (name == "") throw new RefusedOperationException("The SET list is incomplete.", "SET 中的内容不完整。");
                assigned.Add(NameParts(name)[^1]);
            }
        }
        return new(delete, table, delete ? "" : sql[tokens[set + 1].Start..tokens[end - 1].End], where < 0 ? "" : sql[tokens[where + 1].Start..tokens[^1].End],
            where >= 0 && tokens.Skip(where).Any(t => t.Is("SELECT")), assigned);

        static RefusedOperationException Unsupported(string clause) => new($"{clause} cannot be used in batches. Write a DELETE or UPDATE of one table with a WHERE condition.", $"分批执行不支持 {clause}，请改为只涉及一张表、用 WHERE 写条件的语句。");
        static RefusedOperationException Parentheses() => new("The parentheses in the SQL do not match.", "SQL 中的括号不配对。");
    }

    /// <summary>Splits schema.table and removes the quoting of each part.</summary>
    internal static IReadOnlyList<string> NameParts(string name)
    {
        var parts = new List<string>();
        for (int i = 0; ;)
        {
            var part = new System.Text.StringBuilder();
            if (i < name.Length && name[i] is '[' or '"')
            {
                char close = name[i] == '[' ? ']' : '"';
                for (i++; i < name.Length; i++)
                {
                    if (name[i] == close && (++i >= name.Length || name[i] != close)) break;
                    part.Append(name[i]);
                }
            }
            else while (i < name.Length && name[i] != '.') part.Append(name[i++]);
            parts.Add(part.ToString());
            if (i >= name.Length || name[i] != '.') return parts;
            i++;
        }
    }
}

/// <summary>A checked statement, how many rows it matches now, and the state of the database log.</summary>
public sealed record BatchedPlan(BatchedStatement Statement, IReadOnlyList<string> Key, long Rows, string RecoveryModel)
{
    private const string Keys = "#DataPieBatch", Alias = "datapie_batch", Number = "datapie_n";
    /// <summary>The rows to process are fixed by their primary key before the first batch.</summary>
    public bool ByKey => Key.Count > 0;
    // A subquery may read the table that is being changed, so its result is only taken once.
    private bool ChecksAgain => Statement.Condition != "" && !Statement.HasSubquery;
    // A comment inside the condition may run to the end of its line.
    internal string Condition => "(" + Statement.Condition + (Statement.Condition.Contains("--") ? "\n)" : ")");

    internal string Capture(bool empty = false) => $"SELECT {(empty ? "TOP (0) " : "")}ROW_NUMBER() OVER (ORDER BY {string.Join(", ", Key.Select(Column))}) AS {Number}, {string.Join(", ", Key.Select((k, i) => Column(k) + " AS datapie_k" + i))}\n"
        + $"INTO {Keys}\nFROM {Statement.Table}" + (Statement.Condition == "" ? "" : $"\nWHERE {Condition}") + ";";
    internal static string Index => $"CREATE UNIQUE CLUSTERED INDEX datapie_ix ON {Keys} ({Number});";
    internal string Batch
    {
        get
        {
            if (!ByKey) return $"DELETE TOP (@rows) FROM {Statement.Table}\nWHERE {Condition};";
            return (Statement.IsDelete ? $"DELETE FROM {Statement.Table}" : $"UPDATE {Statement.Table}\nSET {Statement.Assignments}")
                + $"\nFROM {Statement.Table}\nINNER JOIN {Keys} AS {Alias} ON {string.Join(" AND ", Key.Select((k, i) => $"{Column(k)} = {Alias}.datapie_k{i}"))}"
                + $"\nWHERE {Alias}.{Number} BETWEEN @first AND @last" + (ChecksAgain ? $"\n    AND {Condition}" : "") + ";";
        }
    }
    internal static string KeyAt(long number) => $"SELECT CONVERT(nvarchar(400), datapie_k0, 121) FROM {Keys} WHERE {Number}={number}";
    private string Column(string name) => Statement.Table + "." + SqlQueryBuilder.SqlServerName(name);

    public string Script => ByKey ? Capture() + "\n" + Index + "\n\n" + Batch : Batch;
}

/// <summary>What has been committed so far. Skipped rows were changed or removed by others in the meantime.</summary>
public sealed record BatchedProgress(long Total, long Processed, long Affected, long Batches, long BatchCount, TimeSpan Elapsed, long LogUsedMb, long LogSizeMb)
{
    public long Skipped => Processed - Affected;
    public int Percent => Total == 0 ? 100 : (int)(Processed * 100 / Total);
    public TimeSpan? Remaining => Processed == 0 || Elapsed.TotalSeconds < 2 ? null : Elapsed * ((Total - Processed) / (double)Processed);
}

/// <summary>How the run ended. LastKey is the primary key up to which rows were processed, when it is a single column.</summary>
public sealed record BatchedOutcome(BatchedProgress Progress, bool Stopped, Exception? Error, string? LastKey);

/// <summary>Runs a large DELETE or UPDATE as many small transactions, so that the log can be cleared in between.</summary>
public static class BatchedChange
{
    /// <summary>SQL Server may lock the whole table from about 5,000 locks on.</summary>
    public const int DefaultRows = 4000;
    public const int MaximumRows = 100000;
    public const int MaximumPause = 60;

    /// <summary>Checks the statement against the database and counts its rows. Nothing is changed.</summary>
    public static BatchedPlan Prepare(string connectionString, string sql, CancellationToken cancellation = default)
    {
        ConnectionAccess.EnsureWritable(connectionString, DatabaseTypes.SqlServer);
        var statement = BatchedStatement.Parse(sql);
        if (BatchedStatement.NameParts(statement.Table).Count > 2)
            throw new RefusedOperationException("Connect to the database that contains the table, and write only its schema and name.", "请先连接到这张表所在的数据库，表名只写架构和名称。");
        using var connection = new SqlConnection(connectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandTimeout = 0;
        command.CommandText = """
            SELECT o.type, c.name, c.is_computed FROM sys.objects o
            LEFT JOIN sys.indexes i ON i.object_id=o.object_id AND i.is_primary_key=1
            LEFT JOIN sys.index_columns x ON x.object_id=i.object_id AND x.index_id=i.index_id AND x.key_ordinal>0
            LEFT JOIN sys.columns c ON c.object_id=x.object_id AND c.column_id=x.column_id
            WHERE o.object_id=OBJECT_ID(@table) ORDER BY x.key_ordinal
            """;
        command.Parameters.AddWithValue("@table", statement.Table);
        string? type = null; bool computed = false;
        var key = new List<string>();
        using (var reader = command.ExecuteReader())
            while (reader.Read())
            {
                type = reader.GetString(0).Trim();
                if (reader.IsDBNull(1)) continue;
                key.Add(reader.GetString(1)); computed |= reader.GetBoolean(2);
            }
        command.Parameters.Clear();
        if (type == null) throw new RefusedOperationException($"Table {statement.Table} was not found.", $"找不到表 {statement.Table}。");
        if (type != "U") throw new RefusedOperationException($"{statement.Table} is not a table. Batches cannot change a view or synonym.", $"{statement.Table} 不是表，分批执行不支持视图和同义词。");
        if (!statement.IsDelete)
        {
            if (key.Count == 0) throw new RefusedOperationException("This table has no primary key, so a row could be updated twice. Updating in batches is not possible.", "这张表没有主键，无法保证每行只更新一次，不能分批更新。");
            if (computed || statement.AssignedColumns.Any(c => key.Contains(c, StringComparer.OrdinalIgnoreCase)))
                throw new RefusedOperationException("The primary key itself cannot be changed in batches.", "分批执行不能修改主键字段。");
        }
        else if (key.Count == 0 && statement.HasSubquery)
            throw new RefusedOperationException("This table has no primary key and the condition contains a query, whose result could change between batches.", "这张表没有主键，而且条件中有子查询，每批执行后它的结果可能改变，不能分批删除。");

        command.CommandText = "SELECT CONVERT(nvarchar(60),DATABASEPROPERTYEX(DB_NAME(),'Recovery'))";
        var plan = new BatchedPlan(statement, key, 0, command.ExecuteScalar() as string ?? "");
        // Compiles and runs both steps without any row, so that a mistake is found before the first batch.
        using (var transaction = connection.BeginTransaction())
        {
            command.Transaction = transaction;
            if (plan.ByKey) Execute(command, plan.Capture(empty: true), cancellation);
            RunBatch(command, plan, 0, 0, cancellation);
            transaction.Rollback();
        }
        command.Transaction = null;
        command.CommandText = $"SELECT @count = COUNT_BIG(*) FROM {statement.Table}" + (statement.Condition == "" ? "" : $" WHERE {plan.Condition}");
        var count = command.Parameters.Add("@count", SqlDbType.BigInt); count.Direction = ParameterDirection.Output;
        DbCommandCancellation.ExecuteNonQuery(command, cancellation);
        return plan with { Rows = (long)count.Value };
    }

    /// <summary>Runs the plan. Each batch is committed by itself; stopping rolls back only the batch in progress.</summary>
    public static BatchedOutcome Run(string connectionString, BatchedPlan plan, int rows, int pauseSeconds, Action<BatchedProgress>? report = null, CancellationToken cancellation = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(rows, 1);
        ConnectionAccess.EnsureWritable(connectionString, DatabaseTypes.SqlServer);
        var watch = Stopwatch.StartNew();
        long Batches(long total) => (total + rows - 1) / rows;
        var progress = new BatchedProgress(plan.Rows, 0, 0, 0, Batches(plan.Rows), TimeSpan.Zero, 0, 0);
        SqlConnection? connection = null;
        try
        {
            connection = new SqlConnection(connectionString);
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandTimeout = 0;
            // An error or a stop always rolls back the whole batch.
            Execute(command, "SET XACT_ABORT ON", cancellation);
            if (plan.ByKey)
            {
                Execute(command, plan.Capture(), cancellation);
                Execute(command, BatchedPlan.Index, cancellation);
                command.CommandText = "SELECT COUNT_BIG(*) FROM #DataPieBatch";
                long total = (long)command.ExecuteScalar();
                progress = progress with { Total = total, BatchCount = Batches(total) };
            }
            long logRead = 0;
            while (true)
            {
                if (progress.Batches == 0 || Environment.TickCount64 - logRead > 1000)
                {
                    command.CommandText = "SELECT ISNULL(SUM(CONVERT(bigint,FILEPROPERTY(name,'SpaceUsed'))),0)/128, ISNULL(SUM(CONVERT(bigint,size)),0)/128 FROM sys.database_files WHERE type=1";
                    using var reader = command.ExecuteReader();
                    if (reader.Read()) progress = progress with { LogUsedMb = reader.GetInt64(0), LogSizeMb = reader.GetInt64(1) };
                    logRead = Environment.TickCount64;
                }
                progress = progress with { Elapsed = watch.Elapsed };
                report?.Invoke(progress);
                if (progress.Processed >= progress.Total) break;
                cancellation.ThrowIfCancellationRequested();
                if (pauseSeconds > 0 && progress.Batches > 0 && cancellation.WaitHandle.WaitOne(TimeSpan.FromSeconds(pauseSeconds))) cancellation.ThrowIfCancellationRequested();

                long size = Math.Min(rows, progress.Total - progress.Processed), affected;
                for (int attempt = 1; ; attempt++)
                {
                    using var transaction = connection.BeginTransaction();
                    command.Transaction = transaction;
                    try
                    {
                        affected = RunBatch(command, plan, progress.Processed + 1, size, cancellation);
                        transaction.Commit();
                        break;
                    }
                    // The server chose this batch to end a deadlock and rolled it back.
                    catch (SqlException ex) when (ex.Number == 1205 && attempt < 5) { cancellation.WaitHandle.WaitOne(200 * attempt); }
                    finally { command.Transaction = null; }
                }
                // Without a key, fewer rows than asked for means that none are left.
                bool finished = !plan.ByKey && affected < size;
                progress = progress with { Processed = finished ? progress.Total : progress.Processed + size, Affected = progress.Affected + affected, Batches = progress.Batches + 1 };
            }
            return new(progress, false, null, null);
        }
        catch (OperationCanceledException) { return new(progress with { Elapsed = watch.Elapsed }, true, null, LastKey()); }
        catch (Exception ex) { return new(progress with { Elapsed = watch.Elapsed }, false, ex, LastKey()); }
        finally { connection?.Dispose(); }

        string? LastKey()
        {
            if (plan.Key.Count != 1 || progress.Processed == 0 || connection?.State != ConnectionState.Open) return null;
            try { using var command = new SqlCommand(BatchedPlan.KeyAt(progress.Processed), connection); return command.ExecuteScalar() as string; }
            catch (Exception ex) when (ex is SqlException or InvalidOperationException) { return null; }
        }
    }

    // Without parameters the batch runs directly, so that the temporary table outlives it.
    private static void Execute(SqlCommand command, string sql, CancellationToken cancellation)
    {
        command.Parameters.Clear();
        command.CommandText = sql;
        DbCommandCancellation.ExecuteNonQuery(command, cancellation);
    }

    private static long RunBatch(SqlCommand command, BatchedPlan plan, long first, long size, CancellationToken cancellation)
    {
        command.CommandText = plan.Batch + "\nSET @affected = ROWCOUNT_BIG();";
        command.Parameters.Clear();
        if (plan.ByKey)
        {
            command.Parameters.Add("@first", SqlDbType.BigInt).Value = first;
            command.Parameters.Add("@last", SqlDbType.BigInt).Value = first + size - 1;
        }
        else command.Parameters.Add("@rows", SqlDbType.BigInt).Value = size;
        var affected = command.Parameters.Add("@affected", SqlDbType.BigInt); affected.Direction = ParameterDirection.Output;
        DbCommandCancellation.ExecuteNonQuery(command, cancellation);
        command.Parameters.Clear();
        return affected.Value is long value ? value : 0;
    }
}
