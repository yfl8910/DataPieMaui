#nullable enable
using System.Collections.Generic;
using System.Data;
using DataPieCore;

namespace DBUtil;

/// <summary>What a procedure prints and returns while it runs. Everything received before a failure is kept.</summary>
public sealed class ProcedureOutput
{
    public const int MaxRows = 100;
    internal const int MaxResults = 20;
    internal const int MaxMessages = 1000;
    private readonly List<string> messages = [];
    private readonly List<QueryPreviewResult> results = [];

    public IReadOnlyList<string> Messages => messages;
    /// <summary>The first rows of each result set.</summary>
    public IReadOnlyList<QueryPreviewResult> Results => results;
    public int OmittedMessages { get; private set; }
    public int OmittedResults { get; private set; }
    public bool IsEmpty => messages.Count == 0 && results.Count == 0;

    internal void AddMessage(string message)
    {
        if (messages.Count < MaxMessages) messages.Add(message); else OmittedMessages++;
    }

    /// <summary>Reads every result to its end. Stopping early would stop the procedure as well.</summary>
    internal void ReadAll(IDataReader reader)
    {
        do if (reader.FieldCount > 0) Add(reader, sequential: true); while (reader.NextResult());
    }

    internal void Add(IDataReader reader, bool sequential = false)
    {
        if (results.Count == MaxResults) OmittedResults++;
        else results.Add(QueryPreviewResult.Read(SqlServerValueReader.Wrap(reader, sequential), MaxRows, bounded: true, sequential));
    }
}