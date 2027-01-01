using DataPie.SQLite.Procedures;
using Microsoft.Data.Sqlite;

using var db = new SqliteConnection("Data Source=:memory:");
db.Open();
SQLiteProcedures.Create(db, "Quote", """
    @quantity INT, @cents INT, @total INT OUTPUT AS
    IF @quantity < 0;
        RAISE 'Negative quantity';
    END IF;
    SET @total = @quantity * @cents;
    SELECT @total;
    RETURN 0;
    """);
var input = new { quantity = 3, cents = 125 };
var quote = SQLiteProcedures.Execute(db, "Quote", input);
var cents = SQLiteProcedures.ExecuteScalar<long>(db, "Quote", input);
if (!quote.HasReturnCode || quote.ReturnCode != 0 || !Equals(quote.OutputParameters["total"], 375L) || cents != 375)
    throw new InvalidOperationException("Unexpected quote.");
Console.WriteLine($"Total = {cents} cents. Return code = {quote.ReturnCode}.");
