#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace DataPieCore;

/// <summary>Reads the query: its parts, selected items, tables and order.</summary>
internal sealed partial class SQLiteViewExport
{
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
}
