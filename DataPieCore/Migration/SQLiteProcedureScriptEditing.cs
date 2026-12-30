using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using DBUtil;

namespace DataPieCore;

internal static partial class SQLiteProcedureScripts
{
    private static readonly object EditLock = new();
    private static string ScriptPath(string connectionString, string name)
        => Path.Combine(Folder(DatabasePath(connectionString)), name + ".txt");
    private static string Revision(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    internal static ObjectDefinition ReadDefinition(string connectionString, string name)
    {
        lock (EditLock)
        {
            // Load validates the active export, name and database ownership.
            var script = Load(connectionString, name);
            var bytes = File.ReadAllBytes(ScriptPath(connectionString, name));
            using var reader = new StreamReader(new MemoryStream(bytes), Encoding.UTF8, true);
            string? header = reader.ReadLine();
            if (!TryReadMetadata(header, out var metadata)) throw new IOException("Invalid script header.");
            if (metadata == null || metadata.Error != null || !BelongsTo(metadata, DatabasePath(connectionString)))
                throw new IOException("Script metadata changed or belongs to another database. Reopen the definition.");
            string sql = reader.ReadToEnd();
            if (sql != script.Sql) throw new IOException("Script changed while loading. Reopen the definition.");
            string warnings = string.Join(" | ", metadata.Warnings);
            bool written = metadata.Declaration != null;
            return new(metadata.Declaration + sql, (written ? "SQLite procedure, saved as a script file beside the database. " : "Converted SQLite script. ") + warnings)
            { ChineseNotice = (written ? "SQLite 存储过程，保存为数据库旁的脚本文件。" : "这是转换后的 SQLite 脚本。") + (warnings.Length == 0 ? "" : "转换说明：" + MigrationMessages.ChineseList(warnings) + "。"), CanEdit = true, Version = Revision(bytes), EditRestriction = "" };
        }
    }

    internal static ObjectDefinition SaveDefinition(string connectionString, string name, ObjectDefinition original, string draft)
    {
        lock (EditLock)
        {
            SQLiteDefinitionValidator.Prepare(new("Procedure", "", name), draft);
            var current = ReadDefinition(connectionString, name);
            if (current.Version != original.Version || current.Sql != original.Sql)
                throw new RefusedOperationException("Script changed since it was opened. Reopen it before editing.", "脚本在打开后已被修改，请重新打开后再编辑。");
            var script = Load(connectionString, name);
            bool written = script.Metadata.Declaration != null;
            if (written) script = Parse(draft, script.Metadata.DatabaseFile);
            else if (HasDeclaration(draft)) throw new InvalidInputException("The parameters of a converted procedure cannot be changed here. Copy it as a new procedure instead.", "转换得到的存储过程不能在这里修改参数，请复制为新存储过程后再改。");
            else script.Sql = draft;
            CheckStatements(connectionString, script);
            string path = ScriptPath(connectionString, name);
            var bytes = File.ReadAllBytes(path);
            if (Revision(bytes) != original.Version) throw new IOException("Script changed during validation. Reopen it.");
            // Preserve the metadata header exactly, including fields from newer converters.
            using var source = new StreamReader(new MemoryStream(bytes), Encoding.UTF8, true);
            string? header = source.ReadLine();
            if (written) header = HeaderLine(script.Metadata);
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            string backup = path + "." + Guid.NewGuid().ToString("N") + ".bak";
            try
            {
                byte[] updated = new UTF8Encoding(false).GetBytes(header + Environment.NewLine + script.Sql);
                File.WriteAllBytes(temp, updated);
                if (ReadDefinition(connectionString, name).Version != original.Version) throw new IOException("Script changed before replacement. Reopen it.");
                File.Replace(temp, path, backup);
                if (written) ChangeIndex(DatabasePath(connectionString), name, script.Metadata);
                return current with { Sql = draft, Version = Revision(updated) };
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
    }

    // EXPLAIN compiles the statements without running them.
    private static void CheckStatements(string connectionString, Script script)
    {
        var parameters = script.Metadata.Parameters.Concat(script.Metadata.Locals).Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var token in SQLiteDefinitionValidator.Statements(script.Sql).SelectMany(s => s))
            if (token[0] is '@' or ':' or '$' or '?' && (!parameters.Contains(token) || token[0] != '@'))
                throw script.Metadata.Declaration != null
                    ? new InvalidInputException("Unknown parameter or variable: " + token + ". Add it before AS, or with DECLARE after AS.", "没有参数或变量 " + token + "。请在 AS 前面添加参数，或在 AS 后面用 DECLARE 声明变量。")
                    : new InvalidInputException("Unknown parameter or local variable: " + token + ". Edit only the SQL body using existing @parameters.", "没有参数或变量 " + token + "。只能修改 SQL 语句，并使用已有的 @参数。");
        using var connection = SQLiteConnections.Create(connectionString);
        connection.Open();
        foreach (string sql in ReadSteps(script.Sql).Select(step => step.Sql).OfType<string>())
        {
            using var command = connection.Command("EXPLAIN " + sql, null, parameters.Select(parameter => (parameter, (object)DBNull.Value)).ToArray());
            command.CommandTimeout = 30;
            using var reader = command.ExecuteReader();
            while (reader.Read()) { }
        }
    }
}
