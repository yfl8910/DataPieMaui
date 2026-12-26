#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace DataPieCore;

/// <summary>Reads the values and conditions of the query, and keeps apart what SQLite and SQL Server compare differently.</summary>
internal sealed partial class SQLiteViewExport
{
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
}
