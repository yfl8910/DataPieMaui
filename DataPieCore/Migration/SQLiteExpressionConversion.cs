// Not checked for null yet; the signatures are annotated.
#nullable enable annotations
#nullable disable warnings
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using DBUtil;

namespace DataPieCore;

/// <summary>
/// Converts the expressions of an SQL Server statement to SQLite. The kind of each value decides what an operator means:
/// + adds numbers, joins text or adds days to a date. What cannot be decided is refused instead of returning other values.
/// </summary>
internal sealed partial class SQLiteExpressionConversion
{
    /// <summary>A converted expression. The scale is known for decimal columns and constants, the most characters for text that can be cut.</summary>
    /// <remarks>Padded text of the type char always has its full length.</remarks>
    private sealed record Value(List<string> Tokens, ValueKind Kind, int? Scale = null, int? MaxLength = null, bool Padded = false, bool MayBeDate = false, bool WholeSeconds = false)
    {
        public Value(string sql, ValueKind kind) : this([sql], kind) { }
        /// <summary>The length counts bytes, of which Chinese characters take two, as for char and varchar.</summary>
        public bool InBytes { get; init; }
        /// <summary>The column of a table, which has its own collation.</summary>
        public bool IsStored { get; init; }
        public bool IsName { get; init; }
        /// <summary>For other kinds, the type of the column, for example time.</summary>
        public string Type { get; init; } = null!;
        public string Sql => string.Join(" ", Tokens);
        public bool IsDate => Kind is ValueKind.DateTime or ValueKind.Date;
        public bool IsNumber => Kind is ValueKind.Bit or ValueKind.Integer or ValueKind.Decimal or ValueKind.Money;
        /// <summary>The text of a constant, or null.</summary>
        public string Constant => Kind == ValueKind.Text && Tokens.Count == 1 && SqlTokens.IsText(Tokens[0]) ? Tokens[0][1..^1].Replace("''", "'") : null;
        /// <summary>The number of an integer constant, which can have a sign, or null.</summary>
        public int? Number => Kind == ValueKind.Integer && int.TryParse(string.Concat(Tokens), System.Globalization.NumberStyles.AllowLeadingSign,
            System.Globalization.CultureInfo.InvariantCulture, out int number) ? number : null;
    }

    // The tables of the query that is being read.
    private SQLiteExpressionTypes types;
    private List<string> tokens;
    private int position;

    // Whether a column was read that distinguishes upper and lower case.
    private bool caseSensitive;
    // What was converted, but can return other values.
    private List<string>? notes;

    private SQLiteExpressionConversion(SQLiteExpressionTypes types) => this.types = types;

    internal static string Convert(List<string> statement, DbSchema? schema, IEnumerable<Column>? variables, List<string>? notes = null)
        => new SQLiteExpressionConversion(new(statement, schema, variables)) { notes = notes }.ReadStatement(statement);

    private bool At(string word) => position < tokens.Count && tokens[position].Equals(word, StringComparison.OrdinalIgnoreCase);
    private bool AtComparison => position < tokens.Count && tokens[position] is "=" or "<>" or "!=" or "<" or ">" or "<=" or ">=";

    private string ReadStatement(List<string> statement)
    {
        if (types.Target is not { } target || !statement[0].Equals("INSERT", StringComparison.OrdinalIgnoreCase)) return ReadAll(statement).Sql;
        int start = statement.FindIndex(token => token.Equals("INTO", StringComparison.OrdinalIgnoreCase)) + 2;
        if (start >= statement.Count || statement[start] != "(")
            return ReadAll(statement, target.Columns.Where(column => !column.IsIdentity && !column.IsComputed).ToList()).Sql;
        int end = statement.IndexOf(")", start);
        return ReadAll(statement, statement.Skip(start + 1).Take(end - start - 1).Where(token => token != ",").Select(types.TargetColumn).ToList()).Sql;
    }

