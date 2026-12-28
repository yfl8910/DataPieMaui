#nullable enable
using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading;
using DBUtil;

namespace DataPieCore;

/// <summary>One result of a SQL text and how to read it again: the SQL to run and which of its results it is.</summary>
internal sealed record QueryBatchItem(QueryPreviewResult Data, string Sql, int Index);

/// <summary>The results of a SQL text. <paramref name="Error"/> is the failure or cancellation that stopped it after some results were read. <paramref name="Affected"/> is null when nothing was changed or the database did not count it.</summary>
internal sealed record QueryBatchResult(IReadOnlyList<QueryBatchItem> Items, int Omitted, Exception? Error, long? Affected = null);

internal static class QueryBatch
{
    public const int MaxResults = 20;
    private static readonly HashSet<string> ServerStatements = new("SET USE GOTO WAITFOR THROW RAISERROR FETCH OPEN CLOSE DEALLOCATE RECEIVE BREAK CONTINUE SAVE".Split(' '), StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> Unpredictable = new("IF WHILE FETCH GOTO RECEIVE EXEC EXECUTE".Split(' '), StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> SetOperators = new("UNION ALL EXCEPT INTERSECT".Split(' '), StringComparer.OrdinalIgnoreCase);

    public static QueryBatchResult Load(string connectionString, string databaseType, string sql, int limit, CancellationToken cancellation,
        bool bounded = false)
    {
        cancellation.ThrowIfCancellationRequested();
        ConnectionAccess.EnsureQueryAllowed(connectionString, databaseType, sql);
        bool sqlServer = databaseType == DatabaseTypes.SqlServer;
        var items = new List<QueryBatchItem>();
        int omitted = 0;
        long? affected = null;
        using var access = DbAccessFactory.Create(connectionString, databaseType);
        try
        {
            // Separate queries stop reading at the limit. One command would first have to receive the rest of each large result.
            var batches = sqlServer ? SqlServerScript.Parts(sql) : [new(sql, 0, sql.Length)];
            var queries = Queries(batches, sqlServer);
            var parts = queries ?? (sqlServer ? batches.Select((batch, i) => (Part: batch, Batch: i + 1)) : SQLiteScript.Parts(sql).Select(part => (Part: part, Batch: 1))).ToList();
            for (int i = 0, index = 0; i < parts.Count; i++)
            {
                var (part, batch) = parts[i];
                try
                {
                    if (queries != null) Read(access.conn, part.Text, part.Text, 1, limit, items, ref omitted, ref affected, cancellation, bounded);
                    else
                        for (int run = 0; run < part.Repeat; run++)
                            // Stopping a large result early could undo a transaction of an earlier batch.
                            index = Read(access.conn, part.Text, sql, sqlServer && batches.Count == 1 && part.Repeat == 1 ? ExpectedResults(part.Text) : int.MaxValue, limit, items, ref omitted, ref affected, cancellation, bounded, index);
                }
                catch (Exception ex) when (sqlServer ? SqlErrorLocation.MarkLine(ex, sql, part, batch, batches.Count) : SqlErrorLocation.Mark(ex, part, i, parts.Count)) { throw; }
            }
            OpenTransaction.Refuse(access.conn);
            // The only statement still shows an empty result.
            if (items.Count == 0) items.Add(new(QueryPreviewResult.FromRows([], [], [], false), sql, 0));
        }
        catch (Exception ex)
        {
            DbCommandCancellation.Rollback(access.conn);
            if (items.Count == 0) throw;
            return new(items, omitted, ex);
        }
        return new(items, omitted, null, affected);
    }

    /// <summary>Reads the results of <paramref name="command"/>, a part of <paramref name="sql"/> whose first result has the given index. Returns the index after the last one.</summary>
    private static int Read(IDbConnection connection, string command, string sql, int expected, int limit, List<QueryBatchItem> items, ref int omitted, ref long? affected, CancellationToken cancellation, bool bounded, int index = 0)
    {
        int skipped = omitted;
        long? changed = null;
        long? before = TotalChanges(connection);
        bool sequential = bounded && connection is Microsoft.Data.SqlClient.SqlConnection;
        QueryPreview.Execute(connection, command, 1000, cancellation, (running, reader) =>
        {
            do
            {
                cancellation.ThrowIfCancellationRequested();
                // Statements without a result.
                if (reader.FieldCount == 0) continue;
                if (items.Count == MaxResults) skipped++;
                else
                {
                    var data = QueryPreviewResult.Read(SqlServerValueReader.Wrap(reader, sequential), limit, bounded, sequential);
                    items.Add(new(data, sql, index));
                    if (data.Truncated && index + 1 == expected) { running.Cancel(); return true; }
                }
                index++;
            }
            while (reader.NextResult());
            if (reader.RecordsAffected >= 0 && !SqlRisk.ReadsOnly(command)) changed = reader.RecordsAffected;
            return true;
        }, sequential: sequential);
        omitted = skipped;
        // After statements such as CREATE TABLE, SQLite reports the rows of an earlier statement again.
        if (changed > 0 && before != null && TotalChanges(connection) == before) changed = 0;
        if (changed != null) affected = (affected ?? 0) + changed;
        return index;
    }

    // Null for other databases, which count per statement.
    private static long? TotalChanges(IDbConnection connection)
    {
        if (connection is Microsoft.Data.SqlClient.SqlConnection) return null;
        if (connection.State != ConnectionState.Open) connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT total_changes()";
        return Convert.ToInt64(command.ExecuteScalar());
    }

    /// <summary>Splits SQL that contains nothing but independent queries. Returns null for anything else.</summary>
    internal static IReadOnlyList<string>? SplitQueries(string sql, bool sqlServer) => QueryParts(sql, sqlServer)?.Select(part => part.Text).ToArray();

    /// <summary>The queries of all batches with the number of their batch, or null when any batch does more than that.</summary>
    private static List<(SqlPart Part, int Batch)>? Queries(IReadOnlyList<SqlPart> batches, bool sqlServer)
    {
        var all = new List<(SqlPart, int)>();
        for (int i = 0; i < batches.Count; i++)
        {
            if (batches[i].Repeat != 1 || QueryParts(batches[i].Text, sqlServer) is not { } queries) return null;
            all.AddRange(queries.Select(query => (query with { Start = batches[i].TextStart + query.Start }, i + 1)));
        }
        return all;
    }

    private static IReadOnlyList<SqlPart>? QueryParts(string sql, bool sqlServer)
    {
        List<SQLiteTableSql.Token> tokens;
        try { tokens = SQLiteTableSql.Tokenize(sql, sqlServer); }
        catch (FormatException) { return null; }
        if (sqlServer && !SqlRisk.ReadsOnly(sql)) return null;
        var queries = new List<SqlPart>();
        for (int start = 0; start < tokens.Count;)
        {
            int end = tokens.FindIndex(start, t => t.Text == ";");
            if (end < 0) end = tokens.Count;
            if (end > start)
            {
                if (!IsQuery(tokens.GetRange(start, end - start), sqlServer)) return null;
                int from = tokens[start].Start, to = tokens[end - 1].End;
                queries.Add(new(sql[from..to], from, to - from));
            }
            start = end + 1;
        }
        // The original text keeps line numbers in error messages.
        return queries.Count switch { 0 => null, 1 => [new(sql, 0, sql.Length)], _ => queries };
    }

    private static bool IsQuery(List<SQLiteTableSql.Token> tokens, bool sqlServer)
    {
        if (!tokens[0].Is("SELECT") && !tokens[0].Is("WITH")) return false;
        int depth = 0, selects = 0;
        for (int i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];
            if (token.Text == "(") depth++;
            else if (token.Text == ")") depth--;
            // Values such as @@ROWCOUNT belong to the statement before.
            else if (sqlServer && token.Text == "@") return false;
            else if (depth > 0 || token.Quoted) continue;
            else if (token.Is("SELECT")) { if (i == 0 || !SetOperators.Contains(tokens[i - 1].Text)) selects++; }
            else if (token.Is("INSERT") || token.Is("UPDATE") || token.Is("DELETE") || token.Is("REPLACE") && i + 1 < tokens.Count && tokens[i + 1].Is("INTO")) return false;
            // T-SQL statements may follow one another without a semicolon.
            else if (sqlServer && (SqlRisk.StartsStatement(token) || ServerStatements.Contains(token.Text))) return false;
        }
        return selects == 1;
    }

    /// <summary>The most results a SQL Server batch can return, or a number never reached when that is unknown.</summary>
    internal static int ExpectedResults(string sql)
    {
        if (!SqlRisk.ReadsOnly(sql)) return int.MaxValue;
        var tokens = SQLiteTableSql.Tokenize(sql, sqlServer: true);
        int depth = 0, selects = 0;
        for (int i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];
            if (token.Text == "(") depth++;
            else if (token.Text == ")") depth--;
            else if (token.Quoted) continue;
            else if (Unpredictable.Contains(token.Text)) return int.MaxValue;
            else if (depth == 0 && token.Is("SELECT") && (i == 0 || !SetOperators.Contains(tokens[i - 1].Text))
                && !(i + 1 < tokens.Count && tokens[i + 1].Text == "@" && Assigns(tokens, i + 1))) selects++;
        }
        return selects == 0 ? int.MaxValue : selects;
    }

    // SELECT @name = value returns nothing.
    private static bool Assigns(List<SQLiteTableSql.Token> tokens, int at)
    {
        while (at + 1 < tokens.Count && tokens[at].End == tokens[at + 1].Start && tokens[at + 1].Text != "=") at++;
        return at + 1 < tokens.Count && tokens[at + 1].Text == "=";
    }
}
