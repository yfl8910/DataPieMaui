using System;
using System.Data;

namespace DBUtil;

/// <summary>A reader that changes values. All ways to read a value go through <see cref="ForwardingDataReader.GetValue"/>.</summary>
internal abstract class ConvertingDataReader : ForwardingDataReader
{
    public abstract override object GetValue(int i);
    public sealed override object this[int i] => GetValue(i);
    public sealed override object this[string name] => GetValue(GetOrdinal(name));
    public sealed override int GetValues(object[] values)
    {
        int count = Math.Min(values.Length, FieldCount);
        for (int i = 0; i < count; i++) values[i] = GetValue(i);
        return count;
    }
}
