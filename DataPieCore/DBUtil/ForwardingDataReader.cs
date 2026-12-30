using System;
using System.Data;

namespace DBUtil
{
    internal abstract class ForwardingDataReader : IDataReader
    {
        protected abstract IDataReader Reader { get; }
        public abstract void Dispose();
        public void Close() => Dispose();
        public virtual bool IsClosed => Reader.IsClosed;
        public virtual int FieldCount => Reader.FieldCount;
        public virtual int Depth => Reader.Depth;
        public virtual int RecordsAffected => Reader.RecordsAffected;
        public virtual object this[int i] => Reader[i];
        public virtual object this[string name] => Reader[name];
        public virtual bool Read() => Reader.Read();
        public virtual bool NextResult() => Reader.NextResult();
        public virtual string GetName(int i) => Reader.GetName(i);
        public virtual Type GetFieldType(int i) => Reader.GetFieldType(i);
        public virtual int GetOrdinal(string name) => Reader.GetOrdinal(name);
        public bool GetBoolean(int i) => Reader.GetBoolean(i);
        public byte GetByte(int i) => Reader.GetByte(i);
        public long GetBytes(int i, long offset, byte[]? buffer, int bufferOffset, int length) => Reader.GetBytes(i, offset, buffer, bufferOffset, length);
        public char GetChar(int i) => Reader.GetChar(i);
        public long GetChars(int i, long offset, char[]? buffer, int bufferOffset, int length) => Reader.GetChars(i, offset, buffer, bufferOffset, length);
        public IDataReader GetData(int i) => Reader.GetData(i);
        public string GetDataTypeName(int i) => Reader.GetDataTypeName(i);
        public DateTime GetDateTime(int i) => Reader.GetDateTime(i);
        public decimal GetDecimal(int i) => Reader.GetDecimal(i);
        public double GetDouble(int i) => Reader.GetDouble(i);
        public float GetFloat(int i) => Reader.GetFloat(i);
        public Guid GetGuid(int i) => Reader.GetGuid(i);
        public short GetInt16(int i) => Reader.GetInt16(i);
        public int GetInt32(int i) => Reader.GetInt32(i);
        public long GetInt64(int i) => Reader.GetInt64(i);
        public virtual DataTable? GetSchemaTable() => Reader.GetSchemaTable();
        public string GetString(int i) => Reader.GetString(i);
        public virtual object GetValue(int i) => Reader.GetValue(i);
        public virtual int GetValues(object[] values) => Reader.GetValues(values);
        public virtual bool IsDBNull(int i) => Reader.IsDBNull(i);
    }
}
