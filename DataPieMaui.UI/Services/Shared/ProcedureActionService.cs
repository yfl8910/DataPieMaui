using DataPieCore;
using DBUtil;

namespace DataPieMaui.Services.Shared;

public sealed class ProcedureActionService(WorkspaceContext context) : WorkspacePageActions(context)
{
    private DefinitionObject Resolve(DefinitionObject target) => Database.Schema!.DefinitionObjects
        .SingleOrDefault(p => p.Kind == "Procedure" && p.Schema == target.Schema && p.Name == target.Name)
        ?? throw new UserException("The procedure is no longer available. Refresh the schema.", "此存储过程已不存在，请刷新对象列表。");

    public Task RunSingleAsync(DefinitionObject target) => target.HasParameters
        ? RunWithParametersAsync(target) : RunProceduresAsync(new[] { target });

    public Task RunWithParametersAsync(DefinitionObject target) => RunAsync("Load procedure parameters", async watch =>
    {
        // SQLite refuses the changes of a procedure itself, so that one that only reads can run.
        if (Type == DatabaseTypes.SqlServer) Database.EnsureWritable();
        var connection = Database.Connection;
        target = Resolve(target);
        if (connection == null || !target.HasParameters) return;
        bool sqlite = connection.DatabaseType == DatabaseTypes.SQLite;
        var (parameters, skipped) = await Task.Run(() =>
        {
            using var access = DbAccessFactory.Create(connection.ConnectionString, connection.DatabaseType);
            return access is SQLiteDbAccess file
                ? (file.ReadProcedureParameters(target), file.GetProcs().FirstOrDefault(p => p.Name == target.Name)?.ScriptWarning ?? "")
                : (((SqlServerDbAccess)access).ReadProcedureParameters(target), "");
        });
        ProcedureExecutionSession session = null!;
        session = new ProcedureExecutionSession(DatabaseLabel(connection), target, parameters, async (values, cancellation) =>
        {
            if (!ReferenceEquals(connection, Database.Connection)) throw new UserException("Connection changed. Reopen this window.", "数据库连接已变化，请重新打开此窗口。");
            State.SetStatus($"Running procedure {target.DisplayName}…", $"正在运行存储过程 {target.DisplayName}…");
            var output = session.Output;
            return await Task.Run(() =>
            {
                using var access = DbAccessFactory.Create(connection.ConnectionString, connection.DatabaseType);
                return access is SQLiteDbAccess file ? file.ExecuteProcedure(target, parameters, values, cancellation, output)
                    : ((SqlServerDbAccess)access).ExecuteProcedure(target, parameters, values, cancellation, output);
            });
        }) { RollsBack = sqlite, Skipped = skipped, Files = OutputFiles };
        session.BecameIdle += () =>
        {
            if (session.Result != null)
                State.SetStatus($"Procedure {target.DisplayName} completed in {session.ElapsedSeconds:F1} s.",
                    $"存储过程 {target.DisplayName} 已完成，耗时 {session.ElapsedSeconds:F1} 秒。");
            else Context.Notify();
        };
        try { await Dialogs.ShowAsync(session); }
        finally { session.Output.Dispose(); }
        if (session.Result != null) return;
        if (session.Canceled)
            State.SetStatus($"Procedure {target.DisplayName} was canceled. " + (sqlite ? "Nothing was changed." : "Check the database before retrying."),
                $"已取消运行存储过程 {target.DisplayName}，" + (sqlite ? "未修改任何数据。" : "重试前请检查数据库。"));
        else if (session.Error.Length > 0)
            State.SetStatus($"Procedure {target.DisplayName} was not completed. " + (sqlite ? "Nothing was changed." : "Check the database before retrying."),
                $"存储过程 {target.DisplayName} 未完成。" + (sqlite ? "未修改任何数据。" : "重试前请检查数据库。"));
        else
            State.SetStatus("Procedure execution canceled.", "已取消运行存储过程。");
    });

    /// <summary>Finds SQLite procedures that would fail, for example because a table or column is gone. Nothing is run.</summary>
    public Task CheckAsync() => RunAsync("Check procedures", async watch =>
    {
        watch.Start();
        var (count, problems) = await Task.Run(() => { using var access = (SQLiteDbAccess)Database.OpenAccess(); return access.CheckProcedures(); });
        watch.Stop();
        string checkedText = $"{Plural.Of(count, "procedure")} checked", chineseChecked = $"已检查 {count:N0} 个存储过程";
        if (problems.Count == 0) { State.SetStatus(checkedText + ". No problems found.", chineseChecked + "，没有发现问题。"); return; }
        State.SetStatus($"{checkedText}. {Plural.Of(problems.Count, "problem")} found.", $"{chineseChecked}，{problems.Count:N0} 个有问题。");
        const int shown = 20;
        string List(Func<Exception, string> text) => string.Join("\n", problems.Take(shown).Select(problem => $"• {problem.Name}: {text(problem.Error).ReplaceLineEndings(" ")}")) + (problems.Count > shown ? $"\n… (+{problems.Count - shown})" : "");
        await Dialogs.AlertAsync("Check procedures", $"{Plural.Of(problems.Count, "procedure")} of {count:N0} would fail. Correct the definition, or the table or column it uses:\n\n" + List(ex => ex.Message),
            "检查存储过程", $"{count:N0} 个存储过程中有 {problems.Count:N0} 个无法运行，请修改定义，或检查它使用的表和字段：\n\n" + List(ex => ex.Chinese()));
    });

