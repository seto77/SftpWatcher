using Microsoft.Extensions.Time.Testing;
using SftpWatcher.Core;
using SftpWatcher.Core.Sftp;

namespace SftpWatcher.Core.Tests;

/// <summary>「指定した日時以降のファイルだけ取得する」(<see cref="WatchOptions.ModifiedSinceUtc"/>) の選び方を、状態の管理だけで確かめる。</summary>
public sealed class ModifiedSinceTrackerTests : IDisposable
{
    private static readonly DateTime Since = new(2026, 11, 27, 3, 0, 0, DateTimeKind.Utc);

    private readonly TempDirectory _dir = new();
    private readonly FakeTimeProvider _time = new();
    private LocalFileStore? _store;
    private long _scan = 1000;

    public void Dispose()
    {
        _store?.Dispose();
        _dir.Dispose();
    }

    private FileStateTracker Create(DateTime? since = null, ListLog? log = null)
    {
        var options = new WatchOptions
        {
            Connection = new ConnectionSettings { Host = "h", UserName = "u", Password = "p" },
            RemoteDirectory = "/data",
            LocalDirectory = _dir.Path,
            ScanInterval = TimeSpan.FromSeconds(10),
            StabilityInterval = TimeSpan.FromSeconds(2),
            ModifiedSinceUtc = since ?? Since,
        };
        _store = new LocalFileStore(_dir.Path, "id");
        _store.Initialize();
        return new FileStateTracker(options, _store, _time) { Log = log };
    }

    /// <summary>指定の日時から seconds 秒ずらした更新日時のファイル (負なら指定より前)。</summary>
    private static RemoteEntry File(string name, long size, int seconds) =>
        new(name, size, Since.AddSeconds(seconds), RemoteEntryKind.File);

    [Fact]
    public void 指定より前のファイルは追跡せず_どの件数にも数えない()
    {
        var log = new ListLog();
        var tracker = Create(log: log);
        Assert.Equal(ObserveOutcome.None, tracker.Observe(File("old.img", 100, -60), ++_scan));
        Assert.Equal(ObserveOutcome.Discovered, tracker.Observe(File("new.img", 100, 60), _scan));
        Assert.Equal(0, tracker.CompleteScan(_scan)); // 消えたものは無い

        var counts = tracker.GetCounts();
        Assert.Equal(1, counts.OlderThanSince);
        Assert.Equal(1, counts.Tracked);
        Assert.Equal(1, counts.NotFetched);
        Assert.Equal(0, counts.NeedsAttention);
        Assert.Equal(0, counts.VerificationPending);
        Assert.Equal(2, counts.RemoteCountAtLastScan); // サーバー側の件数には入れる
        Assert.False(tracker.IsTracked("old.img"));
        Assert.True(tracker.IsOlderThanSince("old.img"));
        Assert.DoesNotContain(tracker.GetNotFetched().Files, f => f.Name == "old.img");

        // 何度見ても、取得の対象にならない。
        _time.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(ObserveOutcome.None, tracker.Observe(File("old.img", 100, -60), ++_scan));
        Assert.Equal(ObserveOutcome.Queued, tracker.Observe(File("new.img", 100, 60), _scan));
        Assert.True(tracker.TryDequeue(out var file, out _, out _));
        Assert.Equal("new.img", file.Name);
        Assert.False(tracker.TryDequeue(out _, out _, out _));

        // 詳しいログには、1 回だけ理由を書く (見るたびには書かない)。
        Assert.Single(log.DetailEntries, e => e.Message.StartsWith("指定の日時より前なので取得の対象にしない: old.img", StringComparison.Ordinal));
    }

    [Fact]
    public void 境目_指定と同じ日時のファイルは取り_1秒でも前なら取らない()
    {
        var tracker = Create();
        Assert.Equal(ObserveOutcome.Discovered, tracker.Observe(File("same.img", 100, 0), ++_scan));
        Assert.Equal(ObserveOutcome.None, tracker.Observe(File("before.img", 100, -1), _scan));
        Assert.Equal(ObserveOutcome.None, tracker.Observe(new RemoteEntry("tick.img", 100, Since.AddTicks(-1), RemoteEntryKind.File), _scan));
        tracker.CompleteScan(_scan);
        Assert.True(tracker.IsTracked("same.img"));
        Assert.Equal(2, tracker.GetCounts().OlderThanSince);
    }

