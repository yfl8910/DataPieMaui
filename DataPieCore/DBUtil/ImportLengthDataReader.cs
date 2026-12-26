using DataPieCore;
using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;

namespace DBUtil
{
    // Normalize target-specific blanks and optionally validate lengths before SqlBulkCopy consumes a row.
    // The caller retains ownership of the underlying Reader.
    internal sealed class ImportLengthDataReader : ForwardingDataReader
    {
        protected override IDataReader Reader { get; }
        private readonly string sourceFile;
        private readonly List<(int Ordinal, int Length)> limits = new();
        /// <summary>The data row being read, without the header.</summary>
        public long RowNumber { get; private set; }
        /// <summary>The column whose text could not be converted.</summary>
        public string WrongColumn { get; private set; }
        private readonly bool[] blankAsNull;
        private readonly Func<string, object>[] converters;

        public ImportLengthDataReader(IDataReader reader, IReadOnlyDictionary<string, int> lengthLimits, string sourceFile, IReadOnlyCollection<string> blankAsNullColumns = null,
            IReadOnlyDictionary<string, Func<string, object>> textConverters = null)
        {
            Reader = reader;
            this.sourceFile = sourceFile;
            blankAsNull = new bool[reader.FieldCount];
            converters = new Func<string, object>[reader.FieldCount];
            var mappedNames = lengthLimits.Count == 0 ? null : new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < Reader.FieldCount; i++)
            {
                string name = Reader.GetName(i);
                if (blankAsNullColumns != null && blankAsNullColumns.Contains(name)) blankAsNull[i] = true;
                if (textConverters != null && textConverters.TryGetValue(name, out var converter)) converters[i] = converter;
                if (mappedNames != null && mappedNames.Add(name) && lengthLimits.TryGetValue(name, out int length) && length >= 0)
                    limits.Add((i, length));
            }
        }

        public override void Dispose() { }
        public override object this[int i] => GetValue(i);
        public override object this[string name] => GetValue(GetOrdinal(name));
        public override bool Read()
        {
            if (!Reader.Read()) return false;
            RowNumber++;
            foreach (var limit in limits)
            {
                if (Read(limit.Ordinal) is string value && value.Length > limit.Length)
                {
                    string column = Reader.GetName(limit.Ordinal);
                    throw new RefusedOperationException(
                        $"A value is too long for its column. File: {sourceFile ?? "(not provided)"}; data row: {RowNumber} (header not counted); column: {column}; length: {value.Length}; allowed: {limit.Length} (UTF-16 units).",
                        $"导入字段长度超限。文件：{sourceFile ?? "（未提供）"}；数据行号：{RowNumber}（不含表头）；列名：{column}；实际长度：{value.Length}；允许长度：{limit.Length}（UTF-16 单元）。");
                }
            }
            return true;
        }
        public override object GetValue(int i)
        {
            var value = ValueOrNull(i);
            if (value is not string text || converters[i] is not { } convert) return value;
            try { return convert(text); }
            catch (FieldValueException) { WrongColumn = Reader.GetName(i); throw; }
        }
        private object Read(int i)
        {
            try { return Reader.GetValue(i); }
            catch (FieldValueException) { WrongColumn = Reader.GetName(i); throw; }
        }
        private object ValueOrNull(int i)
        {
            var value = Read(i);
            return value == null || value is string text && blankAsNull[i] && string.IsNullOrWhiteSpace(text)
                ? DBNull.Value : value;
        }
        public override int GetValues(object[] values)
        {
            int count = Math.Min(values.Length, FieldCount);
            for (int i = 0; i < count; i++) values[i] = GetValue(i);
            return count;
        }
        public override bool IsDBNull(int i) => ValueOrNull(i) == DBNull.Value;
    }
}
