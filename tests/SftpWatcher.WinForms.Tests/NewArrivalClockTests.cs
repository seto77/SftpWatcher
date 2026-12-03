using SftpWatcher.Core;
using SftpWatcher.Core.Tests;
using Xunit;

namespace SftpWatcher.WinForms.Tests;

/// <summary>
/// 小窓の「新着保存」の時計のもとになる値 (<see cref="WatcherStatus.LastNewArrivalSavedUtc"/>) を、偽のサーバーを相手に確かめる。
/// 進むのは、監視中に新しく見つけた画像を通常の転送で確定したときだけ。
/// </summary>
public sealed class NewArrivalClockTests : IDisposable
{
    private readonly TempDirectory _dir = new();
    private readonly FakeRemote _remote = new();
    private readonly ListLog _log = new();
    private readonly List<CompletedFile> _notified = [];
    private FileStream? _heldOpen;

    public void Dispose()
    {
        _heldOpen?.Dispose();
        _dir.Dispose();
    }

    private WatcherController Start(bool autoRefetch = true)
    {
        var controller = new WatcherController(
            new WatchOptions
            {
                Connection = new ConnectionSettings { Host = "fake", UserName = "u", Password = "p" },
                RemoteDirectory = "/data/run1",
                LocalDirectory = _dir.Path,
                ScanInterval = TimeSpan.FromMilliseconds(100),
                StabilityInterval = TimeSpan.FromMilliseconds(150),
                MinimumFreeSpace = 0,

                // 取得した後の内容の読み直しは、この試験の対象ではない。
                ContentRecheckDelays = [],

                // 自動の取り直しは、サーバー側が変わらなくなったことを確かめてから始まる。試験では、その時間を短くする。
                AutoRefetchChanged = autoRefetch,
                AutoRefetchStability = TimeSpan.FromMilliseconds(300),
            },
            _remote,
            _log);
        lock (_notified)
        {
            _notified.Clear();
        }

        controller.FileCompleted += file =>
        {
            lock (_notified)
            {
                _notified.Add(file);
            }
        };
        controller.Start();
        return controller;
    }

    private CompletedFile[] Notified()
    {
        lock (_notified)
        {
            return [.. _notified];
        }
    }

    private static async Task Until(Func<bool> condition, string what, int timeoutMs = 15000)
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

    /// <summary>走査が何回か回るのを待つ (「進まないこと」を確かめる前に、進む機会を与える)。</summary>
    private static async Task Scans(WatcherController controller, int count = 3)
    {
        var from = controller.Metrics.ScanCount;
        await Until(() => controller.Metrics.ScanCount >= from + count, "走査");
    }

    [Fact]
    public async Task 監視を始めたときに溜まっていた分では進まず_その後の新着で進む()
    {
        for (var i = 0; i < 5; i++)
        {
            _remote.Put($"old_{i}.img", 100 + i);
        }

        await using var controller = Start();
        await Until(() => controller.GetStatus().Counts.Completed == 5, "溜まっていた 5 件の取得");
        await Scans(controller);

        var status = controller.GetStatus();
        Assert.Null(status.LastNewArrivalSavedUtc);
        Assert.Equal(0, status.NewArrivalsSaved);
        Assert.NotNull(status.LastSuccessfulScanUtc);
        Assert.True(status.ScanSucceededThisConnection);
        Assert.Equal(5, status.FilesDownloaded);

        // 監視中に新しく現れた画像が手元に確定すると、進む。
        var before = DateTime.UtcNow;
        _remote.Put("new_1.img", 200);
        await Until(() => controller.GetStatus().NewArrivalsSaved == 1, "新着 1 件の確定");
        status = controller.GetStatus();
        Assert.Equal(6, status.Counts.Completed);
        Assert.InRange(status.LastNewArrivalSavedUtc!.Value, before.AddSeconds(-1), DateTime.UtcNow.AddSeconds(1));

        // 1 件につき 1 回だけ。
        var first = status.LastNewArrivalSavedUtc;
        await Scans(controller);
        Assert.Equal(1, controller.GetStatus().NewArrivalsSaved);
        Assert.Equal(first, controller.GetStatus().LastNewArrivalSavedUtc);

        _remote.Put("new_2.img", 200);
        await Until(() => controller.GetStatus().NewArrivalsSaved == 2, "新着 2 件目の確定");
        Assert.True(controller.GetStatus().LastNewArrivalSavedUtc >= first);
    }

