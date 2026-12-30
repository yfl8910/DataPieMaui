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
        bool enclosed = reader.Take("(");
        while (reader.AtVariable)
        {
            ReadParameter(reader, metadata);
            if (!reader.Take(",")) break;
        }
        if (enclosed && !reader.Take(")")) throw new NotSupportedException("Unsupported parameter list.");
        SkipOptions(reader);
        if (!reader.Take("AS")) throw new NotSupportedException("Unsupported parameter or procedure option: " + reader.Next());
        return tokens.Skip(reader.Position).ToList();
    }

    // These options only matter to SQL Server: they concern query plans, permissions and replication.
    private static void SkipOptions(TokenReader reader)
    {
        if (reader.Take("WITH"))
            do
            {
                if (reader.Take("EXECUTE") || reader.Take("EXEC"))
                {
                    if (reader.Take("AS")) reader.Next();
                }
                else if (!reader.Take("RECOMPILE") && !reader.Take("ENCRYPTION"))
                    throw new NotSupportedException("Unsupported procedure option: " + reader.Next());
            } while (reader.Take(","));
        if (reader.Take("FOR") && !reader.Take("REPLICATION")) throw new NotSupportedException("Unsupported procedure option: " + reader.Next());
    }

    private static void ReadParameter(TokenReader reader, Metadata metadata)
    {
        var parameter = new Parameter { Name = reader.Next() };
        reader.Take("AS");
        parameter.SqlType = reader.Next();
        parameter.Type = ParameterType(parameter.SqlType);
        parameter.Size = ReadSize(reader, "Unsupported parameter type specification.", "Invalid parameter type.");
        if (reader.Take("=")) SetDefault(parameter, reader.Next(), reader, "Only literal parameter defaults are supported.");
        if (Find(metadata.Parameters, parameter.Name) != null) throw new NotSupportedException("Duplicate parameter.");
        if (parameter.HasDefault) CheckDefault(parameter, "default value");
        if (reader.Take("OUTPUT") || reader.Take("OUT"))
            metadata.Warnings.Add($"Output parameter {parameter.Name} is unavailable; statements using it are skipped.");
        else metadata.Parameters.Add(parameter);
    }

    /// <summary>Reads the DECLARE statements at the start of the body and removes them from it.</summary>
    private static void ReadLocals(List<string> body, Variables variables)
    {
        var reader = new TokenReader(body, "Incomplete DECLARE.");
        while (true)
        {
            while (reader.Take(";")) { }
            if (!reader.Take("DECLARE")) break;
            do variables.Add(ReadLocal(reader, variables));
            while (reader.Take(","));
        }
        body.RemoveRange(0, reader.Position);
    }

    // A declaration that cannot be read adds no variables.
    private static void ReadDeclare(List<string> statement, Variables variables)
    {
        var locals = variables.Metadata.Locals;
        int declared = locals.Count;
        try
        {
            var declaration = new List<string>(statement);
            ReadLocals(declaration, variables);
            if (declaration.Count != 0) throw new NotSupportedException("Unsupported local initializer expression.");
        }
        catch (NotSupportedException)
        {
            locals.RemoveRange(declared, locals.Count - declared);
            throw;
        }
    }

    private static Parameter ReadLocal(TokenReader reader, Variables variables)
    {
        string name = reader.Next();
        if (!Regex.IsMatch(name, @"^@[\p{L}_][\p{L}\p{N}_]*$") || Find(variables.All, name) != null)
            throw new NotSupportedException($"Invalid or duplicate local variable: {name}");
        reader.Take("AS");
        string type = reader.Next();
        var local = new Parameter { Name = name, Type = ParameterType(type), SqlType = type, HasDefault = true };
        local.Size = ReadSize(reader, "Unsupported local variable type.", "Invalid local variable type.");
        if (reader.Take("=")) ReadValue(reader, local, variables);
        return local;
    }

    // Reads a value, to which integers can be added.
    private static void ReadValue(TokenReader reader, Parameter local, Variables variables)
    {
        ReadInitializer(reader, local, variables);
        while (reader.At("+") || reader.At("-"))
        {
            if (!IsNumeric(local.Type)) throw new NotSupportedException("Initializer arithmetic requires a numeric type.");
            string operation = reader.Next();
            if (!long.TryParse(reader.Next(), NumberStyles.None, CultureInfo.InvariantCulture, out long amount))
                throw new NotSupportedException("Initializer offsets must be integer constants.");
            try { local.Offset = checked(local.Offset + (operation == "-" ? -amount : amount)); }
            catch (OverflowException ex) { throw new NotSupportedException("Initializer offset overflow.", ex); }
        }
    }

    // The value is a date function, an earlier variable or a literal.
    private static void ReadInitializer(TokenReader reader, Parameter local, Variables variables)
    {
        string value = reader.Next();
        string function = value.ToUpperInvariant();
        if (function is "GETDATE" or "YEAR" or "MONTH" or "DAY")
        {
            bool now = function == "GETDATE";
            bool complete = reader.Take("(") && (now || reader.Take("GETDATE") && reader.Take("(") && reader.Take(")")) && reader.Take(")");
            if (!complete) throw new NotSupportedException("Only GETDATE() and YEAR/MONTH/DAY(GETDATE()) initializers are supported.");
            string type = local.SqlType!.ToUpperInvariant();
            if (now ? type is not ("DATETIME" or "DATETIME2") : type is not ("INT" or "INTEGER" or "BIGINT"))
                throw new NotSupportedException("Date initializers require datetime/datetime2; date parts require int/bigint.");
            local.Initializer = function;
        }
        else if (IsVariable(value))
        {
            var source = variables.FindAvailable(value);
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

    // Reads the size of a type, such as (50), (18, 2) or (MAX). Null if there is none.
    private static string? ReadSize(TokenReader reader, string unsupported, string invalid)
    {
        if (!reader.Take("(")) return null;
        string text = "(";
        while (!reader.AtEnd && !reader.At(")"))
        {
            string size = reader.Next();
            if (size != "," && !size.Equals("MAX", StringComparison.OrdinalIgnoreCase) && !int.TryParse(size, out _))
                throw new NotSupportedException(unsupported);
            text += size;
        }
        if (!reader.Take(")")) throw new NotSupportedException(invalid);
        return text + ")";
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
        string? value = parameter.DefaultValue;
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
        "int" or "integer" or "smallint" or "tinyint" or "bigint" => DbType.Int64,
        "decimal" or "numeric" or "money" or "smallmoney" => DbType.Decimal,
        "float" or "real" or "double" => DbType.Double,
        "bit" or "boolean" => DbType.Boolean,
        "varchar" or "nvarchar" or "char" or "nchar" or "text" or "ntext" => DbType.String,
        "date" or "datetime" or "datetime2" or "smalldatetime" => DbType.DateTime,
        "uniqueidentifier" => DbType.Guid,
        "binary" or "varbinary" or "blob" => DbType.Binary,
        _ => throw new NotSupportedException($"Unsupported parameter type: {type}")
    };

    private static Parameter? Find(IEnumerable<Parameter> variables, string name)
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