    /// <summary>Converts a list of tokens. The result has a kind if they are a single expression.</summary>
    /// <param name="source">The tokens.</param>
    /// <param name="inserted">For an INSERT, the columns that its values are written to.</param>
    private Value ReadAll(List<string> source, List<Column>? inserted = null)
    {
        var (outer, outerPosition) = (tokens, position);
        var outerTypes = types;
        (tokens, position) = (source, 0);
        var result = new List<string>();
        Value? single = null;
        bool update = At("UPDATE");
        // The number of the column in the list of SELECT or SET, or -1 outside these lists.
        int item = -1;
        bool itemStarts = false;
        // Whether equal values are combined in this list, or sorted.
        bool distinct = false, sorted = false;
        // A subquery with one column has the kind of this column.
        var selected = ValueKind.Unknown;
        bool subquery = At("SELECT"), severalItems = false;
        while (position < tokens.Count)
        {
            bool first = position == 0;
            if (At("SELECT")) types = new(outerTypes, SQLiteExpressionTypes.Branch(tokens, position));
            if (At("BY")) sorted = true;
            else if (ListEnds.Contains(tokens[position]) || At("SELECT")) sorted = false;
            if (At("SELECT")) distinct = false;
            else if (itemStarts && At("DISTINCT")) distinct = true;
            if (At("SELECT") || update && At("SET"))
            {
                (item, itemStarts) = (0, true);
                if (!first) severalItems = true;
            }
            else if (item >= 0 && At(",")) { item++; itemStarts = severalItems = true; }
            else if (item >= 0 && ListEnds.Contains(tokens[position])) item = -1;
            else if (itemStarts && !At("DISTINCT") && !At("ALL"))
            {
                itemStarts = false;
                string? name = null;
                // SQLite does not accept the name of the table here.
                if (update && position + 3 < tokens.Count && tokens[position + 1] == "." && tokens[position + 3] == "=") position += 2;
                if (position + 1 < tokens.Count && tokens[position + 1] == "=" && (SqlTokens.IsName(tokens[position]) || SqlTokens.IsText(tokens[position])))
                {
                    name = tokens[position];
                    position += 2;
                }
                bool before = StartValue();
                if (ReadSum() is { } value)
                {
                    if (distinct) value = WithCollation(value);
                    caseSensitive |= before;
                    var column = update ? name == null ? null : types.TargetColumn(name) : item < inserted?.Count ? inserted[item] : null;
                    if (column != null) value = Assign(column, value);
                    selected = value.Kind;
                    if (update && name != null) result.AddRange([name, "="]);
                    result.AddRange(value.Tokens);
                    // SELECT name = value names a column; SQLite would compare them.
                    if (!update && name != null) result.AddRange(["AS", name]);
                    continue;
                }
                if (name != null) throw new NotSupportedException("Unsupported calculation.");
            }
            else if (inserted != null && At("VALUES"))
            {
                do
                {
                    result.Add(tokens[position++]);
                    if (!At("(")) break;
                    var values = ReadArguments().Select((argument, index) => index < inserted.Count && inserted[index] != null ? Assign(inserted[index], ReadAll(argument)) : ReadAll(argument));
                    result.Add("(" + string.Join(", ", values.Select(value => value.Sql)) + ")");
                } while (At(","));
                continue;
            }
            bool earlier = StartValue();
            var condition = ReadCondition();
            if (sorted && condition != null) condition = WithCollation(condition);
            caseSensitive |= earlier;
            if (condition != null)
            {
                result.AddRange(condition.Tokens);
                if (first && position == tokens.Count) single = condition;
            }
            else
            {
                if (At("COLLATE")) throw new NotSupportedException("COLLATE is not supported.");
                result.Add(tokens[position++]);
            }
        }
        (tokens, position, types) = (outer, outerPosition, outerTypes);
        return single ?? new(result, subquery && !severalItems ? selected : ValueKind.Unknown);
    }