    [Fact]
    public async Task 履歴からの再発見では進まない()
    {
        _remote.Put("a.img", 100);
        _remote.Put("b.img", 100);
        await using (var first = Start())
        {
            await Until(() => first.GetStatus().Counts.Completed == 2, "最初の取得");
            _remote.Put("c.img", 100);
            await Until(() => first.GetStatus().NewArrivalsSaved == 1, "新着の確定");
            await first.StopAsync();
        }

        var downloads = _remote.Downloads;

        // 監視をやり直す (アプリを起動し直したのと同じ)。取得済みの 3 件は、履歴と手元のファイルから再発見される。
        await using var second = Start();
        await Until(() => second.GetStatus().Counts.Completed == 3, "履歴からの再発見");
        await Scans(second);

        Assert.Equal(downloads, _remote.Downloads);
        Assert.Null(second.GetStatus().LastNewArrivalSavedUtc);
        Assert.Equal(0, second.GetStatus().NewArrivalsSaved);
    }

    [Fact]
    public async Task 利用者の指示による取り直しでは進まない()
    {
        // 自動の取り直しを止めてある (知らせるだけで、取り直しは利用者の指示を待つ)。
        await using var controller = Start(autoRefetch: false);
        await Until(() => controller.GetStatus().ScanSucceededThisConnection, "最初の走査");

        var modified = DateTime.UtcNow.AddMinutes(-5);
        _remote.Put("shot.img", FakeRemote.ContentFor("v1", 300), modified);
        await Until(() => controller.GetStatus().NewArrivalsSaved == 1, "新着の確定");
        var saved = controller.GetStatus().LastNewArrivalSavedUtc;

        // 取得した後で、サーバー側のファイルが書き換わった (大きさと更新日時が変わる)。
        _remote.Put("shot.img", FakeRemote.ContentFor("v2", 400), modified.AddMinutes(1));
        await Until(() => controller.GetStatus().Counts.ChangedAfterCompletion == 1, "取得後の変化の検出");
        await Scans(controller);
        Assert.Equal(0, controller.GetStatus().AutoRefetched);
        Assert.Equal(1, controller.GetStatus().NewArrivalsSaved);

        Assert.Equal(1, controller.RefetchChanged(["shot.img"]));
        await Until(() => controller.GetStatus() is { RefetchReplaced: 1, Counts.ChangedAfterCompletion: 0, Counts.Pending: 0 }, "取り直し");
        await Scans(controller);

        // 取り直しは新しい画像の到着ではないので、時計は進めない。取得の件数にも数えない。
        Assert.Equal(FakeRemote.ContentFor("v2", 400), File.ReadAllBytes(_dir.File("shot.img")));
        var status = controller.GetStatus();
        Assert.Equal(1, status.NewArrivalsSaved);
        Assert.Equal(saved, status.LastNewArrivalSavedUtc);
        Assert.Equal(1, status.FilesDownloaded);
        var again = Assert.Single(Notified(), file => file.IsRefetch);
        Assert.False(again.IsAutoRefetch);
        Assert.False(again.IsBacklog);

        // 取り直した後に現れた新しい画像では、また進む。
        _remote.Put("shot2.img", 300);
        await Until(() => controller.GetStatus().NewArrivalsSaved == 2, "取り直しの後の新着");
    }

    [Fact]
    public async Task 自動の取り直しでは進まない()
    {
        await using var controller = Start();
        await Until(() => controller.GetStatus().ScanSucceededThisConnection, "最初の走査");

        var modified = DateTime.UtcNow.AddMinutes(-5);
        _remote.Put("shot.img", FakeRemote.ContentFor("v1", 300), modified);
        await Until(() => controller.GetStatus().NewArrivalsSaved == 1, "新着の確定");
        var saved = controller.GetStatus().LastNewArrivalSavedUtc;

        // 取得した後で、サーバー側のファイルが書き換わった。何もしなくても、自動で取り直される。
        _remote.Put("shot.img", FakeRemote.ContentFor("v2", 400), modified.AddMinutes(1));
        await Until(() => controller.GetStatus() is { AutoRefetched: 1, AutoRefetchInProgress: 0, Counts.Pending: 0 }, "自動の取り直し", 30000);
        await Scans(controller);

        Assert.Equal(FakeRemote.ContentFor("v2", 400), File.ReadAllBytes(_dir.File("shot.img")));
        var status = controller.GetStatus();
        Assert.Equal(1, status.RefetchReplaced);
        Assert.Equal(1, status.NewArrivalsSaved);
        Assert.Equal(saved, status.LastNewArrivalSavedUtc);
        Assert.Equal(1, status.FilesDownloaded);
        var again = Assert.Single(Notified(), file => file.IsRefetch);
        Assert.True(again.IsAutoRefetch);

        // 取り直しの通知は、新着と同じ「監視中に見つけたもの」の形で届く (IsBacklog = false)。新着と区別できるのは IsRefetch だけ。
        Assert.False(again.IsBacklog);

        _remote.Put("shot2.img", 300);
        await Until(() => controller.GetStatus().NewArrivalsSaved == 2, "取り直しの後の新着");
    }

