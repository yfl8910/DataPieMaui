// The name of this file makes the compiler take it for generated code.
#nullable enable
using System.Data.SQLite;
using DataPieMaui.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;

/// <summary>The SQL designer.</summary>
internal static partial class WorkspaceChecks
{
    private static async Task CheckDesignerAsync()
    {
        await test("SQL designer canvas callbacks retain positions and expose editable join fields", async () =>
        {
            var design = new DataPieMaui.Services.Shared.SqlQueryDesign();
            var first = new DataPieMaui.Services.Shared.SqlDesignTable { Name = "Customers", Columns = [new("Id", typeof(long)), new("Name", typeof(string)), new("Notes", typeof(string))] };
            var second = new DataPieMaui.Services.Shared.SqlDesignTable { Name = "Orders", Columns = [new("CustomerId", typeof(long))] };
            design.Tables.AddRange([first, second]);
            var services = new ServiceCollection().AddLogging().AddSingleton<IJSRuntime>(new NoopJs());
            await using var provider = services.BuildServiceProvider();
            await using var renderer = new HtmlRenderer(provider, provider.GetRequiredService<ILoggerFactory>());
            DesignerHarness? component = null;
            await renderer.Dispatcher.InvokeAsync(async () =>
            {
                var root = await renderer.RenderComponentAsync<DesignerHarness>(ParameterView.FromDictionary(new Dictionary<string, object?>
                {
                    ["Design"] = design, ["Capture"] = (Action<DesignerHarness>)(value => component = value)
                }));
                component!.MoveTable(first.Id, 73, 25);
                Check(first.X == 72 && first.Y == 24, "Canvas position was not retained on the design");
                component.MoveTables([new(first.Id, 81, -7), new(second.Id, 322, 35), new(first.Id, double.NaN, 0), new(Guid.NewGuid(), 0, 0)]);
                Check(first.X == 80 && first.Y == 0 && second.X == 320 && second.Y == 32, "Batch layout lost positions or accepted invalid coordinates");
                component.ConnectFields(second.Id, "CustomerId", first.Id, "Id");
                Check(second.Joins.Count == 1 && second.Joins[0].LeftTable == first.Id && second.Joins[0].LeftField == "Id",
                    "Dragging backwards created an invalid join order");
                string html = root.ToHtmlString();
                Check(html.Contains("sql-design-wires") && html.Contains("data-join-left") && html.Contains("Join settings")
                    && html.Contains("Left field") && html.Contains("Right field") && html.Contains("Remove join"),
                    "Canvas did not expose a visible wire host and editable join dialog");
                component.MoveWireMenu(203, 79);
                html = root.ToHtmlString();
                Check(html.Contains("left:200px;top:80px") && second.Joins.Count == 1, "Moving join settings lost its position or association");
                design.Outputs.Add(new() { Table = first.Id, Field = "Id" });
                component.SetJoinType(second.Id, "LEFT");
                component.Render();
                html = root.ToHtmlString();
                Check(second.KeepLeftRows && html.Contains("value=\"LEFT\" selected")
                    && DataPieMaui.Services.Shared.SqlDesignBuilder.Build(design, "SQLITE").Contains("LEFT JOIN"),
                    "Selecting LEFT JOIN did not update the dropdown and generated SQL");
                component.SetJoinType(second.Id, "INNER");
                component.Render();
                Check(!second.KeepLeftRows && root.ToHtmlString().Contains("value=\"INNER\" selected")
                    && DataPieMaui.Services.Shared.SqlDesignBuilder.Build(design, "SQLITE").Contains("INNER JOIN"),
                    "Selecting INNER JOIN did not restore the dropdown and SQL");
                component.SetJoinType(second.Id, "invalid");
                Check(!second.KeepLeftRows, "Invalid join type changed the design");
                component.ConnectFields(first.Id, "Id", second.Id, "CustomerId");
                Check(second.Joins.Count == 1, "Reconnecting fields duplicated the join");
                component.DismissWireMenu();
                Check(!root.ToHtmlString().Contains("Join settings"), "Join settings did not close");
                component.SetFieldSearch(first.Id, "Name");
                Check(component.VisibleColumns(first).Select(c => c.Name).SequenceEqual(["Id", "Name"]), "Field search hid a joined field or retained unrelated fields");
                component.ToggleCompact(first.Id);
                Check(component.VisibleColumns(first).Select(c => c.Name).SequenceEqual(["Id"]), "Compact view retained unselected fields");
                design.Outputs.Add(new() { Table = first.Id, Field = "Name" });
                Check(component.VisibleColumns(first).Select(c => c.Name).SequenceEqual(["Id", "Name"]), "Compact view hid a selected field");
                component.OpenPanel("outputs"); component.Render();
                Check(root.ToHtmlString().Contains("sql-design-drawer") && root.ToHtmlString().Contains("Output alias"), "Output settings did not open on demand");
                component.OpenPanel("outputs"); component.Render();
                Check(!root.ToHtmlString().Contains("sql-design-drawer"), "Output settings remained visible after closing");
                design.Outputs.Add(new() { Table = second.Id, Field = "CustomerId", Alias = "notes" });
                design.Outputs[1].Alias = "T1_Notes";
                component.AddOutputs(first, first.Columns);
                component.AddOutputs(first, first.Columns);
                Check(design.Outputs.Count == 4 && design.Outputs[1].Alias == "T1_Notes" && design.Outputs[3].Alias == "t1_Notes_2",
                    "Select all duplicated fields or failed to preserve unique output aliases");
            });
        });
        await test("SQL designer suggests unique compatible key fields and leaves ambiguous matches unjoined", () =>
        {
            var design = new DataPieMaui.Services.Shared.SqlQueryDesign();
            var customers = new DataPieMaui.Services.Shared.SqlDesignTable { Name = "Customers", Columns = [new("Id", typeof(long)), new("Name", typeof(string))] };
            var orders = new DataPieMaui.Services.Shared.SqlDesignTable { Name = "Orders", Columns = [new("Id", typeof(long)), new("CustomerId", typeof(int)), new("Name", typeof(string))] };
            design.Tables.AddRange([customers, orders]);
            var join = DataPieMaui.Services.Shared.SqlDesignRelationships.Suggest(design, orders);
            Check(join is { Suggested: true, LeftField: "Id", RightField: "CustomerId" } && join.LeftTable == customers.Id, "CustomerId was not linked to Customers.Id");
            var other = new DataPieMaui.Services.Shared.SqlDesignTable { Name = "Other", Columns = [new("Id", typeof(long)), new("Name", typeof(string))] };
            design.Tables.Add(other);
            Check(DataPieMaui.Services.Shared.SqlDesignRelationships.Suggest(design, other) == null, "Generic Id/Name fields were automatically joined");
            var products = new DataPieMaui.Services.Shared.SqlDesignTable { Name = "Products", Columns = [new("SKU", typeof(string))] };
            var stock = new DataPieMaui.Services.Shared.SqlDesignTable { Name = "Stock", Columns = [new("sku", typeof(string))] };
            var keys = new DataPieMaui.Services.Shared.SqlQueryDesign(); keys.Tables.AddRange([products, stock]);
            Check(DataPieMaui.Services.Shared.SqlDesignRelationships.Suggest(keys, stock) is { LeftField: "SKU", RightField: "sku" }, "Case-insensitive shared key was not recognized");
            var more = new DataPieMaui.Services.Shared.SqlDesignTable { Name = "More", Columns = [new("Sku", typeof(string))] };
            keys.Tables.Add(more);
            Check(DataPieMaui.Services.Shared.SqlDesignRelationships.Suggest(keys, more) == null, "Ambiguous shared keys were guessed");
            var incompatible = new DataPieMaui.Services.Shared.SqlDesignTable { Name = "BadStock", Columns = [new("SKU", typeof(long))] };
            var bad = new DataPieMaui.Services.Shared.SqlQueryDesign(); bad.Tables.AddRange([products, incompatible]);
            Check(DataPieMaui.Services.Shared.SqlDesignRelationships.Suggest(bad, incompatible) == null, "Incompatible key types were linked");
            return Task.CompletedTask;
        });
        await test("Visual SQL design builds executable joins, typed filters and ordered outputs", () =>
        {
            var design = new DataPieMaui.Services.Shared.SqlQueryDesign();
            var first = new DataPieMaui.Services.Shared.SqlDesignTable
            {
                Name = "Items", Schema = "dbo", Label = "Items",
                Columns = [new("Id", typeof(long)), new("Name", typeof(string))]
            };
            var second = new DataPieMaui.Services.Shared.SqlDesignTable
            {
                Name = "Items", Schema = "dbo", Label = "Items",
                Columns = first.Columns, KeepLeftRows = true
            };
            design.Tables.AddRange([first, second]);
            second.Joins.Add(new() { LeftTable = first.Id, LeftField = "Id", RightField = "Id" });
            design.Outputs.Add(new() { Table = first.Id, Field = "Id", Alias = "RecordId", Sort = "DESC" });
            design.Outputs.Add(new() { Table = second.Id, Field = "Name", Alias = "DisplayName" });
            design.Conditions.Add(new() { Table = first.Id, Field = "Id", Operator = ">=", Value = "2" });
            string sql = DataPieMaui.Services.Shared.SqlDesignBuilder.Build(design, "SQLITE");
            using var db = new SQLiteConnection(connection);
            db.Open();
            using var command = new SQLiteCommand(sql, db);
            using (var reader = command.ExecuteReader())
            {
                Check(reader.Read() && reader.GetInt64(0) == 2 && reader.GetString(1) == "second" && !reader.Read(), "Designed query returned the wrong join/filter result");
            }
            design.Conditions.Clear();
            design.Conditions.Add(new() { Table = second.Id, Field = "Name", Value = "O'Brien" });
            Check(DataPieMaui.Services.Shared.SqlDesignBuilder.Build(design, "SQLSERVER").Contains("N'O''Brien'"), "Designer did not quote a string literal");
            design.Conditions[0].Table = first.Id; design.Conditions[0].Field = "Id"; design.Conditions[0].Value = "1 OR 1=1";
            try { DataPieMaui.Services.Shared.SqlDesignBuilder.Build(design, "SQLITE"); throw new Exception("Invalid numeric filter accepted"); }
            catch (InvalidOperationException) { }
            design.Conditions.Clear();
            second.Joins.Clear();
            try { DataPieMaui.Services.Shared.SqlDesignBuilder.Build(design, "SQLITE"); throw new Exception("Unjoined table accepted"); }
            catch (InvalidOperationException) { }
            return Task.CompletedTask;
        });
        await test("SQL design rules join, alias, move and remove tables without a page", () =>
        {
            var design = new DataPieMaui.Services.Shared.SqlQueryDesign();
            DataPieMaui.Services.Shared.SqlDesignTable Table(string name, params string[] fields) => new() { Name = name, Columns = fields.Select(field => new DataPieMaui.Services.Shared.SqlDesignColumn(field, typeof(long))).ToArray() };
            var customers = Table("Customers", "Id", "Name"); var orders = Table("Orders", "Id", "CustomerId", "Name"); var other = Table("Other", "Code");
            design.Add(customers); design.Add(orders); design.Add(other);
            Check(customers.Joins.Count == 0 && orders.Joins is [{ Suggested: true, LeftField: "Id", RightField: "CustomerId" }] && other.Joins is [{ LeftField: "", RightField: "" }], "Added tables were joined wrongly");
            Check(design.Connect((other.Id, "Code"), (orders.Id, "Id")) is var (table, join) && table == other && join.LeftTable == orders.Id && join.LeftField == "Id" && other.Joins.Count == 1, "The join does not belong to the later table, or the empty one stayed");
            Check(design.Connect((orders.Id, "Id"), (other.Id, "Code"))?.Join == other.Joins[0] && other.Joins.Count == 1, "The same join was added twice");
            Check(design.Connect((orders.Id, "Id"), (orders.Id, "Name")) == null && design.Connect((orders.Id, "Missing"), (other.Id, "Code")) == null && design.Connect((Guid.NewGuid(), "Id"), (other.Id, "Code")) == null, "Impossible fields were joined");
            design.AddOutputs(customers, customers.Columns); design.AddOutputs(orders, orders.Columns); design.AddOutputs(orders, orders.Columns);
            Check(design.Outputs.Select(o => o.OutputName).SequenceEqual(["Id", "Name", "t2_Id", "CustomerId", "t2_Name"]), "Output names are not unique");
            design.MoveUp(design.Outputs[0]); design.MoveUp(design.Outputs[3]);
            Check(design.Outputs.Select(o => o.OutputName).SequenceEqual(["Id", "Name", "CustomerId", "t2_Id", "t2_Name"]), "Moving a field up changed the wrong one");
            design.Conditions.Add(new() { Table = customers.Id, Field = "Id" });
            design.Remove(customers);
            Check(design.Outputs.Count == 3 && design.Conditions.Count == 0 && orders.Joins.Count == 0 && other.Joins.Count == 1, "Removing a table left something that refers to it");
            other.Joins.Clear();
            try { DataPieMaui.Services.Shared.SqlDesignBuilder.Build(design, "SQLITE"); throw new Exception("Unjoined table accepted"); }
            catch (DataPieMaui.Services.Shared.UserException ex) { Check(ex.Message.StartsWith("Join each") && ex.ChineseMessage.Contains("关联"), "The reason is not given in both languages"); }
            return Task.CompletedTask;
        });
    }
}
