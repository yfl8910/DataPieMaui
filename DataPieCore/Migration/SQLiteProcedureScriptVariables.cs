using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace DataPieCore;

/// <summary>Reads the parameters and local variables of a SQL Server procedure.</summary>
internal static partial class SQLiteProcedureScripts
{
    /// <summary>Reads CREATE PROCEDURE, its name and its parameters. Returns the tokens after AS.</summary>
    private static List<string> ReadDeclaration(List<string> tokens, Metadata metadata)
    {
        var reader = new TokenReader(tokens, "Incomplete procedure definition.");
        if (reader.Take("CREATE"))
        {
            if (reader.Take("OR") && !reader.Take("ALTER")) throw new NotSupportedException("Unsupported procedure declaration.");
        }
        else if (!reader.Take("ALTER")) throw new NotSupportedException("Expected CREATE or ALTER PROCEDURE.");
        if (!reader.Take("PROCEDURE") && !reader.Take("PROC")) throw new NotSupportedException("Expected PROCEDURE.");
        reader.Next();
        if (reader.Take(".")) reader.Next();
        while (reader.AtVariable)
        {
            ReadParameter(reader, metadata);
            if (!reader.Take(",")) break;
        }
        if (!reader.Take("AS")) throw new NotSupportedException("Output/table parameters and procedure options are not supported.");
        return tokens.Skip(reader.Position).ToList();
    }

    private static void ReadParameter(TokenReader reader, Metadata metadata)
    {
        var parameter = new Parameter { Name = reader.Next() };
        reader.Take("AS");
        parameter.Type = ParameterType(reader.Next());
        SkipSize(reader, "Unsupported parameter type specification.", "Invalid parameter type.");
        if (reader.Take("=")) SetDefault(parameter, reader.Next(), reader, "Only literal parameter defaults are supported.");
        if (Find(metadata.Parameters, parameter.Name) != null) throw new NotSupportedException("Duplicate parameter.");
        if (parameter.HasDefault) CheckDefault(parameter, "default value");
        if (reader.Take("OUTPUT") || reader.Take("OUT"))
            metadata.Warnings.Add($"Output parameter {parameter.Name} is unavailable; statements using it are skipped.");
        else metadata.Parameters.Add(parameter);
    }

    /// <summary>Reads the DECLARE statements at the start of the body and removes them from it.</summary>
    private static void ReadLocals(List<string> body, Metadata metadata)
    {
        var reader = new TokenReader(body, "Incomplete DECLARE.");
        while (true)
        {
            while (reader.Take(";")) { }
            if (!reader.Take("DECLARE")) break;
            do metadata.Locals.Add(ReadLocal(reader, metadata.Parameters.Concat(metadata.Locals).ToList()));
            while (reader.Take(","));
        }
        body.RemoveRange(0, reader.Position);
    }

    // Works on copies, so a declaration that cannot be read adds no variables.
    private static void ReadDeclare(List<string> statement, Metadata metadata)
    {
        var locals = new Metadata { Parameters = metadata.Parameters, Locals = new List<Parameter>(metadata.Locals) };
        var declaration = new List<string>(statement);
        ReadLocals(declaration, locals);
        if (declaration.Count != 0) throw new NotSupportedException("Unsupported local initializer expression.");
        metadata.Locals = locals.Locals;
    }

    private static Parameter ReadLocal(TokenReader reader, List<Parameter> declared)
    {
        string name = reader.Next();
        if (!Regex.IsMatch(name, @"^@[\p{L}_][\p{L}\p{N}_]*$") || Find(declared, name) != null)
            throw new NotSupportedException($"Invalid or duplicate local variable: {name}");
        reader.Take("AS");
        string type = reader.Next();
        var local = new Parameter { Name = name, Type = ParameterType(type), HasDefault = true };
        SkipSize(reader, "Unsupported local variable type.", "Invalid local variable type.");
        if (reader.Take("=")) ReadInitializer(reader, local, type.ToUpperInvariant(), declared);
        while (reader.At("+") || reader.At("-"))
        {
            if (!IsNumeric(local.Type)) throw new NotSupportedException("Initializer arithmetic requires a numeric type.");
            string operation = reader.Next();
            if (!long.TryParse(reader.Next(), NumberStyles.None, CultureInfo.InvariantCulture, out long amount))
                throw new NotSupportedException("Initializer offsets must be integer constants.");
            try { local.Offset = checked(local.Offset + (operation == "-" ? -amount : amount)); }
            catch (OverflowException ex) { throw new NotSupportedException("Initializer offset overflow.", ex); }
        }
        return local;
    }

