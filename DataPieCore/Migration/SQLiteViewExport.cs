#nullable enable
using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace DataPieCore;

/// <summary>What a SQLite value becomes in SQL Server. Number is a decimal, or a value that can be an integer or a real in SQLite; Condition is a comparison.</summary>
internal enum SqlKind { Null, Bit, Integer, Real, Number, Text, Date, Binary, Condition }

internal sealed record SqlColumn(string Name, SqlKind Kind);

/// <summary>
/// Turns the query of a SQLite view into T-SQL that returns the same values. Syntax that is not known here,
/// or whose result depends on how SQLite stored the values, is refused and never guessed.
/// </summary>
internal sealed partial class SQLiteViewExport
{
    internal sealed record Result(string Sql, IReadOnlyList<SqlColumn> Columns, bool OrderLost, bool DatesCompared);

    private enum Use { View, Table, List, Exists, Scalar }
    private enum Level { Primary, Product, Sum, Comparison, Not, And, Or }
    private sealed record Reference(Scope Scope, string Sql);

    private sealed record Value(string Sql, SqlKind Kind, Level Level = Level.Primary)
    {
        /// <summary>The columns used outside of aggregates. A grouped query can only return them when it groups by them.</summary>
        public IReadOnlyList<Reference> Columns { get; init; } = [];
        public bool HasColumn { get; init; }
        public bool HasAggregate { get; init; }
        public bool HasQuery { get; init; }
        public string? Text { get; init; }
        public long? Number { get; init; }
        /// <summary>A text made from a date, and whether it only has digits.</summary>
        public bool IsDateText { get; init; }
        public bool IsDigits { get; init; }
    }

    private sealed record Source(string Name, IReadOnlyList<SqlColumn> Columns);
    private sealed record Item(int Start, int End, string? Name) { public bool Reading { get; set; } }
    private sealed class Scope(Scope? outer)
    {
        public Scope? Outer => outer;
        public List<Source> Sources { get; } = [];
        public List<Item> Items { get; } = [];
        public HashSet<string>? Groups { get; set; }
        public List<Reference> OuterColumns { get; } = [];
    }
    private sealed record Select(Scope Scope, bool Distinct, List<(string? Name, Value Value)> Items, string Rest, bool Aggregated);
    private sealed record Query(string Sql, IReadOnlyList<SqlColumn> Columns, IReadOnlyList<Reference> OuterColumns);

