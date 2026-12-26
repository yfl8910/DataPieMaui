using static DataPieCore.SqlQueryBuilder;
using System.Data.Common;
using System;
using System.Collections.Generic;
using System.Data.SQLite;
using System.Linq;
using System.Text;
using DBUtil;
namespace DataPieCore;
public sealed record SqlServerScriptExport(string Sql, int Tables, int Procedures, IReadOnlyList<MigrationIssue> Issues);
public static class SQLiteSqlServerExporter
{
    private const int TextSampleRows = 1000;
    private static bool IsText(string type) => !type.Contains("INT") &&
        (type.Contains("CHAR") || type.Contains("TEXT") || type.Contains("CLOB"));
    private static Dictionary<string, string> InferTextTypes(DbConnection db, string table, List<object[]> columns)
    {
        var names = columns.Where(c => IsText(Convert.ToString(c[2]).ToUpperInvariant()))
            .Select(c => Convert.ToString(c[1])).ToArray();
        var types = names.ToDictionary(name => name, _ => "NVARCHAR(255)");
        if (names.Length == 0) return types;
        // One bounded scan per table. CAST preserves numeric/mixed values as text;
        // .NET string.Length measures UTF-16 code units, including trailing spaces.
        string projection = string.Join(", ", names.Select(name => "CAST(" + SQLiteName(name) + " AS TEXT)"));
        using var command = SQLiteConnections.Command("SELECT " + projection + " FROM " + SQLiteName(table) + " LIMIT " + TextSampleRows, db);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            for (int i = 0; i < names.Length; i++)
            {
                if (reader.IsDBNull(i)) continue;
                string value = reader.GetString(i);
                if (!string.IsNullOrWhiteSpace(value) && value.Length > 255) types[names[i]] = "NVARCHAR(MAX)";
            }
        }
        return types;
    }
    private static List<object[]> Rows(DbConnection db,string sql)
    {
        using var cmd=SQLiteConnections.Command(sql,db); using var reader=cmd.ExecuteReader(); var result=new List<object[]>();
        while(reader.Read()) { var values=new object[reader.FieldCount]; reader.GetValues(values); result.Add(values); }
        return result;
    }
    public static SqlServerScriptExport Generate(string connectionString)
    {
        var builder=new SQLiteConnectionStringBuilder(connectionString) { ReadOnly=true, FailIfMissing=true, Pooling=false };
        var issues=new List<MigrationIssue>(); var sql=new StringBuilder("-- DataPie SQLite to SQL Server: schema only; no data is copied.\n-- Review and execute in the intended SQL Server database. Tables are mapped to dbo.\n-- Text types sample the first 1000 returned rows per table (no explicit ordering).\n-- NULL/empty/whitespace-only values are ignored; UTF-16 length <=255 uses NVARCHAR(255), otherwise NVARCHAR(MAX).\n-- Empty samples use NVARCHAR(255); later rows may require a wider type.\n\n");
        using var db=SQLiteConnections.Create(builder.ToString()); db.Open();
        var tables=Rows(db,"SELECT name,sql FROM sqlite_master WHERE type='table' AND name NOT GLOB 'sqlite_*' ORDER BY name");
        var exported=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach(var table in tables)
        {
            string name=Convert.ToString(table[0]); string definition=Convert.ToString(table[1]);
            var columns=Rows(db,"PRAGMA table_xinfo("+SQLiteName(name)+")");
            if(columns.Count==0 || columns.Any(c=>Convert.ToInt32(c[6])!=0) || definition.TrimStart().StartsWith("CREATE VIRTUAL",StringComparison.OrdinalIgnoreCase))
            { issues.Add(new(MigrationKind.Table,name,MigrationOutcome.Skipped,"generated/hidden columns or virtual table require manual conversion.")); continue; }
            var textTypes = InferTextTypes(db, name, columns);
            var pk=columns.Where(c=>Convert.ToInt32(c[5])>0).OrderBy(c=>Convert.ToInt32(c[5])).ToList();
            bool identity=pk.Count==1 && Convert.ToString(pk[0][2]).Equals("INTEGER",StringComparison.OrdinalIgnoreCase) && System.Text.RegularExpressions.Regex.IsMatch(definition,@"\bAUTOINCREMENT\b",System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            var fields=new List<string>();
            foreach(var column in columns)
            {
                string columnName=Convert.ToString(column[1]); string type=Convert.ToString(column[2]).ToUpperInvariant();
                string target=type.Contains("INT") ? "BIGINT" : IsText(type) ? textTypes[columnName]
                    : type.Contains("BLOB") || type.Length==0 ? "VARBINARY(MAX)" : type.Contains("REAL") || type.Contains("FLOA") || type.Contains("DOUB") ? "FLOAT"
                    : type.Contains("DATE") || type.Contains("TIME") ? "DATETIME2" : type.Contains("BOOL") ? "BIT" : "DECIMAL(38,10)";
                if(target=="DECIMAL(38,10)") issues.Add(new(MigrationKind.Table,name+"."+columnName,MigrationOutcome.Review,"numeric precision mapped to DECIMAL(38,10)."));
                bool key=Convert.ToInt32(column[5])>0;
                if(column[4]!=DBNull.Value) issues.Add(new(MigrationKind.Default,name+"."+columnName,MigrationOutcome.Omitted,"SQLite default omitted; translate it manually."));
                fields.Add("    "+SqlServerName(columnName)+" "+target+(identity && key ? " IDENTITY(1,1)" : "")+(key || Convert.ToInt32(column[3])!=0 ? " NOT NULL" : " NULL"));
            }
            if(pk.Count>0) fields.Add("    PRIMARY KEY ("+string.Join(", ",pk.Select(c=>SqlServerName(Convert.ToString(c[1]))))+")");
            sql.AppendLine("CREATE TABLE [dbo]."+SqlServerName(name)+" (").AppendLine(string.Join(",\n",fields)).AppendLine(");").AppendLine("GO").AppendLine(); exported.Add(name);
            if (System.Text.RegularExpressions.Regex.IsMatch(definition,@"\bCHECK\s*\(",System.Text.RegularExpressions.RegexOptions.IgnoreCase)) issues.Add(new(MigrationKind.Table,name,MigrationOutcome.Different,"CHECK constraints omitted."));
            if (Rows(db,"PRAGMA index_list("+SQLiteName(name)+")").Any(row=>Convert.ToString(row[3])=="u")) issues.Add(new(MigrationKind.Table,name,MigrationOutcome.Different,"UNIQUE constraints omitted."));
        }
        foreach(var name in exported)
        {
            foreach(var key in Rows(db,"PRAGMA foreign_key_list("+SQLiteName(name)+")").GroupBy(c=>Convert.ToInt32(c[0])))
            {
                var parts=key.OrderBy(c=>Convert.ToInt32(c[1])).ToList(); string parent=Convert.ToString(parts[0][2]);
                if(!exported.Contains(parent) || parts.Any(c=>c[4]==DBNull.Value)) { issues.Add(new(MigrationKind.Table,name,MigrationOutcome.Different,"foreign key to "+parent+" requires manual conversion.")); continue; }
                sql.AppendLine("ALTER TABLE [dbo]."+SqlServerName(name)+" ADD FOREIGN KEY ("+string.Join(", ",parts.Select(c=>SqlServerName(Convert.ToString(c[3]))))+") REFERENCES [dbo]."+SqlServerName(parent)+" ("+string.Join(", ",parts.Select(c=>SqlServerName(Convert.ToString(c[4]))))+");").AppendLine("GO").AppendLine();
                if(Convert.ToString(parts[0][5])!="NO ACTION" || Convert.ToString(parts[0][6])!="NO ACTION") issues.Add(new(MigrationKind.Table,name,MigrationOutcome.Different,"foreign key cascading actions omitted."));
            }
        }
        foreach(var item in Rows(db,"SELECT type,name FROM sqlite_master WHERE type IN ('view','trigger','index') AND name NOT GLOB 'sqlite_*'")) issues.Add(new(Convert.ToString(item[0]) switch {"view"=>MigrationKind.View,"trigger"=>MigrationKind.Trigger,_=>MigrationKind.Index},Convert.ToString(item[1]),MigrationOutcome.Skipped,Convert.ToString(item[0])=="index"?"index requires manual conversion.":"manual SQL Server conversion required."));
        var procedures=SQLiteProcedureScripts.SqlServerDefinitions(connectionString,issues);
        foreach(var procedure in procedures) sql.AppendLine(procedure).AppendLine("GO").AppendLine();
        sql.AppendLine("-- Export warnings:");
        foreach(var issue in issues) sql.AppendLine("-- "+issue.ToString().Replace("\r"," ").Replace("\n"," "));
        return new(sql.ToString(),exported.Count,procedures.Count,issues);
    }
}
