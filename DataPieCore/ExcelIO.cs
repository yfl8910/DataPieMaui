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

namespace DataPieCore
{
    internal readonly record struct ImportReadOptions(bool SampleCsv, bool LowMemoryXlsx);

    public static class ExcelIO
    {
        public static void ExcelDataReaderImport(string filePath, string tableName, IDbAccess dbAccess, bool validateFieldLengths = false, string worksheetName = null)
        {
            ArgumentNullException.ThrowIfNull(filePath);
            ArgumentNullException.ThrowIfNull(dbAccess);
            ReadExcel(filePath, worksheetName ?? tableName, reader => BulkInsertFile(dbAccess, tableName, reader, filePath, validateFieldLengths));
        }

        public static void MiniExcelReaderImport(string filePath, string tableName, IDbAccess dbAccess, bool validateFieldLengths = false, string worksheetName = null)
        {
            ArgumentNullException.ThrowIfNull(filePath);
            ArgumentNullException.ThrowIfNull(dbAccess);
            ReadXlsx(filePath, worksheetName ?? tableName, reader => BulkInsertFile(dbAccess, tableName, reader, filePath, validateFieldLengths));
        }

        public static void CsvImport(string filePath, string tableName, IDbAccess dbAccess, bool validateFieldLengths = false, bool sampleCsv = false)
        {
            if (filePath is null) throw new ArgumentNullException(nameof(filePath));
            if (dbAccess is null) throw new ArgumentNullException(nameof(dbAccess));

            ReadCsv(filePath, sampleCsv, reader => BulkInsertFile(dbAccess, tableName, reader, filePath, validateFieldLengths));
        }

        internal static string[] ReadImportHeaders(string path, string worksheet, ImportReadOptions options)
        {
            string[] names = Array.Empty<string>();
            void ReadNames(IDataReader reader) => names = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToArray();
            switch (Path.GetExtension(path).ToLowerInvariant())
            {
                case ".csv": ReadCsv(path, options.SampleCsv, ReadNames); break;
                case ".xlsx" when !options.LowMemoryXlsx: ReadXlsx(path, worksheet, ReadNames); break;
                case ".xls" or ".xlsx": ReadExcel(path, worksheet, ReadNames); break;
                default: throw new NotSupportedException("Unsupported file format: " + path);
            }
            return names;
        }

        private static void ReadCsv(string path, bool sampleCsv, Action<IDataReader> read)
        {
            using var stream = OpenReadStream(path);
            using var reader = CreateCsvReader(stream, sampleCsv);
            using var headerReader = new HeaderRowDataReader(reader);
            read(headerReader);
        }

        private static void ReadExcel(string path, string worksheet, Action<IDataReader> read)
        {
            using var stream = OpenReadStream(path);
            using var reader = ExcelReaderFactory.CreateReader(stream);
            SelectWorksheet(reader, worksheet);
            using var headerReader = new HeaderRowDataReader(reader);
            read(headerReader);
        }

        private static void ReadXlsx(string path, string worksheet, Action<IDataReader> read)
        {
            using var stream = OpenReadStream(path);
            var sheetNames = MiniExcel.GetSheetNames(stream);
            string sheetName = sheetNames.Count == 1 ? sheetNames[0] : worksheet;
            if (!sheetNames.Contains(sheetName))
                throw new ArgumentException($"Worksheet '{sheetName}' was not found in the workbook.", "tableName");

            stream.Position = 0;
            using var reader = MiniExcel.GetReader(stream, true, sheetName: sheetName);
            read(reader);
        }

        private static void BulkInsertFile(IDbAccess access, string tableName, IDataReader reader, string filePath, bool validateFieldLengths)
        {
            if (validateFieldLengths && access is SqlServerDbAccess sqlServer)
                sqlServer.BulkInsert(tableName, reader, filePath);
            else
                access.BulkInsert(tableName, reader);
        }

        public static int ExportSheetsWithMiniExcel(IList<string> tableNames, string filePath, IDbAccess dbAccess, string databaseType)
        {
            if (tableNames is null || tableNames.Count == 0) throw new ArgumentException("tableNames required", nameof(tableNames));
            return ExportSheetsWithMiniExcel(
                tableNames.Select(name => (name, SqlQueryBuilder.BuildSelectAll(name, databaseType))).ToArray(), filePath, dbAccess);
        }

        public static int ExportSheetsWithMiniExcel(IReadOnlyList<(string Name, string Query)> sources, string filePath, IDbAccess dbAccess)
        {
            if (filePath is null) throw new ArgumentNullException(nameof(filePath));
            if (sources is null || sources.Count == 0) throw new ArgumentException("A sheet source is required.", nameof(sources));
            if (dbAccess is null) throw new ArgumentNullException(nameof(dbAccess));

            var watch = Stopwatch.StartNew();

            PrepareOutputFile(filePath);

            var sheets = new Dictionary<string, object>();

            var readers = new List<IDataReader>();

            try
            {
                foreach (var (name, query) in sources)
                {
                    var reader = new DeferredDataReader(dbAccess.CreateNewAccess, query);
                    readers.Add(reader);
                    sheets.Add(ExcelExporter.SafeSheetName(name, sheets.Keys), reader);
                }

                MiniExcel.SaveAs(filePath, sheets, printHeader: true, configuration: CreateExportConfiguration());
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

        public static int SaveMiniExcel(string filePath, IDataReader reader, string sheetName)
        {
            if (filePath is null) throw new ArgumentNullException(nameof(filePath));
            if (reader is null) throw new ArgumentNullException(nameof(reader));

            var watch = Stopwatch.StartNew();

            PrepareOutputFile(filePath);

            MiniExcel.SaveAs(filePath, reader, printHeader: true, sheetName: sheetName, configuration: CreateExportConfiguration());

            watch.Stop();
            return (int)watch.Elapsed.TotalSeconds;
        }

        private static void PrepareOutputFile(string filePath)
        {
            if (File.Exists(filePath)) File.Delete(filePath);
        }

        private static OpenXmlConfiguration CreateExportConfiguration()
            => new OpenXmlConfiguration { TableStyles = TableStyles.None };

        private static FileStream OpenReadStream(string filePath)
        {
            return new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.SequentialScan);
        }

        private static void SelectWorksheet(IExcelDataReader reader, string sheetName)
        {
            if (reader.ResultsCount == 1) return;
            do
            {
                if (reader.Name == sheetName) return;
            }
            while (reader.NextResult());
            throw new ArgumentException($"Worksheet '{sheetName}' was not found.", nameof(sheetName));
        }

        private static IExcelDataReader CreateCsvReader(Stream stream, bool sampleCsv)
        {
            return ExcelReaderFactory.CreateCsvReader(stream, new ExcelReaderConfiguration
            {
                FallbackEncoding = Encoding.GetEncoding("GB2312"),
                AutodetectSeparators = new[] { ',', ';', '\t', '|', '#' },
                AnalyzeInitialCsvRows = sampleCsv ? 1000 : 0,
            });
        }

        private sealed class HeaderRowDataReader : ForwardingDataReader
        {
            protected override IDataReader Reader { get; }
            private readonly string[] fieldNames;

            public HeaderRowDataReader(IDataReader innerReader)
            {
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

            public override object this[string name] => Reader[GetOrdinal(name)];
            public override void Dispose() => Reader.Dispose();
            public override string GetName(int i) => fieldNames[i];
            public override int GetOrdinal(string name) => Array.FindIndex(fieldNames, fieldName => string.Equals(fieldName, name, StringComparison.OrdinalIgnoreCase));
        }
    }
}
