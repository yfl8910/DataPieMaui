using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;

namespace DBUtil;

/// <summary>Names the columns of a file as the table does, so that they match without regard to case and to spaces around them.</summary>
internal sealed class DestinationNamesReader : ForwardingDataReader
{
    protected override IDataReader Reader { get; }
    private readonly string[] names;

    private DestinationNamesReader(IDataReader reader, string[] names) { Reader = reader; this.names = names; }

    /// <summary>Returns the reader itself if its names need no change. A name that differs in case only from several columns is left as it is.</summary>
    public static IDataReader Wrap(IDataReader reader, IReadOnlyCollection<string> columns)
    {
        var names = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToArray();
        var free = columns.Except(names, StringComparer.Ordinal).ToList();
        bool renamed = false;
        for (int i = 0; i < names.Length; i++)
        {
            if (columns.Contains(names[i])) continue;
            var same = free.Where(column => column.Equals(names[i], StringComparison.OrdinalIgnoreCase)).ToArray();
            if (same.Length == 0) same = free.Where(column => column.Equals(names[i].Trim(), StringComparison.OrdinalIgnoreCase)).ToArray();
            if (same.Length != 1) continue;
            names[i] = same[0]; free.Remove(same[0]); renamed = true;
        }
        return renamed ? new DestinationNamesReader(reader, names) : reader;
    }

    public override string GetName(int i) => names[i];
    public override int GetOrdinal(string name) => Array.IndexOf(names, name) is >= 0 and var index ? index : Reader.GetOrdinal(name);
    public override void Dispose() { }
}
