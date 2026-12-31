using static DataPie.SQLite.Procedures.ProcedureRuntime;
using System;
using System.Collections.Generic;
using System.Data;
using System.Data.SQLite;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Text.Unicode;
using DBUtil;

namespace DataPieCore;

/// <summary>
/// SQLite procedures, converted from SQL Server or written by the user. Each one is a text file next to the database, whose first line holds
/// its parameters; an index lists the procedures of the current conversion. This part finds and reads these files.
/// </summary>
internal static partial class SQLiteProcedureScripts
{
    internal static Script Load(string connectionString, string name) => LoadFile(DatabasePath(connectionString), name);

    internal static List<Proc> List(string connectionString)
    {
        string database = DatabasePath(connectionString);
        if (string.IsNullOrEmpty(database) || database == ":memory:") return new List<Proc>();
        string folder = Folder(database);
        if (!Directory.Exists(folder)) return new List<Proc>();
        var result = new List<Proc>();
        foreach (string name in ActiveNames(database))
        {
            using var reader = File.OpenText(Path.Combine(folder, name + ".txt"));
            if (TryReadMetadata(reader.ReadLine(), out var metadata) && metadata.Error == null && BelongsTo(metadata, database))
                result.Add(new Proc { Name = name, HasParameters = metadata.Parameters.Count > 0, ScriptWarning = string.Join(" | ", metadata.Warnings) });
        }
        return result;
    }

    private static string DatabasePath(string connectionString) => new SQLiteConnectionStringBuilder(connectionString).DataSource;
}