    [Fact]
    public void 後から更新されて指定より新しくなったら_そのとき取得の対象にする()
    {
        var tracker = Create();
        tracker.Observe(File("a.img", 100, -600), ++_scan);
        tracker.CompleteScan(_scan);
        Assert.Equal(1, tracker.GetCounts().OlderThanSince);

        // サーバー側で書き直された (更新日時が新しくなった)。
        _time.Advance(TimeSpan.FromSeconds(10));
        Assert.Equal(ObserveOutcome.Discovered, tracker.Observe(File("a.img", 200, 30), ++_scan));
        tracker.CompleteScan(_scan);
        Assert.Equal(0, tracker.GetCounts().OlderThanSince);
        _time.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(ObserveOutcome.Queued, tracker.Observe(File("a.img", 200, 30), ++_scan));
    }

    [Fact]
    public void 見えなくなった古い名前は_次の走査の終わりに数えから外す()
    {
        var tracker = Create();
        tracker.Observe(File("a.img", 100, -60), ++_scan);
        tracker.Observe(File("b.img", 100, -60), _scan);
        tracker.CompleteScan(_scan);
        Assert.Equal(2, tracker.GetCounts().OlderThanSince);

        tracker.Observe(File("a.img", 100, -60), ++_scan);
        tracker.CompleteScan(_scan);
        Assert.Equal(1, tracker.GetCounts().OlderThanSince);
        Assert.False(tracker.IsOlderThanSince("b.img"));
    }

    [Fact]
    public void 種別の分からない名前として見えた古い名前も_消えたことにしない()
    {
        var tracker = Create();
        tracker.Observe(File("a.img", 100, -60), ++_scan);
        tracker.CompleteScan(_scan);

        // 一覧で属性が省かれた回 (個別の確認の順番を待っている)。見えてはいる。
        tracker.MarkSeen("a.img", ++_scan);
        tracker.CompleteScan(_scan, ["a.img"]);
        Assert.Equal(1, tracker.GetCounts().OlderThanSince);
        Assert.Equal(1, tracker.GetCounts().RemoteCountAtLastScan);

        // 新着の候補として毎回は確かめない (順繰りの枠で確かめ直す)。
        Assert.Equal(2, tracker.UnknownProbePriority("a.img"));
        Assert.Equal(0, tracker.UnknownProbePriority("unseen.img"));
    }

    [Fact]
    public void 個別の確認で更新日時が指定より前に戻っていたら_追跡をやめて古い名前として数える()
    {
        var tracker = Create();
        tracker.Observe(File("a.img", 100, 10), ++_scan);
        _time.Advance(TimeSpan.FromSeconds(3));
        var ticket = Assert.Single(tracker.TakeDueConfirmations());
        Assert.Equal(ObserveOutcome.None, tracker.ApplyConfirmation(ticket, File("a.img", 100, -10)));
        Assert.False(tracker.IsTracked("a.img"));
        var counts = tracker.GetCounts();
        Assert.Equal(1, counts.OlderThanSince);
        Assert.Equal(0, counts.Tracked);
        Assert.Equal(0, counts.Pending);
    }

    [Fact]
    public void 転送待ちの間に更新日時が指定より前に戻っていたら_一覧で見たときに外す()
    {
        var tracker = Create();
        tracker.Observe(File("a.img", 100, 10), ++_scan);
        _time.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(ObserveOutcome.Queued, tracker.Observe(File("a.img", 100, 10), ++_scan));
        Assert.Equal(ObserveOutcome.None, tracker.Observe(File("a.img", 100, -10), ++_scan));
        Assert.False(tracker.TryDequeue(out _, out _, out _));
        Assert.Equal(0, tracker.GetCounts().Queued);
        Assert.Equal(1, tracker.GetCounts().OlderThanSince);
    }

    [Fact]
    public void 転送の直前や直後に取り直した属性が指定より前なら_取得せずに外す()
    {
        var tracker = Create();
        tracker.Observe(File("a.img", 100, 10), ++_scan);
        _time.Advance(TimeSpan.FromSeconds(2));
        tracker.Observe(File("a.img", 100, 10), ++_scan);
        Assert.True(tracker.TryDequeue(out var file, out _, out _));

        // 転送を受け持つ側が、取り直した属性で「変わった」と知らせる (DownloadWorker の転送前・転送後の確認)。
        tracker.MarkChanged(file, File("a.img", 100, -5));
        var counts = tracker.GetCounts();
        Assert.Equal(0, counts.Downloading);
        Assert.Equal(0, counts.Tracked);
        Assert.Equal(1, counts.OlderThanSince);

        // 属性が分からないまま「変わった」(受け取った大きさが違う、など) なら、ふつうどおり安定待ちへ戻す。
        tracker.Observe(File("b.img", 100, 10), ++_scan);
        _time.Advance(TimeSpan.FromSeconds(2));
        tracker.Observe(File("b.img", 100, 10), ++_scan);
        Assert.True(tracker.TryDequeue(out var other, out _, out _));
        tracker.MarkChanged(other, null);
        Assert.Equal(FileState.Stabilizing, other.State);
    }