    private static readonly HashSet<string> ListEnds = new(["FROM", "WHERE", "GROUP", "HAVING", "ORDER", "UNION", "INTERSECT", "EXCEPT", "LIMIT"], StringComparer.OrdinalIgnoreCase);

    /// <summary>The value that a column of this type stores, for example without the time or without decimals.</summary>
    private static Value Assign(Column column, Value value)
    {
        var kind = SQLiteExpressionTypes.KindOf(column.Type);
        string type = column.Type.ToLowerInvariant().Split('(')[0];
        if (kind == ValueKind.Text && type is "char" or "nchar" && value.Kind is not (ValueKind.Null or ValueKind.Unknown))
            return PadTo(AsText(value), type == "nchar" ? column.MaxLength / 2 : column.MaxLength, type == "char");
        if (kind is ValueKind.Decimal or ValueKind.Money && value.Constant != null && AsNumber(value) is { } number) value = number;
        if (value.Kind is ValueKind.Null or ValueKind.Unknown || kind == value.Kind && kind != ValueKind.Decimal) return value;
        switch (kind)
        {
            case ValueKind.Date: return ChangeType(value, "date", null);
            case ValueKind.DateTime: return ToDate(value);
            case ValueKind.Text: return AsText(value);
            case ValueKind.Bit when value.IsNumber: return ChangeType(value, "bit", null);
            case ValueKind.Integer when value.Kind is ValueKind.Decimal or ValueKind.Money: return ChangeType(value, "bigint", null);
            case ValueKind.Other when value.Constant != null: return AsStored(value, type);
            case ValueKind.Money when value.Kind == ValueKind.Decimal && !(value.Scale <= 4): return new(Round(value.Sql, 4), ValueKind.Money);
            case ValueKind.Decimal when value.Kind is ValueKind.Decimal or ValueKind.Money && type is "decimal" or "numeric" && column.Scale is { } scale && !(value.Scale <= scale):
                return new(Round(value.Sql, scale), ValueKind.Decimal);
        }
        if (value.IsDate) throw new NotSupportedException($"A date cannot be stored in the column {column.Name}: {value.Sql}");
        return value;
    }

    // An expression, and what it is compared with. A constant that is compared with a date becomes a date.
    private Value? ReadCondition()
    {
        var left = ReadSum();
        if (left == null) return null;
        if (AtComparison)
        {
            string comparison = tokens[position++];
            var right = ReadSum();
            if (right == null) return new([.. left.Tokens, comparison], ValueKind.Unknown);
            var values = MatchCompared([left, right]);
            // SQLite uses the collation of the left column, or else that of the right one.
            if (values[1].Kind != ValueKind.Text || !values[1].IsStored || left.IsName) values[0] = WithCollation(values[0], values[1]);
            return new([.. values[0].Tokens, comparison, .. values[1].Tokens], ValueKind.Unknown);
        }
        int start = position;
        string not = At("NOT") ? tokens[position++] + " " : "";
        if (At("BETWEEN"))
        {
            position++;
            if (ReadSum() is not { } low || !At("AND")) throw new NotSupportedException("Unsupported BETWEEN condition.");
            position++;
            if (ReadSum() is not { } high) throw new NotSupportedException("Unsupported BETWEEN condition.");
            var values = MatchCompared([left, low, high]);
            values[0] = WithCollation(values[0], values[1]);
            return new($"{values[0].Sql} {not}BETWEEN {values[1].Sql} AND {values[2].Sql}", ValueKind.Unknown);
        }
        if (At("IN") && position + 2 < tokens.Count && tokens[position + 1] == "(" && !tokens[position + 2].Equals("SELECT", StringComparison.OrdinalIgnoreCase))
        {
            position++;
            var values = MatchCompared([left, .. ReadArguments().Select(item => ReadAll(item))]);
            values[0] = WithCollation(values[0], values[1]);
            return new($"{values[0].Sql} {not}IN ({string.Join(", ", values.Skip(1).Select(value => value.Sql))})", ValueKind.Unknown);
        }
        if (At("IN") && position + 2 < tokens.Count && tokens[position + 1] == "(")
        {
            position++;
            return ReadInQuery(left, not);
        }
        else if (At("LIKE"))
        {
            position++;
            return ReadLike(left, not);
        }
        position = start;
        return left;
    }

