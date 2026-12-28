using DBUtil;
using ExcelDataReader;
using MiniExcelLibs;
using MiniExcelLibs.OpenXml;
using System;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace DataPieCore
{
    internal readonly record struct ImportReadOptions(bool SampleCsv, bool UseMiniExcel, bool RefuseUnknownFields = false);

    public static class ExcelIO
    {
        public static long ExcelDataReaderImport(string filePath, string tableName, IDbAccess dbAccess, bool validateFieldLengths = false, string worksheetName = null, CancellationToken cancellation = default)
        {
            ArgumentNullException.ThrowIfNull(filePath);
            ArgumentNullException.ThrowIfNull(dbAccess);
            long rows = 0;
            ReadExcel(filePath, worksheetName ?? tableName, reader => rows = BulkInsertFile(dbAccess, tableName, reader, filePath, validateFieldLengths, cancellation), cancellation);
            return rows;
        }

        public static long MiniExcelReaderImport(string filePath, string tableName, IDbAccess dbAccess, bool validateFieldLengths = false, string worksheetName = null, CancellationToken cancellation = default)
        {
            ArgumentNullException.ThrowIfNull(filePath);
            ArgumentNullException.ThrowIfNull(dbAccess);
            long rows = 0;
            ReadXlsx(filePath, worksheetName ?? tableName, reader => rows = BulkInsertFile(dbAccess, tableName, reader, filePath, validateFieldLengths, cancellation), cancellation);
            return rows;
        }

        public static long CsvImport(string filePath, string tableName, IDbAccess dbAccess, bool validateFieldLengths = false, bool sampleCsv = false, CancellationToken cancellation = default)
        {
            if (filePath is null) throw new ArgumentNullException(nameof(filePath));
            if (dbAccess is null) throw new ArgumentNullException(nameof(dbAccess));

            long rows = 0;
            ReadCsv(filePath, sampleCsv, reader => rows = BulkInsertFile(dbAccess, tableName, reader, filePath, validateFieldLengths, cancellation), cancellation);
            return rows;
        }

        internal static string[] ReadImportHeaders(string path, string worksheet, ImportReadOptions options, CancellationToken cancellation = default)
        {
            string[] names = Array.Empty<string>();
            void ReadNames(IDataReader reader) => names = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToArray();
            switch (Path.GetExtension(path).ToLowerInvariant())
            {
                case ".csv": ReadCsv(path, options.SampleCsv, ReadNames, cancellation); break;
                case ".xlsx" when options.UseMiniExcel: ReadXlsx(path, worksheet, ReadNames, cancellation); break;
                case ".xls" or ".xlsx": ReadExcel(path, worksheet, ReadNames, cancellation); break;
                default: throw new RefusedOperationException("Unsupported file format: " + path, "不支持的文件格式：" + path);
            }
            return names;
        }

        private static void ReadCsv(string path, bool sampleCsv, Action<IDataReader> read, CancellationToken cancellation = default)
        {
            using var stream = OpenReadStream(path, cancellation);
            using var reader = CreateCsvReader(stream, sampleCsv);
            using var headerReader = new HeaderRowDataReader(reader);
            read(headerReader);
        }

        internal static IExcelDataReader OpenExcel(Stream stream)
        {
            try { return ExcelReaderFactory.CreateReader(stream); }
            catch (Exception ex) when (ex is ExcelDataReader.Exceptions.ExcelReaderException or InvalidDataException) { throw NotExcel(ex); }
        }

        private static RefusedOperationException NotExcel(Exception cause) => new(
            "The file cannot be read as an Excel file. It may be damaged, protected by a password, or another type of file with an Excel extension. Open it in Excel and save it as .xlsx.",
            "无法按 Excel 格式读取该文件。文件可能已损坏、设有密码，或只是扩展名为 Excel 的其他文件。请用 Excel 打开后另存为 .xlsx。", cause);

        private static void ReadExcel(string path, string worksheet, Action<IDataReader> read, CancellationToken cancellation = default)
        {
            using var stream = OpenReadStream(path, cancellation);
            using var reader = OpenExcel(stream);
            SelectWorksheet(reader, worksheet);
            using var headerReader = new HeaderRowDataReader(reader, i => reader.GetValue(i) ?? (reader.GetCellError(i) is { } error ? throw ErrorCell(ErrorText(error)) : null));
            read(headerReader);
        }

        // An error such as #N/A would otherwise be imported as an empty value or as text.
        private static FieldValueException ErrorCell(string error) => new($"The cell shows the Excel error {error}. Correct the formula or clear the cell, then import again.",
            $"单元格是 Excel 错误值 {error}。请改正公式或清空该单元格，然后重新导入。", null);

        private static string ErrorText(CellError error) => error switch
        {
            CellError.NULL => "#NULL!", CellError.DIV0 => "#DIV/0!", CellError.VALUE => "#VALUE!", CellError.REF => "#REF!",
            CellError.NAME => "#NAME?", CellError.NUM => "#NUM!", CellError.NA => "#N/A", _ => "#GETTING_DATA"
        };

        /// <summary>MiniExcel returns the errors of a workbook as text, and the days before March 1900 one day early, because Excel counts a February 29, 1900.</summary>
        private sealed class ErrorCellReader(IDataReader reader) : ForwardingDataReader
        {
            private static readonly HashSet<string> Errors = Enum.GetValues<CellError>().Select(ErrorText).ToHashSet();
            // A time without a date is on the day before.
            private static readonly DateTime FirstDay = new(1899, 12, 31), LastDay = new(1900, 2, 28);
            protected override IDataReader Reader => reader;
            public override object GetValue(int i) => reader.GetValue(i) is var value && value is string text && text.StartsWith('#') && Errors.Contains(text) ? throw ErrorCell(text)
                : value is DateTime date && date >= FirstDay && date < LastDay ? date.AddDays(1) : value;
            public override object this[int i] => GetValue(i);
            public override object this[string name] => GetValue(GetOrdinal(name));
            public override void Dispose() { }
        }

        private static void ReadXlsx(string path, string worksheet, Action<IDataReader> read, CancellationToken cancellation = default)
        {
            using var stream = OpenReadStream(path, cancellation);
            List<string> sheetNames;
            try { sheetNames = MiniExcel.GetSheetNames(stream); }
            catch (InvalidDataException ex) { throw NotExcel(ex); }
            string sheetName = sheetNames.Count == 1 ? sheetNames[0] : worksheet;
            if (!sheetNames.Contains(sheetName))
                throw new RefusedOperationException($"Worksheet '{sheetName}' was not found in the workbook.", $"文件中没有名为“{sheetName}”的工作表。");

            stream.Position = 0;
            using var reader = MiniExcel.GetReader(stream, true, sheetName: sheetName, configuration: new OpenXmlConfiguration { MaxSynthesizedCells = null }); // Many empty rows are not an error.
            read(new ErrorCellReader(reader));
        }

        private static long BulkInsertFile(IDbAccess access, string tableName, IDataReader reader, string filePath, bool validateFieldLengths, CancellationToken cancellation)
        {
            if (validateFieldLengths && access is SqlServerDbAccess sqlServer)
                return sqlServer.BulkInsert(tableName, reader, filePath, cancellation);
            if (access is not SQLiteDbAccess file) return access.BulkInsert(tableName, reader, cancellation);
            file.ReadExportedTexts = true;
            try { return file.BulkInsert(tableName, reader, cancellation); }
            finally { file.ReadExportedTexts = false; }
        }

        public static int ExportSheetsWithMiniExcel(IReadOnlyList<(string Name, string Query)> sources, string filePath, IDbAccess dbAccess, CancellationToken cancellation = default, Action<int> reportSheet = null)
        {
            if (filePath is null) throw new ArgumentNullException(nameof(filePath));
            if (sources is null || sources.Count == 0) throw new ArgumentException("A sheet source is required.", nameof(sources));
            if (dbAccess is null) throw new ArgumentNullException(nameof(dbAccess));

            var watch = Stopwatch.StartNew();

            var sheets = new Dictionary<string, object>();

            var readers = new List<IDataReader>();

            try
            {
                for (int i = 0; i < sources.Count; i++)
                {
                    var (name, query) = sources[i];
                    int sheet = i;
                    var reader = new DeferredDataReader(dbAccess.CreateNewAccess, query, cancellation, reportSheet == null ? null : () => reportSheet(sheet));
                    readers.Add(reader);
                    sheets.Add(ExcelExporter.SafeSheetName(name, sheets.Keys), new ExactValueReader(reader));
                }

                OutputFile.Write(filePath, path => MiniExcel.SaveAs(path, sheets, printHeader: true, configuration: CreateExportConfiguration()));
            }
            finally
            {
                foreach (var reader in readers)
                {
                    reader.Dispose();
                }
            }

            watch.Stop();
            return (int)watch.Elapsed.TotalSeconds;
        }

        /// <summary>Saves one table, either ready to read or as a plain workbook.</summary>
        public static void Save(string filePath, IDataReader reader, string sheetName, ExcelStyle? style)
        {
            if (style != null) ExcelExporter.Save(filePath, reader, sheetName, ExcelExportOptions.For(style));
            else SaveMiniExcel(filePath, reader, sheetName);
        }

        public static int SaveMiniExcel(string filePath, IDataReader reader, string sheetName)
        {
            if (filePath is null) throw new ArgumentNullException(nameof(filePath));
            if (reader is null) throw new ArgumentNullException(nameof(reader));

            var watch = Stopwatch.StartNew();

            OutputFile.Write(filePath, path => MiniExcel.SaveAs(path, new ExactValueReader(reader), printHeader: true, sheetName: sheetName, configuration: CreateExportConfiguration()));

            watch.Stop();
            return (int)watch.Elapsed.TotalSeconds;
        }

        private static OpenXmlConfiguration CreateExportConfiguration()
            => new OpenXmlConfiguration { TableStyles = TableStyles.None };

        internal static FileStream OpenReadStream(string filePath, CancellationToken cancellation = default, FileShare share = FileShare.Read)
            => new CancelableFileStream(filePath, cancellation, share);

        /// <summary>Excel readers go through the whole file before they return the first row, so stopping has to happen while they read it.</summary>
        private sealed class CancelableFileStream(string path, CancellationToken cancellation, FileShare share)
            : FileStream(path, FileMode.Open, FileAccess.Read, share, 4096, FileOptions.SequentialScan)
        {
            public override int Read(byte[] buffer, int offset, int count)
            {
                cancellation.ThrowIfCancellationRequested();
                return base.Read(buffer, offset, count);
            }

            public override int Read(Span<byte> buffer)
            {
                cancellation.ThrowIfCancellationRequested();
                return base.Read(buffer);
            }
        }

        private static void SelectWorksheet(IExcelDataReader reader, string sheetName)
        {
            if (reader.ResultsCount == 1) return;
            do
            {
                if (reader.Name == sheetName) return;
            }
            while (reader.NextResult());
            throw new RefusedOperationException($"Worksheet '{sheetName}' was not found.", $"文件中没有名为“{sheetName}”的工作表。");
        }

        private static IExcelDataReader CreateCsvReader(Stream stream, bool sampleCsv)
        {
            return ExcelReaderFactory.CreateCsvReader(stream, new ExcelReaderConfiguration
            {
                FallbackEncoding = Encoding.GetEncoding("GB2312"),
                AutodetectSeparators = new[] { ',', ';', '\t', '|', '#' },
                AnalyzeInitialCsvRows = sampleCsv ? 1000 : 0,
                TrimWhiteSpace = false,
            });
        }

        /// <summary>Gives MiniExcel text for values that Excel cannot hold: early dates, long numbers, bytes and time zones.</summary>
        private sealed class ExactValueReader(IDataReader reader) : ForwardingDataReader
        {
            protected override IDataReader Reader => reader;
            private object Convert(object value, int column)
            {
                switch (value)
                {
                    case DateTime date:
                        ShortenedTimes.Check(date, reader.GetName(column));
                        return date.Year < 1900 ? ExcelExporter.DateText(date) : value;
                    case long or ulong or decimal:
                        string number = ExcelExporter.CellText(value);
                        // The zeros of 1.5000000000 come from the type of the column.
                        if (number.Contains('.')) number = number.TrimEnd('0').TrimEnd('.');
                        return ExcelExporter.NeedsText(value, number) ? number : value;
                    case byte[] or DateTimeOffset: value = ExcelExporter.CellText(value); break;
                    case TimeSpan time when time.Ticks % TimeSpan.TicksPerMillisecond != 0: value = ExcelExporter.CellText(value); break;
                }
                if (value is string { Length: > ExcelExporter.MostCharacters }) throw ExcelExporter.TooLong(reader.GetName(column));
                return value;
            }
            public override object GetValue(int i) => Convert(reader.GetValue(i), i);
            public override object this[int i] => GetValue(i);
            public override object this[string name] => GetValue(GetOrdinal(name));
            public override int GetValues(object[] values)
            {
                int count = reader.GetValues(values);
                for (int i = 0; i < count; i++) values[i] = Convert(values[i], i);
                return count;
            }
            public override void Dispose() => reader.Dispose();
        }

        private sealed class HeaderRowDataReader : ForwardingDataReader
        {
            protected override IDataReader Reader { get; }
            private readonly string[] fieldNames;
            private readonly Func<int, object> read;

            public HeaderRowDataReader(IDataReader innerReader, Func<int, object> read = null)
            {
                this.read = read ?? innerReader.GetValue;
                Reader = innerReader ?? throw new ArgumentNullException(nameof(innerReader));
                fieldNames = new string[innerReader.FieldCount];

                if (!innerReader.Read())
                {
                    return;
                }

                for (int i = 0; i < fieldNames.Length; i++)
                {
                    var name = innerReader.GetValue(i)?.ToString();
                    fieldNames[i] = string.IsNullOrWhiteSpace(name) ? $"Column{i + 1}" : name;
                }
            }

            public override object GetValue(int i) => read(i);
            public override object this[int i] => GetValue(i);
            public override object this[string name] => GetValue(GetOrdinal(name));
            public override void Dispose() => Reader.Dispose();
            public override string GetName(int i) => fieldNames[i];
            public override int GetOrdinal(string name) => Array.FindIndex(fieldNames, fieldName => string.Equals(fieldName, name, StringComparison.OrdinalIgnoreCase));
        }
    }
}