    [Fact]
    public void 転送中のものは_一覧で古く見えても_転送の側の確認に任せる()
    {
        var tracker = Create();
        tracker.Observe(File("a.img", 100, 10), ++_scan);
        _time.Advance(TimeSpan.FromSeconds(2));
        tracker.Observe(File("a.img", 100, 10), ++_scan);
        Assert.True(tracker.TryDequeue(out var file, out _, out _));
        tracker.Observe(File("a.img", 100, -10), ++_scan);
        Assert.Equal(FileState.Downloading, file.State);
        Assert.True(tracker.IsTracked("a.img"));
    }

    [Fact]
    public void 取得済みの画像は_サーバー側の日時が指定より前に戻っても_取得後の変化として扱う()
    {
        var tracker = Create();
        tracker.Observe(File("a.img", 100, 10), ++_scan);
        _time.Advance(TimeSpan.FromSeconds(2));
        tracker.Observe(File("a.img", 100, 10), ++_scan);
        Assert.True(tracker.TryDequeue(out var file, out _, out _));
        tracker.MarkCompleted(file, _dir.File("a.img"));

        Assert.Equal(ObserveOutcome.ChangedAfterCompletion, tracker.Observe(File("a.img", 100, -100), ++_scan));
        tracker.CompleteScan(_scan);
        var counts = tracker.GetCounts();
        Assert.Equal(1, counts.Completed);
        Assert.Equal(1, counts.ChangedAfterCompletion);
        Assert.Equal(0, counts.OlderThanSince);
    }

    [Fact]
    public void 保存先にある同じ名前のファイルが古いサーバー側の名前なら_照合も要確認もせず_手元だけの名前にも数えない()
    {
        System.IO.File.WriteAllBytes(_dir.File("same.img"), new byte[100]);
        System.IO.File.WriteAllBytes(_dir.File("other.img"), new byte[5]);
        var tracker = Create();
        tracker.Observe(File("same.img", 100, -60), ++_scan);   // 指定がなければ照合待ち
        tracker.Observe(File("other.img", 100, -60), _scan);    // 指定がなければ要確認 (大きさが違う)
        tracker.CompleteScan(_scan);

        var counts = tracker.GetCounts();
        Assert.Equal(0, counts.VerificationPending);
        Assert.Equal(0, counts.NeedsAttention);
        Assert.Equal(0, counts.LocalOnlyFiles);
        Assert.Equal(2, counts.OlderThanSince);
        Assert.Equal(new byte[5], System.IO.File.ReadAllBytes(_dir.File("other.img")));
    }

    [Fact]
    public void 古いリンクの先は_間隔を空けて確かめ直す()
    {
        var tracker = Create();
        tracker.Observe(File("link.img", 100, -60), ++_scan, viaLink: true);
        tracker.CompleteScan(_scan);
        Assert.Equal(1, tracker.GetCounts().OlderThanSince);

        // 確かめ直すまで (最初は 10 秒) は、一覧に出ても先を問い合わせない。見えたことは記録する (消えたことにしない)。
        Assert.True(tracker.DeferOldLink("link.img", ++_scan));
        tracker.CompleteScan(_scan);
        Assert.Equal(1, tracker.GetCounts().OlderThanSince);
        _time.Advance(FileStateTracker.OldLinkRecheckDelays[0]);
        Assert.False(tracker.DeferOldLink("link.img", ++_scan));

        // 先がまだ古ければ、間隔を広げる (30 秒)。
        tracker.Observe(File("link.img", 100, -60), _scan, viaLink: true);
        _time.Advance(FileStateTracker.OldLinkRecheckDelays[0]);
        Assert.True(tracker.DeferOldLink("link.img", ++_scan));
        _time.Advance(FileStateTracker.OldLinkRecheckDelays[1]);
        Assert.False(tracker.DeferOldLink("link.img", ++_scan));

        // 先が新しくなっていれば、ふつうのリンクとして追跡する。
        Assert.Equal(ObserveOutcome.Discovered, tracker.Observe(File("link.img", 100, 5), _scan, viaLink: true));
        Assert.True(tracker.IsLink("link.img"));
        Assert.False(tracker.DeferOldLink("link.img", ++_scan));

        // 通常のファイルとして古い名前は、リンクの間隔の対象ではない (一覧に日時が出るので、毎回見比べる)。
        tracker.Observe(File("plain.img", 100, -60), _scan);
        Assert.False(tracker.DeferOldLink("plain.img", ++_scan));
    }

