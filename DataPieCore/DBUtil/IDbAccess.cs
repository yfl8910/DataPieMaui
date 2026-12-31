using System;
using System.Data;

namespace DBUtil
{
    /// <summary>One database connection and the operations that differ between SQL Server and SQLite. Created by <see cref="DbAccessFactory"/>.</summary>
    public interface IDbAccess : IDisposable
    {
        string ConnectionString { get; }

        /// <summary>The connection belongs to this object. Callers may use it but must not dispose it.</summary>
        IDbConnection conn { get; }

        /// <summary>Runs statements and returns the number of affected rows.</summary>
        int ExecuteSql(string strSql, System.Threading.CancellationToken cancellation = default);

        /// <summary>Adds all rows, or none when a row is refused. Returns the number of rows.</summary>
        long BulkInsert(string tableName, IDataReader reader, System.Threading.CancellationToken cancellation = default);

        IDataReader GetDataReader(string strSql, System.Threading.CancellationToken cancellation = default);

        /// <summary>Opens another connection to the same database.</summary>
        IDbAccess CreateNewAccess();

        int TruncateTable(string TableName);

        /// <summary>Runs a procedure without parameters and returns the number of affected rows. <paramref name="output"/> receives its messages and results.</summary>
        int RunProcedure(string storedProcName, System.Threading.CancellationToken cancellation = default, ProcedureOutput? output = null);

        /// <summary>The names of the tables, views and procedures. Columns and definitions are read later, for the selected object.</summary>
        DbSchema ShowDbSchema();

        ObjectDefinition ReadDefinition(DefinitionObject item);

        /// <summary>Creates a view or procedure from what follows its name. Never replaces an existing object.</summary>
        void CreateDefinition(DefinitionObject item, string body, DataPieCore.CopiedDefinition? copied = null);

        DefinitionUses ReadUses(DefinitionObject item);

        /// <summary>Finds what may stop working when a table is deleted or one of its columns is changed.</summary>
        DefinitionUses ReadUses(TableStruct table, ColumnChange? change = null);

        /// <summary>Deletes a view or procedure if its definition is still the one the user saw.</summary>
        void DropDefinition(DefinitionObject item, string sql);

        /// <summary>Saves an edited definition, unless it was changed in the database since <paramref name="original"/> was read.</summary>
        ObjectDefinition SaveDefinition(DefinitionObject item, ObjectDefinition original, string draft);
    }
}
