using System.Globalization;

namespace SftpWatcher.Benchmark;

/// <summary>測定値の要約 (平均・中央値・95 パーセンタイル・最大)。</summary>
public static class Stats
{
    public static string Summarize(IReadOnlyList<double> seconds)
    {
        if (seconds.Count == 0)
        {
            return "n=0";
        }

        var sorted = seconds.OrderBy(x => x).ToArray();
        return string.Create(CultureInfo.InvariantCulture,
            $"n={sorted.Length} mean={sorted.Average():F3}s median={Percentile(sorted, 0.5):F3}s p95={Percentile(sorted, 0.95):F3}s min={sorted[0]:F3}s max={sorted[^1]:F3}s");
    }

    public static double Percentile(double[] sorted, double p)
    {
        if (sorted.Length == 1)
        {
            return sorted[0];
        }

        var rank = p * (sorted.Length - 1);
        var lower = (int)Math.Floor(rank);
        var upper = (int)Math.Ceiling(rank);
        return sorted[lower] + (sorted[upper] - sorted[lower]) * (rank - lower);
    }
}
