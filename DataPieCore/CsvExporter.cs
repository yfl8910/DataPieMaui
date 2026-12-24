using System;
using System.Data;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace DataPieCore
{
    public static class CsvExporter
    {
        private static void WriteField(StreamWriter writer, string value, char separator)
        {
            if (value.AsSpan().IndexOfAny([separator, '\n', '\r', '"']) < 0)
            {
                writer.Write(value);
                return;
            }
            writer.Write('"');
            writer.Write(value.Replace("\"", "\"\""));
            writer.Write('"');
        }

        private static string Text(object value) => value is byte[] bytes ? Convert.ToHexString(bytes) : DateDisplay.Format(value) ?? value?.ToString() ?? "";

        private static void WriteRow(IDataReader reader, StreamWriter writer, bool isHeader = false, char separator = ',')
        {
            for (int column = 0; column < reader.FieldCount; column++)
            {
                if (column > 0) writer.Write(separator);
                WriteField(writer, isHeader ? reader.GetName(column) : Text(reader.GetValue(column)), separator);
            }
            writer.WriteLine();
        }

        public static int SaveCsv(IDataReader reader, string filePath)
        {
            ArgumentNullException.ThrowIfNull(reader);
            using var writer = CreateWriter(filePath);
            return Save(reader, writer, ',');
        }

        /// <summary>GBK rejects characters it cannot store. UTF-8 has a byte order mark so that Excel recognizes it.</summary>
        public static int SaveCsv(IDataReader reader, string filePath, string encoding, char separator)
        {
            ArgumentNullException.ThrowIfNull(reader);
            using var writer = new StreamWriter(filePath, false, encoding == "gbk"
                ? Encoding.GetEncoding(936, EncoderFallback.ExceptionFallback, DecoderFallback.ReplacementFallback) : new UTF8Encoding(true));
            return Save(reader, writer, separator);
        }

        private static int Save(IDataReader reader, StreamWriter writer, char separator)
        {
            var watch = Stopwatch.StartNew();
            WriteRow(reader, writer, isHeader: true, separator);
            while (reader.Read()) WriteRow(reader, writer, separator: separator);
            writer.Flush();
            return (int)watch.Elapsed.TotalSeconds;
        }

        private static StreamWriter CreateWriter(string filePath)
            => new StreamWriter(filePath, false, Encoding.GetEncoding("gb2312"));
    }
}
