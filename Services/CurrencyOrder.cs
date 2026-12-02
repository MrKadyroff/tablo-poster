namespace LedImageUpdaterService.Services;

/// <summary>
/// Order of currencies on the board when they are taken automatically from the point's rates:
/// USD, EUR, RUB, CNY first (when the point has them), the rest A→Z. Gold bars and KZT are skipped.
/// Shared by the settings window and the composer so the preview and the board always agree.
/// </summary>
public static class CurrencyOrder
{
    public static readonly string[] Priority = ["USD", "EUR", "RUB", "CNY"];

    public static List<string> Order(IEnumerable<string> codes)
    {
        var set = codes.Select(c => (c ?? "").Trim().ToUpperInvariant())
            .Where(c => c.Length > 0 && c != "KZT" && !c.StartsWith("GOLD", StringComparison.Ordinal))
            .Distinct().ToList();
        return Priority.Where(set.Contains)
            .Concat(set.Except(Priority).OrderBy(c => c, StringComparer.Ordinal)).ToList();
    }

    /// <summary>Column-major split: the top currencies go into the first column, evenly over <paramref name="cols"/> columns.</summary>
    public static List<List<string>> Split(IReadOnlyList<string> codes, int cols)
    {
        cols = Math.Max(1, cols);
        int rows = Math.Max(1, (codes.Count + cols - 1) / cols);
        return Enumerable.Range(0, cols).Select(c => codes.Skip(c * rows).Take(rows).ToList()).ToList();
    }
}