    // Constants that are compared with a date become dates.
    private static List<Value> MatchDates(List<Value> values)
        => values.Any(value => value.IsDate) ? values.Select(value => value.Kind is ValueKind.Text or ValueKind.Integer ? ToDate(value) : value).ToList() : values;

    private Value? ReadSum()
    {
        var left = ReadProduct();
        while (left != null && (At("+") || At("-")))
        {
            string sign = tokens[position++];
            var right = ReadProduct() ?? throw new NotSupportedException("Unsupported calculation.");
            left = Add(left, right, sign);
        }
        return left;
    }

    private static Value Add(Value left, Value right, string sign)
    {
        if (left.Kind == ValueKind.Null || right.Kind == ValueKind.Null)
            return new("NULL", left.Kind == ValueKind.Null ? right.Kind : left.Kind);
        if (left.IsNumber && right.IsNumber) return new([.. left.Tokens, sign, .. right.Tokens], NumberKind(left, right));
        if (sign == "+" && left.Kind == ValueKind.Text && right.Kind == ValueKind.Text)
            // A longer chain stays one pair of parentheses.
            return new((left.Tokens is [['(', ..] joined] && left.Scale == -1 ? joined[..^1] : "(" + left.Sql) + " || " + right.Sql + ")", ValueKind.Text) { Scale = -1 };
        // Whole days can be added to datetime values, but not to dates.
        if (left.Kind == ValueKind.DateTime && right.Kind is ValueKind.Integer or ValueKind.Bit) return AddTime(left, right, "days", sign == "-" ? -1 : 1);
        if (sign == "+" && right.Kind == ValueKind.DateTime && left.Kind is ValueKind.Integer or ValueKind.Bit) return AddTime(right, left, "days", 1);
        if (sign == "+" && (left.Kind == ValueKind.Text && right.Kind == ValueKind.Unknown && IsOnlyText(left) || right.Kind == ValueKind.Text && left.Kind == ValueKind.Unknown && IsOnlyText(right)))
            return Add(left with { Kind = ValueKind.Text }, right with { Kind = ValueKind.Text }, sign);
        string expression = left.Sql + " " + sign + " " + right.Sql;
        if (sign == "+") throw new NotSupportedException("Cannot tell whether + adds numbers or joins text: " + expression);
        if (left.Kind != ValueKind.Unknown && !left.IsNumber || right.Kind != ValueKind.Unknown && !right.IsNumber || left.MayBeDate || right.MayBeDate)
            throw new NotSupportedException("Unsupported subtraction: " + expression);
        return new([.. left.Tokens, sign, .. right.Tokens], ValueKind.Unknown);
    }

    // With a number or a date, SQL Server would fail to convert this constant, so the other value must be text.
    private static bool IsOnlyText(Value value) => value.Constant is { } text && !text.Any(char.IsAsciiDigit) && text.Any(letter => char.IsLetter(letter) && letter is not ('e' or 'E' or 'd' or 'D') || letter is '/' or '%' or '(' or ')' or '_');

    private static ValueKind NumberKind(Value left, Value right) => left.Kind == ValueKind.Decimal || right.Kind == ValueKind.Decimal ? ValueKind.Decimal
        : left.Kind == ValueKind.Money || right.Kind == ValueKind.Money ? ValueKind.Money : ValueKind.Integer;

