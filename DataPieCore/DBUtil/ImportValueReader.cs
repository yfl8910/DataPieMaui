using DataPieCore;
using System;
using System.Collections.Generic;
using System.Data;

namespace DBUtil;

// Applies the rules of the columns before SqlBulkCopy consumes a row.
// The caller retains ownership of the underlying Reader.
internal sealed class ImportValueReader : ConvertingDataReader
{
    protected override IDataReader Reader { get; }
    private readonly string? sourceFile;
    private readonly ImportRule?[] rules;
    /// <summary>The data row being read, without the header.</summary>
    public long RowNumber { get; private set; }
    /// <summary>The column whose text could not be converted.</summary>
    public string? WrongColumn { get; private set; }

    public ImportValueReader(IDataReader reader, IReadOnlyDictionary<string, ImportRule> rulesByName, string? sourceFile)
    {
        Reader = reader;
        this.sourceFile = sourceFile;
        rules = new ImportRule[reader.FieldCount];
        // Only the first of several columns with the same name is imported.
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < rules.Length; i++)
            if (seen.Add(reader.GetName(i))) rules[i] = rulesByName.GetValueOrDefault(reader.GetName(i));
    }

    public override void Dispose() { }

    public override bool Read()
    {
        if (!Reader.Read()) return false;
        RowNumber++;
        for (int i = 0; i < rules.Length; i++)
        {
            if (rules[i] is not { MaxLength: > 0 and var allowed } || Read(i) is not string value || value.Length <= allowed) continue;
            string column = Reader.GetName(i);
            throw new RefusedOperationException(
                $"A value is too long for its column. File: {sourceFile ?? "(not provided)"}; data row: {RowNumber} (header not counted); column: {column}; length: {value.Length}; allowed: {allowed} (UTF-16 units).",
                $"导入字段长度超限。文件：{sourceFile ?? "（未提供）"}；数据行号：{RowNumber}（不含表头）；列名：{column}；实际长度：{value.Length}；允许长度：{allowed}（UTF-16 单元）。");
        }
        return true;
    }

    public override object GetValue(int i)
    {
        var value = ValueOrNull(i);
        if (value is not string text || rules[i]?.Convert is not { } convert) return value;
        try { return convert(text); }
        catch (FieldValueException) { WrongColumn = Reader.GetName(i); throw; }
    }

    public override bool IsDBNull(int i) => ValueOrNull(i) == DBNull.Value;

    private object ValueOrNull(int i)
    {
        var value = Read(i);
        return value == null || value is string text && rules[i] is { BlankAsNull: true } && string.IsNullOrWhiteSpace(text) ? DBNull.Value : value;
    }

    private object Read(int i)
    {
        try { return Reader.GetValue(i); }
        catch (FieldValueException) { WrongColumn = Reader.GetName(i); throw; }
    }
}
