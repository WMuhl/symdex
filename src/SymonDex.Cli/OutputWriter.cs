using System.Text.Json;

namespace SymonDex.Cli;

/// <summary>
/// Shared output formatting for every verb: plain text (one record per line) or JSON lines,
/// with the "... +K more (narrow the query)" truncation line when a query exceeds --limit.
/// </summary>
internal static class OutputWriter
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public const int DefaultLimit = 50;
    public const int HardCapLimit = 200;

    public static int EffectiveLimit(int requestedLimit) => Math.Clamp(requestedLimit, 1, HardCapLimit);

    /// <param name="totalCount">
    /// Total matches, called only when <paramref name="records"/> has more than the limit. Queries
    /// fetch at most <see cref="HardCapLimit"/> + 1 rows, so the "+K more" figure needs it.
    /// </param>
    public static void WriteRecords<T>(
        IReadOnlyList<T> records, int limit, bool json, Func<T, string> toPlainText, Func<T, object> toJsonObject,
        Func<int>? totalCount = null)
    {
        var effectiveLimit = EffectiveLimit(limit);
        var shown = records.Take(effectiveLimit).ToList();

        foreach (var record in shown)
        {
            Console.WriteLine(json ? JsonSerializer.Serialize(toJsonObject(record), JsonOptions) : toPlainText(record));
        }

        if (records.Count > effectiveLimit)
        {
            var more = (totalCount?.Invoke() ?? records.Count) - effectiveLimit;
            Console.WriteLine(json
                ? JsonSerializer.Serialize(new { truncated = true, more }, JsonOptions)
                : $"... +{more} more (narrow the query)");
        }
    }

    public static void WriteLine(string plainText, bool json, object? jsonObject = null)
    {
        Console.WriteLine(json ? JsonSerializer.Serialize(jsonObject ?? new { message = plainText }, JsonOptions) : plainText);
    }
}
