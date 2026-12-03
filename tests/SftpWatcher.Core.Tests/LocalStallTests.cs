using System.Security.Cryptography;
using Microsoft.Extensions.Time.Testing;
using SftpWatcher.Core;
using SftpWatcher.Core.Sftp;

namespace SftpWatcher.Core.Tests;

/// <summary>
/// 保存先 (NAS・共有) が固まったときに、保存先だけの処理 (届くかの確認・空き容量・差し替え待ちの版の入れ替え・古い保存先の後始末) が
/// 見張りの印を持っていて、「保存先の処理が進んでいません」が出ること。
/// </summary>
public sealed class LocalStallTests : IDisposable
{
    private readonly TempDirectory _dir = new();
    private readonly FakeRemote _remote = new();
    private readonly ListLog _log = new();
    private readonly ManualResetEventSlim _block = new(true);
    private readonly List<LocalFileStore> _stores = [];

    public void Dispose()
    {
        _block.Set();
        foreach (var store in _stores)
        {
            store.Dispose();
        }

        _dir.Dispose();
    }

    private WatchOptions Options() => new()
    {
        Connection = new ConnectionSettings { Host = "fake", UserName = "u", Password = "p" },
        RemoteDirectory = "/data/run1",
        LocalDirectory = _dir.Path,
        ScanInterval = TimeSpan.FromSeconds(1),
        StabilityInterval = TimeSpan.FromMilliseconds(500),
        MinimumFreeSpace = 0,
    };

    private LocalFileStore Store(Func<long>? availableSpace = null)
    {
        var store = new LocalFileStore(_dir.Path, "id", availableSpace);
        store.Initialize();
        _stores.Add(store);
        return store;
    }

    /// <summary>見張りに、その段階の印が付くまで (実時間で) 待つ。</summary>
    private static async Task UntilMarked(ActivityWatch watch, ActivityStage stage)
    {
        for (var i = 0; i < 1000 && !watch.Snapshot().Any(s => s.Stage == stage); i++)
        {
            await Task.Delay(5);
        }

        Assert.Contains(watch.Snapshot(), s => s.Stage == stage);
    }

    private static void AssertLocalStall(ActivityWatch watch, string stageText, string? connection = null)
    {
        var stall = WatcherController.DescribeStall(watch.Snapshot());
        Assert.Contains("保存先の処理が進んでいません", stall.LocalNote);
        Assert.Contains(stageText, stall.LocalNote);
        if (connection is not null)
        {
            Assert.Contains(connection, stall.LocalNote);
        }

        Assert.Null(stall.Note); // 通信の知らせにはしない
    }

    [Fact]
    public async Task 保存先に届くかの確認が戻らないとき_保存先の処理が進んでいないと知らせる()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var watch = new ActivityWatch(time);
        var store = Store();
        var options = Options();
        var tracker = new FileStateTracker(options, store, time);
        var monitor = new RemoteMonitor(options, tracker, new WatcherMetrics(time), _log, time, store)
        {
            DestinationReachable = () => _block.Wait(TimeSpan.FromSeconds(60)),
            Watch = watch,
        };
        var session = _remote.Create(options.Connection);
        await session.ConnectAsync(default);

        _block.Reset(); // Directory.Exists が戻らない (固まった NAS)
        using var stop = new CancellationTokenSource();
        var run = Task.Run(() => monitor.RunAsync(session, stop.Token));
        await UntilMarked(watch, ActivityStage.LocalCheck);
        time.Advance(WatcherController.LocalWarningAfter + TimeSpan.FromSeconds(10));
        AssertLocalStall(watch, "保存先の確認", "保存先");

