using DataPieCore;
using System.Collections.Generic;

namespace DBUtil
{
    /// <summary>
    /// 数据库Schema信息
    /// </summary>
    ///
    public class DbSchema
    {
        public IReadOnlyList<DefinitionObject> DefinitionObjects { get; set; } = new List<DefinitionObject>();
        public string Name { set; get; }

        public List<TableStruct> Tables { get; set; } = new();

        public List<string> ViewNames { get; set; } = new();

        public List<ViewSchema> ViewDefinitions { get; set; } = new();

        public List<Proc> Procedures { get; set; } = new();

        /// <summary>Active triggers of the tables and views. Only loaded to report that they are not converted.</summary>
        public List<string> Triggers { get; set; } = new();

        /// <summary>Whether SQL Server distinguishes upper and lower case in texts that do not come from a column.</summary>
        public bool IsCaseSensitive { get; set; }

    }

    public class TableStruct
    {
        public string TableSchemaName { set; get; }
        public string Name { set; get; }

        public List<Column> Columns { get; set; } = new();
        public bool ColumnsLoaded { get; set; } = true;


        public List<ForeignKeySchema> ForeignKeys { get; set; } = new();
        /// <summary>Indexes and unique constraints other than the primary key. Only loaded to convert a database.</summary>
        public List<IndexSchema> Indexes { get; set; } = new();
    }

    public class IndexSchema
    {
        public string Name { get; set; }
        /// <summary>The kind of index as SQL Server names it, for example NONCLUSTERED.</summary>
        public string Type { get; set; } = "NONCLUSTERED";
        public bool IsUnique { get; set; }
        /// <summary>The condition of a filtered index.</summary>
        public string Filter { get; set; }
        public List<(string Name, bool Descending)> Columns { get; set; } = new();
    }

    public class Column
    {
        public int? Precision { get; set; }
        public int? Scale { get; set; }
        public bool? IsComputed { get; set; }
        /// <summary>Whether SQL Server distinguishes upper and lower case in this column, which it usually does not.</summary>
        public bool IsCaseSensitive { get; set; }
        public bool DefaultLoaded { get; set; }
        public string DisplayType(string databaseType)
        {
            if (databaseType != DatabaseTypes.SqlServer || string.IsNullOrEmpty(Type) || Type.Contains("(")) return Type ?? "";
            string type = Type.ToLowerInvariant();
            if (type is "nvarchar" or "nchar" or "varchar" or "char" or "varbinary" or "binary")
                return Type + "(" + (MaxLength == -1 ? "max" : (type is "nvarchar" or "nchar" ? MaxLength / 2 : MaxLength).ToString()) + ")";
            if (type is "decimal" or "numeric" && Precision.HasValue && Scale.HasValue) return $"{Type}({Precision},{Scale})";
            if (type is "datetime2" or "datetimeoffset" or "time" && Scale.HasValue) return $"{Type}({Scale})";
            return Type;
        }
        public string Name { set; get; }
        public string Type { set; get; }


        public bool IsIdentity { set; get; }

        public bool IsNullable { set; get; }

        public bool IsPrimaryKey { set; get; }

        public string Default { set; get; }

        public int MaxLength { set; get; }
    }

    public class Proc
    {
        public string ScriptWarning { get; set; }
        public bool HasParameters { get; set; }
        public string SchemaName { get; set; }
        public string Name { set; get; }
        public string CreateSql { set; get; }

    }

    public class ForeignKeySchema
    {

        public List<string> ColumnNames { get; set; } = new();

        public string ReferencedTableName { get; set; }

        public List<string> ReferencedColumnNames { get; set; } = new();
        public string OnDelete { get; set; } = "NO ACTION";
        public string OnUpdate { get; set; } = "NO ACTION";

    }

    public class ViewSchema
    {
        public string SchemaName;
        public string ViewName;

        public string ViewSQL;
        /// <summary>The names and types of the columns. Only loaded to convert a database.</summary>
        public List<Column> Columns = new();
    }


}
