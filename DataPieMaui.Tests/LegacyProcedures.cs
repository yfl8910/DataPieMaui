using System.Security.Cryptography;
using System.Text;

/// <summary>Writes procedures as DataPie 3.1 did: a folder beside the database with an index and a text file for each.</summary>
internal static class LegacyProcedures
{
    /// <param name="procedures">The name, the metadata without the name of the database, and the statements.</param>
    public static string Write(string database, params (string Name, string Metadata, string Sql)[] procedures)
    {
        string file = Path.GetFileName(database), folder = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(database)!, "StoredProcedures", file)).FullName;
        foreach (var (name, metadata, sql) in procedures)
            File.WriteAllText(Path.Combine(folder, name + ".txt"), $"-- DataPie SQLite procedure: {{\"DatabaseFile\":\"{file}\",{metadata}}}\r\n{sql}");
        string index = ".datapie-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(file.ToUpperInvariant())))[..12] + ".json";
        File.WriteAllText(Path.Combine(folder, index), $"{{\"Version\":2,\"DatabaseFile\":\"{file}\",\"Procedures\":[{string.Join(",", procedures.Select(p => $"{{\"Name\":\"{p.Name}\"}}"))}]}}");
        return folder;
    }
}