    private Value? ReadProduct()
    {
        var left = ReadSigned();
        // A star after a name can also stand for all columns, but then nothing follows that could be multiplied.
        while (left != null && (At("*") || At("/") || At("%")))
        {
            string operation = tokens[position++];
            var right = ReadSigned() ?? throw new NotSupportedException("Unsupported calculation.");
            if (left.Kind is ValueKind.Text or ValueKind.Other || left.IsDate || right.Kind is ValueKind.Text or ValueKind.Other || right.IsDate)
                throw new NotSupportedException($"Unsupported calculation: {left.Sql} {operation} {right.Sql}");
            bool numbers = left.IsNumber && right.IsNumber;
            var kind = numbers ? NumberKind(left, right) : ValueKind.Unknown;
            if (operation == "%" && kind is ValueKind.Decimal or ValueKind.Money)
                throw new NotSupportedException($"Unsupported calculation: {left.Sql} % {right.Sql}");
            // Money keeps four decimals, and the others are cut off.
            if (operation == "/" && kind == ValueKind.Money)
            {
                left = new($"({FourDecimals($"{left.Sql} * 1.0 / {right.Sql}")})", kind);
                continue;
            }
            // SQLite stores 10.00 as the integer 10, and divides integers without decimals.
            var dividend = operation == "/" && kind is ValueKind.Decimal or ValueKind.Money ? [$"CAST({left.Sql} AS REAL)"] : left.Tokens;
            left = new([.. dividend, operation, .. right.Tokens], kind);
        }
        return left;
    }

    private Value? ReadSigned()
    {
        if (!At("-") && !At("+")) return ReadPrimary();
        int start = position;
        string sign = tokens[position++];
        if (ReadSigned() is not { } value) { position = start; return null; }
        if (value.Kind is ValueKind.Text or ValueKind.Other || value.IsDate) throw new NotSupportedException($"Unsupported calculation: {sign} {value.Sql}");
        return new([sign, .. value.Tokens], value.Kind, value.Scale);
    }

    private Value? ReadPrimary()
    {
        if (position >= tokens.Count) return null;
        string token = tokens[position];
        if (SqlTokens.IsNumber(token))
        {
            position++;
            int point = token.IndexOf('.');
            return new([token], point < 0 ? ValueKind.Integer : ValueKind.Decimal, point < 0 ? null : token.Length - point - 1);
        }
        if (SqlTokens.IsText(token)) { position++; return new(token, ValueKind.Text); }
        if (SqlTokens.IsVariable(token)) { position++; return ReadVariable(token); }
        if (At("NULL")) { position++; return new(token, ValueKind.Null); }
        if (At("CASE")) return ReadCase();
        if (token == "(")
        {
            var group = ReadGroup();
            if (group.Count > 0 && group[0].Equals("SELECT", StringComparison.OrdinalIgnoreCase)) SQLiteViewMigration.ConvertTop(group);
            var inner = ReadAll(group);
            return inner with { Tokens = ["(", .. inner.Tokens, ")"], MaxLength = null };
        }
        bool call = position + 1 < tokens.Count && tokens[position + 1] == "(";
        if (call && !SqlTokens.IsQuotedName(token) && ReadFunction(token.ToUpperInvariant()) is { } result) return result;
        if (At("CURRENT_TIMESTAMP")) { position++; return Now(utc: false); }
        return SqlTokens.IsName(token) ? ReadName() : null;
    }

    private Value ReadVariable(string token)
    {
        if (types.Variable(token) is not { Type: not null } variable) return new(token, ValueKind.Unknown);
        string type = variable.Type.ToLowerInvariant();
        // A char variable is filled with spaces, as char columns are.
        return new Value(token, SQLiteExpressionTypes.KindOf(type)) { Padded = type is "char" or "nchar", MaxLength = variable.MaxLength > 0 ? variable.MaxLength : null, InBytes = type == "char" };
    }

