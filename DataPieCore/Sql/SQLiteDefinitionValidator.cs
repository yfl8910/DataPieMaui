using static DataPie.SQLite.Procedures.ProcedureRuntime;
using System;
using System.Collections.Generic;
using System.Linq;
using DBUtil;

namespace DataPieCore;

// Delimit statements without interpreting semicolons inside literals, identifiers or comments.
public static class SQLiteDefinitionValidator
{
    internal static bool Mentions(string sql, string name)
        => Statements(sql).Any(words => words.Any(word => word[0] != '\'' && SQLiteTableSql.Unquote(word).Equals(name, StringComparison.OrdinalIgnoreCase)));

    /// <summary>Finds where CREATE starts, where the name of the view ends, and where its query starts.</summary>
    internal static (int Start, int NameEnd, int BodyStart) FindViewParts(string sql)
    {
        var words = Statements(sql, out _, out var offsets)[0];
        int End(int index) => offsets[0][index] + words[index].Length;
        int name = words.FindIndex(word => word.Equals("VIEW", StringComparison.OrdinalIgnoreCase)) + 1;
        if (name > 0 && name + 1 < words.Count && words[name + 1] == ".") name += 2;
        int start = name <= 0 || name >= words.Count ? -1 : words.FindIndex(name + 1, word => word.Equals("AS", StringComparison.OrdinalIgnoreCase));
        if (start < 0) throw new RefusedOperationException("This definition has an unusual form and cannot be copied.", "此定义的写法比较特殊，无法复制。");
        return (offsets[0][0], End(name), End(start));
    }

    public static string Prepare(DefinitionObject target, string sql)
    {
        if (target.Kind == "Procedure")
        {
            if (HasDeclaration(sql)) SQLiteProcedureScripts.Parse(sql, "");
            else CheckProcedureStatements(sql);
            return sql;
        }
        var statements = Statements(sql);
        if (target.Kind != "View" || target.Schema != "main" || statements.Count != 1)
            throw new InvalidInputException("Provide one CREATE VIEW statement for the selected main view.", "请为所选视图提供一个 CREATE VIEW 语句。");
        var t = statements[0];
        if (t.Count < 5 || !t[0].Equals("CREATE", StringComparison.OrdinalIgnoreCase) || !t[1].Equals("VIEW", StringComparison.OrdinalIgnoreCase))
            throw new InvalidInputException("Provide CREATE VIEW without TEMP or IF NOT EXISTS.", "请使用 CREATE VIEW，不要加 TEMP 或 IF NOT EXISTS。");
        int nameIndex = 2;
        if (t.Count > 4 && t[3] == ".")
        {
            if (!SQLiteTableSql.Unquote(t[2]).Equals("main", StringComparison.OrdinalIgnoreCase)) throw new InvalidInputException("Only main views can be edited.", "只能编辑主数据库中的视图。");
            nameIndex = 4;
        }
        if (!SQLiteTableSql.Unquote(t[nameIndex]).Equals(target.Name, StringComparison.OrdinalIgnoreCase))
            throw new InvalidInputException("The view name must match the selected object.", "视图名称必须与所选对象一致。");
        return sql;
    }
}