    // The value is a date function, an earlier variable or a literal.
    private static void ReadInitializer(TokenReader reader, Parameter local, string type, List<Parameter> declared)
    {
        string value = reader.Next();
        string function = value.ToUpperInvariant();
        if (function is "GETDATE" or "YEAR" or "MONTH" or "DAY")
        {
            bool now = function == "GETDATE";
            bool complete = reader.Take("(") && (now || reader.Take("GETDATE") && reader.Take("(") && reader.Take(")")) && reader.Take(")");
            if (!complete) throw new NotSupportedException("Only GETDATE() and YEAR/MONTH/DAY(GETDATE()) initializers are supported.");
            if (now ? type is not ("DATETIME" or "DATETIME2") : type is not ("INT" or "BIGINT"))
                throw new NotSupportedException("Date initializers require datetime/datetime2; date parts require int/bigint.");
            local.Initializer = function;
        }
        else if (IsVariable(value))
        {
            var source = Find(declared, value);
            if (source == null || !IsNumeric(source.Type) || source.Type != local.Type)
                throw new NotSupportedException("Local initializer requires a previously declared numeric variable of the same type.");
            local.SourceVariable = source.Name;
        }
        else
        {
            SetDefault(local, value, reader, "Local initializers must be literals or supported date functions.");
            CheckDefault(local, "initializer");
        }
    }

    // Skips the size of a type, such as (50), (18, 2) or (MAX).
    private static void SkipSize(TokenReader reader, string unsupported, string invalid)
    {
        if (!reader.Take("(")) return;
        while (!reader.AtEnd && !reader.At(")"))
        {
            string size = reader.Next();
            if (size != "," && !size.Equals("MAX", StringComparison.OrdinalIgnoreCase) && !int.TryParse(size, out _))
                throw new NotSupportedException(unsupported);
        }
        if (!reader.Take(")")) throw new NotSupportedException(invalid);
    }

    private static void SetDefault(Parameter parameter, string value, TokenReader reader, string unsupported)
    {
        if (value == "-" || value == "+") value += reader.Next();
        parameter.HasDefault = true;
        if (value.Equals("NULL", StringComparison.OrdinalIgnoreCase)) parameter.DefaultValue = null;
        else if (value.StartsWith("'") && value.EndsWith("'"))
            parameter.DefaultValue = value.Substring(1, value.Length - 2).Replace("''", "'");
        else if (decimal.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
            parameter.DefaultValue = value;
        else throw new NotSupportedException(unsupported);
    }

    private static void CheckDefault(Parameter parameter, string kind)
    {
        try { DefaultValue(parameter); }
        catch (Exception ex) when (ex is FormatException || ex is OverflowException)
        {
            throw new NotSupportedException($"Unsupported {kind} for {parameter.Name}.", ex);
        }
    }

    private static object DefaultValue(Parameter parameter)
    {
        string value = parameter.DefaultValue;
        if (value == null) return DBNull.Value;
        return parameter.Type switch
        {
            DbType.Int64 => long.Parse(value, CultureInfo.InvariantCulture),
            DbType.Decimal => decimal.Parse(value, CultureInfo.InvariantCulture),
            DbType.Double => double.Parse(value, CultureInfo.InvariantCulture),
            DbType.Boolean => decimal.Parse(value, CultureInfo.InvariantCulture) != 0,
            DbType.DateTime => DateTime.Parse(value, CultureInfo.InvariantCulture),
            DbType.Guid => Guid.Parse(value),
            _ => value
        };
    }

    private static DbType ParameterType(string type) => type.ToLowerInvariant() switch
    {
        "int" or "smallint" or "tinyint" or "bigint" => DbType.Int64,
        "decimal" or "numeric" or "money" or "smallmoney" => DbType.Decimal,
        "float" or "real" => DbType.Double,
        "bit" => DbType.Boolean,
        "varchar" or "nvarchar" or "char" or "nchar" or "text" or "ntext" => DbType.String,
        "date" or "datetime" or "datetime2" or "smalldatetime" => DbType.DateTime,
        "uniqueidentifier" => DbType.Guid,
        "binary" or "varbinary" => DbType.Binary,
        _ => throw new NotSupportedException($"Unsupported parameter type: {type}")
    };

    private static Parameter Find(IEnumerable<Parameter> variables, string name)
        => variables.FirstOrDefault(item => item.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    private static bool IsNumeric(DbType type) => type is DbType.Int64 or DbType.Decimal or DbType.Double;

    /// <summary>Reads tokens one after another.</summary>
    private sealed class TokenReader(List<string> tokens, string incomplete)
    {
        public int Position { get; private set; }
        public bool AtEnd => Position >= tokens.Count;
        public bool AtVariable => !AtEnd && IsVariable(tokens[Position]);

        public bool At(string word) => !AtEnd && tokens[Position].Equals(word, StringComparison.OrdinalIgnoreCase);

        /// <summary>Moves on if the next token is this word.</summary>
        public bool Take(string word)
        {
            if (!At(word)) return false;
            Position++;
            return true;
        }

        public string Next() => AtEnd ? throw new NotSupportedException(incomplete) : tokens[Position++];
    }
}
