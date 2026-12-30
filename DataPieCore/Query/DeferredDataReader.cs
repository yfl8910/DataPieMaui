using System;
using System.Data;
using DBUtil;

namespace DataPieCore
{
    // Opening is deferred until the writer reaches this sheet. Exhaustion releases
    // both the reader and its connection, including empty result sets.
    internal sealed class DeferredDataReader : ForwardingDataReader
    {
        private readonly Func<IDbAccess> createAccess;
        private readonly string sql;
        private IDbAccess? access;
        private IDataReader? reader;
        private string[]? names;
        private Type[]? types;
        private bool closed;

        private readonly System.Threading.CancellationToken cancellation;
        private readonly Action? onOpen;

        public DeferredDataReader(Func<IDbAccess> createAccess, string sql, System.Threading.CancellationToken cancellation = default, Action? onOpen = null)
        {
            this.cancellation = cancellation;
            this.createAccess = createAccess;
            this.sql = sql;
            this.onOpen = onOpen;
        }

        protected override IDataReader Reader
        {
            get
            {
                if (closed) throw new ObjectDisposedException(nameof(DeferredDataReader));
                if (reader != null) return reader;
                try
                {
                    cancellation.ThrowIfCancellationRequested();
                    onOpen?.Invoke();
                    access = createAccess();
                    reader = access.GetDataReader(sql, cancellation);
                    names = new string[reader.FieldCount];
                    types = new Type[reader.FieldCount];
                    for (int i = 0; i < names.Length; i++)
                    {
                        names[i] = reader.GetName(i);
                        types[i] = reader.GetFieldType(i);
                    }
                    return reader;
                }
                catch { Dispose(); throw; }
            }
        }

        private void EnsureSchema() { if (names == null) _ = Reader; }
        public override int FieldCount { get { EnsureSchema(); return names!.Length; } }
        public override string GetName(int i) { EnsureSchema(); return names![i]; }
        public override Type GetFieldType(int i) { EnsureSchema(); return types![i]; }
        public override int GetOrdinal(string name)
        {
            EnsureSchema();
            int ordinal = Array.FindIndex(names!, n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase));
            return ordinal >= 0 ? ordinal : throw new IndexOutOfRangeException(name);
        }
        public override bool Read()
        {
            if (closed) return false;
            try
            {
                if (Reader.Read()) return true;
                Dispose();
                return false;
            }
            catch { Dispose(); throw; }
        }
        public override void Dispose()
        {
            if (closed) return;
            closed = true;
            try { reader?.Dispose(); }
            finally { access?.Dispose(); }
        }
        public override bool IsClosed => closed;
        public override bool NextResult() => false;
        public override int Depth => 0;
        public override int RecordsAffected => -1;
        public override object this[string name] => Reader[GetOrdinal(name)];
    }
}
