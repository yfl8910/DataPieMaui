using System.Data.SQLite;
using System.Text;

// Runs all checks, or only those given as arguments: a group from the list below, or part of the names of single checks.
// --localdb runs the checks for SQL Server in LocalDB.
Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
string root = Path.Combine(Path.GetTempPath(), "DataPieMauiTests-" + Guid.NewGuid().ToString("N"));
string[] filters = args.Where(arg => !arg.StartsWith("--")).ToArray();
if (args.Contains("--localdb")) TestServer.UseLocalDb();
bool wholeGroup = true;
int passed = 0;

(string Name, Func<Task> Run)[] groups =
[
    ("Schema", () => SchemaChecks.Run(root, Test)),
    ("ResultSnapshot", () => ResultSnapshotChecks.Run(root, Test)),
    ("DataTransfer", () => DataTransferChecks.Run(root, Test)),
    ("Connection", () => ConnectionChecks.Run(root, Test)),
    ("Conversion", () => ConversionChecks.Run(root, Test)),
    ("ProcedureRoundTrip", () => ProcedureRoundTripChecks.Run(Test)),
    ("SqlCipher", () => SqlCipherChecks.Run(root, Test)),
    ("DefinitionEdit", () => DefinitionEditChecks.Run(Test)),
    ("NewDefinition", () => NewDefinitionChecks.Run(root, Test)),
    ("DialogLifecycle", () => DialogLifecycleChecks.Run(Test)),
    ("ProcedureExecution", () => ProcedureExecutionChecks.Run(root, Test)),
    ("SQLiteDefinitionEdit", () => SQLiteDefinitionEditChecks.Run(root, Test)),
    ("TableStructure", () => TableStructureChecks.Run(root, Test)),
    ("SqlProtection", () => SqlProtectionChecks.Run(root, Test, new TableStructureChecks.NoDesktop())),
    ("Export", () => ExportChecks.Run(root, Test)),
    ("Workflow", () => WorkflowChecks.Run(root, Test)),
    ("GoScript", () => GoScriptChecks.Run(Test)),
    ("CancelTransfer", () => CancelTransferChecks.Run(root, Test)),
    ("SqlEditor", () => SqlEditorChecks.Run(root, Test)),
    ("SqlDraft", () => SqlDraftChecks.Run(root, Test)),
    ("MultiResult", () => MultiResultChecks.Run(root, Test)),
    ("DatabaseFile", () => DatabaseFileChecks.Run(root, Test)),
    ("BatchedChange", () => BatchedChangeChecks.Run(root, Test)),
    ("ServerTools", () => ServerToolsChecks.Run(root, Test)),
    ("SavedSql", () => SavedSqlChecks.Run(root, Test)),
    ("Message", () => MessageChecks.Run(root, Test)),
    ("SQLiteImport", () => SQLiteImportChecks.Run(root, Test)),
    ("SqlFormatting", () => SqlFormattingChecks.Run(Test)),
    ("QueryResults", () => QueryResultsChecks.Run(Test)),
    ("TableEditor", () => TableEditorChecks.Run(root, Test)),
    ("SqlServerScript", () => SqlServerScriptChecks.Run(root, Test)),
    ("SqlServerValue", () => SqlServerValueChecks.Run(root, Test)),
    ("UnifiedAdvancedSearch", () => UnifiedAdvancedSearchChecks.Run(root, Test)),
    ("ExcelExporter", () => ExcelExporterChecks.Run(root, Test)),
    ("RoundTrip", () => RoundTripChecks.Run(root, Test)),
    ("RecordValue", () => RecordValueChecks.Run(root, Test)),
    ("DateRepair", () => DateRepairChecks.Run(root, Test)),
    ("SearchCondition", () => SearchConditionChecks.Run(root, Test)),
    ("Workspace", () => WorkspaceChecks.Run(root, Test, args.Contains("--render-ui")))
];

async Task Test(string name, Func<Task> test)
{
    if (!wholeGroup && !filters.Any(filter => name.Contains(filter, StringComparison.OrdinalIgnoreCase))) return;
    await test();
    Console.WriteLine("PASS " + name);
    passed++;
}

Directory.CreateDirectory(root);
try
{
    var selected = groups.Where(group => filters.Contains(group.Name, StringComparer.OrdinalIgnoreCase)).ToArray();
    wholeGroup = filters.Length == 0 || selected.Length > 0;
    foreach (var group in selected.Length > 0 ? selected : groups) await group.Run();
    if (passed == 0 && filters.Length > 0)
    {
        Console.Error.WriteLine("No check matches. Groups: " + string.Join(", ", groups.Select(group => group.Name)));
        return 1;
    }
    Console.WriteLine($"{passed} regression checks passed.");
    // The names of skipped checks are not known, so this says nothing about single ones.
    if (wholeGroup && TestServer.SkippedText is { } skipped) Console.WriteLine(skipped);
    return 0;
}
catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
finally
{
    SQLiteConnection.ClearAllPools();
    Directory.Delete(root, recursive: true);
}