    private static readonly Regex Lexer = new(@"\G(?:\s+|--[^\n]*|/\*[\s\S]*?(?:\*/|$)|(?<t>'(?:''|[^'])*'|\[[^\]]*\]|""(?:""""|[^""])*""|`(?:``|[^`])*`|[\p{L}_][\p{L}\p{N}_$]*|(?:\d+(?:\.\d*)?|\.\d+)(?:[eE][+-]?\d+)?|\|\||<>|!=|==|<=|>=|<<|>>|->>|->|\S))", RegexOptions.CultureInvariant);
    private static readonly HashSet<string> Keywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "SELECT", "FROM", "WHERE", "GROUP", "HAVING", "ORDER", "LIMIT", "OFFSET", "UNION", "INTERSECT", "EXCEPT", "WINDOW", "JOIN", "INNER", "LEFT", "RIGHT",
        "FULL", "OUTER", "CROSS", "NATURAL", "ON", "USING", "AS", "AND", "OR", "NOT", "IS", "IN", "LIKE", "GLOB", "MATCH", "REGEXP", "BETWEEN", "ISNULL",
        "NOTNULL", "NULL", "CASE", "WHEN", "THEN", "ELSE", "END", "EXISTS", "COLLATE", "ESCAPE", "DISTINCT", "ALL", "BY", "ASC", "DESC", "VALUES", "WITH", "INDEXED"
    };
    // Formats that are part of this one can be cut out of the text of a date.
    private const string DateFormat = "%Y-%m-%d %H:%M:%S", DateText = "yyyy-MM-dd HH:mm:ss";

    private readonly List<string> _tokens;
    private readonly Func<string, IReadOnlyList<SqlColumn>?> _objects;
    private readonly Dictionary<string, IReadOnlyList<SqlColumn>> _commonTables = new(StringComparer.OrdinalIgnoreCase);
    private int _at, _unnamed;
    private Scope _scope = new(null);
    private bool _orderLost, _datesCompared;

    private SQLiteViewExport(List<string> tokens, Func<string, IReadOnlyList<SqlColumn>?> objects) { _tokens = tokens; _objects = objects; }

    /// <summary>Converts the query of a CREATE VIEW statement. <paramref name="objects"/> returns the columns of a table or view in the script, or null.</summary>
    internal static Result Convert(string definition, Func<string, IReadOnlyList<SqlColumn>?> objects)
    {
        var tokens = Tokenize(definition);
        // SQL Server usually ignores the case anyway.
        for (int i = tokens.Count - 2; i >= 0; i--)
            if (tokens[i].Equals("COLLATE", StringComparison.OrdinalIgnoreCase) && tokens[i + 1].Equals("NOCASE", StringComparison.OrdinalIgnoreCase)) tokens.RemoveRange(i, 2);
        int start = FindTopLevel(tokens, 0, tokens.Count, "AS");
        if (start < 0) throw Unsupported("CREATE VIEW");
        var view = new SQLiteViewExport(tokens, objects) { _at = start + 1 };
        var query = view.ReadQuery(null, Use.View);
        view.Accept(";");
        if (view._at < tokens.Count) throw view.Unexpected();
        return new(query.Sql, query.Columns, view._orderLost, view._datesCompared);
    }

    internal static List<string> Tokenize(string sql)
    {
        var tokens = new List<string>();
        for (int at = 0; at < sql.Length;)
        {
            var match = Lexer.Match(sql, at);
            if (match.Groups["t"].Success) tokens.Add(match.Value);
            at += match.Length;
        }
        return tokens;
    }

    /// <summary>The position of the first of these words outside of parentheses, or -1.</summary>
    internal static int FindTopLevel(List<string> tokens, int start, int end, params string[] words)
    {
        for (int i = start, depth = 0; i < end; i++)
        {
            if (tokens[i] == "(") depth++;
            else if (tokens[i] == ")") { if (--depth < 0) return -1; }
            else if (depth == 0 && words.Contains(tokens[i], StringComparer.OrdinalIgnoreCase)) return i;
        }
        return -1;
    }

    internal static bool IsName(string token) => token[0] is '[' or '"' or '`' || (char.IsLetter(token[0]) || token[0] == '_') && !Keywords.Contains(token);
    internal static string Name(string token) => SqlText.Unquote(token, bracketEscape: false);
    internal static string TextLiteral(string text) => "N" + SqlQueryBuilder.TextValue(text);
    internal static bool IsNumber(SqlKind kind) => kind is SqlKind.Bit or SqlKind.Integer or SqlKind.Real or SqlKind.Number;
    private static string Quote(string name) => SqlQueryBuilder.SqlServerName(name);
    private static NotSupportedException Unsupported(string what) => new($"{what} is not supported in views.");
    private static NotSupportedException Mixed() => new("the query mixes numbers, texts or dates.");

    private string Token => _at < _tokens.Count ? _tokens[_at] : "";
    private bool Is(string word) => Token.Equals(word, StringComparison.OrdinalIgnoreCase);
    private bool IsNext(string word) => _at + 1 < _tokens.Count && _tokens[_at + 1].Equals(word, StringComparison.OrdinalIgnoreCase);
    private bool Accept(string word) { if (!Is(word)) return false; _at++; return true; }
    private void Expect(string word) { if (!Accept(word)) throw Unexpected(); }
    private NotSupportedException Unexpected() => Unsupported(_at < _tokens.Count ? Token : "...");
    private string ReadName() { if (Token == "" || !IsName(Token)) throw Unexpected(); return Name(_tokens[_at++]); }
}
