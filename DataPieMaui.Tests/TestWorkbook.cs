using System.Data;

internal static class TestWorkbook
{
    /// <summary>Reads a small workbook. MiniExcel advises against this only for the memory that large files need.</summary>
#pragma warning disable CS0618
    public static DataTable Load(string path, bool useHeaderRow = true)
        => MiniExcelLibs.MiniExcel.QueryAsDataTable(path, useHeaderRow);
#pragma warning restore CS0618
}
