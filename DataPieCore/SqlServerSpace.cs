#nullable enable
using System;
using System.Collections.Generic;
using Microsoft.Data.SqlClient;

namespace DataPieCore;

/// <summary>Sizes are in KB. The data includes the clustered index; the other indexes are counted separately.</summary>
public sealed record TableSpace(string Schema, string Name, long Rows, long DataKb, long IndexKb)
{
    public long TotalKb => DataKb + IndexKb;
}

public sealed record DatabaseSpace(string Database, long FileMb, long UnusedMb, IReadOnlyList<TableSpace> Tables);

/// <summary>Reads how much space each table uses. The numbers come from the catalog, so large tables are not scanned.</summary>
public static class SqlServerSpace
{
    public static DatabaseSpace Read(string connectionString)
    {
        using var connection = new SqlConnection(connectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandTimeout = 120;
        command.CommandText = """
            SELECT s.name, t.name, ISNULL(r.total,0), ISNULL(u.data,0)*8, ISNULL(u.indexes,0)*8
            FROM sys.tables t JOIN sys.schemas s ON s.schema_id=t.schema_id
            OUTER APPLY (SELECT SUM(p.rows) total FROM sys.partitions p WHERE p.object_id=t.object_id AND p.index_id IN (0,1)) r
            OUTER APPLY (SELECT SUM(CASE WHEN p.index_id<2 THEN a.used_pages ELSE 0 END) data, SUM(CASE WHEN p.index_id<2 THEN 0 ELSE a.used_pages END) indexes
                FROM sys.partitions p JOIN sys.allocation_units a ON a.container_id=CASE WHEN a.type=2 THEN p.partition_id ELSE p.hobt_id END WHERE p.object_id=t.object_id) u
            WHERE t.is_ms_shipped=0
            """;
        var tables = new List<TableSpace>();
        using (var reader = command.ExecuteReader())
            while (reader.Read()) tables.Add(new(reader.GetString(0), reader.GetString(1), reader.GetInt64(2), reader.GetInt64(3), reader.GetInt64(4)));
        command.CommandText = "SELECT DB_NAME(), ISNULL(SUM(CONVERT(bigint,size)),0)/128, ISNULL(SUM(CONVERT(bigint,size)-CONVERT(bigint,FILEPROPERTY(name,'SpaceUsed'))),0)/128 FROM sys.database_files WHERE type=0";
        using var total = command.ExecuteReader();
        total.Read();
        return new(total.GetString(0), total.GetInt64(1), total.GetInt64(2), tables);
    }
}