    [Fact]
    public async Task 入れ替えから手を引いた取り直しでは進まず_通知も来ない()
    {
        await using var controller = Start();
        await Until(() => controller.GetStatus().ScanSucceededThisConnection, "最初の走査");

        var modified = DateTime.UtcNow.AddMinutes(-5);
        _remote.Put("shot.img", FakeRemote.ContentFor("v1", 300), modified);
        await Until(() => controller.GetStatus().NewArrivalsSaved == 1, "新着の確定");
        var saved = controller.GetStatus().LastNewArrivalSavedUtc;

        // 解析ソフトが、保存先の画像を開いたまま。その間にサーバー側が変わり、自動で取り直したが、入れ替えから手を引いた。
        _heldOpen = new FileStream(_dir.File("shot.img"), FileMode.Open, FileAccess.Read, FileShare.None);
        _remote.Put("shot.img", FakeRemote.ContentFor("v2", 400), modified.AddMinutes(1));
        await Until(() => controller.GetStatus().RefetchHeldForUser == 1, "入れ替えから手を引く", 60000);
        await Scans(controller);

        // 完成名に何も置いていないので、取り直しの通知は来ない。新着としても、取得の件数としても数えない。
        Assert.DoesNotContain(Notified(), file => file.IsRefetch);
        var status = controller.GetStatus();
        Assert.Equal(1, status.NewArrivalsSaved);
        Assert.Equal(saved, status.LastNewArrivalSavedUtc);
        Assert.Equal(1, status.FilesDownloaded);

        _remote.Put("shot2.img", 300);
        await Until(() => controller.GetStatus().NewArrivalsSaved == 2, "取り直しの後の新着");
    }

    [Fact]
    public async Task 記録の無い既存ファイルを照合して採用したものでは進まない()
    {
        // 保存先に、このアプリの記録が無い同じ名前の画像が既にある (WinSCP などで先に取得していた)。
        var content = FakeRemote.ContentFor("shared", 500);
        var modified = DateTime.UtcNow.AddMinutes(-5);
        var existing = Path.Combine(_dir.Path, "shared.img");
        File.WriteAllBytes(existing, content);
        File.SetLastWriteTimeUtc(existing, modified);

        await using var controller = Start();
        await Until(() => controller.GetStatus().ScanSucceededThisConnection, "最初の走査");
        await Scans(controller);

        // 監視中に、サーバー側へ同じ名前・大きさ・日時の画像が現れる。内容を取得して見比べ、一致したので、手元のものを採用する。
        _remote.Put("shared.img", content, modified);
        await Until(() => controller.Metrics.ExistingFilesVerified == 1, "照合しての採用", 30000);
        await Until(() => controller.GetStatus() is { Counts.Completed: 1, Counts.Pending: 0 }, "採用の記録");
        await Scans(controller);

        // 新しいファイルは置いていない。新着でも、取得の件数でもない (完了の通知も来ない)。
        var status = controller.GetStatus();
        Assert.Null(status.LastNewArrivalSavedUtc);
        Assert.Equal(0, status.NewArrivalsSaved);
        Assert.Equal(0, status.FilesDownloaded);
        Assert.Empty(Notified());
        Assert.Equal(content, File.ReadAllBytes(_dir.File("shared.img")));

        // そのあとに現れた、ふつうの新しい画像では進む。
        _remote.Put("fresh.img", 300);
        await Until(() => controller.GetStatus().NewArrivalsSaved == 1, "照合の後の新着");
    }

