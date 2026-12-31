using static DataPie.SQLite.Procedures.ProcedureRuntime;
using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DBUtil;

namespace DataPieCore;

/// <summary>
/// Procedures that the user writes for SQLite. Their text starts with the parameters, AS and DECLARE, as in SQL Server;
/// the statements after that are SQLite SQL and what <see cref="ReadSteps"/> describes.
/// </summary>
internal static partial class SQLiteProcedureScripts
{
    internal static bool HasDeclaration(string text) => DataPie.SQLite.Procedures.ProcedureRuntime.HasDeclaration(text);

    internal static Script Parse(string text, string databaseFile) => ParseText(text, databaseFile, MigrationMessages.Chinese);

    /// <summary>The complete text for a copy. For a converted procedure, the declaration is written from its metadata.</summary>
    internal static string ReadText(string connectionString, string name)
    {
        var script = Load(connectionString, name);
        if (script.Metadata.Declaration is { } declaration) return declaration + script.Sql;
        var text = new StringBuilder(string.Join(",\n", script.Metadata.Parameters.Select(p => "    " + p.Name + " " + TypeText(p) + (p.HasDefault ? " = " + LiteralText(p) : ""))));
        if (text.Length > 0) text.Append('\n');
        text.Append("AS\n");
        var later = new StringBuilder();
        foreach (object step in Steps(script.Metadata))
        {
            if (step is ConditionalAssignment assignment)
            {
                later.Append($"IF {assignment.Left} {assignment.Operator} {assignment.Right};\n    SET {assignment.Target} = {assignment.Expression};\nEND IF;\n");
                continue;
            }
            var local = (Parameter)step;
            string value = local.SourceVariable ?? local.Initializer switch { null => LiteralText(local), "GETDATE" => "GETDATE()", var part => part + "(GETDATE())" };
            if (local.Offset != 0 && value != "NULL") value += (local.Offset < 0 ? " - " : " + ") + local.Offset.ToString(CultureInfo.InvariantCulture).TrimStart('-');
            // After a conditional assignment, another variable may have a new value. All DECLAREs come first.
            bool computed = later.Length > 0 && local.SourceVariable != null;
            text.Append($"DECLARE {local.Name} {TypeText(local)}{(computed || value == "NULL" ? "" : " = " + value)};\n");
            if (computed) later.Append($"SET {local.Name} = {value};\n");
        }
        return text.Append(later).Append(script.Sql).ToString();
    }

    private static string TypeText(Parameter variable) => variable.Declared?.ToUpperInvariant() ?? (variable.MaxBytes > 0 ? $"VARCHAR({variable.MaxBytes})" : variable.Type switch
    {
        DbType.Int64 => "INTEGER", DbType.Decimal => "DECIMAL", DbType.Double => "REAL", DbType.Boolean => "BIT",
        DbType.DateTime => "DATETIME", DbType.Guid => "UNIQUEIDENTIFIER", DbType.Binary => "BLOB", _ => "TEXT"
    });

    private static string LiteralText(Parameter variable) => variable.DefaultValue is not { } value ? "NULL"
        : IsNumeric(variable.Type) || variable.Type == DbType.Boolean ? value : SqlQueryBuilder.TextValue(value);

    /// <summary>Refuses names that cannot be a file name.</summary>
    internal static void CheckName(string name)
    {
        if (!IsFileName(name) || SafeName(name) != name) throw new InvalidInputException("The procedure is saved as a file. Its name cannot contain \\ / : * ? \" < > | or end with a dot.",
            "存储过程保存为文件，名称不能包含 \\ / : * ? \" < > |，不能以句点结尾，也不能是 CON 等系统保留名称。");
    }

    /// <summary>Checks a new procedure and saves it beside the database. Never replaces a file.</summary>
    internal static void Create(string connectionString, string name, string text)
    {
        CheckName(name);
        string database = DatabasePath(connectionString);
        if (string.IsNullOrEmpty(database) || database == ":memory:") throw new RefusedOperationException("A database in memory cannot have procedures.", "内存数据库不能保存存储过程。");
        lock (EditLock)
        {
            // Older conversions share one folder. It stays in use only for databases that are listed there.
            if (!File.Exists(IndexPath(database))) Directory.CreateDirectory(MigrationFolder(database));
            string path = ScriptPath(connectionString, name);
            if (ActiveNames(database).Contains(name, StringComparer.OrdinalIgnoreCase)) throw new RefusedOperationException($"{name} already exists. Choose another name.", $"{name} 已存在，请换一个名称。");
            if (File.Exists(path)) throw new RefusedOperationException("This file already exists: " + path, "已有同名文件，请换一个名称：" + path);
            var script = Parse(text, Path.GetFileName(database));
            CheckStatements(connectionString, script);
            using (var file = new FileStream(path, FileMode.CreateNew)) file.Write(Encoding.UTF8.GetBytes(HeaderLine(script.Metadata) + Environment.NewLine + script.Sql));
            try { ChangeIndex(database, name, script.Metadata); }
            catch { File.Delete(path); throw; }
        }
    }

    /// <summary>Removes the procedure from the list. Its file is kept as a .bak file.</summary>
    internal static void Delete(string connectionString, string name, string expected)
    {
        lock (EditLock)
        {
            if (ReadDefinition(connectionString, name).Sql != expected) throw new RefusedOperationException("The definition changed meanwhile. Nothing was deleted; check it again first.", "定义刚刚被修改过，没有删除。请重新查看后再决定。");
            string path = ScriptPath(connectionString, name);
            ChangeIndex(DatabasePath(connectionString), name, null);
            File.Move(path, path + "." + Guid.NewGuid().ToString("N") + ".bak");
        }
    }

    private static string HeaderLine(Metadata metadata) => Header + JsonSerializer.Serialize(metadata, ReadableMetadataJson);

    /// <summary>Adds or updates a procedure in the index, or removes it when there is no metadata.</summary>
    private static void ChangeIndex(string database, string name, Metadata? metadata)
    {
        string path = IndexPath(database), json = File.Exists(path) ? File.ReadAllText(path) : "";
        bool Same(string other) => other.Equals(name, StringComparison.OrdinalIgnoreCase);
        object content;
        if (json.TrimStart().StartsWith('['))
        {
            var names = JsonSerializer.Deserialize<List<string>>(json)!;
            names.RemoveAll(Same);
            if (metadata != null) names.Add(name);
            content = names;
        }
        else
        {
            var index = json.Length > 0 ? JsonSerializer.Deserialize<ProcedureExportIndex>(json)! : new ProcedureExportIndex { DatabaseFile = Path.GetFileName(database), GeneratedUtc = DateTime.UtcNow };
            index.Procedures.RemoveAll(entry => Same(entry.Name));
            if (metadata != null) index.Procedures.Add(IndexEntry(new Proc { Name = name, SchemaName = "" }, name, metadata));
            index.Procedures = index.Procedures.OrderBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase).ToList();
            content = index;
        }
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            WriteText(temp, JsonSerializer.Serialize(content, new JsonSerializerOptions(ReadableMetadataJson) { WriteIndented = true }));
            File.Move(temp, path, overwrite: true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}
