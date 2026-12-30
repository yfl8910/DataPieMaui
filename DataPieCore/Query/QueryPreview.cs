using System;
using System.Data;
using System.Diagnostics;
using System.Threading;
using DBUtil;

namespace DataPieCore;

public static class QueryPreview
{
    internal const int LongQuerySeconds = 1000;

    internal static QueryPreviewResult Load(string connectionString, string databaseType, string sql, int limit,
        CancellationToken cancellation = default, int? commandTimeout = null, bool bounded = false)
    {
        cancellation.ThrowIfCancellationRequested();
        ConnectionAccess.EnsureQueryAllowed(connectionString, databaseType, sql);
        using var access = DbAccessFactory.Create(connectionString, databaseType);
        return Load(access, sql, limit, cancellation, commandTimeout, bounded);
    }

    internal static (QueryPreviewResult Preview, QueryResultArchive Archive) LoadFull(string connectionString, string databaseType,
        string sql, int limit, Action<QueryPreviewResult>? previewReady, CancellationToken cancellation, int resultIndex = 0,
        QueryCaptureTiming? timing = null)
    {
        cancellation.ThrowIfCancellationRequested();
        ConnectionAccess.EnsureQueryAllowed(connectionString, databaseType, sql);
        using var access = DbAccessFactory.Create(connectionString, databaseType);
        return LoadFullCore(access, sql, limit, previewReady, cancellation, resultIndex, timing, bounded: true);
    }

    public static (QueryPreviewResult Preview, QueryResultArchive Archive) LoadFull(IDbAccess access, string sql, int limit,
        Action<QueryPreviewResult>? previewReady = null, CancellationToken cancellation = default, int resultIndex = 0)
        => LoadFullCore(access, sql, limit, previewReady, cancellation, resultIndex, null, bounded: false);

    private static (QueryPreviewResult Preview, QueryResultArchive Archive) LoadFullCore(IDbAccess access, string sql, int limit,
        Action<QueryPreviewResult>? previewReady, CancellationToken cancellation, int resultIndex, QueryCaptureTiming? timing, bool bounded)
    {
        ValidateLimit(limit);
        QueryResultArchive? archive = null;
        try
        {
            var statements = access is SQLiteDbAccess ? SQLiteScript.Parts(sql) : SqlServerScript.Parts(sql);
            QueryPreviewResult? preview = null;
            int skip = resultIndex;
            // Statements after the wanted result are not run again.
            for (int i = 0, run = 0; preview == null;)
            {
                if (i == statements.Count) throw new QueryResultMissingException();
                var statement = statements[i];
                if (++run == statement.Repeat) { i++; run = 0; }
                bool last = i == statements.Count;
                preview = Execute(access.conn, statement.Text, DbCommandCancellation.TimeLimit(access.conn, cancellation, LongQuerySeconds), cancellation, (_, reader) =>
                {
                    while (reader.FieldCount == 0 || skip > 0)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        if (reader.FieldCount > 0) skip--;
                        if (reader.NextResult()) continue;
                        if (!last) return null;
                        if (resultIndex == 0) break;
                        throw new QueryResultMissingException();
                    }
                    long started = Stopwatch.GetTimestamp();
                    archive = QueryResultArchive.Capture(DBUtil.SqlServerValueReader.Wrap(reader), limit, previewReady, cancellation, out var first, bounded);
                    if (timing != null) timing.ReadAndSave = Stopwatch.GetElapsedTime(started);
                    return first;
                }, timing);
            }
            return (preview, archive!);
        }
        catch
        {
            archive?.Dispose();
            DbCommandCancellation.Rollback(access.conn);
            throw;
        }
    }
    // Do not rewrite arbitrary SQL: it may contain CTEs, batches or procedures.
    public static QueryPreviewResult Load(IDbAccess access, string sql, int limit, CancellationToken cancellation = default,
        int? commandTimeout = null)
        => Load(access, sql, limit, cancellation, commandTimeout, bounded: false);

    private static QueryPreviewResult Load(IDbAccess access, string sql, int limit, CancellationToken cancellation,
        int? commandTimeout, bool bounded)
    {
        ValidateLimit(limit);
        bool sequential = bounded && access.conn is Microsoft.Data.SqlClient.SqlConnection;
        return Execute(access.conn, sql, commandTimeout ?? DbCommandCancellation.TimeLimit(access.conn, cancellation, LongQuerySeconds), cancellation, (command, reader) =>
        {
            var result = QueryPreviewResult.Read(DBUtil.SqlServerValueReader.Wrap(reader, sequential), limit, bounded, sequential);
            if (result.Truncated) command.Cancel();
            return result;
        }, sequential: sequential);
    }

    private static void ValidateLimit(int limit)
    {
        if (limit < 1) throw new ArgumentOutOfRangeException(nameof(limit));
    }

    /// <summary>The reader is not wrapped: SQL Server values depend on the columns of each result.</summary>
    internal static T Execute<T>(IDbConnection connection, string sql, int timeout, CancellationToken cancellation,
        Func<IDbCommand, IDataReader, T> read, QueryCaptureTiming? timing = null, bool sequential = false)
    {
        if (timeout < 0) throw new ArgumentOutOfRangeException(nameof(timeout));
        cancellation.ThrowIfCancellationRequested();
        try
        {
            if (connection.State != ConnectionState.Open)
            {
                long opening = Stopwatch.GetTimestamp();
                connection.Open();
                if (timing != null) timing.OpenConnection += Stopwatch.GetElapsedTime(opening);
            }
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            command.CommandTimeout = timeout;
            using var registration = DbCommandCancellation.Register(command, cancellation);
            cancellation.ThrowIfCancellationRequested();
            long executing = Stopwatch.GetTimestamp();
            using var reader = command.ExecuteReader(sequential ? CommandBehavior.SequentialAccess : CommandBehavior.Default);
            if (timing != null) timing.ExecuteToReader += Stopwatch.GetElapsedTime(executing);
            T result = read(command, reader);
            cancellation.ThrowIfCancellationRequested();
            return result;
        }
        catch (System.Data.Common.DbException ex) when (cancellation.IsCancellationRequested)
        {
            throw new OperationCanceledException("Query canceled.", ex, cancellation);
        }
    }
}

/// <summary>The SQL returned fewer results than when it ran first.</summary>
public sealed class QueryResultMissingException() : InvalidOperationException("The query no longer returns this result. Run it again."), ILocalizedError
{
    public string ChineseMessage => "再次执行后没有返回这个结果，请重新运行查询。";
}
