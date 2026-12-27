#nullable enable
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Xml;
using System.Xml.Linq;
using DBUtil;
using Microsoft.Data.SqlClient;

namespace DataPieCore;

/// <summary>One step of an execution plan. <paramref name="Slow"/> marks steps that often take long on large tables.</summary>
public sealed record QueryPlanStep(int Depth, string English, string Chinese, string Note = "", string ChineseNote = "", bool Slow = false);

/// <summary>The steps of one statement. Simple statements, such as inserting fixed values, have none.</summary>
public sealed record QueryPlanStatement(string Sql, IReadOnlyList<QueryPlanStep> Steps);

/// <summary>Asks the database how it would run a SQL text, without running it.</summary>
public static class QueryPlan
{
    public static IReadOnlyList<QueryPlanStatement> Explain(string connectionString, string databaseType, string sql, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        return databaseType == DatabaseTypes.SqlServer ? ExplainSqlServer(connectionString, sql, cancellation) : ExplainSQLite(connectionString, sql, cancellation);
    }

    private static readonly HashSet<string> SQLiteStatements = new("SELECT WITH VALUES INSERT REPLACE UPDATE DELETE".Split(' '), StringComparer.OrdinalIgnoreCase);

    private static List<QueryPlanStatement> ExplainSQLite(string connectionString, string sql, CancellationToken cancellation)
    {
        var tokens = SQLiteTableSql.Tokenize(sql);
        var statements = new List<string>();
        for (int start = 0; start < tokens.Count;)
        {
            int end = tokens.FindIndex(start, t => t.Text == ";");
            if (end < 0) end = tokens.Count;
            if (end > start)
            {
                // Some other statements, such as PRAGMA, take effect even when they are only explained.
                if (!SQLiteStatements.Contains(tokens[start].Text))
                    throw new RefusedOperationException("Only SELECT, INSERT, UPDATE and DELETE statements have an execution plan. Select one of them and try again.",
                        "只有 SELECT、INSERT、UPDATE、DELETE 语句有执行计划，请选中其中一条后重试。");
                statements.Add(sql[tokens[start].Start..tokens[end - 1].End]);
            }
            start = end + 1;
        }
        var result = new List<QueryPlanStatement>();
        using var connection = SQLiteConnections.Create(connectionString);
        connection.Open();
        // The database itself refuses changes, whatever the text contains.
        using (var guard = SQLiteConnections.Command("PRAGMA query_only=ON", connection)) guard.ExecuteNonQuery();
        foreach (string statement in statements)
        {
            cancellation.ThrowIfCancellationRequested();
            using var command = SQLiteConnections.Command("EXPLAIN QUERY PLAN " + statement, connection);
            using var reader = command.ExecuteReader();
            var rows = new List<(int Id, int Parent, string Detail)>();
            while (reader.Read()) rows.Add((Convert.ToInt32(reader.GetValue(0)), Convert.ToInt32(reader.GetValue(1)), Convert.ToString(reader.GetValue(3)) ?? ""));
            result.Add(new(statement, ReadSQLite(rows)));
        }
        return result;
    }

    internal static IReadOnlyList<QueryPlanStep> ReadSQLite(IReadOnlyList<(int Id, int Parent, string Detail)> rows)
    {
        var depths = new Dictionary<int, int>();
        var temporary = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var steps = new List<QueryPlanStep>();
        foreach (var (id, parent, detail) in rows)
        {
            int depth = depths.TryGetValue(parent, out int above) ? above + 1 : 0;
            depths[id] = depth;
            foreach (string prefix in new[] { "MATERIALIZE ", "CO-ROUTINE " })
                if (detail.StartsWith(prefix, StringComparison.Ordinal)) temporary.Add(detail[prefix.Length..]);
            steps.Add(DescribeSQLite(detail, depth, temporary));
        }
        return steps;
    }

