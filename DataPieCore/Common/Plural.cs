namespace DataPieCore;

public static class Plural
{
    /// <summary>A number with its English noun, such as "1 row" or "1,200 rows". The plural defaults to the noun with an s.</summary>
    public static string Of(long count, string singular, string? plural = null) => $"{count:N0} {(count == 1 ? singular : plural ?? singular + "s")}";
}
