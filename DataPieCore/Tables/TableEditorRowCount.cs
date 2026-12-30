using System;
using System.Data;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using DBUtil;

namespace DataPieCore;

/// <summary>Tracks the total for the editor's current filter and owns any pending count.</summary>
internal sealed class TableEditorRowCount(bool onDemand, Func<SearchPredicate, CancellationToken, long> read) : IDisposable
{
    private readonly object gate = new();
    private SearchPredicate? currentFilter;
    private CancellationTokenSource? pending;
    private bool disposed;

    public bool CountPending { get; private set; }
    public bool CountKnown { get; private set; }
    public string? CountError { get; private set; }
    public long TotalRows { get; private set; }
    public Task CountTask { get; private set; } = Task.CompletedTask;
    public event Action? CountChanged;

    public void SetPage(SearchPredicate filter, long? exactTotal, int? firstPageTotal)
    {
        lock (gate)
        {
            if (disposed) return;
            CancelPending();
            currentFilter = filter;
            if (!exactTotal.HasValue && !onDemand)
            {
                Start(filter);
                return;
            }

            var total = exactTotal ?? firstPageTotal;
            TotalRows = total.GetValueOrDefault();
            CountKnown = total.HasValue;
            CountPending = false;
            CountError = null;
            CountTask = Task.CompletedTask;
        }
    }

    public Task RequestAsync()
    {
        lock (gate)
        {
            if (!disposed && onDemand && !CountKnown && !CountPending && currentFilter != null)
                Start(currentFilter);
            return CountTask;
        }
    }

    // Called with gate held. Only the request still in pending may publish a result.
    private void Start(SearchPredicate filter)
    {
        var request = new CancellationTokenSource();
        pending = request;
        CountKnown = false;
        CountPending = true;
        CountError = null;
        CountTask = Task.Run(() => Complete(filter, request));
    }

    private void Complete(SearchPredicate filter, CancellationTokenSource request)
    {
        long? total = null;
        string? error = null;
        try
        {
            request.Token.ThrowIfCancellationRequested();
            total = read(filter, request.Token);
        }
        catch (Exception ex) { if (!request.IsCancellationRequested) error = ex.Message; }

        bool publish;
        lock (gate)
        {
            publish = ReferenceEquals(pending, request);
            if (publish)
            {
                CountPending = false;
                CountKnown = total.HasValue;
                CountError = error;
                if (total.HasValue) TotalRows = total.Value;
                pending = null;
            }
        }
        request.Dispose();
        if (publish) CountChanged?.Invoke();
    }

    private void CancelPending()
    {
        var request = pending;
        pending = null;
        request?.Cancel();
    }

    public void Dispose()
    {
        lock (gate)
        {
            disposed = true;
            CancelPending();
        }
    }

    internal static long Read(string connectionString, string databaseType, string destination, SearchPredicate filter, CancellationToken cancellation)
    {
        using var access = DbAccessFactory.Create(connectionString, databaseType);
        access.conn.Open();
        using var command = access.conn.CreateCommand();
        command.CommandTimeout = 30;
        SearchConditions.Bind(command, filter.Parameters);
        using var registration = DbCommandCancellation.Register(command, cancellation);
        cancellation.ThrowIfCancellationRequested();
        return Read(command, databaseType, destination, filter.Sql);
    }

    internal static long Read(IDbCommand command, string databaseType, string destination, string predicate)
    {
        command.CommandText = $"SELECT {(databaseType == DatabaseTypes.SqlServer ? "COUNT_BIG(*)" : "COUNT(*)")} FROM {destination}"
            + (predicate.Length == 0 ? "" : " WHERE " + predicate);
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }
}