    private static QueryPlanStep DescribeSQLite(string detail, int depth, HashSet<string> temporary)
    {
        bool scan = detail.StartsWith("SCAN ", StringComparison.Ordinal);
        if (scan || detail.StartsWith("SEARCH ", StringComparison.Ordinal))
        {
            string rest = detail[(scan ? 5 : 7)..];
            if (rest.StartsWith("TABLE ", StringComparison.Ordinal)) rest = rest[6..];
            int at = rest.IndexOf(" USING ", StringComparison.Ordinal);
            string target = at < 0 ? rest : rest[..at], use = at < 0 ? "" : rest[(at + 7)..];
            int join = target.IndexOf(" LEFT-JOIN", StringComparison.Ordinal);
            if (join > 0) target = target[..join];
            string english = (scan ? "Scan " : "Search ") + target, chinese = (scan ? "扫描 " : "查找 ") + target;
            if (target.Contains("VIRTUAL TABLE")) return new(depth, english, chinese);
            // This index is built for the query and removed afterwards.
            if (use.StartsWith("AUTOMATIC ", StringComparison.Ordinal))
                return new(depth, english, chinese, "Builds a temporary index", "临时建立索引", true);
            if (use.StartsWith("INTEGER PRIMARY KEY", StringComparison.Ordinal) || use.StartsWith("PRIMARY KEY", StringComparison.Ordinal))
                return new(depth, english, chinese, "Uses the primary key", "使用主键");
            string index = use.StartsWith("COVERING INDEX ", StringComparison.Ordinal) ? use[15..] : use.StartsWith("INDEX ", StringComparison.Ordinal) ? use[6..] : "";
            int condition = index.IndexOf(" (", StringComparison.Ordinal);
            if (condition > 0) index = index[..condition];
            if (scan)
            {
                if (target == "CONSTANT ROW") return new(depth, "Fixed values", "固定值");
                if (temporary.Contains(target) || target.StartsWith('(')) return new(depth, english, chinese, "Reads an intermediate result", "读取中间结果");
                return index.Length > 0 ? new(depth, english, chinese, "Reads the whole index " + index, "读取整个索引 " + index, true)
                    : new(depth, english, chinese, "Reads the whole table", "读取整张表", true);
            }
            return new(depth, english, chinese, index.Length > 0 ? "Uses index " + index : use, index.Length > 0 ? "使用索引 " + index : use);
        }
        if (detail.StartsWith("USE TEMP B-TREE FOR ", StringComparison.Ordinal))
        {
            string purpose = detail[20..];
            string chinese = purpose.Contains("ORDER BY") ? "排序" : purpose.Contains("GROUP BY") ? "分组" : purpose.Contains("DISTINCT") ? "去重" : purpose;
            string english = purpose.Contains("ORDER BY") ? "Sort" : purpose.Contains("GROUP BY") ? "Group" : purpose.Contains("DISTINCT") ? "Remove duplicates" : purpose;
            return new(depth, english, chinese, "Needs temporary space", "使用临时空间", true);
        }
        string text = detail switch
        {
            "COMPOUND QUERY" => "合并多个查询",
            "LEFT-MOST SUBQUERY" => "第一个查询",
            "UNION ALL" => "合并结果",
            "UNION USING TEMP B-TREE" => "合并并去重",
            "MULTI-INDEX OR" => "分别使用多个索引",
            "SETUP" => "初始步骤",
            "RECURSIVE STEP" => "递归步骤",
            _ when detail.StartsWith("CORRELATED ", StringComparison.Ordinal) => "关联子查询（每行执行一次）",
            _ when detail.StartsWith("SCALAR SUBQUERY", StringComparison.Ordinal) || detail.StartsWith("LIST SUBQUERY", StringComparison.Ordinal) => "子查询",
            _ when detail.StartsWith("MATERIALIZE ", StringComparison.Ordinal) => "生成中间结果 " + detail[12..],
            _ when detail.StartsWith("CO-ROUTINE ", StringComparison.Ordinal) => "子查询 " + detail[11..],
            _ => detail
        };
        return new(depth, detail, text, Slow: detail.StartsWith("CORRELATED ", StringComparison.Ordinal));
    }

