using System.Text;

namespace DataPieMaui.Services.Shared;

public sealed class SqlFileException(string message, string chineseMessage) : InvalidOperationException(message), DataPieCore.ILocalizedError
{
    public string ChineseMessage { get; } = chineseMessage;
}

/// <summary>Reads and writes SQL script files.</summary>
public static class SqlFile
{
    private const long MaxSize = 5 * 1024 * 1024;

    /// <summary>Reads Unicode files, and files without a byte order mark as UTF-8 or else GBK.</summary>
    public static string Read(string path)
    {
        if (new FileInfo(path).Length > MaxSize) throw new SqlFileException("The file is larger than 5 MB. Open it in another editor.", "文件超过 5 MB，请使用其他编辑器打开。");
        byte[] bytes = File.ReadAllBytes(path);
        string text;
        using (var reader = new StreamReader(new MemoryStream(bytes), new UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: true))
        {
            try { text = reader.ReadToEnd(); }
            catch (DecoderFallbackException)
            {
                try { text = Encoding.GetEncoding(936, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback).GetString(bytes); }
                catch (DecoderFallbackException) { throw Unreadable(); }
            }
        }
        if (text.Contains('\0')) throw Unreadable();
        return text.Replace("\r\n", "\n").Replace('\r', '\n');
    }
    private static SqlFileException Unreadable() => new("This is not a text file in UTF-8, UTF-16, or GBK.", "这不是 UTF-8、UTF-16 或 GBK 编码的文本文件。");

    /// <summary>Writes UTF-8 with a byte order mark, which SQL Server tools and Notepad recognize. An existing file stays intact if writing fails.</summary>
    public static void Write(string path, string sql)
    {
        string temporary = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        try
        {
            File.WriteAllText(temporary, sql.Replace("\r\n", "\n").Replace("\n", "\r\n"), new UTF8Encoding(true));
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }
}