    [Fact]
    public void 指定が無ければ_古いファイルもこれまでどおり全部を取る()
    {
        var options = new WatchOptions
        {
            Connection = new ConnectionSettings { Host = "h", UserName = "u", Password = "p" },
            RemoteDirectory = "/data",
            LocalDirectory = _dir.Path,
        };
        _store = new LocalFileStore(_dir.Path, "id");
        _store.Initialize();
        var tracker = new FileStateTracker(options, _store, _time);
        Assert.Null(tracker.ModifiedSinceUtc);
        Assert.Equal(ObserveOutcome.Discovered, tracker.Observe(new RemoteEntry("a.img", 1, new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc), RemoteEntryKind.File), ++_scan));
        Assert.Equal(0, tracker.GetCounts().OlderThanSince);
        Assert.False(tracker.DeferOldLink("a.img", _scan));
    }

    [Fact]
    public void 指定の日時は協定世界時にそろえて比べる()
    {
        var local = new DateTime(2026, 11, 27, 12, 0, 0, DateTimeKind.Local);
        Assert.Equal(local.ToUniversalTime(), ModifiedSince.ToUtc(local));
        Assert.Equal(DateTimeKind.Utc, ModifiedSince.ToUtc(local)!.Value.Kind);
        Assert.Equal(DateTimeKind.Utc, ModifiedSince.ToUtc(new DateTime(2026, 11, 27, 3, 0, 0, DateTimeKind.Unspecified))!.Value.Kind);
        Assert.Null(ModifiedSince.ToUtc(null));

        // 地方時で渡しても、同じ瞬間として比べる。
        var tracker = Create(since: Since.ToLocalTime());
        Assert.Equal(Since, tracker.ModifiedSinceUtc);
        Assert.Equal(ObserveOutcome.Discovered, tracker.Observe(File("same.img", 1, 0), ++_scan));
        Assert.Equal(ObserveOutcome.None, tracker.Observe(File("before.img", 1, -1), _scan));

        // 画面から来る値: 秒を切り捨てて、協定世界時にする。
        var typed = new DateTime(2026, 11, 27, 9, 30, 45, DateTimeKind.Unspecified);
        var utc = ModifiedSince.FromLocal(typed);
        Assert.Equal(DateTimeKind.Utc, utc.Kind);
        Assert.Equal(new DateTime(2026, 11, 27, 9, 30, 0, DateTimeKind.Local).ToUniversalTime(), utc);
        Assert.Equal("2026/11/27 09:30", ModifiedSince.Text(utc));
    }
}

