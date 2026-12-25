using DataPieCore;
using DBUtil;

namespace DataPieMaui.Services.Shared;

public sealed class ProcedureActionService(WorkspaceContext context) : WorkspacePageActions(context)
{
    private DefinitionObject Resolve(DefinitionObject target) => Database.Schema!.DefinitionObjects
        .SingleOrDefault(p => p.Kind == "Procedure" && p.Schema == target.Schema && p.Name == target.Name)
        ?? throw new UserException("The procedure is no longer available. Refresh the schema.", "此存储过程已不存在，请刷新对象列表。");

    public Task RunSingleAsync(DefinitionObject target) => target.HasParameters && Type == DatabaseTypes.SqlServer
        ? RunWithParametersAsync(target) : RunProceduresAsync(new[] { target });

    public Task RunWithParametersAsync(DefinitionObject target) => RunAsync("Load procedure parameters", async watch =>
    {
        Database.EnsureWritable();
        var connection = Database.Connection;
        target = Resolve(target);
        if (connection?.DatabaseType != DatabaseTypes.SqlServer || !target.HasParameters) return;
        var parameters = await Task.Run(() =>
        {
            using var access = (SqlServerDbAccess)DbAccessFactory.Create(connection.ConnectionString, DatabaseTypes.SqlServer);
            return access.ReadProcedureParameters(target);
        });
        var builder = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(connection.ConnectionString);
        var session = new ProcedureExecutionSession(builder.DataSource + " / " + builder.InitialCatalog, target, parameters, async values =>
        {
            if (!ReferenceEquals(connection, Database.Connection)) throw new UserException("Connection changed. Reopen this window.", "数据库连接已变化，请重新打开此窗口。");
            State.SetStatus($"Running procedure {target.DisplayName}…", $"正在运行存储过程 {target.DisplayName}…");
            return await Task.Run(() =>
            {
                using var access = (SqlServerDbAccess)DbAccessFactory.Create(connection.ConnectionString, DatabaseTypes.SqlServer);
                return access.ExecuteProcedure(target, parameters, values);
            });
        });
        await Dialogs.ShowAsync(session);
        if (session.Result != null)
            State.SetStatus($"Procedure {target.DisplayName} completed in {session.ElapsedSeconds:F1} s.",
                $"存储过程 {target.DisplayName} 已完成，耗时 {session.ElapsedSeconds:F1} 秒。");
        else if (session.Error.Length > 0)
            State.SetStatus($"Procedure {target.DisplayName} was not completed. Check the database before retrying.",
                $"存储过程 {target.DisplayName} 未完成。重试前请检查数据库。");
        else
            State.SetStatus("Procedure execution canceled.", "已取消运行存储过程。");
    });

    public Task RunProceduresAsync(IReadOnlyList<DefinitionObject> targets) => RunAsync("Run stored procedures", async watch =>
    {
        Database.EnsureWritable();
        var selected = targets.Select(Resolve).ToArray();
        if (Type == DatabaseTypes.SqlServer && selected.Any(p => p.HasParameters)) throw new UserException("Use the parameter dialog for procedures with parameters.", "带参数的存储过程请使用“带参数运行”。");
        var names = selected.Select(p => Type == DatabaseTypes.SqlServer ? SqlServerDbAccess.QualifiedProcedureName(p) : p.Name).ToArray();
        if (names.Length == 0) throw new UserException("Select stored procedures.", "请选择存储过程。");
        string displayNames = string.Join(", ", selected.Select(p => p.DisplayName));
        if (!await Dialogs.ConfirmAsync("Run stored procedures", $"Run {displayNames} in {State.Connection}? They may modify data.", "Run",
            "运行存储过程", $"在 {State.Connection} 中运行 {displayNames} 吗？这些过程可能修改数据。", "运行")) return;
        watch.Start();
        var outcomes = await Task.Run(() =>
        {
            using var access = Database.OpenAccess();
            var scripts = access is SQLiteDbAccess ? access.GetProcs() : new List<Proc>();
            var results = new List<(string Name, string? Warning, Exception? Failure)>();
            foreach (var (name, index) in names.Select((name, index) => (name, index)))
            {
                try
                {
                    access.RunProcedure(name);
                    results.Add((selected[index].DisplayName, scripts.FirstOrDefault(p => p.Name == name)?.ScriptWarning, null));
                }
                catch (Exception ex)
                {
                    results.Add((selected[index].DisplayName, null, ex));
                    break;
                }
            }
            return results;
        });
        watch.Stop();
        bool failed = outcomes.Any(item => item.Failure != null);
        bool warnings = outcomes.Any(item => !string.IsNullOrEmpty(item.Warning));
        if (failed || warnings)
        {
            string Report(bool chinese) => string.Join(Environment.NewLine, outcomes.Select(item =>
                item.Name + " · " + (item.Failure != null
                    ? (chinese ? "失败，请核对已产生的更改：" : "Failed; check for changes: ") + item.Failure.Message
                    : string.IsNullOrEmpty(item.Warning) ? (chinese ? "成功" : "Succeeded") : item.Warning))
                .Concat(selected.Skip(outcomes.Count).Select(item => item.DisplayName + (chinese ? " · 未执行" : " · Not run"))));
            State.SetStatus(failed ? "Procedure batch stopped on failure." : "Procedures completed with skipped SQL statements.",
                failed ? "存储过程批次因失败而停止。" : "存储过程已完成，部分 SQL 语句已跳过。");
            await Dialogs.AlertAsync(failed ? "Procedure execution results" : "Partial execution warning", Report(false),
                failed ? "存储过程执行结果" : "部分语句未执行", Report(true));
        }
        else State.SetStatus($"Run stored procedures completed · {outcomes.Count} succeeded · {displayNames}",
            $"存储过程执行完成 · {outcomes.Count} 项成功 · {displayNames}");
    });

}
