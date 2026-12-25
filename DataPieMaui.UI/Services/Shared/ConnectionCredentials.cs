using System.Data.Common;
using System.Data.SQLite;

namespace DataPieMaui.Services.Shared;

internal static class ConnectionCredentials
{
    private static bool IsSecret(string key) => key.Contains("password", StringComparison.OrdinalIgnoreCase)
        || key.Equals("pwd", StringComparison.OrdinalIgnoreCase);

    public static string WithoutPassword(string connectionString)
    {
        var builder = new DbConnectionStringBuilder { ConnectionString = connectionString };
        foreach (string key in builder.Keys.Cast<string>().Where(IsSecret).ToArray()) builder.Remove(key);
        return builder.ConnectionString;
    }

    public static string Display(string connectionString)
    {
        var builder = new DbConnectionStringBuilder { ConnectionString = connectionString };
        foreach (string key in builder.Keys.Cast<string>().Where(IsSecret).ToArray()) builder[key] = "********";
        return builder.ConnectionString;
    }

    /// <summary>An encrypted SQLite file does not start with the usual file header. Empty files are plain databases.</summary>
    public static bool MayBeEncrypted(string path)
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var header = new byte[16];
            return file.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) > 0 && !header.AsSpan().SequenceEqual("SQLite format 3\0"u8);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return false; }
    }

    public static string WithSqlitePassword(string connectionString, string password)
    {
        var builder = new SQLiteConnectionStringBuilder(WithoutPassword(connectionString)) { FailIfMissing = true };
        if (password.Length > 0) builder.Password = password;
        return builder.ToString();
    }
}