/// <summary>走査・リンク・名前で先に探す仕組みと合わせた、日時の指定の選び方。</summary>
public sealed class ModifiedSinceMonitorTests : IDisposable
{
    private readonly TempDirectory _dir = new();
    private readonly FakeRemote _remote = new();
    private readonly ListLog _log = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 27, 3, 0, 0, TimeSpan.Zero));
    private LocalFileStore? _store;
    private double _listingSeconds = 0.2;

    public ModifiedSinceMonitorTests()
    {
        _remote.ListingMeasurement = n => ServerProfileTests.Listing(Math.Max(1, n), 100, _listingSeconds, openMs: 5);
    }

    public void Dispose()
    {
        _store?.Dispose();
        _dir.Dispose();
    }

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    private WatchOptions Options() => new()
    {
        Connection = new ConnectionSettings { Host = "fake", UserName = "u", Password = "p" },
        RemoteDirectory = "/data/run1",
        LocalDirectory = _dir.Path,
        ScanInterval = TimeSpan.FromSeconds(10),
        StabilityInterval = TimeSpan.FromSeconds(2),
        MinimumFreeSpace = 0,
        NameOnlyListingWhenSlow = false,
        ModifiedSinceUtc = Now,
    };

    private async Task<(FileStateTracker Tracker, RemoteMonitor Monitor, ISftpSession Session)> Start(WatchOptions options)
    {
        _store = new LocalFileStore(_dir.Path, "id");
        _store.Initialize();
        var tracker = new FileStateTracker(options, _store, _time);
        var monitor = new RemoteMonitor(options, tracker, new WatcherMetrics(_time), _log, _time);
        var session = _remote.Create(options.Connection);
        await session.ConnectAsync(default);
        return (tracker, monitor, session);
    }

    private async Task Scans(RemoteMonitor monitor, ISftpSession session, int count)
    {
        for (var i = 0; i < count; i++)
        {
            await monitor.ScanOnceAsync(session, default);
            _time.Advance(TimeSpan.FromSeconds(1));
        }
    }

    [Fact]
    public async Task リンクは先の日時で選び_古いリンクの先を毎回は問い合わせない()
    {
        var options = Options();
        _remote.PutLink("old.img", [1, 2, 3], Now.AddMinutes(-5));
        _remote.PutLink("new.img", [4, 5, 6], Now.AddMinutes(1));
        _remote.Put("plain.img", 10, Now.AddMinutes(-5));
        var (tracker, monitor, session) = await Start(options);

        await Scans(monitor, session, 5);
        Assert.True(tracker.IsTracked("new.img"));
        Assert.False(tracker.IsTracked("old.img"));
        Assert.Equal(2, tracker.GetCounts().OlderThanSince);
        Assert.Equal(0, monitor.UnresolvedSymlinks);

        // 5 回の走査 (5 秒) の間に、古いリンクの先を問い合わせたのは最初の 1 回だけ。
        Assert.Single(_remote.TargetLookupNames, n => n == "old.img");

        // リンクの先が書き直されて新しくなったら、確かめ直したときに取得の対象にする。
        _remote.PutLink("old.img", [7, 8, 9], Now);
        _time.Advance(FileStateTracker.OldLinkRecheckDelays[0]);
        await Scans(monitor, session, 1);
        Assert.True(tracker.IsTracked("old.img"));
        Assert.True(tracker.IsLink("old.img"));
        Assert.Equal(1, tracker.GetCounts().OlderThanSince);
    }

    [Fact]
    public async Task 最初の走査の終わりに_指定より前で取得しない件数をログに出す()
    {
        var options = Options();
        _remote.Put("a.img", 10, Now.AddDays(-1));
        _remote.Put("b.img", 10, Now.AddDays(-1));
        _remote.Put("c.img", 10, Now.AddSeconds(1));
        var (tracker, monitor, session) = await Start(options);
        await Scans(monitor, session, 1);
        Assert.True(_log.Contains($"更新日時が指定の日時 ({ModifiedSince.Text(options.ModifiedSinceUtc!.Value)}) より前のファイル 2 件は、取得していません"));
        Assert.Equal(1, tracker.GetCounts().NotFetched);
    }

    [Fact]
    public async Task 名前の予測で見つけた名前も_指定より前なら取らず_問い合わせ直さない()
    {
        var options = Options();
        for (var i = 1; i <= 10; i++)
        {
            _remote.Put($"det_{i:D6}.img", 100, Now.AddMinutes(-20 + i));
        }

        var (tracker, monitor, session) = await Start(options);
        _listingSeconds = 30;
        await Scans(monitor, session, 2);
        Assert.True(monitor.Fast.Active);
        Assert.Equal(10, tracker.GetCounts().OlderThanSince);

        // 古い日時のまま置かれた次の番号 (前の実験から写した画像など)。予測で見つけても、取得の対象にしない。
        _remote.Put("det_000011.img", 100, Now.AddMinutes(-1));
        await monitor.Fast.StepAsync(session, default);
        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.False(tracker.IsTracked("det_000011.img"));
        Assert.True(tracker.IsKnown("det_000011.img"));
        Assert.Single(_remote.SelfLookupNames, n => n == "det_000011.img");

        // 新しい画像は、予測で見つけて追跡する。古いと分かった名前は、名前で問い合わせ直さない。
        _remote.Put("det_000012.img", 100, Now.AddSeconds(1));
        await monitor.Fast.StepAsync(session, default);
        _time.Advance(TimeSpan.FromSeconds(1));
        await monitor.Fast.StepAsync(session, default);
        Assert.True(tracker.IsTracked("det_000012.img"));
        Assert.Single(_remote.SelfLookupNames, n => n == "det_000011.img");
    }
}

/// <summary>監視の全体 (転送・保存先・やり直し) で、日時の指定を確かめる。</summary>
public sealed class ModifiedSinceWatcherTests : IDisposable
{
    private readonly TempDirectory _dir = new();
    private readonly FakeRemote _remote = new();
    private readonly ListLog _log = new();

