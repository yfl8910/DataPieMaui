#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace DataPieCore;

/// <summary>A table or view that can be suggested. SQLite objects have no schema.</summary>
public sealed record SqlObjectName(string Schema, string Name, string Kind);
/// <summary>Kind is Table, View, Column or Keyword. Source names the table of a column.</summary>
public sealed record SqlSuggestion(string Text, string Label, string Kind, string Source = "");
/// <summary>Suggestions that replace the text from <paramref name="From"/> to the caret.</summary>
public sealed record SqlSuggestions(int From, IReadOnlyList<SqlSuggestion> Items);

/// <summary>Suggests names and keywords while SQL is typed. It reads unfinished SQL and never checks or changes it.</summary>
public static class SqlCompletion
{
    private const int Limit = 40;
    private enum Kind { Word, Name, Text, Comment, Symbol }
    private sealed record Token(int Start, int End, string Text, Kind Kind, bool Open = false)
    {
        public bool Is(string word) => Kind == Kind.Word && Text.Equals(word, StringComparison.OrdinalIgnoreCase);
        public bool In(HashSet<string> words) => Kind == Kind.Word && words.Contains(Text);
        public bool IsName => Kind == Kind.Name || Kind == Kind.Word && !char.IsDigit(Text[0]) && !Reserved.Contains(Text);
        public string Name => Kind != Kind.Name ? Text : Text[0] == '[' ? Text[1..^1].Replace("]]", "]") : Text[1..^1].Replace(new string(Text[0], 2), Text[..1]);
    }
    private sealed record Reference(string[] Name, string Alias, int Position);

