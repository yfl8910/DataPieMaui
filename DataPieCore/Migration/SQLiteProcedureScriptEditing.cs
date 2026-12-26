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
            string header = reader.ReadLine();
            if (!TryReadMetadata(header, out var metadata)) throw new IOException("Invalid script header.");
            if (metadata == null || metadata.Error != null || !BelongsTo(metadata, DatabasePath(connectionString)))
                throw new IOException("Script metadata changed or belongs to another database. Reopen the definition.");
            string sql = reader.ReadToEnd();
            if (sql != script.Sql) throw new IOException("Script changed while loading. Reopen the definition.");
            string warnings = string.Join(" | ", metadata.Warnings);
            return new(sql, "Converted SQLite script. Saving edits the script file only; parameters, local initializers and conversion warnings are retained. " + warnings)
            { ChineseNotice = "这是转换后的 SQLite 脚本。保存只修改脚本文件，参数、变量初始值和转换说明保持不变。" + (warnings.Length == 0 ? "" : "转换说明：" + MigrationMessages.ChineseList(warnings) + "。"), CanEdit = true, Version = Revision(bytes), EditRestriction = "" };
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
            var parameters = script.Metadata.Parameters.Concat(script.Metadata.Locals).Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var statements = SQLiteDefinitionValidator.Statements(draft);
            foreach (var token in statements.SelectMany(s => s))
                if (token[0] is '@' or ':' or '$' or '?')
                    if (!parameters.Contains(token) || token[0] != '@')
                        throw new InvalidInputException("Unknown parameter or local variable: " + token + ". Edit only the SQL body using existing @parameters.", "没有参数或变量 " + token + "。只能修改 SQL 语句，并使用已有的 @参数。");
            using (var connection = SQLiteConnections.Create(connectionString))
            {
                connection.Open();
                foreach (string sql in ReadSteps(draft).Select(step => step.Sql).Where(sql => sql != null))
                {
                    using var command = SQLiteConnections.Command("EXPLAIN " + sql, connection);
                    command.CommandTimeout = 30;
                    foreach (string parameterName in parameters)
                    {
                        var parameter = command.CreateParameter(); parameter.ParameterName = parameterName; parameter.Value = DBNull.Value; command.Parameters.Add(parameter);
                    }
                    using var reader = command.ExecuteReader();
                    while (reader.Read()) { }
                }
            }
            string path = ScriptPath(connectionString, name);
            var bytes = File.ReadAllBytes(path);
            if (Revision(bytes) != original.Version) throw new IOException("Script changed during validation. Reopen it.");
            // Preserve the metadata header exactly, including fields from newer converters.
            using var source = new StreamReader(new MemoryStream(bytes), Encoding.UTF8, true);
            string header = source.ReadLine();
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            string backup = path + "." + Guid.NewGuid().ToString("N") + ".bak";
            try
            {
                byte[] updated = new UTF8Encoding(false).GetBytes(header + Environment.NewLine + draft);
                File.WriteAllBytes(temp, updated);
                if (ReadDefinition(connectionString, name).Version != original.Version) throw new IOException("Script changed before replacement. Reopen it.");
                File.Replace(temp, path, backup);
                return current with { Sql = draft, Version = Revision(updated) };
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
    }
}
