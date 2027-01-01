using System.Data.Common;
using DataPie.SQLite.Procedures;
using static ValueChecks;

internal static class ResultChecks
{
    internal static void RunAll(DbConnection db)
    {
        var amount = SQLiteProcedure.Parse("@n DECIMAL(5,2) AS SELECT @n;");
        Same(-1.26m, amount.ExecuteScalar<decimal>(db, new { n = -1.255m }));
        Same(999.99m, amount.ExecuteScalar<decimal>(db, new { n = "999.994" }));
        foreach (decimal n in new[] { -999.995m, 999.995m, 12345.67m })
            Same("DP2003", Throws<InvalidInputException>(() => amount.ExecuteResult(db, new { n })).Code);
        foreach (string size in new[] { "(0)", "(4,5)", "(39,1)", "(MAX)", "(5,)" })
            Throws<InvalidInputException>(() => SQLiteProcedure.Parse($"@n NUMERIC{size} AS SELECT @n;"));
        Same("DP2001", Throws<InvalidInputException>(() => amount.ExecuteResult(db)).Code);
        Same("DP2002", Throws<InvalidInputException>(() => amount.ExecuteResult(db, new { n = "abc" })).Code);
        Same("DP1002", Throws<InvalidInputException>(() => SQLiteProcedure.Parse("AS SELECT @unknown;")).Code);
        foreach (object n in new object[] { "1e9999", double.NaN, double.PositiveInfinity })
            Same("DP2002", Throws<InvalidInputException>(() => SQLiteProcedure.Parse("@n REAL AS SELECT @n;").ExecuteResult(db, new { n })).Code);
        Same(0.01m, SQLiteProcedure.Parse("@n NUMERIC(2,2) OUTPUT AS SET @n = 0.005;").ExecuteResult(db).OutputParameters["n"]);
        Same("DP2003", Throws<InvalidInputException>(() => SQLiteProcedure.Parse("AS DECLARE @n NUMERIC(2,2) = 1; SELECT @n;").Execute(db)).Code);
        Run(db, "CREATE TABLE ResultLog(n INTEGER)");
        SQLiteProcedures.Create(db, "Totals", """
            @n INT, @sum DECIMAL(5,2) OUTPUT, @label TEXT = 'ok' OUT AS
            INSERT INTO ResultLog VALUES (@n);
            SET @sum = @n + 0.125;
            SELECT @sum;
            SELECT @label;
            IF @n > 0;
              RETURN @n + 1;
            END IF;
            SET @label = NULL;
            RETURN;
            """);
        var saved = SQLiteProcedures.Load(db, "Totals");
        Same(true, saved.Parameters[1].IsOutput);
        var result = SQLiteProcedures.Execute(db, "Totals", new { n = 2 });
        Same(1, result.RowsAffected);
        Same(2, result.ResultSetCount);
        Same(3, result.ReturnCode);
        Same(true, result.HasReturnCode);
        Same(2.13m, result.OutputParameters["SUM"]);
        Same("ok", result.OutputParameters["label"]);
        var next = saved.ExecuteResult(db, new { n = 0 });
        Same(false, next.HasReturnCode);
        Same(null, next.OutputParameters["label"]);
        Same("ok", result.OutputParameters["label"]);
        Same(3.13m, SQLiteProcedures.ExecuteScalar<decimal>(db, "Totals", new { n = 3 }));
        Same(null, SQLiteProcedure.Parse("AS SELECT NULL; SELECT 5;").ExecuteScalar<int?>(db));
        Same(new DateOnly(2026, 12, 31), SQLiteProcedure.Parse("AS SELECT '2026-12-31';").ExecuteScalar<DateOnly>(db));
        var guid = Guid.NewGuid();
        Same(guid, SQLiteProcedure.Parse("@g UNIQUEIDENTIFIER AS SELECT @g;").ExecuteScalar<Guid>(db, new { g = guid }));
        foreach (string value in new[] { "1.5", "-1.5", "2147483648" })
            Same("DP2002", Throws<InvalidInputException>(() => SQLiteProcedure.Parse($"AS SELECT {value};").ExecuteScalar<int>(db)).Code);
        Same(9999999999999999L, SQLiteProcedure.Parse("AS SELECT 9999999999999999;").ExecuteScalar<long>(db));
        Same(null, SQLiteProcedure.Parse("AS SELECT 1 WHERE 0; SELECT 5;").ExecuteScalar<int?>(db));
        var error = Throws<InvalidInputException>(() => saved.ExecuteResult(db, new { n = 1000 }));
        Same("DP2003", error.Code);
        Same("Totals", error.ProcedureName);
        Same(3, error.LineNumber);
        Same(2, error.StatementIndex);
        var scalarError = Throws<InvalidInputException>(() =>
            SQLiteProcedure.Parse("AS INSERT INTO ResultLog VALUES(9); SELECT 'bad';").ExecuteScalar<int>(db));
        Same("DP2002", scalarError.Code);
        Same(2, scalarError.StatementIndex);
        foreach (string expression in new[] { "NULL", "1.25", "2147483648", "'bad'" })
            Throws<InvalidInputException>(() => SQLiteProcedure.Parse($"AS INSERT INTO ResultLog VALUES(9); RETURN {expression};").Execute(db));
        Same("3", Scalar(db, "SELECT COUNT(*) FROM ResultLog"));
        using (var tx = db.BeginTransaction())
        {
            saved.ExecuteResult(db, new { n = 5 }, transaction: tx);
            using var cancel = new CancellationTokenSource();
            Throws<OperationCanceledException>(() => saved.ExecuteResult(db, new { n = 6 }, _ => cancel.Cancel(), tx, cancel.Token));
            Throws<InvalidOperationException>(() => saved.ExecuteResult(db, new { n = 7 }, _ => throw new InvalidOperationException(), tx));
            Same(8.13m, SQLiteProcedures.ExecuteScalar<decimal>(db, "Totals", new { n = 8 }, tx));
            tx.Commit();
        }
        Same("2,0,3,5,8", Scalar(db, "SELECT group_concat(n) FROM ResultLog"));
        var nonzero = SQLiteProcedure.Parse("AS INSERT INTO ResultLog VALUES(11); RETURN 7; INSERT INTO ResultLog VALUES(12);").ExecuteResult(db);
        Same(7, nonzero.ReturnCode);
        Same("11", Scalar(db, "SELECT MAX(n) FROM ResultLog"));
    }
}
