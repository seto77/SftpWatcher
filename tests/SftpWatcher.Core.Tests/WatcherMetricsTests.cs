using Microsoft.Extensions.Time.Testing;

namespace SftpWatcher.Core.Tests;

/// <summary>計測の集計 (中央値・95 パーセンタイル・最大)。</summary>
public sealed class WatcherMetricsTests
{
    [Theory]
    [InlineData(new[] { 30.7, 20.9 }, 20.9, 30.7)]      // 受入の試験で逆転した 2 件 (median=30663ms p95=20914ms と出ていた)
    [InlineData(new[] { 5.0 }, 5.0, 5.0)]
    [InlineData(new[] { 3.0, 1.0, 2.0 }, 2.0, 3.0)]
    [InlineData(new[] { 1.0, 2.0, 3.0, 4.0 }, 2.0, 4.0)]
    public void 件数が少なくても_95_パーセンタイルは中央値より小さくならない(double[] seconds, double median, double p95)
    {
        var metrics = new WatcherMetrics(new FakeTimeProvider());
        foreach (var value in seconds)
        {
            metrics.FileDownloaded(TimeSpan.Zero, TimeSpan.Zero, TimeSpan.FromSeconds(value), isBacklog: true);
        }

        var stats = metrics.TransferStats();
        Assert.Equal((median, p95, seconds.Max(), seconds.Length), (stats.Median, stats.P95, stats.Max, stats.Count));
        Assert.True(stats.P95 >= stats.Median);
    }

    [Fact]
    public void 件数が多いときの_95_パーセンタイルは_小さい方から_95_パーセント目の値()
    {
        var sorted = Enumerable.Range(1, 100).Select(i => (double)i).ToArray();
        Assert.Equal(95, WatcherMetrics.Rank(sorted, 0.95));
        Assert.Equal(50, WatcherMetrics.Rank(sorted, 0.5));
        for (var n = 1; n <= 50; n++)
        {
            var values = Enumerable.Range(1, n).Select(i => (double)i).ToArray();
            Assert.True(WatcherMetrics.Rank(values, 0.95) >= WatcherMetrics.Rank(values, 0.5), $"{n} 件");
        }
    }
}