    public void Dispose() => _dir.Dispose();

    private WatcherController Start(DateTime? since)
    {
        var controller = new WatcherController(new WatchOptions
        {
            Connection = new ConnectionSettings { Host = "fake", UserName = "u", Password = "p" },
            RemoteDirectory = "/data/run1",
            LocalDirectory = _dir.Path,
            ScanInterval = TimeSpan.FromMilliseconds(100),
            StabilityInterval = TimeSpan.FromMilliseconds(150),
            MinimumFreeSpace = 0,
            AutoRefetchStability = TimeSpan.FromMilliseconds(300),
            ModifiedSinceUtc = since,
        }, _remote, _log);
        controller.Start();
        return controller;
    }

    private static async Task Until(Func<bool> condition, string what, int timeoutMs = 10000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline)
            {
                Assert.Fail("時間内に条件が成り立ちませんでした: " + what);
            }

            await Task.Delay(20);
        }
    }

    [Fact]
    public async Task 指定より前のファイルは取得せず_新しいファイルだけを取る()
    {
        var since = DateTime.UtcNow.AddMinutes(-1);
        for (var i = 0; i < 5; i++)
        {
            _remote.Put($"old_{i}.img", 100 + i, since.AddHours(-1));
        }

        _remote.Put("new_0.img", 200, since.AddSeconds(10));
        await using var controller = Start(since);
        await Until(() => controller.GetStatus().Counts.Completed == 1, "新しいファイルの取得");

        // 後から現れた新しいファイルも取る。古い日時で置かれたものは取らない。
        _remote.Put("new_1.img", 300);
        _remote.Put("old_late.img", 50, since.AddDays(-3));
        await Until(() => controller.GetStatus().Counts.Completed == 2, "後から現れた新しいファイル");
        var scans = controller.Metrics.ScanCount;
        await Until(() => controller.Metrics.ScanCount >= scans + 3, "その後の走査");

        var status = controller.GetStatus();
        Assert.Equal(6, status.Counts.OlderThanSince);
        Assert.Equal(0, status.Counts.NotFetched);
        Assert.Equal(0, status.Counts.NeedsAttention);
        Assert.Equal(8, status.Counts.RemoteCountAtLastScan);
        Assert.Equal(new[] { "new_0.img", "new_1.img" }, _remote.DownloadedNames.Order(StringComparer.Ordinal).ToArray());
        Assert.False(File.Exists(_dir.File("old_0.img")));
        Assert.True(_log.Contains("更新日時が " + ModifiedSince.Text(since) + " 以降のものだけ"));
    }

    [Fact]
    public async Task 途中で日時を変えて始め直しても_取得済みの画像はそのまま_以後は新しい日時で選ぶ()
    {
        var t0 = DateTime.UtcNow.AddHours(-2);
        _remote.Put("a.img", 100, t0);
        _remote.Put("b.img", 100, t0.AddMinutes(30));
        await using (var first = Start(since: null))
        {
            await Until(() => first.GetStatus().Counts.Completed == 2, "指定なしで全部を取得");
            await first.StopAsync();
        }

        // 日時を、取得済みの 2 枚より後にして始め直す。その間に、古い日時のファイルが 1 枚増えた。
        _remote.Put("c.img", 100, t0.AddMinutes(10));
        var downloads = _remote.Downloads;
        await using var second = Start(since: t0.AddHours(1));
        await Until(() => second.Metrics.ScanCount >= 1, "始め直した後の走査");
        var scans = second.Metrics.ScanCount;
        await Until(() => second.Metrics.ScanCount >= scans + 3, "その後の走査");

        var counts = second.GetStatus().Counts;
        Assert.Equal(2, counts.Completed);
        Assert.Equal(1, counts.OlderThanSince);
        Assert.Equal(0, counts.NotFetched);
        Assert.Equal(downloads, _remote.Downloads);
        Assert.True(File.Exists(_dir.File("a.img")));
        Assert.False(File.Exists(_dir.File("c.img")));

        // 取得済みの画像がサーバー側で書き直されたら、ふだんどおり自動で取り直す (日時の指定で消したり、外したりしない)。
        _remote.Put("a.img", FakeRemote.ContentFor("a.img", 150), t0.AddHours(3));
        await Until(() => File.Exists(_dir.File("a.img")) && new FileInfo(_dir.File("a.img")).Length == 150, "取得済みの画像の取り直し", 20000);
    }
}
