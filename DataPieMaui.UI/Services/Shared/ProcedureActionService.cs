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
        Database.EnsureWritable();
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
        var session = new ProcedureExecutionSession(DatabaseLabel(connection), target, parameters, async (values, cancellation) =>
        {
            if (!ReferenceEquals(connection, Database.Connection)) throw new UserException("Connection changed. Reopen this window.", "数据库连接已变化，请重新打开此窗口。");
            State.SetStatus($"Running procedure {target.DisplayName}…", $"正在运行存储过程 {target.DisplayName}…");
            return await Task.Run(() =>
            {
                using var access = DbAccessFactory.Create(connection.ConnectionString, connection.DatabaseType);
                return access is SQLiteDbAccess file ? file.ExecuteProcedure(target, parameters, values, cancellation)
                    : ((SqlServerDbAccess)access).ExecuteProcedure(target, parameters, values, cancellation);
            });
        }) { RollsBack = sqlite, Skipped = skipped };
        session.BecameIdle += () =>
        {
            if (session.Result != null)
                State.SetStatus($"Procedure {target.DisplayName} completed in {session.ElapsedSeconds:F1} s.",
                    $"存储过程 {target.DisplayName} 已完成，耗时 {session.ElapsedSeconds:F1} 秒。");
            else Context.Notify();
        };
        await Dialogs.ShowAsync(session);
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
        Database.EnsureWritable();
        var selected = targets.Select(Resolve).ToArray();
        if (selected.Any(p => p.HasParameters)) throw new UserException("Use the parameter dialog for procedures with parameters.", "带参数的存储过程请使用“带参数运行”。");
        if (selected.Length == 0) throw new UserException("Select stored procedures.", "请选择存储过程。");
        if (selected.Length > 1)
        {
            var form = new ProcedureRunForm(State.Connection, selected);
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
        // One procedure can be named in the message; several are listed in a window.
        bool canceled = false;
        var outcomes = await Context.Operations.RunCancelableAsync(cancellation =>
        {
            using var access = Database.OpenAccess();
            var scripts = access is SQLiteDbAccess file ? file.GetProcs() : new List<Proc>();
            var results = new List<(string Name, string? Warning, Exception? Failure)>();
            foreach (var (name, index) in names.Select((name, index) => (name, index)))
            {
                if (cancellation.IsCancellationRequested) { canceled = true; break; }
                if (names.Length > 1) State.SetStatus($"Running {selected[index].DisplayName} ({index + 1} of {names.Length})…", $"正在运行 {selected[index].DisplayName}（{index + 1} / {names.Length}）…");
                try
                {
                    access.RunProcedure(name, cancellation);
                    results.Add((selected[index].DisplayName, scripts.FirstOrDefault(p => p.Name == name)?.ScriptWarning, null));
                }
                catch (OperationCanceledException ex) when (cancellation.IsCancellationRequested)
                {
                    canceled = true;
                    results.Add((selected[index].DisplayName, null, ex));
                    break;
                }
                catch (Exception ex)
                {
                    results.Add((selected[index].DisplayName, null, ex));
                    break;
                }
            }
            return results;
        }, $"Running {displayNames}…", $"正在运行 {displayNames}…", ("Cancel run", "取消运行"));
        watch.Stop();
        string elapsed = $"{watch.Elapsed.TotalSeconds:F1} s";
        string chineseElapsed = $"耗时 {watch.Elapsed.TotalSeconds:F1} 秒";
        if (canceled && names.Length == 1)
        {
            State.SetStatus(sqlite ? $"Procedure {displayNames} was canceled. Nothing was changed." : $"Procedure {displayNames} was canceled. Check the database before retrying.",
                sqlite ? $"已取消运行存储过程 {displayNames}，未修改任何数据。" : $"已取消运行存储过程 {displayNames}，重试前请检查数据库。");
            return;
        }
        bool failed = outcomes.Any(item => item.Failure != null);
        bool warnings = outcomes.Any(item => !string.IsNullOrEmpty(item.Warning));
        if (failed || warnings || canceled)
        {
            string Report(bool chinese) => (canceled ? "" : (chinese ? "总" + chineseElapsed + "。" : $"Total time: {elapsed}.") + Environment.NewLine)
                + string.Join(Environment.NewLine, outcomes.Select(item =>
                item.Name + " · " + (item.Failure is OperationCanceledException && canceled
                    ? sqlite ? (chinese ? "已取消，未修改数据" : "Canceled; nothing was changed") : (chinese ? "已取消，未提交的事务已撤销，请核对已产生的更改" : "Canceled; an uncommitted transaction was rolled back, check for changes")
                    : item.Failure != null
                    ? (chinese ? "失败，请核对已产生的更改：" + item.Failure.Chinese() : "Failed; check for changes: " + item.Failure.Message)
                    : string.IsNullOrEmpty(item.Warning) ? (chinese ? "成功" : "Succeeded")
                    : chinese ? "已跳过部分语句：" + MigrationMessages.ChineseList(item.Warning) : "Some statements were left out: " + item.Warning))
                .Concat(selected.Skip(outcomes.Count).Select(item => item.DisplayName + (chinese ? " · 未执行" : " · Not run"))));
            if (canceled) State.SetStatus("Running the procedures was canceled.", "已取消运行存储过程。");
            else State.SetStatus(failed ? $"Procedure batch stopped on failure after {elapsed}." : $"Procedures completed in {elapsed} with skipped SQL statements.",
                failed ? $"存储过程批次因失败而停止，{chineseElapsed}。" : $"存储过程已完成，{chineseElapsed}，部分 SQL 语句已跳过。");
            await Dialogs.AlertAsync(failed || canceled ? "Procedure execution results" : "Partial execution warning", Report(false),
                failed || canceled ? "存储过程执行结果" : "部分语句未执行", Report(true));
        }
        else State.SetStatus($"Run stored procedures completed in {elapsed} · {outcomes.Count} succeeded · {displayNames}",
            $"存储过程执行完成 · {chineseElapsed} · {outcomes.Count} 项成功 · {displayNames}");
    });

}
