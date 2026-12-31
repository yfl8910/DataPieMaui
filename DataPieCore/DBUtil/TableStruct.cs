using DataPieCore;
using System;
using System.Collections.Generic;

namespace DBUtil;

/// <summary>What is known about a database. The definitions, triggers and case sensitivity are only loaded to convert it.</summary>
public sealed class DbSchema
{
    public string Name { get; set; } = null!;
    public List<TableStruct> Tables { get; set; } = new();
    /// <summary>The views and procedures without their definitions.</summary>
    public IReadOnlyList<DefinitionObject> DefinitionObjects { get; set; } = [];
    /// <summary>For SQLite, the number of procedures that DataPie 3.1 wrote beside the database and that are not saved in it.</summary>
    public int ProceduresInFiles { get; set; }
    /// <summary>For SQLite, the number of deleted procedures that can be restored.</summary>
    public int DeletedProcedures { get; set; }

    public List<ViewSchema> ViewDefinitions { get; set; } = new();
    public List<Proc> Procedures { get; set; } = new();
    /// <summary>Active triggers of the tables and views, to report that they are not converted.</summary>
    public List<string> Triggers { get; set; } = new();
    /// <summary>Whether SQL Server distinguishes upper and lower case in texts that do not come from a column.</summary>
    public bool IsCaseSensitive { get; set; }
}

public sealed class TableStruct
{
    private IReadOnlyList<Column> columns = null!;

    /// <summary>The schema of SQL Server. SQLite has none.</summary>
    public string TableSchemaName { get; init; } = null!;
    public string Name { get; init; } = null!;
    /// <summary>The name with its schema, for example dbo.Items.</summary>
    public string FullName => string.IsNullOrEmpty(TableSchemaName) ? Name : TableSchemaName + "." + Name;

    /// <summary>Connecting reads only the names of tables. The columns are empty until they are read.</summary>
    public IReadOnlyList<Column> Columns
    {
        get => columns ?? [];
        set => columns = value ?? throw new ArgumentNullException(nameof(value));
    }
    public bool ColumnsLoaded => columns != null;

    /// <summary>Only loaded to convert a database.</summary>
    public List<ForeignKeySchema> ForeignKeys { get; set; } = new();
    /// <summary>Indexes and unique constraints other than the primary key. Only loaded to convert a database.</summary>
    public List<IndexSchema> Indexes { get; set; } = new();
}

public sealed class Column
{
    public string Name { get; set; } = null!;
    public string Type { get; set; } = null!;
    /// <summary>In bytes, or -1 without a limit. SQLite declares the length as part of the type.</summary>
    public int MaxLength { get; set; }
    public int? Precision { get; set; }
    public int? Scale { get; set; }
    public bool IsPrimaryKey { get; set; }
    public bool IsNullable { get; set; }
    public bool IsIdentity { get; set; }
    public bool IsComputed { get; set; }
    /// <summary>Whether SQL Server distinguishes upper and lower case in this column, which it usually does not.</summary>
    public bool IsCaseSensitive { get; set; }
    /// <summary>The SQL of the default value, or empty.</summary>
    public string? Default { get; set; }

    /// <summary>The type as it is written in SQL, for example nvarchar(50).</summary>
    public string DisplayType(string databaseType)
    {
        if (databaseType != DatabaseTypes.SqlServer || string.IsNullOrEmpty(Type) || Type.Contains('(')) return Type ?? "";
        return Type.ToLowerInvariant() switch
        {
            "nvarchar" or "nchar" => $"{Type}({(MaxLength == -1 ? "max" : MaxLength / 2)})",
            "varchar" or "char" or "varbinary" or "binary" => $"{Type}({(MaxLength == -1 ? "max" : MaxLength)})",
            "decimal" or "numeric" when Precision.HasValue && Scale.HasValue => $"{Type}({Precision},{Scale})",
            "datetime2" or "datetimeoffset" or "time" when Scale.HasValue => $"{Type}({Scale})",
            _ => Type
        };
    }
}

public sealed class IndexSchema
{
    public string Name { get; init; } = null!;
    /// <summary>The kind of index as SQL Server names it, for example NONCLUSTERED.</summary>
    public string Type { get; init; } = "NONCLUSTERED";
    public bool IsUnique { get; init; }
    /// <summary>The condition of a filtered index.</summary>
    public string? Filter { get; init; }
    public List<(string Name, bool Descending)> Columns { get; init; } = new();
}

public sealed class ForeignKeySchema
{
    public List<string> ColumnNames { get; init; } = new();
    public string ReferencedTableName { get; init; } = null!;
    public List<string> ReferencedColumnNames { get; init; } = new();
    public string OnDelete { get; init; } = "NO ACTION";
    public string OnUpdate { get; init; } = "NO ACTION";
}

public sealed class ViewSchema
{
    public string SchemaName { get; init; } = null!;
    public string ViewName { get; init; } = null!;
    /// <summary>Null when it is encrypted or may not be read.</summary>
    public string? ViewSQL { get; init; }
    /// <summary>The names and types of the columns.</summary>
    public List<Column> Columns { get; init; } = new();
}

/// <summary>A procedure of SQL Server with its definition, or the script of a converted one beside a SQLite file.</summary>
public sealed class Proc
{
    public string SchemaName { get; init; } = null!;
    public string Name { get; init; } = null!;
    /// <summary>Null when it is encrypted or may not be read.</summary>
    public string? CreateSql { get; init; }
    public bool HasParameters { get; init; }
    public string? ScriptWarning { get; init; }
}