    private static List<QueryPlanStatement> ExplainSqlServer(string connectionString, string sql, CancellationToken cancellation)
    {
        // The setting stays with the connection, so this one is not returned to the pool.
        using var connection = new SqlConnection(new SqlConnectionStringBuilder(connectionString) { Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        using var registration = DbCommandCancellation.Register(command, cancellation);
        var result = new List<QueryPlanStatement>();
        try
        {
            command.CommandText = "SET SHOWPLAN_XML ON";
            command.ExecuteNonQuery();
            foreach (var batch in SqlServerScript.Parts(sql))
            {
                cancellation.ThrowIfCancellationRequested();
                command.CommandText = batch.Text;
                using var reader = command.ExecuteReader();
                do
                    while (reader.Read())
                        result.AddRange(ReadSqlServer(reader.GetString(0)));
                while (reader.NextResult());
            }
        }
        catch (SqlException ex) when (!cancellation.IsCancellationRequested && ex.Errors.Cast<SqlError>().Any(error => error.Number == 262))
        {
            throw new RefusedOperationException("This account may not view execution plans. Ask the administrator for the SHOWPLAN permission.", "此账号没有查看执行计划的权限，请联系管理员授予 SHOWPLAN 权限。");
        }
        catch (DbException ex) when (cancellation.IsCancellationRequested) { throw new OperationCanceledException("Canceled.", ex, cancellation); }
        cancellation.ThrowIfCancellationRequested();
        return result;
    }

    internal static IEnumerable<QueryPlanStatement> ReadSqlServer(string xml)
    {
        using var reader = XmlReader.Create(new StringReader(xml), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit });
        var document = XDocument.Load(reader);
        foreach (var statement in document.Descendants().Where(e => e.Name.LocalName.StartsWith("Stmt", StringComparison.Ordinal) && e.Attribute("StatementText") != null))
        {
            // IF and WHILE contain other statements, which are listed by themselves.
            bool Own(XElement e) => e.Ancestors().First(a => a.Name.LocalName.StartsWith("Stmt", StringComparison.Ordinal) && a.Attribute("StatementText") != null) == statement;
            var steps = statement.Descendants().Where(e => e.Name.LocalName == "RelOp" && Own(e))
                .Select(e => DescribeSqlServer(e, e.Ancestors().TakeWhile(a => a != statement).Count(a => a.Name.LocalName == "RelOp"))).ToArray();
            if (steps.Length > 0 || statement.Name.LocalName == "StmtSimple") yield return new(statement.Attribute("StatementText")!.Value.Trim(), steps);
        }
    }

    private static readonly Dictionary<string, string> Operators = new()
    {
        ["Table Scan"] = "扫描", ["Clustered Index Scan"] = "扫描", ["Index Scan"] = "扫描索引", ["Index Seek"] = "查找", ["Clustered Index Seek"] = "查找",
        ["Key Lookup"] = "回表读取", ["RID Lookup"] = "回表读取", ["Sort"] = "排序", ["Nested Loops"] = "循环连接", ["Hash Match"] = "哈希匹配", ["Merge Join"] = "合并连接",
        ["Compute Scalar"] = "计算", ["Stream Aggregate"] = "汇总", ["Filter"] = "筛选", ["Top"] = "取前几行", ["Concatenation"] = "合并结果", ["Constant Scan"] = "固定值",
        ["Parallelism"] = "并行处理", ["Table Spool"] = "暂存中间结果", ["Index Spool"] = "暂存中间结果", ["Segment"] = "分段", ["Sequence Project"] = "计算序号", ["Window Aggregate"] = "窗口计算",
        ["Table Insert"] = "写入", ["Clustered Index Insert"] = "写入", ["Table Update"] = "修改", ["Clustered Index Update"] = "修改", ["Table Delete"] = "删除", ["Clustered Index Delete"] = "删除",
        ["Table-valued function"] = "表值函数", ["Adaptive Join"] = "自适应连接"
    };

    private static QueryPlanStep DescribeSqlServer(XElement step, int depth)
    {
        string name = step.Attribute("PhysicalOp")?.Value ?? "";
        // The details of a step are beside, not inside, the steps it reads from.
        var own = step.Descendants().Where(e => e.Name.LocalName is "Object" or "IndexScan" && e.Ancestors().First(a => a.Name.LocalName == "RelOp") == step).ToArray();
        if (own.Any(e => e.Name.LocalName == "IndexScan" && e.Attribute("Lookup")?.Value is "1" or "true")) name = "Key Lookup";
        static string Plain(string? value) => (value ?? "").Trim('[', ']').Replace("]]", "]");
        var target = own.FirstOrDefault(e => e.Name.LocalName == "Object");
        string table = Plain(target?.Attribute("Table")?.Value), schema = Plain(target?.Attribute("Schema")?.Value), index = Plain(target?.Attribute("Index")?.Value);
        if (table.Length > 0 && schema.Length > 0 && schema != "dbo") table = schema + "." + table;
        string suffix = table.Length == 0 ? "" : " " + table;
        string rows = "", chineseRows = "";
        if (double.TryParse(step.Attribute("EstimateRows")?.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double estimate))
        {
            string count = Math.Max(1, Math.Round(estimate)).ToString("N0", CultureInfo.InvariantCulture);
            rows = $"about {count} {(count == "1" ? "row" : "rows")}"; chineseRows = $"约 {count} 行";
        }
        var (note, chineseNote, slow) = name switch
        {
            "Table Scan" or "Clustered Index Scan" when !table.StartsWith('#') && !table.StartsWith('@') => ("Reads the whole table", "读取整张表", true),
            "Index Scan" => ("Reads the whole index " + index, "读取整个索引 " + index, true),
            "Index Seek" => ("Uses index " + index, "使用索引 " + index, false),
            "Clustered Index Seek" => ("Uses the primary key or clustered index", "使用主键或聚集索引", false),
            "Key Lookup" or "RID Lookup" => ("Reads the other columns row by row", "逐行读取其余字段", false),
            "Sort" => ("Needs temporary space", "使用临时空间", true),
            _ => ("", "", false)
        };
        static string Join(string a, string b, string separator) => a.Length == 0 ? b : b.Length == 0 ? a : a + separator + b;
        return new(depth, name + suffix, Operators.GetValueOrDefault(name, name) + suffix, Join(note, rows, " · "), Join(chineseNote, chineseRows, " · "), slow);
    }
}