    /// <summary>Lets the user choose a deleted SQLite procedure and saves it again.</summary>
    public Task RestoreDeletedAsync() => RunAsync("Restore a deleted procedure", async watch =>
    {
        Database.EnsureWritable();
        var connection = Database.Connection!;
        SQLiteDbAccess Open() => (SQLiteDbAccess)DbAccessFactory.Create(connection.ConnectionString, connection.DatabaseType);
        var form = new DeletedProceduresForm(await Task.Run(() => { using var access = Open(); return access.ReadDeletedProcedures(); }));
        if (form.Selected == null || !await Dialogs.ShowAsync(form) || !ReferenceEquals(connection, Database.Connection)) return;
        watch.Start();
        string name = form.Selected.Name;
        await Task.Run(() => { using var access = Open(); access.RestoreProcedure(form.Selected); });
        State.SetStatus($"Procedure {name} restored.", $"存储过程 {name} 已找回。");
        await Context.RefreshAfterChangeAsync("Procedure restored", "The procedure was restored", "存储过程已找回");
    });

    /// <summary>Saves the procedures that DataPie 3.1 wrote beside the database in the database itself.</summary>
    public Task SaveFilesAsync() => RunAsync("Save procedures in the database", async watch =>
    {
        Database.EnsureWritable();
        var connection = Database.Connection!;
        watch.Start();
        var (saved, skipped) = await Task.Run(() =>
        {
            using var access = (SQLiteDbAccess)DbAccessFactory.Create(connection.ConnectionString, connection.DatabaseType);
            return access.SaveProcedureFiles();
        });
        State.SetStatus($"{Plural.Of(saved, "procedure")} saved in the database. The files stay in the folder." + (skipped == 0 ? "" : $" {skipped:N0} skipped, because they were not converted or cannot be read."),
            $"已将 {saved:N0} 个存储过程存入数据库，文件夹中的原文件保留不变。" + (skipped == 0 ? "" : $"跳过 {skipped:N0} 个转换失败或无法读取的文件。"));
        await Context.RefreshAfterChangeAsync("Procedures saved", "The procedures were saved", "存储过程已存入数据库");
    });

    private ProcedureOutputFiles OutputFiles => new(Desktop, () => Context.Form.ExportStyle);

    private static string DatabaseLabel(DatabaseConnectionInfo connection)
    {
        if (connection.DatabaseType == DatabaseTypes.SQLite)
            return Path.GetFileName(new System.Data.SQLite.SQLiteConnectionStringBuilder(connection.ConnectionString).DataSource);
        var builder = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(connection.ConnectionString);
        return builder.DataSource + " / " + builder.InitialCatalog;
    }

