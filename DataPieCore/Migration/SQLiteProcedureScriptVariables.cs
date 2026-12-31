using static DataPie.SQLite.Procedures.ProcedureRuntime;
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
}