    private Value ReadName()
    {
        var name = new List<string> { tokens[position++] };
        while (At(".") && position + 1 < tokens.Count && (SqlTokens.IsName(tokens[position + 1]) || tokens[position + 1] == "*"))
        {
            name.AddRange(tokens.GetRange(position, 2));
            position += 2;
        }
        // The name of a function, or of a table with a list of columns.
        if (At("(")) return new([.. name, "(", .. ReadAll(ReadGroup()).Tokens, ")"], ValueKind.Unknown);
        var parts = name.Where(part => part != ".").Select(SqlText.Name).ToList();
        if (types.Column(parts) is not { Type: not null } column) return new(name, ValueKind.Unknown, MayBeDate: types.MayBeDate(parts[^1]));
        string type = column.Type.Split('(')[0].Trim().ToLowerInvariant();
        caseSensitive |= column.IsCaseSensitive;
        return new(name, SQLiteExpressionTypes.KindOf(type), type is "decimal" or "numeric" ? column.Scale : null,
            column.MaxLength > 0 ? type.StartsWith('n') ? column.MaxLength / 2 : column.MaxLength : null, type is "char" or "nchar")
        { WholeSeconds = type is "date" or "smalldatetime", InBytes = type is "char" or "varchar", IsStored = types.IsStored(column), IsName = true, Type = type };
    }

    private Value ReadCase()
    {
        int depth = 0, end = position;
        for (; end < tokens.Count; end++)
        {
            if (tokens[end].Equals("CASE", StringComparison.OrdinalIgnoreCase)) depth++;
            else if (tokens[end].Equals("END", StringComparison.OrdinalIgnoreCase) && --depth == 0) break;
        }
        if (end == tokens.Count) throw new NotSupportedException("Unsupported CASE expression.");
        // Each part starts with its keyword: CASE, WHEN, THEN or ELSE.
        var parts = new List<(string Keyword, List<string> Tokens)>();
        int nested = 0;
        for (; position < end; position++)
        {
            string word = tokens[position].ToUpperInvariant();
            if (word is ")" or "END") nested--;
            if (nested == 0 && word is "WHEN" or "THEN" or "ELSE" || parts.Count == 0) parts.Add((word, []));
            else parts[^1].Tokens.Add(tokens[position]);
            if (word == "(" || word == "CASE" && parts.Count > 0 && parts[^1].Tokens.Count > 0) nested++;
        }
        position++;
        var values = parts.Select(part => ReadAll(part.Tokens)).ToList();
        // CASE value WHEN other compares them.
        if (parts[0].Tokens.Count > 0)
        {
            var compared = parts.Select((part, index) => index == 0 || part.Keyword == "WHEN" ? index : -1).Where(index => index >= 0).ToList();
            var matched = MatchCompared(compared.Select(index => values[index]).ToList());
            for (int i = 0; i < compared.Count; i++) values[compared[i]] = matched[i];
            values[0] = WithCollation(values[0], matched[^1]);
        }
        var results = parts.Select((part, index) => part.Keyword is "THEN" or "ELSE" ? index : -1).Where(index => index >= 0).ToList();
        var kind = Match(values, results);
        var sql = new List<string>();
        for (int i = 0; i < parts.Count; i++) { sql.Add(parts[i].Keyword); sql.AddRange(values[i].Tokens); }
        return new([.. sql, "END"], kind);
    }