    private static HashSet<string> Words(string words) => new(words.Split(' ', StringSplitOptions.RemoveEmptyEntries), StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> BeforeObject = Words("FROM JOIN UPDATE INTO TABLE VIEW");
    private static readonly HashSet<string> Clauses = Words("SELECT FROM WHERE SET VALUES BY ON HAVING INTO UPDATE");
    private static readonly HashSet<string> Reserved = Words("SELECT FROM WHERE AND OR NOT IN IS NULL AS ON JOIN INNER LEFT RIGHT FULL OUTER CROSS NATURAL APPLY GROUP BY ORDER HAVING ASC DESC "
        + "DISTINCT TOP LIMIT OFFSET FETCH UNION ALL EXCEPT INTERSECT CASE WHEN THEN ELSE END LIKE BETWEEN EXISTS WITH INSERT INTO VALUES UPDATE SET DELETE CREATE VIEW TABLE DROP ALTER OVER "
        + "COLLATE ESCAPE USER KEY INDEX DEFAULT CHECK PRIMARY FOREIGN REFERENCES UNIQUE PROCEDURE PROC TRIGGER TRANSACTION TRAN DATABASE EXEC EXECUTE PLAN FILE PUBLIC BACKUP GRANT IF TO USE OPEN "
        + "CLOSE PERCENT SCHEMA BEGIN COMMIT COLUMN ADD CONSTRAINT MERGE RULE SAVE FUNCTION OPTION OF OFF OFFSETS NATIONAL DOUBLE IDENTITY IDENTITY_INSERT IDENTITYCOL CURRENT CURRENT_DATE "
        + "CURRENT_TIME CURRENT_TIMESTAMP CURRENT_USER CURSOR DEALLOCATE DECLARE PRINT READ READTEXT RECONFIGURE RETURN RESTORE RESTRICT GOTO KILL LOAD SHUTDOWN STATISTICS TRUNCATE WAITFOR WHILE "
        + "BROWSE BULK CHECKPOINT CLUSTERED COALESCE COMPUTE CONTAINS CONTAINSTABLE CONTINUE CONVERT DBCC DENY DISK DISTRIBUTED DUMP ERRLVL EXIT EXTERNAL FILLFACTOR FOR FREETEXT FREETEXTTABLE "
        + "HOLDLOCK LINENO NOCHECK NONCLUSTERED NULLIF OPENDATASOURCE OPENQUERY OPENROWSET OPENXML PIVOT UNPIVOT PRECISION RAISERROR REPLICATION REVERT REVOKE ROLLBACK ROWCOUNT ROWGUIDCOL "
        + "SECURITYAUDIT SESSION_USER SETUSER SOME SYSTEM_USER TABLESAMPLE TEXTSIZE TSEQUAL UPDATETEXT VARYING WITHIN WRITETEXT AUTHORIZATION ANY BREAK CASCADE "
        + "ISNULL NOTNULL RETURNING DEFERRABLE AUTOINCREMENT GO");
    private const string CommonKeywords = "SELECT|FROM|WHERE|AND|OR|NOT|IN|LIKE|BETWEEN|EXISTS|IS NULL|IS NOT NULL|GROUP BY|ORDER BY|HAVING|ASC|DESC|DISTINCT|AS|ON|JOIN|LEFT JOIN|INNER JOIN|CROSS JOIN|"
        + "UNION|UNION ALL|CASE|WHEN|THEN|ELSE|END|WITH|INSERT INTO|VALUES|UPDATE|SET|DELETE FROM|NULL|CREATE|ALTER|DROP|TABLE|VIEW|COUNT|SUM|AVG|MIN|MAX|CAST|COALESCE|";
    private static readonly string[] SqlServerKeywords = (CommonKeywords + "TOP|RIGHT JOIN|FULL JOIN|OFFSET|GETDATE|ISNULL|EXEC|DECLARE|TRUNCATE TABLE").Split('|');
    private static readonly string[] SQLiteKeywords = (CommonKeywords + "LIMIT|OFFSET|IFNULL|DATE|DATETIME|STRFTIME").Split('|');

    /// <summary>Returns null when nothing should be shown. <paramref name="force"/> is an explicit request and also shows short or complete words.</summary>
    public static async Task<SqlSuggestions?> SuggestAsync(string sql, int caret, bool force, string databaseType, IReadOnlyList<SqlObjectName> objects,
        Func<SqlObjectName, Task<IReadOnlyList<string>>> readColumns)
    {
        if (caret < 0 || caret > sql.Length) return null;
        bool sqlServer = databaseType == DatabaseTypes.SqlServer;
        var all = Scan(sql);
        // Text, comments, quoted names and the middle of a word are left alone.
        if (all.Any(t => t.Start < caret && (caret < t.End || caret == t.End && t.Open) && t.Kind != Kind.Symbol)) return null;
        all.RemoveAll(t => t.Kind == Kind.Comment);
        int first = all.FindLastIndex(t => t.Text == ";" && t.End <= caret) + 1, last = all.FindIndex(first, t => t.Text == ";");
        var tokens = all.GetRange(first, (last < 0 ? all.Count : last) - first);

        int at = tokens.FindIndex(t => t.End == caret && t.Kind == Kind.Word);
        string prefix = at < 0 ? "" : tokens[at].Text;
        int from = at < 0 ? caret : tokens[at].Start;
        if (prefix.Length > 0 && char.IsDigit(prefix[0])) return null;
        if (at < 0) { at = tokens.FindIndex(t => t.Start >= caret); if (at < 0) at = tokens.Count; }
        var previous = at > 0 ? tokens[at - 1] : null;
        // Variables and temporary tables are not in the schema.
        if (previous is { Text: "@" or "#" or ":" or "$" } && previous.End == from) return null;

        var references = References(tokens);
        async Task<List<SqlSuggestion>> ColumnsAsync(SqlObjectName item, string qualifier = "") => (await readColumns(item))
            .Select(c => new SqlSuggestion(qualifier + Quote(c, databaseType), c, "Column", item.Name)).ToList();

        List<SqlSuggestion> found;
        bool dot = previous is { Text: "." } && previous.End == from;
        bool afterObjectWord = previous != null && (previous.In(BeforeObject) || previous.Text == "," && Clause(tokens, at - 1) is "FROM");
        if (dot)
        {
            var parts = new List<string>(); int start = 0;
            for (int i = at - 1; i > 0 && tokens[i].Text == "." && tokens[i - 1].End == tokens[i].Start && tokens[i - 1].Kind is Kind.Word or Kind.Name; i -= 2)
            {
                parts.Insert(0, tokens[i - 1].Name); start = tokens[i - 1].Start;
            }
            if (parts.Count == 0) return null;
            var reference = references.Where(r => r.Position != start && parts.Count == 1 && (Same(r.Alias, parts[0]) || r.Alias.Length == 0 && Same(r.Name[^1], parts[0])))
                .OrderBy(r => Math.Abs(r.Position - caret)).FirstOrDefault();
            if (reference != null) found = Find(objects, reference.Name) is { } target ? await ColumnsAsync(target) : [];
            else
            {
                found = objects.Where(o => o.Schema.Length > 0 && Same(o.Schema, parts[^1])).Select(o => new SqlSuggestion(Quote(o.Name, databaseType), o.Name, o.Kind)).ToList();
                if (found.Count == 0 && Find(objects, parts) is { } named) found = await ColumnsAsync(named);
            }
        }
        else if (afterObjectWord) found = Objects();
        else if (previous != null && previous.Is("AS")) return null;
        else
        {
            // A name, value or closing bracket is followed by a keyword, or by an alias that is the user's own.
            bool keywordsOnly = previous != null && (previous.IsName || previous.Kind is Kind.Text or Kind.Name || previous.Text == ")" || char.IsDigit(previous.Text[0]));
            found = [];
            // Do not read columns for a word that is too short to suggest anything.
            if (!force && prefix.Length < 2) return null;
            if (!keywordsOnly)
            {
                var used = references.Select(r => (Reference: r, Object: Find(objects, r.Name))).Where(r => r.Object != null)
                    .DistinctBy(r => (r.Object, r.Reference.Alias.ToUpperInvariant())).ToArray();
                foreach (var (reference, item) in used)
                    found.AddRange(await ColumnsAsync(item!, used.Length > 1 ? Quote(reference.Alias.Length > 0 ? reference.Alias : item!.Name, databaseType) + "." : ""));
                // Only a column that several tables share needs its table.
                var shared = found.GroupBy(c => c.Label, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
                found = found.Select(c => shared.Contains(c.Label) ? c with { Label = c.Text } : c with { Text = Quote(c.Label, databaseType) }).ToList();
            }
            found.AddRange((sqlServer ? SqlServerKeywords : SQLiteKeywords).Select(k => new SqlSuggestion(k, k, "Keyword")));
            if (!keywordsOnly) found.AddRange(Objects());
        }

        if (!force)
        {
            if (prefix.Length == 0 && !dot) return null;
            // Enter after a complete word must start a new line.
            if (prefix.Length > 0 && found.Any(s => Same(s.Label, prefix) || Same(s.Text, prefix) || Same(LastPart(s.Label), prefix))) return null;
        }
        bool Starts(SqlSuggestion s) => s.Label.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || s.Kind != "Keyword" && LastPart(s.Label).StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        var items = found.Where(Starts).Concat(prefix.Length < 2 ? [] : found.Where(s => s.Kind != "Keyword" && !Starts(s) && s.Label.Contains(prefix, StringComparison.OrdinalIgnoreCase)))
            .Take(Limit).ToArray();
        return items.Length == 0 ? null : new(from, items);

        List<SqlSuggestion> Objects() => objects.Select(o =>
        {
            bool plain = o.Schema.Length == 0 || Same(o.Schema, "dbo");
            return new SqlSuggestion((plain ? "" : Quote(o.Schema, databaseType) + ".") + Quote(o.Name, databaseType), plain ? o.Name : o.Schema + "." + o.Name, o.Kind);
        }).ToList();
    }

    private static bool Same(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase);
    private static string LastPart(string label) => label[(label.LastIndexOf('.') + 1)..];
    private static string Quote(string name, string databaseType) => name.Length > 0 && (char.IsLetter(name[0]) || name[0] == '_') && name.All(c => char.IsLetterOrDigit(c) || c == '_') && !Reserved.Contains(name)
        ? name : SqlQueryBuilder.QuoteIdentifier(name, databaseType);

    private static SqlObjectName? Find(IReadOnlyList<SqlObjectName> objects, IReadOnlyList<string> name)
    {
        var matches = objects.Where(o => Same(o.Name, name[^1]) && (name.Count < 2 || o.Schema.Length == 0 || Same(o.Schema, name[^2]))).ToArray();
        return matches.FirstOrDefault(o => Same(o.Schema, "dbo")) ?? matches.FirstOrDefault();
    }

    private static string? Clause(List<Token> tokens, int from)
    {
        for (int i = from, depth = 0; i >= 0; i--)
        {
            if (tokens[i].Text == ")") depth++;
            else if (tokens[i].Text == "(" && depth-- == 0) return null;
            else if (depth == 0 && tokens[i].In(Clauses)) return tokens[i].Text.ToUpperInvariant();
        }
        return null;
    }

    // Tables named after FROM, JOIN, UPDATE and INTO, with their aliases.
    private static List<Reference> References(List<Token> tokens)
    {
        var found = new List<Reference>();
        for (int i = 0; i < tokens.Count; i++)
        {
            if (!tokens[i].Is("FROM") && !tokens[i].Is("JOIN") && !tokens[i].Is("UPDATE") && !tokens[i].Is("INTO")) continue;
            bool list = tokens[i].Is("FROM");
            int next = i + 1;
            do
            {
                var name = new List<string>(); int position = next < tokens.Count ? tokens[next].Start : 0;
                if (next < tokens.Count && tokens[next].Text == "(") next = SkipGroup(tokens, next);
                else
                    while (next < tokens.Count && tokens[next].IsName)
                    {
                        name.Add(tokens[next++].Name);
                        if (next < tokens.Count && tokens[next].Text == "." && tokens[next].Start == tokens[next - 1].End) next++; else break;
                    }
                string alias = "";
                if (next < tokens.Count && tokens[next].Is("AS")) next++;
                if (next < tokens.Count && tokens[next].IsName) alias = tokens[next++].Name;
                if (name.Count > 0) found.Add(new([.. name], alias, position));
                if (next + 1 < tokens.Count && tokens[next].Is("WITH") && tokens[next + 1].Text == "(") next = SkipGroup(tokens, next + 1);
            } while (list && next < tokens.Count && tokens[next++].Text == ",");
        }
        return found;
    }

    private static int SkipGroup(List<Token> tokens, int open)
    {
        for (int depth = 0; open < tokens.Count; open++)
        {
            if (tokens[open].Text == "(") depth++;
            else if (tokens[open].Text == ")" && --depth == 0) return open + 1;
        }
        return open;
    }

    private static List<Token> Scan(string sql)
    {
        var tokens = new List<Token>();
        for (int i = 0; i < sql.Length;)
        {
            char c = sql[i]; int start = i; bool open = false; Kind kind;
            if (char.IsWhiteSpace(c)) { i++; continue; }
            if (c == '-' && i + 1 < sql.Length && sql[i + 1] == '-')
            {
                i = sql.IndexOf('\n', i); if (i < 0) i = sql.Length;
                kind = Kind.Comment; open = true;
            }
            else if (c == '/' && i + 1 < sql.Length && sql[i + 1] == '*')
            {
                i = sql.IndexOf("*/", i + 2, StringComparison.Ordinal); open = i < 0; i = open ? sql.Length : i + 2;
                kind = Kind.Comment;
            }
            else if (c is '\'' or '"' or '`' or '[')
            {
                char end = c == '[' ? ']' : c; open = true;
                for (i++; i < sql.Length; i++)
                {
                    if (sql[i] != end) continue;
                    if (i + 1 < sql.Length && sql[i + 1] == end) { i++; continue; }
                    i++; open = false; break;
                }
                // An unfinished name is not a name yet.
                kind = c == '\'' || open ? Kind.Text : Kind.Name;
            }
            else if (char.IsLetterOrDigit(c) || c == '_')
            {
                while (i < sql.Length && (char.IsLetterOrDigit(sql[i]) || sql[i] is '_' or '$' or '#')) i++;
                kind = Kind.Word;
            }
            else { i++; kind = Kind.Symbol; }
            tokens.Add(new(start, i, sql[start..i], kind, open));
        }
        return tokens;
    }
}
