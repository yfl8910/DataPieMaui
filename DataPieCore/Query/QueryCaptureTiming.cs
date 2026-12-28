using System;

namespace DataPieCore;

// Database work can continue while rows are streamed into the archive.
internal sealed class QueryCaptureTiming
{
    public TimeSpan OpenConnection { get; set; }
    public TimeSpan ExecuteToReader { get; set; }
    public TimeSpan ReadAndSave { get; set; }
    public TimeSpan FirstPreview { get; set; }
    public TimeSpan Total { get; set; }
}