    /// <summary>Finds the kind that several alternatives have together. Constants become dates if another value is a date.</summary>
    private static ValueKind Match(List<Value> values, IReadOnlyList<int> alternatives)
    {
        if (alternatives.Any(index => values[index].IsDate))
        {
            foreach (int index in alternatives)
                if (values[index].Kind is ValueKind.Text or ValueKind.Integer) values[index] = ToDate(values[index]);
        }
        else if (alternatives.Any(index => values[index].IsNumber))
        {
            bool integers = alternatives.All(index => values[index].Kind is not (ValueKind.Decimal or ValueKind.Money));
            foreach (int index in alternatives)
                if (values[index].Kind == ValueKind.Text) values[index] = ToNumber(values[index], integers);
        }
        var kinds = alternatives.Select(index => values[index].Kind).Where(kind => kind != ValueKind.Null).Distinct().ToList();
        return kinds.Count switch
        {
            0 => ValueKind.Null,
            1 => kinds[0],
            _ when kinds.All(kind => kind is ValueKind.Bit or ValueKind.Integer or ValueKind.Decimal or ValueKind.Money)
                => kinds.Contains(ValueKind.Decimal) ? ValueKind.Decimal : kinds.Contains(ValueKind.Money) ? ValueKind.Money : ValueKind.Integer,
            2 when kinds.All(kind => kind is ValueKind.DateTime or ValueKind.Date) => ValueKind.DateTime,
            _ => ValueKind.Unknown
        };
    }

    /// <summary>A text constant that is used where a number is expected. Empty text is 0.</summary>
    private static Value ToNumber(Value value, bool integer)
    {
        string? text = value.Constant?.Trim();
        if (integer && text == "") return new("0", ValueKind.Integer);
        if (text == null || !Regex.IsMatch(text, integer ? @"^-?\d{1,9}$" : @"^-?\d{1,9}(?:\.\d+)?$"))
            throw new NotSupportedException("Numbers and text are mixed: " + value.Sql);
        int point = text.IndexOf('.');
        return new([text], point < 0 ? ValueKind.Integer : ValueKind.Decimal, point < 0 ? null : text.Length - point - 1);
    }

    // The tokens between a pair of parentheses.
    private List<string> ReadGroup()
    {
        int depth = 0, start = position;
        for (; position < tokens.Count; position++)
        {
            if (tokens[position] == "(") depth++;
            else if (tokens[position] == ")" && --depth == 0) return tokens.GetRange(start + 1, position++ - start - 1);
        }
        throw new NotSupportedException("Unbalanced function parentheses.");
    }

    private List<List<string>> ReadArguments()
    {
        var arguments = new List<List<string>> { new() };
        int depth = 0;
        foreach (string token in ReadGroup())
        {
            if (token == "," && depth == 0) { arguments.Add(new()); continue; }
            if (token == "(") depth++;
            if (token == ")") depth--;
            arguments[^1].Add(token);
        }
        return arguments;
    }

    /// <summary>Finds the columns of a subquery, or returns null if they are not known.</summary>
    internal static List<Column>? Describe(List<string> query, SQLiteExpressionTypes outer)
    {
        try
        {
            query = [.. query];
            SQLiteViewMigration.ConvertTop(query);
            List<Column>? columns = null;
            for (int start = 0; start < query.Count;)
            {
                if (!query[start].Equals("SELECT", StringComparison.OrdinalIgnoreCase)) return null;
                var branch = SQLiteExpressionTypes.Branch(query, start);
                var found = DescribeBranch(branch, new(outer, branch));
                if (found == null || columns != null && columns.Count != found.Count) return null;
                columns = columns == null ? found : columns.Zip(found, Combine).ToList();
                start += branch.Count + 1;
                if (start < query.Count && query[start].Equals("ALL", StringComparison.OrdinalIgnoreCase)) start++;
            }
            return columns;
        }
        // The same reason is reported when the subquery itself is converted.
        catch (NotSupportedException) { return null; }
    }

