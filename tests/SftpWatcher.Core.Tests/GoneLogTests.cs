using Microsoft.Extensions.Time.Testing;
using SftpWatcher.Core;

namespace SftpWatcher.Core.Tests;

/// <summary>取得する前にリモートから消えたファイルの記録: 一括で消されても、1 件ずつ並べてログを埋めない。</summary>
public sealed class GoneLogTests : IDisposable
{
    private readonly TempDirectory _dir = new();
    private readonly FakeRemote _remote = new();
    private readonly ListLog _log = new();
    private LocalFileStore? _store;

    public void Dispose()
    {
        _store?.Dispose();
        _dir.Dispose();
    }

    [Fact]
    public async Task 溜まっている間に一括で消されたら_まとめて記録する()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var options = new WatchOptions
        {
            Connection = new ConnectionSettings { Host = "fake", UserName = "u", Password = "p" },
            RemoteDirectory = "/data/run1",
            LocalDirectory = _dir.Path,
            ScanInterval = TimeSpan.FromSeconds(10),
            StabilityInterval = TimeSpan.FromSeconds(1),
            MinimumFreeSpace = 0,
        };
        _store = new LocalFileStore(_dir.Path, "id");
        _store.Initialize();
        var tracker = new FileStateTracker(options, _store, time);
        var metrics = new WatcherMetrics(time);
        var monitor = new RemoteMonitor(options, tracker, metrics, _log, time, _store);
        var worker = new DownloadWorker(options, tracker, _store, metrics, _log, time, monitor.PathOf, monitor.GetCurrentAttributesAsync, null);
        var session = _remote.Create(options.Connection);
        await session.ConnectAsync(default);

        await monitor.ScanOnceAsync(session, default);
        for (var i = 0; i < 50; i++)
        {
            _remote.Put($"f{i:D3}.img", 100);
        }

        await monitor.ScanOnceAsync(session, default);
        time.Advance(TimeSpan.FromSeconds(2));
        await monitor.ScanOnceAsync(session, default);
        Assert.Equal(50, tracker.GetCounts().Queued);

        // 転送が始まる前に、サーバー側で一括に消された。
        for (var i = 0; i < 50; i++)
        {
            _remote.Remove($"f{i:D3}.img");
        }

        using var stop = new CancellationTokenSource();
        var run = worker.RunAsync(session, stop.Token, default);
        for (var i = 0; i < 1000 && tracker.GetCounts().Queued > 0; i++)
        {
            await Task.Delay(5);
        }

        stop.Cancel();
        await run.WaitAsync(TimeSpan.FromSeconds(10));

        var lines = _log.Entries.Where(e => e.Message.Contains("取得する前にリモートから消え", StringComparison.Ordinal)).Select(e => e.Message).ToList();
        Assert.Equal(2, lines.Count); // 1 件目はそのまま、残りは 1 行に
        Assert.Matches(@"^f\d{3}\.img は取得する前にリモートから消えました。$", lines[0]);
        Assert.Contains("さらに 49 件", lines[1]);
        Assert.Equal(DownloadWorker.GoneLogNames, System.Text.RegularExpressions.Regex.Matches(lines[1], @"f\d{3}\.img").Count); // 先頭の数件の名前だけ
        Assert.Contains("ほか", lines[1]);
    }
}
