using DataPieCore;
using DBUtil;

namespace DataPieMaui.Services.Shared;

/// <summary>Compares the field names of files with a table before they are imported.</summary>
internal static class ImportReview
{
    /// <summary>Describes a file, or every file of a folder. A file that cannot be read shows why, without hiding the others.</summary>
    public static string Describe(string source, bool folder, TableStruct table, string provider, ImportReadOptions options,
        Func<string, string, string> text, CancellationToken cancellation, string? worksheet = null)
    {
        string[] files = folder ? ImportFiles.GetFiles(source).Select(file => file.FullName).OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray() : [source];
        var target = table.Columns.Select(column => column.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        string label = TableSelection.Label(table, provider);
        return text($"Target: {label} · {Plural.Of(files.Length, "file")}", $"目标：{label} · {files.Length:N0} 个文件")
            + "\n" + text("Field-name check. Generated columns and row values are handled during import.", "此处检查字段名称。自动生成的字段和数据值将在导入时处理。")
            + "\n\n" + string.Join("\n\n", files.Select(DescribeFile));

        string DescribeFile(string file)
        {
            cancellation.ThrowIfCancellationRequested();
            try
            {
                // The import ignores spaces around names, too.
                var names = ReadNames(file, worksheet ?? table.Name, options, cancellation).Select(name => target.Contains(name) ? name : name.Trim()).ToArray();
                var unmatched = names.Where(name => !target.Contains(name)).ToArray();
                return Path.GetFileName(file) + "\n" + text("Matching names: ", "匹配字段名：") + string.Join(", ", names.Where(target.Contains))
                    + (unmatched.Length == 0 ? "" : "\n" + text("Unmatched source fields: ", "未匹配的源字段：") + string.Join(", ", unmatched));
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { return Path.GetFileName(file) + " · " + text(ex.Message, ex.Chinese()); }
        }
    }

    private static string[] ReadNames(string file, string table, ImportReadOptions options, CancellationToken cancellation)
    {
        if (!Path.GetExtension(file).Equals(".db", StringComparison.OrdinalIgnoreCase)) return ExcelIO.ReadImportHeaders(file, table, options, cancellation);
        if (!File.Exists(file)) throw new UserException("Select an existing SQLite file.", "请选择已有的 SQLite 文件。");
        var connection = new System.Data.SQLite.SQLiteConnectionStringBuilder { DataSource = file, ReadOnly = true, FailIfMissing = true };
        using var access = DbAccessFactory.Create(connection.ToString(), DatabaseTypes.SQLite);
        using var reader = access.GetDataReader(SqlQueryBuilder.BuildSelectAll(table, DatabaseTypes.SQLite) + " LIMIT 0");
        return Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToArray();
    }
}