    private static List<Column>? DescribeBranch(List<string> branch, SQLiteExpressionTypes types)
    {
        int start = 1, depth = 0;
        while (start < branch.Count && branch[start].ToUpperInvariant() is "DISTINCT" or "ALL") start++;
        var items = new List<List<string>> { new() };
        foreach (string token in branch.Skip(start))
        {
            if (depth == 0 && ListEnds.Contains(token)) break;
            if (depth == 0 && token == ",") { items.Add(new()); continue; }
            if (token == "(") depth++;
            if (token == ")") depth--;
            items[^1].Add(token);
        }
        var columns = new List<Column>();
        foreach (var item in items)
        {
            if (item.Count == 0) return null;
            if (item[^1] == "*")
            {
                if (item.Count is not (1 or 3) || types.All(item.Count == 1 ? null : SqlText.Name(item[0])) is not { } all) return null;
                columns.AddRange(all);
                continue;
            }
            string? name = null;
            var expression = item;
            bool IsAlias(string token) => SqlTokens.IsName(token) || SqlTokens.IsText(token);
            if (item.Count > 2 && item[1] == "=" && IsAlias(item[0])) (name, expression) = (item[0], item.Skip(2).ToList());
            else if (item.Count > 2 && item[^2].Equals("AS", StringComparison.OrdinalIgnoreCase)) (name, expression) = (item[^1], item.Take(item.Count - 2).ToList());
            else if (item.Count > 1 && IsAlias(item[^1]) && (item[^2] == ")" || IsAlias(item[^2]) || SqlTokens.IsNumber(item[^2]) || SqlTokens.IsVariable(item[^2]) ||
                item[^2].ToUpperInvariant() is "END" or "NULL")) (name, expression) = (item[^1], item.Take(item.Count - 1).ToList());
            else if (SqlTokens.IsName(item[^1])) name = item[^1];
            var conversion = new SQLiteExpressionConversion(types);
            var value = conversion.ReadAll(expression);
            name = name == null ? "" : SqlTokens.IsText(name) ? name[1..^1] : SqlText.Name(name);
            if (value.MayBeDate) types.AddDateColumn(name);
            columns.Add(new Column
            {
                Name = name,
                Type = value.Kind switch
                {
                    ValueKind.Bit => "bit", ValueKind.Integer => "bigint", ValueKind.Money => "money", ValueKind.Date => "date",
                    ValueKind.Decimal => value.Scale == null ? "float" : "decimal",
                    ValueKind.Text => (value.InBytes ? "" : "n") + (value.Padded ? "char" : "varchar"),
                    ValueKind.DateTime => value.WholeSeconds ? "smalldatetime" : "datetime",
                    ValueKind.Other => value.Type ?? "sql_variant",
                    _ => null
                },
                Scale = value.Scale,
                IsCaseSensitive = conversion.caseSensitive,
                MaxLength = (value.InBytes ? 1 : 2) * (value.MaxLength ?? value.Constant?.Length ?? 0)
            });
        }
        return columns;
    }

    // The column of a UNION. Its name comes from the first query.
    private static Column Combine(Column first, Column second)
    {
        var (one, two) = (SQLiteExpressionTypes.KindOf(first.Type), SQLiteExpressionTypes.KindOf(second.Type));
        bool numbers = one is ValueKind.Bit or ValueKind.Integer or ValueKind.Decimal or ValueKind.Money && two is ValueKind.Bit or ValueKind.Integer or ValueKind.Decimal or ValueKind.Money;
        bool dates = one is ValueKind.Date or ValueKind.DateTime && two is ValueKind.Date or ValueKind.DateTime;
        return new Column
        {
            Name = first.Name,
            Type = first.Type == second.Type && first.Scale == second.Scale && (first.Type is not ("nchar" or "char") || first.MaxLength == second.MaxLength) ? first.Type
                : numbers ? one == ValueKind.Decimal || two == ValueKind.Decimal ? "float" : one == ValueKind.Money || two == ValueKind.Money ? "money" : "bigint"
                : dates ? "datetime" : one == ValueKind.Text && two == ValueKind.Text ? "nvarchar" : null,
            Scale = first.Scale == second.Scale ? first.Scale : null,
            IsCaseSensitive = first.IsCaseSensitive || second.IsCaseSensitive,
            MaxLength = first.MaxLength <= 0 || second.MaxLength <= 0 ? 0 : Math.Max(first.MaxLength, second.MaxLength)
        };
    }
}