    [Fact]
    public async Task 再接続の直後に追い付いた分では進まない()
    {
        await using var controller = Start();
        await Until(() => controller.GetStatus().ScanSucceededThisConnection, "最初の走査");
        _remote.Put("live_1.img", 100);
        await Until(() => controller.GetStatus().NewArrivalsSaved == 1, "新着の確定");
        var saved = controller.GetStatus().LastNewArrivalSavedUtc;

        // 通信が切れている間に、サーバー側に画像が溜まる。
        _remote.Offline = true;
        await Until(() => controller.GetStatus().State == WatcherState.ReconnectWait, "切断の検出");
        _remote.Put("missed_1.img", 100);
        _remote.Put("missed_2.img", 100);

        _remote.Offline = false;
        await Until(() => controller.GetStatus().Counts.Completed == 3, "復帰後の追い付き", 30000);
        await Until(() => controller.GetStatus().ScanSucceededThisConnection, "復帰後の走査");
        await Scans(controller);

        // 追い付いた分は「いま届いた新着」ではないので、時計は進めない (取得そのものは行う)。
        Assert.Equal(1, controller.GetStatus().NewArrivalsSaved);
        Assert.Equal(saved, controller.GetStatus().LastNewArrivalSavedUtc);

        // 復帰して、一覧を最後まで読めた後に現れた画像では進む。
        _remote.Put("live_2.img", 100);
        await Until(() => controller.GetStatus().NewArrivalsSaved == 2, "復帰後の新着");
    }

    [Fact]
    public void 新着の判定は_いまの接続で一覧を読み終えた後の走査で見つけたものだけ()
    {
        var time = new ManualTime();
        var metrics = new WatcherMetrics(time);

        // まだ一覧を読めていない。
        Assert.False(metrics.NewFileSaved(TimeSpan.Zero));

        metrics.ScanStarted();
        time.Advance(TimeSpan.FromSeconds(1));
        metrics.ScanSucceeded(TimeSpan.FromSeconds(1), 10, 10);
        Assert.Equal(time.GetUtcNow().UtcDateTime, metrics.LastSuccessfulScanUtc);

        // 最初の走査で見つけたものは、読み終えた後に確定しても数えない (次の走査が始まる前でも、始まった後でも)。
        time.Advance(TimeSpan.FromSeconds(2));
        Assert.False(metrics.NewFileSaved(TimeSpan.FromSeconds(2.5)));
        metrics.ScanStarted();
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.False(metrics.NewFileSaved(TimeSpan.FromSeconds(3.5)));
        Assert.Null(metrics.LastNewArrivalSavedUtc);

        // 2 回目の走査で見つけたもの (見つけたのは 0.5 秒前)。
        Assert.True(metrics.NewFileSaved(TimeSpan.FromSeconds(0.5)));
        Assert.Equal(time.GetUtcNow().UtcDateTime, metrics.LastNewArrivalSavedUtc);
        Assert.Equal(1, metrics.NewArrivalsSaved);

        // 再接続を試みると、次に一覧を読み終えて、その次の走査が始まるまでは数えない。
        metrics.ConnectionAttemptStarted();
        time.Advance(TimeSpan.FromSeconds(5));
        Assert.False(metrics.NewFileSaved(TimeSpan.Zero));
        metrics.ScanStarted();
        metrics.ScanSucceeded(TimeSpan.FromSeconds(1), 10, 10);
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.False(metrics.NewFileSaved(TimeSpan.FromSeconds(0.5))); // 復帰後の最初の走査の後、次の走査の前
        metrics.ScanStarted();
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.False(metrics.NewFileSaved(TimeSpan.FromSeconds(4))); // 切れている間に見つけていたもの
        Assert.True(metrics.NewFileSaved(TimeSpan.FromSeconds(0.5)));
        Assert.Equal(2, metrics.NewArrivalsSaved);
    }

    /// <summary>手で進める時計。</summary>
    private sealed class ManualTime : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 11, 26, 7, 0, 0, TimeSpan.Zero);
        private long _ticks = 1000;

        public void Advance(TimeSpan by)
        {
            _now += by;
            _ticks += by.Ticks;
        }

        public override DateTimeOffset GetUtcNow() => _now;

        public override long GetTimestamp() => _ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    }
}
