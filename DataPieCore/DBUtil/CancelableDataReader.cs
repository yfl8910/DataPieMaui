using System.Data;
using System.Threading;

namespace DBUtil
{
    /// <summary>Stops a copy between two rows. The caller keeps ownership of the reader.</summary>
    internal sealed class CancelableDataReader(IDataReader reader, CancellationToken cancellation) : ForwardingDataReader
    {
        protected override IDataReader Reader => reader;
        public override bool Read()
        {
            cancellation.ThrowIfCancellationRequested();
            if (reader.Read()) return true;
            // An interrupted SQLite query sometimes ends as if there were no more rows.
            cancellation.ThrowIfCancellationRequested();
            return false;
        }
        public override void Dispose() { }
    }
}
