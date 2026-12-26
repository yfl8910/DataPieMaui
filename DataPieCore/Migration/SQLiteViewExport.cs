#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace DataPieCore;

/// <summary>What a SQLite value becomes in SQL Server. Number is a decimal, or a value that can be an integer or a real in SQLite; Condition is a comparison.</summary>
internal enum SqlKind { Null, Bit, Integer, Real, Number, Text, Date, Binary, Condition }

internal sealed record SqlColumn(string Name, SqlKind Kind);

/// <summary>
/// Turns the query of a SQLite view into T-SQL that returns the same values. Syntax that is not known here,
/// or whose result depends on how SQLite stored the values, is refused and never guessed.
/// </summary>
internal sealed class SQLiteViewExport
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

    // ---- Queries ----

    private Query ReadQuery(Scope? outer, Use use)
    {
        string common = "";
        if (Is("WITH"))
        {
            // SQL Server only allows WITH at the start of the view.
            if (use != Use.View || IsNext("RECURSIVE")) throw Unsupported(use != Use.View ? "(WITH ...)" : "WITH RECURSIVE");
            _at++;
            var parts = new List<string>();
            do
            {
                string name = ReadName();
                var names = new List<string>();
                if (Accept("(")) { do names.Add(ReadName()); while (Accept(",")); Expect(")"); }
                Expect("AS"); Expect("(");
                var part = ReadQuery(null, Use.Table);
                Expect(")");
                if (names.Count > 0 && names.Count != part.Columns.Count) throw Unsupported("WITH " + name);
                var columns = names.Count == 0 ? part.Columns : part.Columns.Select((column, i) => column with { Name = names[i] }).ToArray();
                parts.Add($"{Quote(name)} ({ColumnList(columns)}) AS (\n{part.Sql}\n)");
                _commonTables[name] = columns;
            } while (Accept(","));
            common = "WITH " + string.Join(",\n", parts) + "\n";
        }

        var selects = new List<Select> { ReadSelect(outer) };
        var operators = new List<string>();
        while (Is("UNION") || Is("INTERSECT") || Is("EXCEPT"))
        {
            string word = _tokens[_at++].ToUpperInvariant();
            operators.Add(word == "UNION" && Accept("ALL") ? "UNION ALL" : word);
            selects.Add(ReadSelect(outer));
        }
        // SQL Server reads INTERSECT before the others, SQLite from left to right.
        if (operators.Contains("INTERSECT") && operators.Distinct().Count() > 1) throw Unsupported("UNION ... INTERSECT");
        var first = selects[0];
        if (selects.Any(select => select.Items.Count != first.Items.Count)) throw Unexpected();

        int orderAt = -1;
        if (Is("ORDER"))
        {
            orderAt = _at;
            while (_at < _tokens.Count && !Is("LIMIT") && !Is(")") && !Is(";")) { if (Is("(")) SkipParentheses(); else _at++; }
        }
        long? limit = null;
        if (Accept("LIMIT"))
        {
            if (!long.TryParse(Token, NumberStyles.None, CultureInfo.InvariantCulture, out long rows)) throw Unsupported("LIMIT " + Token);
            limit = rows; _at++;
            if (Is(",") || Is("OFFSET") && !IsNext("0")) throw Unsupported("LIMIT ... OFFSET");
            if (Accept("OFFSET")) _at++;
        }
        int end = _at;
        // SQLite uses the first row of a subquery that is used as a value; SQL Server stops with an error when there are more.
        if (use == Use.Scalar && (selects.Count > 1 || first.Scope.Groups != null || !first.Aggregated)) limit = Math.Min(limit ?? 1, 1);
        if (limit != null && selects.Count > 1) throw Unsupported(operators[0] + " ... LIMIT");

        string order = "";
        if (orderAt >= 0 && limit != null) { _at = orderAt; order = ReadOrder(first); _at = end; }
        else if (orderAt >= 0 && use == Use.View) _orderLost = true;

        var kinds = first.Items.Select((_, i) => Combine(selects.Select(select => select.Items[i].Value.Kind))).ToArray();
        string sql = common + string.Concat(selects.Select((select, i) => (i == 0 ? "" : "\n" + operators[i - 1] + "\n") + "SELECT " + (select.Distinct ? "DISTINCT " : "") +
            (limit != null ? $"TOP ({limit}) " : "") + string.Join(", ", select.Items.Select(item => item.Value.Sql)) + select.Rest)) + order;
        return new(sql, NameColumns(first.Items.Select(item => item.Name), kinds), selects.SelectMany(select => select.Scope.OuterColumns).ToArray());
    }

    private void SkipParentheses()
    {
        int depth = 0;
        do
        {
            if (_at >= _tokens.Count) throw Unexpected();
            if (Is("(")) depth++; else if (Is(")")) depth--;
            _at++;
        } while (depth > 0);
    }

    // Like SQLite, a second column of the same name gets a number.
    private static SqlColumn[] NameColumns(IEnumerable<string?> names, SqlKind[] kinds)
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return names.Select((name, i) =>
        {
            string unique = name ??= "_column" + (i + 1);
            for (int number = 1; !used.Add(unique); number++) unique = name + ":" + number;
            return new SqlColumn(unique, kinds[i]);
        }).ToArray();
    }
    private static string ColumnList(IEnumerable<SqlColumn> columns) => string.Join(", ", columns.Select(column => Quote(column.Name)));

    private Select ReadSelect(Scope? outer)
    {
        Expect("SELECT");
        bool distinct = Accept("DISTINCT");
        if (!distinct) Accept("ALL");
        int start = _at, end = _at;
        for (int depth = 0; end < _tokens.Count; end++)
        {
            if (_tokens[end] == "(") depth++;
            else if (_tokens[end] == ")" && --depth < 0) break;
            else if (depth == 0 && (_tokens[end] == ";" || _tokens[end].ToUpperInvariant() is "UNION" or "INTERSECT" or "EXCEPT" or "ORDER" or "LIMIT")) break;
        }
        int Clause(string word) => FindTopLevel(_tokens, start, end, word);
        int from = Clause("FROM"), where = Clause("WHERE"), group = Clause("GROUP"), having = Clause("HAVING");
        if (Clause("WINDOW") >= 0) throw Unsupported("WINDOW");
        int After(int clause) => new[] { from, where, group, having, end }.Where(position => position > clause).Min();
        void Ends(int position) { if (_at != position) throw Unexpected(); }

        var parent = _scope;
        var scope = _scope = new Scope(outer);
        string rest = "";
        if (from >= 0) { _at = from + 1; rest = "\nFROM " + ReadSources(); Ends(After(from)); }
        ReadItems(start, After(-1));
        if (where >= 0)
        {
            _at = where + 1;
            var condition = Condition(ReadExpression()); Ends(After(where));
            if (condition.HasAggregate) throw Unsupported("WHERE SUM()");
            rest += "\nWHERE " + condition.Sql;
        }
        if (group >= 0)
        {
            _at = group + 1; Expect("BY");
            var groups = new List<string>();
            do
            {
                var term = Plain(ReadExpression());
                if (term.Number is { } position) term = ReadItem(position);
                if (term.HasAggregate || term.HasQuery || !term.HasColumn) throw Unsupported("GROUP BY " + term.Sql);
                if (!groups.Contains(term.Sql)) groups.Add(term.Sql);
            } while (Accept(","));
            Ends(After(group));
            scope.Groups = [.. groups];
            rest += "\nGROUP BY " + string.Join(", ", groups);
        }
        Value? filter = null;
        if (having >= 0) { _at = having + 1; filter = Condition(ReadExpression()); Ends(After(having)); rest += "\nHAVING " + filter.Sql; }

        var items = new List<(string?, Value)>();
        foreach (var item in scope.Items)
        {
            if (_tokens[item.End - 1] != "*" || item.Name != null) { items.Add((item.Name, ReadItem(item))); continue; }
            string? only = item.End - item.Start == 3 ? Name(_tokens[item.Start]) : null;
            var sources = scope.Sources.Where(source => only == null || source.Name.Equals(only, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (sources.Length == 0 || item.End - item.Start is not (1 or 3)) throw Unsupported("*");
            items.AddRange(sources.SelectMany(source => source.Columns.Select(column => ((string?)column.Name, ColumnValue(scope, source, column)))));
        }
        bool aggregated = scope.Groups != null || filter != null || items.Any(item => item.Item2.HasAggregate);
        if (aggregated)
        {
            foreach (var (_, value) in items) CheckGrouped(value);
            if (filter != null) CheckGrouped(filter);
        }
        _at = end; _scope = parent;
        return new(scope, distinct, items, rest, aggregated);
    }

    private void CheckGrouped(Value value)
    {
        // SQLite takes the value of any row of the group; SQL Server refuses the query.
        if (value.Columns.FirstOrDefault(column => column.Scope == _scope) is { } column)
            throw new NotSupportedException($"{column.Sql} is neither grouped nor aggregated.");
    }

    // The items are found before they are read, because conditions and groups can use their names.
    private void ReadItems(int start, int end)
    {
        for (int next; start < end; start = next + 1)
        {
            next = FindTopLevel(_tokens, start, end, ",");
            if (next < 0) next = end;
            int length = next - start;
            if (length == 0) throw Unsupported(",");
            string last = _tokens[next - 1], before = length > 1 ? _tokens[next - 2] : "";
            if (length > 2 && before.Equals("AS", StringComparison.OrdinalIgnoreCase) && (IsName(last) || last[0] == '\'')) _scope.Items.Add(new(start, next - 2, Name(last)));
            else if (length > 1 && IsName(last) && (IsName(before) || before[0] is ')' or '\'' || char.IsDigit(before[0]) || before.ToUpperInvariant() is "END" or "NULL"))
                _scope.Items.Add(new(start, next - 1, Name(last)));
            else _scope.Items.Add(new(start, next, IsName(last) && (length == 1 || length == 3 && before == ".") ? Name(last) : null));
        }
    }

    private Value ReadItem(long position) => position >= 1 && position <= _scope.Items.Count && !IsStar(_scope.Items) ? ReadItem(_scope.Items[(int)position - 1]) : throw Unsupported("GROUP BY " + position);
    private bool IsStar(IEnumerable<Item> items) => items.Any(item => item.Name == null && _tokens[item.End - 1] == "*");

    private Value ReadItem(Item item)
    {
        if (item.Reading) throw Unsupported(item.Name ?? "");
        int back = _at;
        item.Reading = true; _at = item.Start;
        var value = Plain(ReadExpression());
        if (_at != item.End) throw Unexpected();
        item.Reading = false; _at = back;
        return value;
    }

    private string ReadSources()
    {
        string sql = ReadSource();
        while (true)
        {
            string join;
            if (Accept(",") || Is("CROSS") && IsNext("JOIN") && (_at += 2) > 0) join = "CROSS";
            else if (Accept("JOIN")) join = "INNER";
            else if (Is("INNER") || Is("LEFT") || Is("RIGHT") || Is("FULL"))
            {
                join = _tokens[_at++].ToUpperInvariant();
                if (join != "INNER") Accept("OUTER");
                Expect("JOIN");
            }
            else return sql;
            string source = ReadSource();
            if (Accept("ON"))
            {
                if (join == "CROSS") join = "INNER";
                var condition = Condition(ReadExpression());
                sql += $"\n{join} JOIN {source} ON {condition.Sql}";
            }
            else if (join is "CROSS" or "INNER") sql += "\nCROSS JOIN " + source;
            else throw Unexpected();
        }
    }

    private string ReadSource()
    {
        string sql, name;
        IReadOnlyList<SqlColumn> columns;
        bool derived = Accept("(");
        if (derived)
        {
            if (!Is("SELECT")) throw Unsupported(Is("WITH") ? "(WITH ...)" : "FROM (... JOIN ...)");
            var query = ReadQuery(null, Use.Table);
            Expect(")");
            sql = $"(\n{query.Sql}\n)"; columns = query.Columns; name = "_query" + ++_unnamed;
        }
        else
        {
            name = ReadName();
            if (name.Equals("main", StringComparison.OrdinalIgnoreCase) && Accept(".")) name = ReadName();
            if (Is("(") || Is(".")) throw Unsupported(name + Token);
            bool common = _commonTables.TryGetValue(name, out var found);
            columns = found ?? _objects(name) ?? throw new NotSupportedException($"{name} is not in the script.");
            sql = (common ? "" : "[dbo].") + Quote(name);
        }
        string? alias = null;
        if (Accept("AS") || Token != "" && IsName(Token)) alias = Token.StartsWith('\'') ? Name(_tokens[_at++]) : ReadName();
        if (derived) sql += $" AS {Quote(alias ?? name)} ({ColumnList(columns)})";
        else if (alias != null) sql += " AS " + Quote(alias);
        name = alias ?? name;
        if (_scope.Sources.Any(source => source.Name.Equals(name, StringComparison.OrdinalIgnoreCase))) throw Unsupported($"FROM {name}, {name}");
        _scope.Sources.Add(new(name, columns));
        return sql;
    }

    private string ReadOrder(Select select)
    {
        var parent = _scope;
        _scope = select.Scope;
        Expect("ORDER"); Expect("BY");
        var terms = new List<string>();
        var used = new HashSet<string>();
        do
        {
            string? term = null;
            bool single = _at + 1 >= _tokens.Count || _tokens[_at + 1].ToUpperInvariant() is "," or "ASC" or "DESC" or "LIMIT" or ")" or ";";
            int position = !single ? -1 : IsName(Token) ? select.Items.FindIndex(item => Name(Token).Equals(item.Name, StringComparison.OrdinalIgnoreCase))
                : int.TryParse(Token, NumberStyles.None, CultureInfo.InvariantCulture, out int number) ? number <= select.Items.Count && number > 0 ? number - 1 : throw Unexpected() : -1;
            if (position >= 0) _at++;
            else
            {
                var value = Plain(ReadExpression());
                if (select.Aggregated) CheckGrouped(value);
                position = select.Items.FindIndex(item => item.Value.Sql == value.Sql);
                if (position < 0 && select.Distinct) throw Unsupported("DISTINCT ... ORDER BY " + value.Sql);
                if (position < 0 && (value.HasColumn || value.HasAggregate)) term = value.Sql;
            }
            if (position >= 0) term = (position + 1).ToString(CultureInfo.InvariantCulture);
            string direction = Accept("DESC") ? " DESC" : Accept("ASC") ? "" : "";
            // SQL Server refuses a column that is listed twice; a second one never changes the order.
            if (term != null && used.Add(term)) terms.Add(term + direction);
        } while (Accept(","));
        if (Token != "" && !Is("LIMIT") && !Is(")") && !Is(";")) throw Unexpected();
        _scope = parent;
        return terms.Count == 0 ? "" : "\nORDER BY " + string.Join(", ", terms);
    }

    // ---- Expressions ----

    private Value Make(string sql, SqlKind kind, Level level, params Value[] parts)
    {
        bool grouped = _scope.Groups?.Contains(sql) == true;
        return new(sql, kind, level)
        {
            Columns = parts.SelectMany(part => part.Columns).Where(column => !grouped || column.Scope != _scope).ToArray(),
            HasColumn = parts.Any(part => part.HasColumn), HasAggregate = parts.Any(part => part.HasAggregate), HasQuery = parts.Any(part => part.HasQuery)
        };
    }

    private static string Wrap(Value value, Level highest) => value.Level > highest ? "(" + value.Sql + ")" : value.Sql;

    /// <summary>A value that can be returned. SQLite conditions are 1, 0 or NULL.</summary>
    private Value Plain(Value value) => value.Kind != SqlKind.Condition ? value
        : Make($"CASE WHEN {value.Sql} THEN 1 WHEN NOT ({value.Sql}) THEN 0 END", SqlKind.Integer, Level.Primary, value);

    private Value Condition(Value value) => value.Kind == SqlKind.Condition ? value
        : IsNumber(value.Kind) ? Make(Wrap(value, Level.Sum) + " <> 0", SqlKind.Condition, Level.Comparison, value) : throw Mixed();

    private static SqlKind Combine(IEnumerable<SqlKind> kinds)
    {
        var found = kinds.Where(kind => kind != SqlKind.Null).Distinct().ToArray();
        if (found.Length == 0) return SqlKind.Null;
        if (found.Length == 1) return found[0];
        if (!found.All(IsNumber)) throw Mixed();
        return found.All(kind => kind is SqlKind.Bit or SqlKind.Integer) ? SqlKind.Integer : SqlKind.Number;
    }

    private Value ReadExpression()
    {
        var left = ReadAnd();
        while (Accept("OR"))
        {
            Value a = Condition(left), b = Condition(ReadAnd());
            left = Make(a.Sql + " OR " + b.Sql, SqlKind.Condition, Level.Or, a, b);
        }
        return left;
    }

    private Value ReadAnd()
    {
        var left = ReadNot();
        while (Accept("AND"))
        {
            Value a = Condition(left), b = Condition(ReadNot());
            left = Make(Wrap(a, Level.And) + " AND " + Wrap(b, Level.And), SqlKind.Condition, Level.And, a, b);
        }
        return left;
    }

    private Value ReadNot()
    {
        if (!Accept("NOT")) return ReadEquality();
        var value = Condition(ReadNot());
        return Make("NOT " + Wrap(value, Level.Comparison), SqlKind.Condition, Level.Not, value);
    }

    private Value ReadEquality()
    {
        var left = ReadComparison();
        while (true)
        {
            if (Is("=") || Is("==") || Is("<>") || Is("!=")) { string sign = _tokens[_at++]; left = Compare(left, sign is "=" or "==" ? "=" : "<>", ReadComparison()); continue; }
            if (Accept("ISNULL")) { left = IsNull(left, false); continue; }
            if (Accept("NOTNULL")) { left = IsNull(left, true); continue; }
            if (Accept("IS"))
            {
                bool notNull = Accept("NOT");
                if (!Is("NULL")) throw Unsupported("IS " + Token);
                _at++; left = IsNull(left, notNull); continue;
            }
            bool not = Is("NOT") && (IsNext("IN") || IsNext("LIKE") || IsNext("BETWEEN") || IsNext("NULL"));
            if (not) _at++;
            if (not && Accept("NULL")) left = IsNull(left, true);
            else if (Accept("IN")) left = ReadIn(Plain(left), not);
            else if (Accept("LIKE")) left = ReadLike(Plain(left), not);
            else if (Accept("BETWEEN"))
            {
                var low = ReadComparison(); Expect("AND"); var high = ReadComparison();
                Value from = Compare(left, ">=", low), to = Compare(left, "<=", high);
                left = Make((not ? "NOT (" : "(") + from.Sql + " AND " + to.Sql + ")", SqlKind.Condition, not ? Level.Not : Level.Primary, from, to);
            }
            else return left;
        }
    }

    private Value IsNull(Value value, bool not)
    {
        value = Plain(value);
        return Make(Wrap(value, Level.Sum) + (not ? " IS NOT NULL" : " IS NULL"), SqlKind.Condition, Level.Comparison, value);
    }

    private Value ReadIn(Value left, bool not)
    {
        Expect("(");
        string word = not ? " NOT IN (" : " IN (";
        if (Is("SELECT"))
        {
            var query = ReadQuery(_scope, Use.List);
            Expect(")");
            if (query.Columns.Count != 1) throw Unsupported("IN (SELECT a, b)");
            var inner = FromQuery(query, query.Sql, query.Columns[0].Kind);
            if (left.Kind == SqlKind.Date != (inner.Kind == SqlKind.Date)) throw Mixed();
            Compare(left, "=", inner);
            return Make(Wrap(left, Level.Sum) + word + query.Sql + ")", SqlKind.Condition, Level.Comparison, left, inner);
        }
        var values = new List<Value>();
        do { var value = Plain(ReadExpression()); Compare(left, "=", value); values.Add(left.Kind == SqlKind.Date ? AsDate(value) : value); } while (Accept(","));
        Expect(")");
        return Make(Wrap(left, Level.Sum) + word + string.Join(", ", values.Select(value => value.Sql)) + ")", SqlKind.Condition, Level.Comparison, [left, .. values]);
    }

    private Value ReadLike(Value left, bool not)
    {
        var pattern = ReadComparison();
        // SQL Server also reads [a-z] in a pattern.
        if (pattern.Text == null || pattern.Text.Contains('[')) throw Unsupported("LIKE " + pattern.Sql);
        string escape = "";
        if (Accept("ESCAPE")) { var sign = ReadPrimary(); if (sign.Text?.Length != 1) throw Unsupported("ESCAPE"); escape = " ESCAPE " + sign.Sql; }
        left = AsText(left);
        return Make(Wrap(left, Level.Sum) + (not ? " NOT LIKE " : " LIKE ") + pattern.Sql + escape, SqlKind.Condition, Level.Comparison, left);
    }

    private Value ReadComparison()
    {
        var left = ReadSum();
        while (Is("<") || Is("<=") || Is(">") || Is(">=")) { string sign = _tokens[_at++]; left = Compare(left, sign, ReadSum()); }
        return left;
    }

    private Value Compare(Value left, string sign, Value right)
    {
        left = Plain(left); right = Plain(right);
        if (left.Kind == SqlKind.Binary || right.Kind == SqlKind.Binary) throw Mixed();
        if (left.Kind == SqlKind.Date && right.Kind == SqlKind.Text || right.Kind == SqlKind.Date && left.Kind == SqlKind.Text)
        {
            var text = left.Kind == SqlKind.Text ? left : right;
            // As text, '2026-01-31 00:00:00' is greater than '2026-01-31'. Only >= and < return the same for both ways to store a date.
            bool same = text.Text?.Length > 10 || (left.Kind == SqlKind.Date ? sign is ">=" or "<" : sign is "<=" or ">");
            _datesCompared |= !same;
            left = AsDate(left); right = AsDate(right);
        }
        else Combine([left.Kind, right.Kind]);
        return Make($"{Wrap(left, Level.Sum)} {sign} {Wrap(right, Level.Sum)}", SqlKind.Condition, Level.Comparison, left, right);
    }

    private Value AsDate(Value value)
    {
        if (value.Kind is SqlKind.Date or SqlKind.Null) return value;
        bool valid = value.Text is { } text ? Regex.IsMatch(text, @"^\d{4}-\d\d-\d\d( \d\d:\d\d(:\d\d(\.\d{1,3})?)?)?$", RegexOptions.ECMAScript) &&
            DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out _) : value.IsDateText;
        return valid ? Make($"CAST({value.Sql} AS DATETIME2)", SqlKind.Date, Level.Primary, value) : throw Mixed();
    }

    private Value AsText(Value value) => value.Kind switch
    {
        SqlKind.Text => value,
        SqlKind.Integer or SqlKind.Bit => Make($"CAST({value.Sql} AS NVARCHAR(20))", SqlKind.Text, Level.Primary, value),
        SqlKind.Null => Make("CAST(NULL AS NVARCHAR(20))", SqlKind.Text, Level.Primary, value),
        SqlKind.Condition => AsText(Plain(value)),
        // SQLite writes 1.5 and dates as they are stored, SQL Server in its own way.
        _ => throw new NotSupportedException("a decimal, date or binary value is used as text.")
    };

    private Value AsNumber(Value value)
    {
        value = Plain(value);
        if (!IsNumber(value.Kind)) throw Mixed();
        // Decimals would be rounded to fewer digits; SQLite calculates with floating-point numbers.
        return value.Kind == SqlKind.Bit ? Make($"CAST({value.Sql} AS BIGINT)", SqlKind.Integer, Level.Primary, value)
            : value.Kind == SqlKind.Number ? Make($"CAST({value.Sql} AS FLOAT)", SqlKind.Number, Level.Primary, value) : value;
    }

    private Value ReadSum()
    {
        var left = ReadProduct();
        while (Is("+") || Is("-")) { string sign = _tokens[_at++]; left = Calculate(left, sign, ReadProduct(), Level.Sum); }
        return left;
    }

    private Value ReadProduct()
    {
        var left = ReadConcatenation();
        while (Is("*") || Is("/") || Is("%")) { string sign = _tokens[_at++]; left = Calculate(left, sign, ReadConcatenation(), Level.Product); }
        return left;
    }

    private Value Calculate(Value left, string sign, Value right, Level level)
    {
        left = AsNumber(left); right = AsNumber(right);
        bool integer = left.Kind == SqlKind.Integer && right.Kind == SqlKind.Integer, real = left.Kind == SqlKind.Real || right.Kind == SqlKind.Real;
        if (sign == "/" && !integer && !real) throw new NotSupportedException("the result of a decimal division depends on how SQLite stored the values; multiply one side by 1.0.");
        if (sign == "%" && !integer) throw Unsupported("1.5 % 2");
        string divisor = Wrap(right, level - 1);
        // SQLite returns NULL for a division by zero, SQL Server stops with an error.
        if (sign is "/" or "%" && right.Number is null or 0) divisor = $"NULLIF({right.Sql}, 0)";
        return Make($"{Wrap(left, level)} {sign} {divisor}", integer ? SqlKind.Integer : real ? SqlKind.Real : SqlKind.Number, level, left, right);
    }

    private Value ReadConcatenation()
    {
        var left = ReadSign();
        if (!Is("||")) return left;
        var parts = new List<Value> { AsText(left) };
        while (Accept("||")) parts.Add(AsText(ReadSign()));
        // Shorter types would be cut after 4,000 characters.
        if (parts.Count > 10) parts[0] = Make($"CAST({parts[0].Sql} AS NVARCHAR(MAX))", SqlKind.Text, Level.Primary, parts[0]);
        return Make(string.Join(" + ", parts.Select(part => Wrap(part, Level.Sum))), SqlKind.Text, Level.Sum, [.. parts]);
    }

    private Value ReadSign()
    {
        if (Accept("+")) return ReadSign();
        if (!Accept("-")) return ReadPrimary();
        var value = AsNumber(ReadSign());
        return Make("(-" + Wrap(value, Level.Primary) + ")", value.Kind, Level.Primary, value) with { Number = -value.Number };
    }

    private Value ReadPrimary()
    {
        string token = Token;
        if (token == "") throw Unexpected();
        if (token[0] == '\'') { _at++; string text = Name(token); return new(TextLiteral(text), SqlKind.Text) { Text = text }; }
        if (char.IsDigit(token[0]) || token[0] == '.' && token.Length > 1)
        {
            _at++;
            if (token.All(char.IsAsciiDigit))
            {
                if (!long.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out long number)) throw Unsupported(token);
                // SQL Server reads larger numbers as decimals.
                return new(number > int.MaxValue ? $"CAST({number} AS BIGINT)" : number.ToString(CultureInfo.InvariantCulture), SqlKind.Integer) { Number = number };
            }
            return new(token.Contains('e', StringComparison.OrdinalIgnoreCase) ? token : token + "E0", SqlKind.Real);
        }
        if (Accept("(")) return ReadParentheses();
        if (Accept("NULL")) return new("NULL", SqlKind.Null);
        if (Accept("CASE")) return ReadCase();
        if (Accept("EXISTS"))
        {
            Expect("(");
            var query = ReadQuery(_scope, Use.Exists);
            Expect(")");
            return FromQuery(query, $"EXISTS ({query.Sql})", SqlKind.Condition);
        }
        if (!IsName(token) && !(IsNext("(") && token.ToUpperInvariant() is "LEFT" or "RIGHT")) throw Unexpected();
        if (IsNext("(") && char.IsLetter(token[0])) { _at += 2; return ReadFunction(token); }
        return ReadColumn();
    }

    private Value ReadParentheses()
    {
        if (Is("SELECT"))
        {
            var query = ReadQuery(_scope, Use.Scalar);
            Expect(")");
            if (query.Columns.Count != 1) throw Unsupported("(SELECT a, b)");
            return FromQuery(query, "(" + query.Sql + ")", query.Columns[0].Kind);
        }
        var value = ReadExpression();
        Expect(")");
        return value;
    }

    private Value FromQuery(Query query, string sql, SqlKind kind)
    {
        // Columns of queries further out are also outer columns of this one.
        _scope.OuterColumns.AddRange(query.OuterColumns.Where(column => column.Scope != _scope));
        return new(sql, kind) { Columns = query.OuterColumns.Where(column => _scope.Groups?.Contains(column.Sql) != true || column.Scope != _scope).ToArray(), HasColumn = true, HasQuery = true };
    }

    private static Value ColumnValue(Scope scope, Source source, SqlColumn column)
    {
        string sql = Quote(source.Name) + "." + Quote(column.Name);
        return new(sql, column.Kind) { HasColumn = true, Columns = scope.Groups?.Contains(sql) == true ? [] : [new(scope, sql)] };
    }

    private Value ReadColumn()
    {
        string token = _tokens[_at++], name = Name(token);
        string? source = null;
        if (Accept(".")) { source = name; name = ReadName(); if (Is(".")) throw Unexpected(); }
        for (var scope = _scope; scope != null; scope = scope.Outer)
        {
            var found = scope.Sources.Where(item => source == null || item.Name.Equals(source, StringComparison.OrdinalIgnoreCase))
                .SelectMany(item => item.Columns.Where(column => column.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Select(column => ColumnValue(scope, item, column))).ToArray();
            if (found.Length > 1) throw Unsupported(name);
            if (found.Length == 1)
            {
                if (scope != _scope) _scope.OuterColumns.AddRange(found[0].Columns);
                return found[0];
            }
            // SQLite also accepts the name of a returned column in conditions and groups.
            if (source == null && scope == _scope && scope.Items.FirstOrDefault(item => name.Equals(item.Name, StringComparison.OrdinalIgnoreCase) && !item.Reading) is { } named) return ReadItem(named);
        }
        if (source == null && token[0] == '"') return new(TextLiteral(name), SqlKind.Text) { Text = name };
        if (source == null && token.ToUpperInvariant() is "TRUE" or "FALSE") return token.Length == 4 ? new("1", SqlKind.Integer) { Number = 1 } : new("0", SqlKind.Integer) { Number = 0 };
        throw Unsupported(source == null ? name : source + "." + name);
    }

    private Value ReadCase()
    {
        var parts = new List<Value>();
        var results = new List<Value>();
        string sql = "CASE";
        var compared = Is("WHEN") ? null : Plain(ReadExpression());
        while (Accept("WHEN"))
        {
            var condition = ReadExpression();
            condition = compared == null ? Condition(condition) : Compare(compared, "=", condition);
            Expect("THEN");
            var result = Plain(ReadExpression());
            sql += $" WHEN {condition.Sql} THEN {result.Sql}";
            parts.Add(condition); results.Add(result);
        }
        if (results.Count == 0) throw Unexpected();
        if (Accept("ELSE")) { var result = Plain(ReadExpression()); sql += " ELSE " + result.Sql; results.Add(result); }
        Expect("END");
        return Make(sql + " END", Typed(results), Level.Primary, [.. parts, .. results]);
    }

    // SQL Server needs at least one value whose type is known.
    private static SqlKind Typed(IEnumerable<Value> values) => Combine(values.Select(value => value.Kind)) is var kind && kind != SqlKind.Null ? kind : throw Unsupported("NULL");

    private Value ReadFunction(string token)
    {
        string name = token.ToUpperInvariant();
        if (name == "CAST") return ReadCast();
        bool star = Is("*") && IsNext(")"), distinct = !star && Accept("DISTINCT");
        if (star) _at++;
        var a = new List<Value>();
        if (!star && !Is(")")) do a.Add(Plain(ReadExpression())); while (Accept(","));
        Expect(")");
        int count = a.Count;
        bool aggregate = star || name is "COUNT" or "SUM" or "AVG" || name is "MIN" or "MAX" && count == 1;
        if (aggregate || name is "ROW_NUMBER" or "RANK" or "DENSE_RANK" or "LAG" or "LEAD") return ReadAggregate(name, star, distinct, a);
        if (distinct) throw Unsupported("DISTINCT");
        Value F(string sql, SqlKind kind) => Make(sql, kind, Level.Primary, [.. a]);
        Value Text(int i) => a[i].Kind is SqlKind.Text or SqlKind.Null ? AsText(a[i]) : throw Mixed();
        switch (name)
        {
            case "COALESCE" or "IFNULL" when count > 1: return F($"COALESCE({string.Join(", ", a.Select(value => value.Sql))})", Typed(a));
            case "NULLIF" when count == 2: Compare(a[0], "=", a[1]); if (a[0].Kind is SqlKind.Date or SqlKind.Null) throw Mixed(); return F($"NULLIF({a[0].Sql}, {a[1].Sql})", a[0].Kind);
            case "IIF" when count == 3: { var condition = Condition(a[0]); return F($"CASE WHEN {condition.Sql} THEN {a[1].Sql} ELSE {a[2].Sql} END", Typed(a.Skip(1))); }
            case "MAX" or "MIN" when count == 2:
            {
                var kind = Combine(a.Select(value => value.Kind));
                if (kind is SqlKind.Null or SqlKind.Binary) throw Mixed();
                string x = Wrap(a[0], Level.Sum), y = Wrap(a[1], Level.Sum);
                return F($"CASE WHEN {x} IS NULL OR {y} IS NULL THEN NULL WHEN {x} {(name == "MAX" ? ">=" : "<=")} {y} THEN {x} ELSE {y} END", kind);
            }
            case "ABS" when count == 1: { var value = AsNumber(a[0]); return F($"ABS({value.Sql})", value.Kind); }
            case "ROUND" when count is 1 or 2:
            {
                if (count == 2 && a[1].Number is null or < 0 or > 15) throw Unsupported("ROUND()");
                var value = AsNumber(a[0]);
                return F($"ROUND({(value.Kind == SqlKind.Integer ? $"CAST({value.Sql} AS FLOAT)" : value.Sql)}, {(count == 2 ? a[1].Number : 0)})", SqlKind.Real);
            }
            case "UPPER" or "LOWER" when count == 1: return F($"{name}({Text(0).Sql})", SqlKind.Text);
            case "TRIM" or "LTRIM" or "RTRIM" when count == 1 || count == 2 && a[1].Text == " ":
                return F(name == "TRIM" ? $"LTRIM(RTRIM({Text(0).Sql}))" : $"{name}({Text(0).Sql})", SqlKind.Text);
            // SQLite returns the text when nothing is searched for, SQL Server returns NULL if the new text is NULL.
            case "REPLACE" when count == 3 && a[1].Text == "": Text(2); return Text(0);
            case "REPLACE" when count == 3 && (a[1].Text ?? a[2].Text) != null: return F($"REPLACE({Text(0).Sql}, {Text(1).Sql}, {Text(2).Sql})", SqlKind.Text);
            case "LENGTH" when count == 1: return F($"(LEN(CAST({AsText(a[0]).Sql} AS NVARCHAR(MAX)) + N'#') - 1)", SqlKind.Integer);
            case "INSTR" when count == 2 && a[1].Text is { Length: > 0 }: return F($"CHARINDEX({a[1].Sql}, {Text(0).Sql})", SqlKind.Integer);
            case "SUBSTR" or "SUBSTRING" when count is 2 or 3: return F(Substring(AsText(a[0]).Sql, a), SqlKind.Text);
            case "DATE" or "DATETIME" or "STRFTIME": return ReadDate(name, a);
            default: throw Unsupported(token + "()");
        }
    }

    private static string Substring(string text, List<Value> a)
    {
        Value start = a[1];
        if (start.Kind != SqlKind.Integer || a.Count == 3 && a[2].Kind != SqlKind.Integer) throw Mixed();
        if (a.Count == 2) return start.Number < 0 ? $"RIGHT({text}, {-start.Number})" : start.Number > 0 ? $"SUBSTRING({text}, {start.Sql}, 2147483647)"
            : $"CASE WHEN {Wrap(start, Level.Sum)} < 0 THEN RIGHT({text}, ABS({start.Sql})) ELSE SUBSTRING({text}, {start.Sql}, 2147483647) END";
        if (start.Number is null or <= 0) throw Unsupported("SUBSTR()");
        if (a[2].Number >= 0) return $"SUBSTRING({text}, {start.Sql}, {a[2].Sql})";
        // A negative length returns the characters before the start: none for the first one.
        return start.Number == 1 ? $"SUBSTRING({text}, 1, CASE WHEN {Wrap(a[2], Level.Sum)} < 0 THEN 0 ELSE {a[2].Sql} END)" : throw Unsupported("SUBSTR()");
    }

    private Value ReadDate(string name, List<Value> a)
    {
        string format = name switch { "DATE" => "%Y-%m-%d", "DATETIME" => DateFormat, _ => a.Count > 0 && a[0].Text is { } text ? text : throw Unsupported("STRFTIME()") };
        if (name == "STRFTIME") a = a[1..];
        bool now = a.Count > 0 && a[0].Text == "now", local = a.Count == 2 && a[1].Text == "localtime";
        int start = format.StartsWith('%') ? DateFormat.IndexOf(format, StringComparison.Ordinal) : -1;
        if (start < 0 || format.EndsWith('%') || a.Count == 0 || a.Count > 1 && !(now && local)) throw Unsupported(name + "()");
        var value = a[0];
        if (!now && value.Kind == SqlKind.Text) _datesCompared = true;
        string date = now ? local ? "GETDATE()" : "GETUTCDATE()" : value.Kind switch
        {
            SqlKind.Date => value.Sql,
            SqlKind.Text => $"TRY_CONVERT(DATETIME2, {value.Sql})",
            _ => throw Mixed()
        };
        int from = TextPosition(start), length = TextPosition(start + format.Length) - from;
        string sql = from == 0 ? $"CONVERT(NVARCHAR({length}), {date}, 120)" : $"SUBSTRING(CONVERT(NVARCHAR({DateText.Length}), {date}, 120), {from + 1}, {length})";
        return Make(sql, SqlKind.Text, Level.Primary, [.. a]) with { IsDateText = from == 0 && length >= 10, IsDigits = format.Length == 2 };
    }

    // %Y stands for four characters, every other code for two.
    private static int TextPosition(int formatPosition) => DateFormat[..formatPosition].Replace("%Y", "yyyy").Length;

    private Value ReadCast()
    {
        var value = Plain(ReadExpression());
        Expect("AS");
        string type = "";
        while (Token != "" && !Is(")") && !Is("(")) type += _tokens[_at++].ToUpperInvariant();
        if (Is("(")) SkipParentheses();
        Expect(")");
        if (type.Contains("INT"))
        {
            if (value.Kind == SqlKind.Text && !value.IsDigits) throw Unsupported("CAST(text AS " + type + ")");
            return IsNumber(value.Kind) || value.IsDigits ? Make($"CAST({value.Sql} AS BIGINT)", SqlKind.Integer, Level.Primary, value) : throw Mixed();
        }
        if (type is "REAL" or "FLOAT" or "DOUBLE") return IsNumber(value.Kind) ? Make($"CAST({value.Sql} AS FLOAT)", SqlKind.Real, Level.Primary, value) : throw Unsupported("CAST(text AS " + type + ")");
        if (type.Contains("CHAR") || type == "TEXT") return AsText(value);
        throw Unsupported("CAST AS " + type);
    }

    private Value ReadAggregate(string name, bool star, bool distinct, List<Value> a)
    {
        bool window = Is("OVER"), ranking = name is "ROW_NUMBER" or "RANK" or "DENSE_RANK", moving = name is "LAG" or "LEAD";
        if (Is("FILTER") || star && name != "COUNT" || !star && !ranking && !moving && a.Count != 1 || ranking && a.Count > 0 || (ranking || moving) && !window) throw Unsupported(name + (Is("FILTER") ? "() FILTER" : "()"));
        string sql; SqlKind kind;
        string unique = distinct ? "DISTINCT " : "";
        if (star) (sql, kind) = ("COUNT_BIG(*)", SqlKind.Integer);
        else if (ranking) (sql, kind) = (name + "()", SqlKind.Integer);
        else if (moving)
        {
            if (a.Count is 0 or > 3 || a.Count > 1 && a[1].Number == null) throw Unsupported(name + "()");
            (sql, kind) = ($"{name}({string.Join(", ", a.Select(value => value.Sql))})", Typed(a.Where((_, i) => i != 1)));
            // The type of the first value decides; another one would be rounded or cut.
            if (a.Count == 3 && a[2].Kind != a[0].Kind) throw Mixed();
        }
        else if (name == "COUNT") (sql, kind) = ($"COUNT_BIG({unique}{(a[0].Kind == SqlKind.Null ? AsText(a[0]) : a[0]).Sql})", SqlKind.Integer);
        else if (name == "AVG") { if (!IsNumber(a[0].Kind)) throw Mixed(); (sql, kind) = ($"AVG({unique}CAST({a[0].Sql} AS FLOAT))", SqlKind.Real); }
        else
        {
            var value = a[0].Kind == SqlKind.Bit ? AsNumber(a[0]) : a[0];
            if (value.Kind is SqlKind.Null or SqlKind.Binary || name == "SUM" && !IsNumber(value.Kind)) throw Mixed();
            (sql, kind) = ($"{name}({unique}{value.Sql})", value.Kind);
        }
        if (!window)
        {
            if (a.Any(value => value.HasAggregate || value.HasQuery)) throw Unsupported(name + "((SELECT ...))");
            return Make(sql, kind, Level.Primary, [.. a]) with { HasAggregate = true, Columns = a.SelectMany(value => value.Columns).Where(column => column.Scope != _scope).ToArray() };
        }

        _at++; Expect("(");
        var parts = new List<Value>(a);
        string over = "";
        if (Accept("PARTITION")) { Expect("BY"); over = "PARTITION BY " + ReadWindowTerms(parts, false); }
        if (Accept("ORDER")) { Expect("BY"); over += (over == "" ? "" : " ") + "ORDER BY " + ReadWindowTerms(parts, true); }
        else if (ranking || moving) throw Unsupported(name + "() OVER ()");
        if (!Is(")")) throw Unexpected();
        _at++;
        return Make($"{sql} OVER ({over})", kind, Level.Primary, [.. parts]);
    }

    private string ReadWindowTerms(List<Value> parts, bool order)
    {
        var terms = new List<string>();
        do
        {
            var value = Plain(ReadExpression());
            if (!value.HasColumn && !value.HasAggregate) throw Unsupported("OVER (ORDER BY 1)");
            parts.Add(value);
            string direction = !order ? "" : Accept("DESC") ? " DESC" : Accept("ASC") ? "" : "";
            if (!terms.Contains(value.Sql) && !terms.Contains(value.Sql + " DESC")) terms.Add(value.Sql + direction);
        } while (Accept(","));
        return string.Join(", ", terms);
    }
}