        stop.Cancel();
        _block.Set();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Empty(watch.Snapshot()); // 終われば印は外れる
    }

    [Fact]
    public async Task 空き容量の確認が戻らないとき_転送の接続の名前つきで知らせる()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var watch = new ActivityWatch(time);
        var store = Store(() =>
        {
            _block.Wait(TimeSpan.FromSeconds(60));
            return long.MaxValue / 4;
        });
        var options = Options();
        var tracker = new FileStateTracker(options, store, time);
        var metrics = new WatcherMetrics(time);
        var monitor = new RemoteMonitor(options, tracker, metrics, _log, time, store);
        var worker = new DownloadWorker(options, tracker, store, metrics, _log, time, monitor.PathOf, monitor.GetCurrentAttributesAsync, null, watch);
        var session = _remote.Create(options.Connection);
        await session.ConnectAsync(default);

        await monitor.ScanOnceAsync(session, default); // 空のフォルダ。以後に現れるものは新着。
        _remote.Put("a.img", 2000);
        await monitor.ScanOnceAsync(session, default);
        time.Advance(TimeSpan.FromSeconds(2));
        await monitor.ScanOnceAsync(session, default);
        Assert.Equal(1, tracker.GetCounts().Queued);

        _block.Reset(); // 空き容量の問い合わせ (GetDiskFreeSpaceEx) が戻らない
        using var stop = new CancellationTokenSource();
        var run = Task.Run(() => worker.RunAsync(session, stop.Token, default, "転送用 1"));
        await UntilMarked(watch, ActivityStage.LocalCheck);
        time.Advance(WatcherController.LocalWarningAfter + TimeSpan.FromSeconds(10));
        AssertLocalStall(watch, "保存先の確認", "転送用 1");

        _block.Set();
        for (var i = 0; i < 1000 && tracker.GetCounts().Completed == 0; i++)
        {
            await Task.Delay(5);
        }

        stop.Cancel();
        await run.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, tracker.GetCounts().Completed);
    }

    [Fact]
    public async Task 保存先が戻った後に古い保存先を閉じる処理が戻らないとき_保存先の処理が進んでいないと知らせる()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var probe = new ToggleProbe();
        _remote.Put("a.img", 2000);
        await using var controller = new WatcherController(Options(), _remote, _log, time)
        {
            DestinationProbe = probe,
            BeforeRestartDispose = _ => _block.Wait(TimeSpan.FromSeconds(60)),
        };
        controller.Start();
        await Advance(time, () => controller.GetStatus().Counts.Completed == 1, "最初の取得");

        probe.Reachable = false;
        await Advance(time, () => controller.State == WatcherState.DestinationUnavailable, "保存先の待機");

        // 戻った。古い保存先を閉じる処理が戻らない (外れていた媒体の上のハンドル)。
        _block.Reset();
        probe.Reachable = true;
        await Advance(time, () => controller.GetStatus().LongestIdle is { Stage: ActivityStage.ClosingLocal }, "古い保存先を閉じる処理");
        time.Advance(WatcherController.LocalWarningAfter + TimeSpan.FromSeconds(10));
        var status = controller.GetStatus();
        Assert.Contains("保存先の処理が進んでいません", status.LocalStallNote);
        Assert.Contains("保存先の後始末", status.LocalStallNote);
        Assert.NotEqual(WatcherState.Watching, status.State);

        _block.Set();
        await Advance(time, () => controller.State == WatcherState.Watching, "再開");
    }

    private static async Task Advance(FakeTimeProvider time, Func<bool> until, string what)
    {
        for (var i = 0; i < 4000 && !until(); i++)
        {
            time.Advance(TimeSpan.FromMilliseconds(500));
            await Task.Delay(5);
        }

        Assert.True(until(), "時間内に条件が成り立ちませんでした: " + what);
    }

    private sealed class ToggleProbe : IDestinationProbe
    {
        public volatile bool Reachable = true;

        public bool IsReachable(string directory, string stateDirectory) => Reachable;

        public DestinationCheck Check(LocalFileStore store, string? expectedId) =>
            Reachable ? new DestinationCheck(true, null) : DestinationCheck.NotReachable;
    }

    private static string Sha(byte[] content) => Convert.ToHexStringLower(SHA256.HashData(content));

    private static string WriteTemp(LocalFileStore store, byte[] content)
    {
        using var temp = store.CreateTemp(content.Length, out var path);
        temp.Write(content);
        temp.Flush();
        return path;
    }
}
