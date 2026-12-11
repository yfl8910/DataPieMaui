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

        internal static string[] ReadImportHeaders(string path, string worksheet, bool sampleCsv)
        {
            string[] names = Array.Empty<string>();
            void ReadNames(IDataReader reader) => names = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToArray();
            switch (Path.GetExtension(path).ToLowerInvariant())
            {
                case ".csv": ReadCsv(path, sampleCsv, ReadNames); break;
                case ".xlsx": ReadXlsx(path, worksheet, ReadNames); break;
                case ".xls": ReadExcel(path, worksheet, ReadNames); break;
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

        private sealed class HeaderRowDataReader : IDataReader
        {
            private readonly IDataReader innerReader;
            private readonly string[] fieldNames;

            public HeaderRowDataReader(IDataReader innerReader)
            {
                this.innerReader = innerReader ?? throw new ArgumentNullException(nameof(innerReader));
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

            public int FieldCount => innerReader.FieldCount;
            public object this[int i] => innerReader[i];
            public object this[string name] => innerReader[GetOrdinal(name)];
            public int Depth => innerReader.Depth;
            public bool IsClosed => innerReader.IsClosed;
            public int RecordsAffected => innerReader.RecordsAffected;

            public void Close() => innerReader.Close();
            public void Dispose() => innerReader.Dispose();
            public bool GetBoolean(int i) => innerReader.GetBoolean(i);
            public byte GetByte(int i) => innerReader.GetByte(i);
            public long GetBytes(int i, long fieldOffset, byte[] buffer, int bufferoffset, int length) => innerReader.GetBytes(i, fieldOffset, buffer, bufferoffset, length);
            public char GetChar(int i) => innerReader.GetChar(i);
            public long GetChars(int i, long fieldoffset, char[] buffer, int bufferoffset, int length) => innerReader.GetChars(i, fieldoffset, buffer, bufferoffset, length);
            public IDataReader GetData(int i) => innerReader.GetData(i);
            public string GetDataTypeName(int i) => innerReader.GetDataTypeName(i);
            public DateTime GetDateTime(int i) => innerReader.GetDateTime(i);
            public decimal GetDecimal(int i) => innerReader.GetDecimal(i);
            public double GetDouble(int i) => innerReader.GetDouble(i);
            public Type GetFieldType(int i) => innerReader.GetFieldType(i);
            public float GetFloat(int i) => innerReader.GetFloat(i);
            public Guid GetGuid(int i) => innerReader.GetGuid(i);
            public short GetInt16(int i) => innerReader.GetInt16(i);
            public int GetInt32(int i) => innerReader.GetInt32(i);
            public long GetInt64(int i) => innerReader.GetInt64(i);
            public string GetName(int i) => fieldNames[i];
            public int GetOrdinal(string name) => Array.FindIndex(fieldNames, fieldName => string.Equals(fieldName, name, StringComparison.OrdinalIgnoreCase));
            public DataTable GetSchemaTable() => innerReader.GetSchemaTable();
            public string GetString(int i) => innerReader.GetString(i);
            public object GetValue(int i) => innerReader.GetValue(i);
            public int GetValues(object[] values) => innerReader.GetValues(values);
            public bool IsDBNull(int i) => innerReader.IsDBNull(i);
            public bool NextResult() => innerReader.NextResult();
            public bool Read() => innerReader.Read();
        }
    }
}