    /// <summary>Runs procedures without parameters. For several, the user can change the order first; <paramref name="ordered"/> receives it.</summary>
    public Task RunProceduresAsync(IReadOnlyList<DefinitionObject> targets, Action<IReadOnlyList<DefinitionObject>>? ordered = null) => RunAsync("Run stored procedures", async watch =>
    {
        if (Type == DatabaseTypes.SqlServer) Database.EnsureWritable();
        var selected = targets.Select(Resolve).ToArray();
        if (selected.Any(p => p.HasParameters)) throw new UserException("Use the parameter dialog for procedures with parameters.", "带参数的存储过程请使用“带参数运行”。");
        if (selected.Length == 0) throw new UserException("Select stored procedures.", "请选择存储过程。");
        if (selected.Length > 1)
        {
            var plans = Context.ProcedurePlans;
            var form = new ProcedureRunForm(State.Connection, selected)
            {
                SavePlan = plans.SaveAsync, PlanNames = () => plans.Plans.Select(p => p.Name), PlanName = plans.CurrentPlan?.Name ?? ""
            };
            bool accepted = await Dialogs.ShowAsync(form);
            selected = form.Items.ToArray();
            ordered?.Invoke(selected);
            if (!accepted) return;
        }
        else if (!await Dialogs.ConfirmAsync("Run stored procedures", $"Run {selected[0].DisplayName} in {State.Connection}? It may modify data.", "Run",
            "运行存储过程", $"在 {State.Connection} 中运行 {selected[0].DisplayName} 吗？此过程可能修改数据。", "运行")) return;
        var names = selected.Select(p => Type == DatabaseTypes.SqlServer ? SqlServerDbAccess.QualifiedProcedureName(p) : p.Name).ToArray();
        string displayNames = string.Join(", ", selected.Select(p => p.DisplayName));
        watch.Start();
        bool sqlite = Type == DatabaseTypes.SQLite;
        bool canceled = false;
        var outputs = new List<ProcedureOutput>();
        try
        {
            var outcomes = await Context.Operations.RunCancelableAsync(cancellation =>
            {
                using var access = Database.OpenAccess();
                var scripts = access is SQLiteDbAccess file ? file.GetProcs() : new List<Proc>();
                var results = new List<ProcedureOutcome>();
                foreach (var (name, index) in names.Select((name, index) => (name, index)))
                {
                    if (cancellation.IsCancellationRequested) { canceled = true; break; }
                    if (names.Length > 1) State.SetStatus($"Running {selected[index].DisplayName} ({index + 1} of {names.Length})…", $"正在运行 {selected[index].DisplayName}（{index + 1} / {names.Length}）…");
                    var output = new ProcedureOutput();
                    outputs.Add(output);
                    void Add(ProcedureState state, string details = "", string chineseDetails = "") => results.Add(new(selected[index].DisplayName, state, details, chineseDetails, output));
                    try
                    {
                        access.RunProcedure(name, cancellation, output);
                        if (scripts.FirstOrDefault(p => p.Name == name)?.ScriptWarning is { Length: > 0 } warning)
                            Add(ProcedureState.Partial, "Some statements were left out: " + warning, "已跳过部分语句：" + MigrationMessages.ChineseList(warning));
                        else Add(ProcedureState.Succeeded);
                    }
                    catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
                    {
                        canceled = true;
                        if (sqlite) Add(ProcedureState.Canceled, "Nothing was changed.", "未修改数据。");
                        else Add(ProcedureState.Canceled, "An uncommitted transaction was rolled back; check for changes.", "未提交的事务已撤销，请核对已产生的更改。");
                        break;
                    }
                    catch (Exception ex)
                    {
                        if (sqlite) Add(ProcedureState.Failed, ex.Message.Sentence(".") + " Nothing was changed.", ex.Chinese().Sentence("。") + "未修改数据。");
                        else Add(ProcedureState.Failed, "Check for changes: " + ex.Message, "请核对已产生的更改：" + ex.Chinese());
                        break;
                    }
                }
                return results;
            }, $"Running {displayNames}…", $"正在运行 {displayNames}…", ("Cancel run", "取消运行"));
            watch.Stop();
            string elapsed = $"{watch.Elapsed.TotalSeconds:F1} s";
            string chineseElapsed = $"耗时 {watch.Elapsed.TotalSeconds:F1} 秒";
            bool printed = outcomes.Any(item => item.Output is { IsEmpty: false });
            if (canceled && names.Length == 1 && !printed)
            {
                State.SetStatus(sqlite ? $"Procedure {displayNames} was canceled. Nothing was changed." : $"Procedure {displayNames} was canceled. Check the database before retrying.",
                    sqlite ? $"已取消运行存储过程 {displayNames}，未修改任何数据。" : $"已取消运行存储过程 {displayNames}，重试前请检查数据库。");
                return;
            }
            bool failed = outcomes.Any(item => item.State == ProcedureState.Failed);
            bool warnings = outcomes.Any(item => item.State == ProcedureState.Partial);
            if (canceled) State.SetStatus("Running the procedures was canceled.", "已取消运行存储过程。");
            else if (failed || warnings)
                State.SetStatus(failed ? $"Procedure batch stopped on failure after {elapsed}." : $"Procedures completed in {elapsed} with skipped SQL statements.",
                    failed ? $"存储过程批次因失败而停止，{chineseElapsed}。" : $"存储过程已完成，{chineseElapsed}，部分 SQL 语句已跳过。");
            else State.SetStatus($"Run stored procedures completed in {elapsed} · {outcomes.Count} succeeded · {displayNames}",
                $"存储过程执行完成 · {chineseElapsed} · {outcomes.Count} 项成功 · {displayNames}");
            // Without problems, the window opens only when there is something to read.
            if (!canceled && !failed && !warnings && !printed) return;
            await Dialogs.ShowAsync(new ProcedureReportForm(
                canceled ? "The run was canceled." : failed ? $"Stopped after a failure. Total time: {elapsed}." : $"Total time: {elapsed}.",
                canceled ? "已取消运行。" : failed ? $"因失败而停止，总{chineseElapsed}。" : $"总{chineseElapsed}。",
                [.. outcomes, .. selected.Skip(outcomes.Count).Select(item => new ProcedureOutcome(item.DisplayName, ProcedureState.NotRun))]) { Files = OutputFiles });
        }
        finally { foreach (var output in outputs) output.Dispose(); }
    });

}
