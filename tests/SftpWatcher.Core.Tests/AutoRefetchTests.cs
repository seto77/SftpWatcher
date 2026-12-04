using System.Security.Cryptography;
using Microsoft.Extensions.Time.Testing;
using SftpWatcher.Core;
using SftpWatcher.Core.Sftp;

namespace SftpWatcher.Core.Tests;

/// <summary>
/// 取得した後でサーバー側が変わったと分かったファイルを、自動で取り直す (古い方は消さずに退避する)。
/// 時間はすべて試験の時計で進める。
/// </summary>
public sealed class AutoRefetchTests : IDisposable
{
    private static readonly DateTime T0 = new(2026, 11, 25, 0, 0, 0, DateTimeKind.Utc);

    private readonly TempDirectory _dir = new();
    private readonly FakeRemote _remote = new();
    private readonly ListLog _log = new();
    private readonly FakeTimeProvider _time = new();
    private readonly List<CompletedFile> _notified = [];
    private LocalFileStore? _store;
    private long _scan;

    // 追跡だけを相手にした試験で、完成させるときに、取得時の内容の見本を持たせるか
    // (サーバー側が元の大きさと日時に戻ったときに、見本で内容を確かめる経路の試験で使う)。
    private bool _completeWithSamples;

    private ContentSample[]? CompletionSamples => _completeWithSamples ? [new ContentSample(0, 1, "same")] : null;

    // 保存先の空き容量を、試験から決める (null なら実際の空き)。
    private Func<long>? _availableSpace;

    public void Dispose()
    {
        _store?.Dispose();
        _dir.Dispose();
    }

    private WatchOptions Options() => new()
    {
        Connection = new ConnectionSettings { Host = "fake", UserName = "u", Password = "p" },
        RemoteDirectory = "/data/run1",
        LocalDirectory = _dir.Path,
        ScanInterval = TimeSpan.FromSeconds(10),
        StabilityInterval = TimeSpan.FromSeconds(2),
        MinimumFreeSpace = 0,
    };

    private sealed record Rig(WatchOptions Options, FileStateTracker Tracker, RemoteMonitor Monitor, DownloadWorker Worker, ISftpSession Session, WatcherMetrics Metrics);

    /// <summary>監視を始める (2 回目以降の呼び出しは、アプリを起動し直したことに当たる)。</summary>
    private async Task<Rig> StartAsync(WatchOptions options, Action<LocalFileStore>? configure = null)
    {
        _store?.Dispose();
        _store = new LocalFileStore(_dir.Path, "id", _availableSpace);
        configure?.Invoke(_store);
        _store.Initialize();
        var tracker = new FileStateTracker(options, _store, _time);
        var metrics = new WatcherMetrics(_time);
        // 完了の通知は、転送の側から届く (WatcherController と同じ配線)。
        void Notify(CompletedFile file)
        {
            lock (_notified)
            {
                _notified.Add(file);
            }
        }

        var monitor = new RemoteMonitor(options, tracker, metrics, _log, _time, _store);
        var worker = new DownloadWorker(options, tracker, _store, metrics, _log, _time, monitor.PathOf, monitor.GetCurrentAttributesAsync, Notify);
        var session = _remote.Create(options.Connection);
        await session.ConnectAsync(default);
        return new Rig(options, tracker, monitor, worker, session, metrics);
    }

    private static Task Scan(Rig rig) => rig.Monitor.ScanOnceAsync(rig.Session, default);

    /// <summary>転送待ちが無くなるまで転送を動かす。</summary>
    private static async Task Transfer(Rig rig)
    {
        using var stop = new CancellationTokenSource();
        var run = rig.Worker.RunAsync(rig.Session, stop.Token, default);
        var deadline = Environment.TickCount64 + 10000;
        while (rig.Tracker.GetCounts() is { Queued: > 0 } or { Downloading: > 0 })
        {
            Assert.True(Environment.TickCount64 < deadline, "時間内に転送が終わりませんでした");
            await Task.Delay(10);
        }

        stop.Cancel();
        await run.WaitAsync(TimeSpan.FromSeconds(5));
    }

    /// <summary>条件が成り立つまで転送を動かす (転送待ちに残るものがある場合に使う)。</summary>
    private static async Task TransferUntil(Rig rig, Func<bool> done)
    {
        using var stop = new CancellationTokenSource();
        var run = rig.Worker.RunAsync(rig.Session, stop.Token, default);
        var deadline = Environment.TickCount64 + 10000;
        while (!done())
        {
            Assert.True(Environment.TickCount64 < deadline, "時間内に転送が終わりませんでした");
            await Task.Delay(10);
        }

        stop.Cancel();
        await run.WaitAsync(TimeSpan.FromSeconds(5));
    }

    /// <summary>走査 → 安定待ち → 走査 → 転送、までを進める。</summary>
    private async Task Fetch(Rig rig)
    {
        await Scan(rig);
        _time.Advance(rig.Tracker.CurrentStabilityInterval + TimeSpan.FromSeconds(1));
        await Scan(rig);
        await Transfer(rig);
    }

    /// <summary>
    /// 自動の取り直しの完成の確認 (30 秒の待ちと、その始めと終わりの内容の見本) を通して、転送まで進める。
    /// 待ちの始めの見本は、取り直しを始めた走査で読んである。
    /// </summary>
    private async Task CompleteRefetch(Rig rig)
    {
        _time.Advance(TimeSpan.FromSeconds(31));
        await Scan(rig);
        await Transfer(rig);
    }

    private string StateDirectory => Path.Combine(_dir.Path, LocalFileStore.StateDirectoryName);

    private string[] Replaced => Directory.Exists(Path.Combine(StateDirectory, "replaced"))
        ? Directory.GetFiles(Path.Combine(StateDirectory, "replaced"))
        : [];

    /// <summary>最終サイズを先に確保し、前半だけ書いた状態 (後半は 0 のまま)。</summary>
    private static byte[] HalfWritten(byte[] full)
    {
        var partial = new byte[full.Length];
        full.AsSpan(0, full.Length / 2).CopyTo(partial);
        return partial;
    }

    [Fact]
    public async Task 中身だけが後から埋まったファイルを_自動で取り直して置き換え_古い方は退避する()
    {
        var rig = await StartAsync(Options());
        await Scan(rig); // 空のフォルダ。以後に現れるものは新着。

        var full = FakeRemote.ContentFor("a.img", 20000);
        _remote.Put("a.img", HalfWritten(full), T0);
        await Fetch(rig);
        Assert.Equal(HalfWritten(full), File.ReadAllBytes(_dir.File("a.img")));

        // 残りが書かれた (大きさも更新日時も変わらない)。取得の 10 秒後の読み直しで気付き、その走査のうちに取り直しを始める。
        _remote.Put("a.img", full, T0);
        _time.Advance(TimeSpan.FromSeconds(11));
        await Scan(rig);
        var counts = rig.Tracker.GetCounts();
        Assert.Equal(1, counts.ContentChangesDetected);
        Assert.Equal(1, counts.AutoRefetchStarted);
        Assert.Equal(1, counts.Stabilizing);
        Assert.Equal(0, counts.ChangedAfterCompletion); // 取り直しに入ったので、「変わったまま」の一覧からは外れる
        Assert.Null(rig.Tracker.Latest); // 途中の状態のものを、最新画像として開かせない
        Assert.True(_log.Contains("a.img を自動で取り直します"));

        // 書き終わったことを、ふつうより厳しく確かめる: 30 秒たつまでは転送しない。
        _time.Advance(TimeSpan.FromSeconds(20));
        await Scan(rig);
        Assert.Equal(0, rig.Tracker.GetCounts().Queued);
        Assert.Equal(1, _remote.Downloads);

        // 30 秒たち、内容の見本も始めと同じだったので、転送して置き換える。
        await CompleteRefetch(rig);
        Assert.Equal(full, File.ReadAllBytes(_dir.File("a.img")));
        Assert.Equal(HalfWritten(full), File.ReadAllBytes(Assert.Single(Replaced)));
        Assert.Equal(T0, File.GetLastWriteTimeUtc(_dir.File("a.img")));
        Assert.Empty(Directory.GetFiles(StateDirectory, "replace-*.journal"));
        Assert.Empty(Directory.GetFiles(Path.Combine(StateDirectory, "tmp")));
        Assert.Equal("a.img", rig.Tracker.Latest?.Name);
        Assert.True(_log.Contains("自動で取り直しました: a.img"));

        // 件数: 取り直しは、新しい画像の取得の件数や時間の統計には数えない。
        counts = rig.Tracker.GetCounts();
        Assert.Equal(1, counts.Completed);
        Assert.Equal(1, counts.AutoRefetchCompleted);
        Assert.Equal(1, rig.Metrics.FilesDownloaded);
        Assert.Equal(1, rig.Metrics.AutoRefetched);
        Assert.Equal(1, rig.Metrics.RefetchReplaced);
        Assert.Equal(0, rig.Metrics.RefetchDeferred);
        Assert.Equal(1, rig.Metrics.AvailableStats().Count);

        // 通知: 取り直しであることと、古い方の退避先が分かる。
        lock (_notified)
        {
            Assert.Equal(2, _notified.Count);
            Assert.False(_notified[0].IsRefetch);
            var again = _notified[1];
            Assert.True(again.IsRefetch && again.IsAutoRefetch);
            Assert.Equal(_dir.File("a.img"), again.LocalPath);
            Assert.Equal(Assert.Single(Replaced), again.PreviousVersionPath);
        }

        // 取り直した版も、あとで読み直して確かめる。変わっていなければ、それ以上は何もしない。
        _remote.RangeReadNames.Clear();
        for (var i = 0; i < 8; i++)
        {
            _time.Advance(TimeSpan.FromSeconds(10));
            await Scan(rig);
        }

        Assert.Equal(2, _remote.RangeReadNames.Count);
        Assert.Equal(2, _remote.Downloads);
        Assert.Equal(0, rig.Tracker.GetCounts().ChangedAfterCompletion);
    }

    [Fact]
    public async Task 監視全体でも_大きさが変わったファイルを自動で取り直し_新しい画像の取得も続く()
    {
        // 実際の監視 (走査のループと転送) を、短い間隔で動かす。
        var options = Options() with
        {
            ScanInterval = TimeSpan.FromMilliseconds(100),
            StabilityInterval = TimeSpan.FromMilliseconds(150),
            AutoRefetchStability = TimeSpan.FromMilliseconds(300),
        };
        var full = FakeRemote.ContentFor("a.img", 4000);
        _remote.Put("a.img", full[..1500], T0);
        var notified = new List<CompletedFile>();
        await using var controller = new WatcherController(options, _remote, _log);
        controller.FileCompleted += file =>
        {
            lock (notified)
            {
                notified.Add(file);
            }
        };
        controller.Start();

        async Task Until(Func<bool> condition, string what)
        {
            var deadline = Environment.TickCount64 + 10000;
            while (!condition())
            {
                Assert.True(Environment.TickCount64 < deadline, "時間内に条件が成り立ちませんでした: " + what);
                await Task.Delay(20);
            }
        }

        await Until(() => controller.GetStatus().Counts.Completed == 1, "途中の状態での取得");
        Assert.Equal(full[..1500], File.ReadAllBytes(_dir.File("a.img")));

        // 書き込みが終わった (大きさと更新日時が変わる)。あわせて、新しい画像も現れる。
        _remote.Put("a.img", full, T0.AddSeconds(5));
        _remote.Put("b.img", 2000, T0.AddSeconds(6));
        await Until(() => controller.GetStatus() is { AutoRefetched: 1, Counts.Completed: 2, AutoRefetchInProgress: 0 }, "自動の取り直しと、新しい画像の取得");
        // 完了の通知は、保存先に置いて数えた後で出る。数えたのを見た直後には、まだ届いていないことがあるので、通知を待つ。
        await Until(() => { lock (notified) { return notified.Count == 3; } }, "完了の通知");

        Assert.Equal(full, File.ReadAllBytes(_dir.File("a.img")));
        Assert.Equal(full[..1500], File.ReadAllBytes(Assert.Single(Replaced)));
        Assert.Equal(FakeRemote.ContentFor("b.img", 2000), File.ReadAllBytes(_dir.File("b.img")));
        var status = controller.GetStatus();
        Assert.Equal(1, status.RefetchReplaced);
        Assert.Equal(0, status.Counts.ChangedAfterCompletion);
        Assert.Equal(2, status.FilesDownloaded); // 取り直しは、取得の件数に数えない
        Assert.Contains("自動で取り直しました: 1 件", status.RefetchNote);
        lock (notified)
        {
            Assert.Equal(3, notified.Count);
            Assert.Single(notified, n => n.IsRefetch && n.IsAutoRefetch && n.Name == "a.img" && n.PreviousVersionPath is not null);
        }
    }

    [Fact]
    public async Task 同じ名前で作り直している最中のファイルを_途中の版で置き換えない_書き終わったら置き換える()
    {
        var rig = await StartAsync(Options());
        await Scan(rig);
        var original = FakeRemote.ContentFor("first measurement", 1000);
        _remote.Put("a.img", original, T0);
        await Fetch(rig);

        // サーバー側で、同じ名前のファイルを作り直し始めた: 0 バイト → 少しずつ伸びる。
        var renewed = FakeRemote.ContentFor("second measurement", 1500);
        var step = 0;
        foreach (var written in new[] { 0, 200, 500, 800 })
        {
            _remote.Put("a.img", renewed[..written], T0.AddSeconds(10 + step++));
            await Scan(rig);
            await Transfer(rig);
            _time.Advance(TimeSpan.FromSeconds(10));
        }

        Assert.Equal(1, rig.Tracker.GetCounts().AutoRefetchStarted);
        Assert.Equal(1, _remote.Downloads);

        // 書き手が、800 バイトのところで 30 秒を超えて止まった。大きさも日時も内容も動かないが、手元の版 (1,000 バイト) より小さい。
        // 途中かもしれないので、置き換えない。理由を付けて、利用者の確認に回す。
        for (var i = 0; i < 5; i++)
        {
            _time.Advance(TimeSpan.FromSeconds(10));
            await Scan(rig);
            await Transfer(rig);
        }

        Assert.Equal(1, _remote.Downloads);
        Assert.Equal(original, File.ReadAllBytes(_dir.File("a.img")));
        Assert.Empty(Replaced);
        var counts = rig.Tracker.GetCounts();
        Assert.Equal(1, counts.Completed);
        Assert.Equal(1, counts.ChangedAfterCompletion);
        Assert.Equal(0, counts.Pending);
        Assert.Contains("取得済みの版 (1,000 バイト) より小さくなっています", Assert.Single(rig.Tracker.GetRefetchAttention()).Note);
        Assert.Contains(_log.Entries, e => e.Level == LogLevel.Error && e.Message.Contains("要確認: a.img", StringComparison.Ordinal));

        // 書き込みが再開し、書き終わった (手元の版以上の大きさになった)。また自動の取り直しの対象になる。
        _remote.Put("a.img", renewed, T0.AddSeconds(60));
        await Scan(rig);
        Assert.Equal(1, rig.Tracker.GetCounts().Stabilizing);
        Assert.Empty(rig.Tracker.GetRefetchAttention());
        await CompleteRefetch(rig);
        Assert.Equal(renewed, File.ReadAllBytes(_dir.File("a.img")));
        Assert.Equal(original, File.ReadAllBytes(Assert.Single(Replaced)));
        Assert.Equal(2, _remote.Downloads);
    }

    [Fact]
    public async Task 自動の取り直しがサーバー側の版が小さいとして保留した名前は_取り直すを1回押しても小さい版を置かず_もう一度の指示で初めて置く()
    {
        // codex2 r10 A1: 自動の保留の文 (「自動では置き換えません。」) を見た画面は「今回は置き換えずに保留します」と知らせる。
        // その 1 回目の [取り直す] で、小さい版 (書き込みの途中かもしれない) を完成名に置かない。
        var rig = await StartAsync(Options());
        await Scan(rig);
        var original = FakeRemote.ContentFor("first measurement", 1000);
        _remote.Put("a.img", original, T0);
        await Fetch(rig);

        // サーバー側の書き手が、800 バイトのところで止まった (手元の版より小さい)。自動の取り直しは、置き換えずに保留する。
        var smaller = FakeRemote.ContentFor("second measurement", 800);
        _remote.Put("a.img", smaller, T0.AddSeconds(10));
        for (var i = 0; i < 5; i++)
        {
            await Scan(rig);
            await Transfer(rig);
            _time.Advance(TimeSpan.FromSeconds(10));
        }

        Assert.Equal(1, rig.Tracker.GetCounts().AutoRefetchStarted);
        Assert.Equal(1, _remote.Downloads);
        var autoNote = Assert.Single(rig.Tracker.GetRefetchAttention()).Note;
        Assert.Contains("取得済みの版 (1,000 バイト) より小さくなっています", autoNote);
        Assert.Contains("自動では置き換えません。", autoNote);
        Assert.DoesNotContain("もう一度、取り直しを指示", autoNote); // 画面が再承認とみなす文は、まだ無い

        // 利用者が 1 回 [取り直す] を押した。小さいことは理由にしたまま確かめ直し、また保留する (今度は、手動の保留の文)。
        Assert.Equal(1, rig.Tracker.RequestRefetch(["a.img"]));
        for (var i = 0; i < 5; i++)
        {
            await Scan(rig);
            await Transfer(rig);
            _time.Advance(TimeSpan.FromSeconds(10));
        }

        Assert.Equal(1, _remote.Downloads);
        Assert.Equal(original, File.ReadAllBytes(_dir.File("a.img")));
        Assert.Empty(Replaced);
        var counts = rig.Tracker.GetCounts();
        Assert.Equal((1, 1, 0, 0), (counts.Completed, counts.ChangedAfterCompletion, counts.Stabilizing, counts.Queued));
        var manualNote = Assert.Single(rig.Tracker.GetRefetchAttention()).Note;
        Assert.Contains("取得済みの版 (1,000 バイト) より小さくなっています", manualNote);
        Assert.Contains("もう一度、取り直しを指示", manualNote);

        // 理由を見たうえで、もう一度指示された。今度は、小さい版を完成名に置く (古い版は、消さずに replaced へ退避する)。
        Assert.Equal(1, rig.Tracker.RequestRefetch(["a.img"]));
        await Scan(rig); // 待ちの始めの見本
        await CompleteRefetch(rig);
        Assert.Equal(2, _remote.Downloads);
        Assert.Equal(smaller, File.ReadAllBytes(_dir.File("a.img")));
        Assert.Equal(original, File.ReadAllBytes(Assert.Single(Replaced)));
        Assert.Empty(rig.Tracker.GetRefetchAttention());
        Assert.True(_store!.TryGetCompleted("a.img", out var record));
        Assert.Equal(800, record.Size);
    }

    [Theory]
    [InlineData("beforeClick")] // 保留した後、2 回目の指示の前に、サーバー側が変わった
    [InlineData("afterApproval")] // 2 回目の指示で承認した後、待っているうちに、サーバー側が変わった
    [InlineData("queuedListing")] // 承認した版が転送待ちに入った後で変わり、一覧で見つけた (codex2 r12 A1)
    [InlineData("queuedTransfer")] // 承認した版が転送待ちに入った後で変わり、転送の前の属性の確かめで見つけた (codex2 r12 A1)
    public async Task 小さい版を置くという承認は_その版にだけ効き_サーバー側がさらに小さい版に変われば_また保留する(string when)
    {
        // codex2 r11・r12 A1: 800 バイトの版への承認を、200 バイトの版に引き継がない (利用者の指示だけで取り直す)。
        var rig = await StartAsync(Options() with { AutoRefetchChanged = false });
        await Scan(rig);
        var original = FakeRemote.ContentFor("first measurement", 1000);
        _remote.Put("a.img", original, T0);
        await Fetch(rig);

        // 利用者の指示した取り直しで、800 バイトの版を保留した (手動の保留の文)。
        _remote.Put("a.img", FakeRemote.ContentFor("second measurement", 800), T0.AddSeconds(10));
        await Scan(rig);
        Assert.Equal(1, rig.Tracker.RequestRefetch(["a.img"]));
        for (var i = 0; i < 5; i++)
        {
            await Scan(rig);
            await Transfer(rig);
            _time.Advance(TimeSpan.FromSeconds(10));
        }

        Assert.Contains("もう一度、取り直しを指示", Assert.Single(rig.Tracker.GetRefetchAttention()).Note);
        var smallest = FakeRemote.ContentFor("third measurement", 200);
        if (when == "afterApproval")
        {
            // 理由を見たうえで、800 バイトの版を承認した。その直後に、サーバー側が 200 バイトに変わった。
            Assert.Equal(1, rig.Tracker.RequestRefetch(["a.img"]));
            await Scan(rig);
            _remote.Put("a.img", smallest, T0.AddSeconds(60));
        }
        else if (when is "queuedListing" or "queuedTransfer")
        {
            // 承認した 800 バイトの版が、書き込みが落ち着いたと確かめられて転送待ちに入った。その後で、サーバー側が 200 バイトに変わった。
            Assert.Equal(1, rig.Tracker.RequestRefetch(["a.img"]));
            await Scan(rig); // 待ちの始めの見本
            _time.Advance(TimeSpan.FromSeconds(31));
            await Scan(rig);
            Assert.Equal(1, rig.Tracker.GetCounts().Queued);
            _remote.Put("a.img", smallest, T0.AddSeconds(60));
            if (when == "queuedListing")
            {
                await Scan(rig);
                Assert.Equal(0, rig.Tracker.GetCounts().Queued);
            }
            else
            {
                // 転送の前後の確かめで、食い違いを見つける (受け取った内容は、完成名に置かない)。
                await Transfer(rig);
            }
        }
        else
        {
            // 2 回目の指示の前に、サーバー側が 200 バイトに変わった。それから指示した。
            _remote.Put("a.img", smallest, T0.AddSeconds(60));
            await Scan(rig);
            Assert.Equal(1, rig.Tracker.RequestRefetch(["a.img"]));
        }

        for (var i = 0; i < 5; i++)
        {
            await Scan(rig);
            await Transfer(rig);
            _time.Advance(TimeSpan.FromSeconds(10));
        }

        // 200 バイトの版は置かない。また (手動の) 保留にし、200 バイトと知らせる。
        Assert.Equal(when == "queuedTransfer" ? 2 : 1, _remote.Downloads);
        Assert.Equal(original, File.ReadAllBytes(_dir.File("a.img")));
        Assert.Empty(Replaced);
        var note = Assert.Single(rig.Tracker.GetRefetchAttention()).Note;
        Assert.Contains("サーバー側のファイル (200 バイト) が、取得済みの版 (1,000 バイト) より小さくなっています", note);
        Assert.Contains("もう一度、取り直しを指示", note);

        // その 200 バイトの版を見たうえで、もう一度指示されたら、置く。
        Assert.Equal(1, rig.Tracker.RequestRefetch(["a.img"]));
        await Scan(rig); // 待ちの始めの見本
        await CompleteRefetch(rig);
        Assert.Equal(smallest, File.ReadAllBytes(_dir.File("a.img")));
        Assert.Equal(original, File.ReadAllBytes(Assert.Single(Replaced)));
    }

    [Fact]
    public async Task 大きさと日時が動かなくても_中身を書いている最中は転送しない()
    {
        var rig = await StartAsync(Options());
        await Scan(rig);
        _remote.Put("a.img", FakeRemote.ContentFor("first measurement", 1000), T0);
        await Fetch(rig);

        // 作り直し: 最終サイズ (20,000 バイト) を先に確保し、中身を前から少しずつ書いていく。大きさと更新日時は、最初から動かない。
        var renewed = FakeRemote.ContentFor("second measurement", 20000);
        byte[] Written(int bytes)
        {
            var partial = new byte[renewed.Length];
            renewed.AsSpan(0, bytes).CopyTo(partial);
            return partial;
        }

        _remote.Put("a.img", Written(2000), T0.AddSeconds(10));
        await Scan(rig); // 変化を見つけ、取り直しを始め、待ちの始めの見本を読む
        Assert.Equal(1, rig.Tracker.GetCounts().AutoRefetchStarted);

        // 35 秒ごとに見ても、そのたびに中身が進んでいる。大きさと日時の見比べだけなら「完成」に見えるが、転送しない。
        foreach (var written in new[] { 9000, 12000, 20000 })
        {
            _remote.Put("a.img", Written(written), T0.AddSeconds(10));
            _time.Advance(TimeSpan.FromSeconds(35));
            await Scan(rig);
            await Transfer(rig);
            Assert.Equal(1, _remote.Downloads);
        }

        // 書き終わってから 30 秒たち、内容の見本が前と同じになって初めて、転送して置き換える。
        await CompleteRefetch(rig);
        Assert.Equal(2, _remote.Downloads);
        Assert.Equal(renewed, File.ReadAllBytes(_dir.File("a.img")));
        Assert.Single(Replaced);
    }

    [Fact]
    public async Task サーバー側の内容を読めないときは_置き換えずに見送り_間隔を空けて確かめ直す()
    {
        var rig = await StartAsync(Options());
        await Scan(rig);
        _remote.Put("a.img", 1000, T0);
        await Fetch(rig);

        // サーバー側が変わったが、内容を読めない (走査のたびに失敗する)。
        _remote.RangeReadFails = true;
        _remote.Put("a.img", 1500, T0.AddSeconds(5));
        for (var i = 0; i < FileStateTracker.RefetchProbeAttempts; i++)
        {
            await Scan(rig);
            await Transfer(rig);
            _time.Advance(TimeSpan.FromSeconds(35));
        }

        // 確かめられないので、置き換えない。ただし、あきらめてはいない (間隔を空けて、もう一度確かめる)。
        Assert.Equal(1, _remote.Downloads);
        Assert.Equal(FakeRemote.ContentFor("a.img", 1000), File.ReadAllBytes(_dir.File("a.img")));
        var counts = rig.Tracker.GetCounts();
        Assert.Equal(1, counts.ChangedAfterCompletion);
        Assert.Equal(0, counts.AutoRefetchGivenUp);
        Assert.Equal(1, counts.AutoRefetchWaiting);
        var note = Assert.Single(rig.Tracker.GetRefetchAttention()).Note;
        Assert.Contains("サーバー側の内容を読めない", note);
        Assert.Contains("約 5 分後に、もう一度確かめます", note);
        await Scan(rig); // 見送ったことの知らせは、次の走査で出る
        Assert.Equal(1, _log.Entries.Count(e => e.Message.Contains("サーバー側の内容を読めない")));

        // 5 分後。まだ読めない。もう一度見送り、次は 15 分後にする (知らせは繰り返さない)。
        _time.Advance(TimeSpan.FromMinutes(5));
        for (var i = 0; i < FileStateTracker.RefetchProbeAttempts; i++)
        {
            await Scan(rig);
            await Transfer(rig);
            _time.Advance(TimeSpan.FromSeconds(35));
        }

        counts = rig.Tracker.GetCounts();
        Assert.Equal(2, counts.AutoRefetchStarted);
        Assert.Equal(1, counts.AutoRefetchWaiting);
        Assert.Equal(1, _remote.Downloads);
        Assert.Contains("約 15 分後に、もう一度確かめます", Assert.Single(rig.Tracker.GetRefetchAttention()).Note);
        await Scan(rig);
        Assert.Equal(1, _log.Entries.Count(e => e.Message.Contains("サーバー側の内容を読めない")));
        Assert.Empty(_store!.GetAutoRefetchCounts()); // 何も転送していないので、回数 (上限 3 回) には数えない

        // 読めるようになった。次に確かめたとき、書き終わっていることを確かめて、取り直す。
        _remote.RangeReadFails = false;
        _time.Advance(TimeSpan.FromMinutes(15));
        await Scan(rig);
        Assert.Equal(3, rig.Tracker.GetCounts().AutoRefetchStarted);
        await CompleteRefetch(rig);
        Assert.Equal(FakeRemote.ContentFor("a.img", 1500), File.ReadAllBytes(_dir.File("a.img")));
        Assert.Equal(2, _remote.Downloads);
        Assert.Empty(rig.Tracker.GetRefetchAttention());
        Assert.Equal(0, rig.Tracker.GetCounts().ChangedAfterCompletion);
    }

    [Fact]
    public async Task リンクの先が後から変わったときも_自動で取り直して置き換える()
    {
        var rig = await StartAsync(Options());
        await Scan(rig);
        var partial = FakeRemote.ContentFor("link target", 5000)[..2000];
        var full = FakeRemote.ContentFor("link target", 5000);
        _remote.PutLink("a.img", partial, T0);
        await Fetch(rig);
        Assert.Equal(partial, File.ReadAllBytes(_dir.File("a.img")));
        Assert.True(rig.Tracker.IsLink("a.img"));

        // リンクの先が書き終わった。一覧にはリンクそのものの属性しか出ないので、取得済みリンクの確かめ直しで気付く。
        _remote.PutLink("a.img", full, T0.AddSeconds(5));
        await Scan(rig);
        Assert.Equal(1, rig.Tracker.GetCounts().AutoRefetchStarted);
        await CompleteRefetch(rig);

        Assert.Equal(full, File.ReadAllBytes(_dir.File("a.img")));
        Assert.Equal(partial, File.ReadAllBytes(Assert.Single(Replaced)));
        Assert.True(rig.Tracker.IsLink("a.img"));
        Assert.Equal(1, rig.Metrics.AutoRefetched);
        Assert.Equal(0, rig.Tracker.GetCounts().ChangedAfterCompletion);
    }

    [Fact]
    public async Task 設定で止めていれば_知らせるだけで_取り直さない()
    {
        var rig = await StartAsync(Options() with { AutoRefetchChanged = false });
        await Scan(rig);
        _remote.Put("a.img", 1000, T0);
        await Fetch(rig);

        _remote.Put("a.img", 1500, T0.AddSeconds(5));
        for (var i = 0; i < 5; i++)
        {
            _time.Advance(TimeSpan.FromMinutes(2));
            await Scan(rig);
            await Transfer(rig);
        }

        Assert.Equal(1, _remote.Downloads);
        Assert.Equal(FakeRemote.ContentFor("a.img", 1000), File.ReadAllBytes(_dir.File("a.img")));
        var counts = rig.Tracker.GetCounts();
        Assert.Equal(1, counts.ChangedAfterCompletion);
        Assert.Equal(0, counts.AutoRefetchStarted);
        Assert.True(_log.Contains("(再取得はしません)"));

        // 利用者の指示では、これまでどおり取り直せる。
        Assert.Equal(1, rig.Tracker.RequestRefetch(["a.img"]));
        await Scan(rig);
        await CompleteRefetch(rig);
        Assert.Equal(FakeRemote.ContentFor("a.img", 1500), File.ReadAllBytes(_dir.File("a.img")));
        lock (_notified)
        {
            Assert.True(_notified[^1].IsRefetch);
            Assert.False(_notified[^1].IsAutoRefetch);
        }
    }

    [Fact]
    public async Task 変わり続けるファイルは_間隔を空けて3回まで取り直し_その後は自動ではやめて残す()
    {
        var rig = await StartAsync(Options());
        await Scan(rig);
        _remote.Put("a.img", 1000, T0);
        await Fetch(rig);

        // 取り直すたびに、サーバー側でまた書き換えられる (同じ名前で作り直され続けるファイル)。
        TimeSpan[] waits = [TimeSpan.Zero, TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(300)];
        for (var round = 1; round <= FileStateTracker.AutoRefetchLimit; round++)
        {
            _remote.Put("a.img", 1000 + (round * 100), T0.AddSeconds(round));
            await Scan(rig);
            if (waits[round - 1] > TimeSpan.Zero)
            {
                // 2 回目以降は、すぐには取り直さない (前の取り直しで足りなかったので、間隔を空ける)。
                var waiting = rig.Tracker.GetCounts();
                Assert.Equal(1, waiting.AutoRefetchWaiting);
                Assert.Equal(round - 1, waiting.AutoRefetchStarted);
                Assert.True(Assert.Single(rig.Tracker.GetChangedAfterCompletion()).AutoRefetchWaiting);
                _time.Advance(waits[round - 1] - TimeSpan.FromSeconds(5));
                await Scan(rig);
                Assert.Equal(round - 1, rig.Tracker.GetCounts().AutoRefetchStarted);
                _time.Advance(TimeSpan.FromSeconds(6));
                await Scan(rig);
            }

            Assert.Equal(round, rig.Tracker.GetCounts().AutoRefetchStarted);
            await CompleteRefetch(rig);
            Assert.Equal(FakeRemote.ContentFor("a.img", 1000 + (round * 100)), File.ReadAllBytes(_dir.File("a.img")));
            Assert.Equal(round, Replaced.Length);
        }

        // 4 回目の変化。もう自動では取り直さない。
        _remote.Put("a.img", 2000, T0.AddSeconds(10));
        for (var i = 0; i < 6; i++)
        {
            await Scan(rig);
            await Transfer(rig);
            _time.Advance(TimeSpan.FromMinutes(10));
        }

        var counts = rig.Tracker.GetCounts();
        Assert.Equal(FileStateTracker.AutoRefetchLimit, counts.AutoRefetchStarted);
        Assert.Equal(1, counts.AutoRefetchGivenUp);
        Assert.Equal(1, counts.ChangedAfterCompletion);
        var givenUp = Assert.Single(rig.Tracker.GetChangedAfterCompletion());
        Assert.True(givenUp.AutoRefetchGivenUp);
        Assert.Contains("自動の取り直しをやめました", givenUp.Note);
        Assert.Contains("a.img", Assert.Single(rig.Tracker.GetRefetchAttention()).Name);
        Assert.Equal(1 + FileStateTracker.AutoRefetchLimit, _remote.Downloads);
        Assert.Equal(1, _log.Entries.Count(e => e.Level == LogLevel.Error && e.Message.Contains("自動の取り直しをやめました", StringComparison.Ordinal)));
        Assert.Equal(FakeRemote.ContentFor("a.img", 1300), File.ReadAllBytes(_dir.File("a.img")));
        Assert.Contains("1 件は、3 回取り直しても変わり続けたので、自動の取り直しをやめました",
            WatcherController.DescribeRefetch(rig.Metrics.AutoRefetched, rig.Metrics.RefetchReplaced, 0, counts));

        // 利用者の指示では、まだ取り直せる。取り直したら、「やめた」の件数と印は戻る。
        Assert.Equal(1, rig.Tracker.RequestRefetch(["a.img"]));
        Assert.Equal(0, rig.Tracker.GetCounts().AutoRefetchGivenUp);
        Assert.Empty(rig.Tracker.GetRefetchAttention());
        await Scan(rig);
        await CompleteRefetch(rig);
        Assert.Equal(FakeRemote.ContentFor("a.img", 2000), File.ReadAllBytes(_dir.File("a.img")));
    }

    [Theory]
    [InlineData(true)] // 自動の取り直し
    [InlineData(false)] // 利用者が指示した取り直し
    public async Task 取り直しの通知は_置き換えたときだけ届き_取り直しと分かる_手を引いたときは届かない(bool auto)
    {
        var rig = await StartAsync(Options() with { AutoRefetchChanged = auto });
        await Scan(rig);
        var first = FakeRemote.ContentFor("first", 1000);
        var second = FakeRemote.ContentFor("second", 1500);
        var third = FakeRemote.ContentFor("third", 2000);
        _remote.Put("a.img", first, T0);
        await Fetch(rig);

        // 取り直しを転送待ちまで進める (自動なら何もしなくても進む。手動なら、また手を引いた名前なら、指示してから進む)。
        async Task Requeue(byte[] content, int seconds, bool request)
        {
            _remote.Put("a.img", content, T0.AddSeconds(seconds));
            await Scan(rig);
            if (request)
            {
                Assert.Equal(1, rig.Tracker.RequestRefetch(["a.img"]));
            }

            _time.Advance(TimeSpan.FromSeconds(61));
            await Scan(rig);
            _time.Advance(TimeSpan.FromSeconds(31));
            await Scan(rig);
            Assert.Equal(1, rig.Tracker.GetCounts().Queued);
        }

        int Count()
        {
            lock (_notified)
            {
                return _notified.Count;
            }
        }

        // 1. 完成名が開かれていて、手を引いた。完成名には何も置いていないので、通知は来ない。
        await Requeue(second, 5, request: !auto);
        using (new FileStream(_dir.File("a.img"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            await Transfer(rig);
        }

        Assert.Equal(1, Count());
        Assert.Equal(first, File.ReadAllBytes(_dir.File("a.img")));

        // 2. 利用者が [取り直す] を押した (手を引いた名前は、自動の設定でも、この指示でだけ試す)。置き換えた。
        await Requeue(third, 10, request: true);
        await Transfer(rig);
        CompletedFile replaced;
        lock (_notified)
        {
            Assert.Equal(2, _notified.Count);
            Assert.False(_notified[0].IsRefetch);
            replaced = _notified[1];
        }

        Assert.True(replaced.IsRefetch);
        Assert.False(replaced.IsAutoRefetch);
        Assert.Equal(_dir.File("a.img"), replaced.LocalPath);
        Assert.NotNull(replaced.PreviousVersionPath);
        Assert.Equal(third, File.ReadAllBytes(replaced.LocalPath));
        Assert.Equal(first, File.ReadAllBytes(replaced.PreviousVersionPath!));
    }
    [Fact]
    public async Task 完成を確かめた後_転送までの間に中身が入れ替わったら_その版では置き換えず_確かめ直す()
    {
        var rig = await StartAsync(Options());
        await Scan(rig);
        var first = FakeRemote.ContentFor("first", 20000);
        _remote.Put("a.img", first, T0);
        await Fetch(rig);

        // サーバー側が変わり、自動の取り直しが「30 秒以上変化なし・内容の見本が 2 回同じ」を通って、転送待ちに入った。
        var second = FakeRemote.ContentFor("second", 30000);
        _remote.Put("a.img", second, T0.AddSeconds(5));
        await Scan(rig);
        _time.Advance(TimeSpan.FromSeconds(31));
        await Scan(rig);
        Assert.Equal(1, rig.Tracker.GetCounts().Queued);

        // 転送待ちの間に、大きさも更新日時も同じまま、中身が別のものになった (リンク先の切り替え、書き込みの再開)。
        var third = FakeRemote.ContentFor("third", 30000);
        _remote.Put("a.img", third, T0.AddSeconds(5));
        await Transfer(rig);

        // 確かめたのは second で、受け取ったのは third。確かめていない版なので、完成名へは出さない。
        Assert.Equal(first, File.ReadAllBytes(_dir.File("a.img")));
        Assert.Empty(Replaced);
        Assert.Empty(Directory.GetFiles(Path.Combine(StateDirectory, "tmp")));
        Assert.Equal(1, rig.Tracker.GetCounts().Stabilizing);
        Assert.True(_log.Contains("確かめたときの内容と違っています"));

        // 確かめ直し (もう一度、30 秒と見本 2 回) を通ってから、置き換える。
        await Scan(rig);
        _time.Advance(TimeSpan.FromSeconds(20));
        await Scan(rig);
        Assert.Equal(0, rig.Tracker.GetCounts().Queued);
        await CompleteRefetch(rig);
        Assert.Equal(third, File.ReadAllBytes(_dir.File("a.img")));
        Assert.Equal(first, File.ReadAllBytes(Assert.Single(Replaced)));
        Assert.Equal(1, Assert.Single(_store!.GetAutoRefetchCounts()).Count); // 取り直しとしては 1 回
    }

    [Fact]
    public async Task 補助の確認に時間がかかっても_1回の走査の後に使う時間を抑え_残りは次の機会に回す()
    {
        // 走査の間隔は 10 秒。補助の確認 (取得した後の内容の読み直しなど) に使ってよいのは、その半分の 5 秒まで。
        var rig = await StartAsync(Options() with { AutoRefetchChanged = false });
        await Scan(rig);
        var names = Enumerable.Range(0, 20).Select(i => $"f{i:D2}.img").ToArray();
        for (var i = 0; i < names.Length; i++)
        {
            _remote.Put(names[i], 1000, T0.AddSeconds(i));
        }

        await Fetch(rig);
        Assert.Equal(20, rig.Tracker.GetCounts().Completed);

        // 範囲の読み取りが遅いサーバー (1 件に 2 秒)。20 件の読み直しの期限が、いっせいに来る。
        _remote.RangeReadHook = (_, _) =>
        {
            _time.Advance(TimeSpan.FromSeconds(2));
            return Task.CompletedTask;
        };
        _time.Advance(TimeSpan.FromSeconds(11));
        var before = _time.GetTimestamp();
        await Scan(rig);
        var spent = _time.GetElapsedTime(before);

        // 20 件を順に待てば 40 秒かかる。予算の 5 秒を過ぎたら新しく読み始めないので、始めていた分 (同時に 4 本まで) を足した程度で済む。
        Assert.True(spent <= TimeSpan.FromSeconds(5 + (2 * 4)), $"補助の確認に {spent.TotalSeconds:F0} 秒かかりました");
        Assert.InRange(_remote.RangeReadNames.Count, 1, 7);

        // 確かめ切れていない件数と、最も古い遅れが分かる。
        var (backlog, oldest) = rig.Tracker.GetContentRecheckBacklog();
        Assert.InRange(backlog, 13, 19);
        Assert.True(oldest > TimeSpan.Zero);
        Assert.Equal(20 - _remote.RangeReadNames.Count, rig.Monitor.AuxiliaryChecksDeferred);
        Assert.True(_log.Contains("残りは次の機会に回します"));

        // 残りは、以後の走査で順に確かめる (後回しになるだけで、省かれはしない)。
        for (var i = 0; i < 20 && _remote.RangeReadNames.Distinct().Count() < names.Length; i++)
        {
            await Scan(rig);
        }

        Assert.Equal(names, _remote.RangeReadNames.Distinct().Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task 内容の変化を見つけた後で停止しても_再開したら_変わったものとして取り直す()
    {
        // 検出だけを行う設定で、途中の版を取得してしまい、取得の 10 秒後の読み直しで内容の違いに気付いた。
        var rig = await StartAsync(Options() with { AutoRefetchChanged = false });
        await Scan(rig);
        var full = FakeRemote.ContentFor("a.img", 20000);
        _remote.Put("a.img", HalfWritten(full), T0);
        await Fetch(rig);
        _remote.Put("a.img", full, T0); // 中身だけが埋まった (大きさも更新日時も同じ)
        _time.Advance(TimeSpan.FromSeconds(11));
        await Scan(rig);
        Assert.Equal(1, rig.Tracker.GetCounts().ContentChangedAfterCompletion);
        Assert.True(_store!.TryGetUnresolvedChange("a.img", out var change));
        Assert.True(change.ContentOnly);

        // 取り直す前に停止して、起動し直す。サーバー側の大きさと更新日時は、履歴の記録と同じ — 属性だけを見れば「取得済み」。
        await rig.Session.DisposeAsync();
        var restarted = await StartAsync(Options());
        await Scan(restarted);
        var counts = restarted.Tracker.GetCounts();
        Assert.Equal(0, counts.Completed); // 変わったことを覚えていて、取り直しに入っている
        Assert.Equal(1, counts.AutoRefetchStarted);
        Assert.Equal(1, _remote.Downloads);

        await CompleteRefetch(restarted);
        Assert.Equal(full, File.ReadAllBytes(_dir.File("a.img")));
        Assert.Equal(HalfWritten(full), File.ReadAllBytes(Assert.Single(Replaced)));
        Assert.Equal(0, _store!.UnresolvedChangeCount); // 新しい版を完成名に置いたので、解決

        // 解決した後の再開では、もう変わったものとしては扱わない。
        await restarted.Session.DisposeAsync();
        var third = await StartAsync(Options());
        await Scan(third);
        counts = third.Tracker.GetCounts();
        Assert.Equal((1, 0, 0), (counts.Completed, counts.ChangedAfterCompletion, counts.AutoRefetchStarted));
    }

    [Fact]
    public async Task 変わったと記録したものは_大きさと日時が戻っただけでは解決にせず_全量が同じと確かめて解決する()
    {
        var rig = await StartAsync(Options() with { AutoRefetchChanged = false });
        await Scan(rig);
        var first = FakeRemote.ContentFor("first", 20000);
        _remote.Put("a.img", first, T0);
        await Fetch(rig);

        // サーバー側が一度伸びた (変わったと記録する)。その後、取得したときの大きさと更新日時に戻った。
        _remote.Put("a.img", FakeRemote.ContentFor("growing", 30000), T0.AddSeconds(5));
        await Scan(rig);
        Assert.Equal(1, rig.Tracker.GetCounts().ChangedAfterCompletion);
        _remote.Put("a.img", first, T0);
        await Scan(rig);
        Assert.Equal(1, rig.Tracker.GetCounts().ChangedAfterCompletion); // 戻っただけでは、一覧から外さない
        Assert.Equal(1, _store!.UnresolvedChangeCount);

        // 停止して再開しても、未解決のまま。自動の取り直しが、全量を取得して確かめる。
        await rig.Session.DisposeAsync();
        var restarted = await StartAsync(Options());
        await Scan(restarted);
        Assert.Equal(1, restarted.Tracker.GetCounts().AutoRefetchStarted);
        await CompleteRefetch(restarted);

        // 全量の SHA-256 が手元の版と同じだった。置き換えずに、解決として記録する。
        Assert.Equal(2, _remote.Downloads);
        Assert.Empty(Replaced);
        Assert.Equal(first, File.ReadAllBytes(_dir.File("a.img")));
        Assert.Equal(0, _store!.UnresolvedChangeCount);
        Assert.True(_log.Contains("内容は、手元の版と同じでした"));

        await restarted.Session.DisposeAsync();
        var third = await StartAsync(Options());
        await Scan(third);
        var counts = third.Tracker.GetCounts();
        Assert.Equal((1, 0, 0), (counts.Completed, counts.ChangedAfterCompletion, counts.AutoRefetchStarted));
        Assert.Equal(2, _remote.Downloads);
    }

    [Fact]
    public async Task 最後の読み直しで内容の違いを見つけたときも_取得時の見本を持ったまま変化を記録する()
    {
        var rig = await StartAsync(Options() with { AutoRefetchChanged = false });
        await Scan(rig);
        var full = FakeRemote.ContentFor("a.img", 20000);
        _remote.Put("a.img", HalfWritten(full), T0);
        await Fetch(rig);
        _time.Advance(TimeSpan.FromSeconds(11));
        await Scan(rig); // 10 秒後の読み直しでは、まだ同じ

        // 60 秒後 (最後) の読み直しの前に、中身が埋まった。
        _remote.Put("a.img", full, T0);
        _time.Advance(TimeSpan.FromSeconds(61));
        await Scan(rig);
        var changed = Assert.Single(rig.Tracker.GetChangedAfterCompletion());
        Assert.Equal(ChangeReason.Content, changed.Reason);
        Assert.True(rig.Tracker.HoldsSamplesAtChange("a.img")); // 以前は、変化を記録する前に見本を捨てていた
    }

    [Theory]
    [InlineData(false)] // ふつうに停止して、起動し直した
    [InlineData(true)] // 強制終了・電源断の後で、起動し直した
    public async Task 読み直しが済む前に止まったら_再開の後で読み直しをやり直す_止まっていた時間を変化なしに数えない(bool crashed)
    {
        // 途中の版を取得した直後 (10 秒後の読み直しの前) に、監視が止まった。
        var rig = await StartAsync(Options() with { AutoRefetchChanged = false });
        await Scan(rig);
        var full = FakeRemote.ContentFor("a.img", 20000);
        _remote.Put("a.img", HalfWritten(full), T0);
        await Fetch(rig);
        await rig.Session.DisposeAsync();
        _store!.SimulateCrashOnDispose = crashed;

        // 止まっている間に、サーバー側で中身が埋まった (大きさも更新日時も同じ)。止まっていた時間は長い。
        _remote.Put("a.img", full, T0);
        _time.Advance(TimeSpan.FromMinutes(30));
        var restarted = await StartAsync(Options() with { AutoRefetchChanged = false });
        Assert.Equal(crashed, _store!.PreviousRunUnclean);
        Assert.Equal(1, _store.RechecksRestoredOnStart);
        Assert.Equal(crashed, _store.RecoveryNotes.Any(note => note.Contains("正常に終了していません")));

        // 再開した直後の走査では、まだ読まない (読み直しの予定は、再開した時点から数え直す)。
        _remote.RangeReadNames.Clear();
        await Scan(restarted);
        Assert.Empty(_remote.RangeReadNames);
        Assert.Equal(1, restarted.Tracker.GetCounts().Completed);

        // 10 秒後の読み直しで、内容の違いに気付く。
        _time.Advance(TimeSpan.FromSeconds(11));
        await Scan(restarted);
        Assert.Equal(["a.img"], _remote.RangeReadNames);
        Assert.Equal(1, restarted.Tracker.GetCounts().ContentChangesDetected);
        Assert.True(_store.TryGetUnresolvedChange("a.img", out _));
    }

    [Fact]
    public async Task 読み直しの10秒後と60秒後の間で止まったら_再開の後で読み直しをやり直し_止まっている間の内容の変化に気付く()
    {
        // 受入 ⑤: 途中の版を取得した。10 秒後の読み直しでは、まだ同じだった。60 秒後 (最後) の読み直しの前に、監視を止めた。
        var options = Options() with { AutoRefetchChanged = false };
        var rig = await StartAsync(options);
        await Scan(rig);
        var full = FakeRemote.ContentFor("a.img", 20000);
        _remote.Put("a.img", HalfWritten(full), T0);
        await Fetch(rig);
        _time.Advance(TimeSpan.FromSeconds(11));
        await Scan(rig);
        Assert.Equal(["a.img"], _remote.RangeReadNames);
        Assert.Equal(0, rig.Tracker.GetCounts().ContentChangesDetected);
        _time.Advance(TimeSpan.FromSeconds(20));
        await rig.Session.DisposeAsync();

        // 止まっている間に、サーバー側で中身が埋まった (大きさも更新日時も同じ)。
        _remote.Put("a.img", full, T0);
        _time.Advance(TimeSpan.FromMinutes(30));
        var restarted = await StartAsync(options);
        Assert.False(_store!.PreviousRunUnclean);
        Assert.Equal(1, _store.RechecksRestoredOnStart); // 残っていた読み直しが、復元される

        // 属性だけを見れば「取得済み」。読み直しをやり直して、内容の違いに気付く (未解決の変化として、履歴に残る)。
        _remote.RangeReadNames.Clear();
        await Scan(restarted);
        Assert.Equal(1, restarted.Tracker.GetCounts().Completed);
        _time.Advance(TimeSpan.FromSeconds(11));
        await Scan(restarted);
        Assert.Equal(["a.img"], _remote.RangeReadNames);
        Assert.Equal(1, restarted.Tracker.GetCounts().ContentChangedAfterCompletion);
        Assert.True(_store.TryGetUnresolvedChange("a.img", out var change));
        Assert.True(change.ContentOnly);
    }

    [Fact]
    public async Task 内容の変化を履歴に書けないまま終わっても_再開の後で読み直して_変わったものとして取り直す()
    {
        // 受入 ⑤: 変化の記録の追記だけが失敗し、そのまま終わった。ディスクには、昔の正常な取得の行だけが残る。
        var rig = await StartAsync(Options() with { AutoRefetchChanged = false });
        await Scan(rig);
        var full = FakeRemote.ContentFor("a.img", 20000);
        _remote.Put("a.img", HalfWritten(full), T0);
        await Fetch(rig);
        BreakHistory();
        _remote.Put("a.img", full, T0); // 中身だけが埋まった (大きさも更新日時も同じ)
        _time.Advance(TimeSpan.FromSeconds(11));
        await Scan(rig);
        var failed = rig.Tracker.GetCounts();
        Assert.Equal((1, 1), (failed.ContentChangedAfterCompletion, failed.ChangeRecordFailures));
        await rig.Session.DisposeAsync(); // 書けないまま終わる (正常に閉じた記録は、残らない)

        // 起動し直す。履歴に「変わった」の行は無く、サーバー側の大きさと更新日時は、取得の記録と同じ。
        var restarted = await StartAsync(Options());
        Assert.True(_store!.PreviousRunUnclean);
        Assert.False(_store.TryGetUnresolvedChange("a.img", out _));
        Assert.Equal(1, _store.RechecksRestoredOnStart);

        // それでも「正常な取得済み」のままにはしない: 読み直しをやり直して気付き、取り直して、正しい内容を公開する。
        await Scan(restarted);
        _time.Advance(TimeSpan.FromSeconds(11));
        await Scan(restarted);
        Assert.Equal(1, restarted.Tracker.GetCounts().ContentChangesDetected);
        Assert.True(_store.TryGetUnresolvedChange("a.img", out _));
        await CompleteRefetch(restarted);
        Assert.Equal(full, File.ReadAllBytes(_dir.File("a.img")));
        Assert.Equal(HalfWritten(full), File.ReadAllBytes(Assert.Single(Replaced)));
        Assert.Equal(0, _store.UnresolvedChangeCount);
    }

    [Fact]
    public async Task 履歴の一部が欠けた保存先では_記録の無い画像を取得済みにせず_照合してから採用する_上書きはしない()
    {
        // 受入 ④: 5 枚を取得した後、履歴の終わりの 2 枚ぶんの行が失われ、最後の行は途中で切れている (書いている最中に電源が落ちた、など)。
        var rig = await StartAsync(Options());
        await Scan(rig);
        var names = Enumerable.Range(0, 5).Select(i => $"f{i}.img").ToArray();
        foreach (var name in names)
        {
            _remote.Put(name, FakeRemote.ContentFor(name, 4000), T0);
        }

        await Fetch(rig);
        Assert.Equal(5, rig.Tracker.GetCounts().Completed);
        await rig.Session.DisposeAsync();
        _store!.Dispose();
        var history = _store.HistoryPath;
        var kept = File.ReadAllLines(history).Where(line => !line.StartsWith("F\tf3.img\t", StringComparison.Ordinal)
            && !line.StartsWith("F\tf4.img\t", StringComparison.Ordinal) && !line.StartsWith("# closed", StringComparison.Ordinal));
        File.WriteAllText(history, string.Join('\n', kept) + "\nF\tf4.img\t4000\t63"); // 最後の行は、途中まで
        var stamps = names.ToDictionary(name => name, name => File.GetLastWriteTimeUtc(_dir.File(name)));
        var downloads = _remote.Downloads;

        // 起動し直す。記録の残っている 3 枚は取得済み。記録の無い 2 枚は、保存先にあっても取得済みにはせず、照合待ち。
        var restarted = await StartAsync(Options());
        await Scan(restarted);
        var counts = restarted.Tracker.GetCounts();
        Assert.Equal((3, 2, 0, 0), (counts.Completed, counts.VerificationPending, counts.NotFetched, counts.NeedsAttention));

        // 全量を取得して見比べ、同じなので採用する。保存先のファイルは、書き換えていない。
        _time.Advance(restarted.Tracker.CurrentStabilityInterval + TimeSpan.FromSeconds(1));
        await Scan(restarted);
        await Transfer(restarted);
        counts = restarted.Tracker.GetCounts();
        Assert.Equal((5, 0, 0), (counts.Completed, counts.VerificationPending, counts.NeedsAttention));
        Assert.Equal(downloads + 2, _remote.Downloads);
        Assert.All(names, name => Assert.Equal(stamps[name], File.GetLastWriteTimeUtc(_dir.File(name))));
        Assert.All(names, name => Assert.Equal(FakeRemote.ContentFor(name, 4000), File.ReadAllBytes(_dir.File(name))));
        Assert.Empty(Replaced);

        // 途中で切れていた行の後ろにも、正しく書き足せている: もう一度起動し直すと、5 枚とも取得済み (採用の記録が読める)。
        var third = await StartAsync(Options());
        await Scan(third);
        counts = third.Tracker.GetCounts();
        Assert.Equal((5, 0, 0, 0), (counts.Completed, counts.VerificationPending, counts.NotFetched, counts.NeedsAttention));
        Assert.Equal(downloads + 2, _remote.Downloads);
    }

    [Fact]
    public async Task 補助の検査が詰まっている間に来た新着30件は_次の走査で転送に回り_全部届く_後回しにした検査は件数に出る()
    {
        // 受入 ⑦: 取得済み 40 枚 (読み直しの期限が来る)、そのうち 5 枚はサーバー側で変わった (取り直しのための見本待ち)、
        // 保存先には記録の無い既存の画像 10 枚 (照合待ち)。サーバーの範囲の読み取りは遅い (1 件に 2 秒)。そこへ新着 30 枚。
        var rig = await StartAsync(Options());
        await Scan(rig);
        for (var i = 0; i < 40; i++)
        {
            _remote.Put($"f{i:D2}.img", FakeRemote.ContentFor($"f{i:D2}", 2000), T0.AddSeconds(i));
        }

        await Fetch(rig);
        Assert.Equal(40, rig.Tracker.GetCounts().Completed);
        await rig.Session.DisposeAsync();
        for (var i = 0; i < 10; i++)
        {
            PlaceWithoutRecord($"ex{i:D2}.img", FakeRemote.ContentFor($"ex{i:D2}", 2500), T0);
            _remote.Put($"ex{i:D2}.img", FakeRemote.ContentFor($"ex{i:D2}", 2500), T0);
        }

        for (var i = 0; i < 5; i++)
        {
            _remote.Put($"f{i:D2}.img", FakeRemote.ContentFor($"f{i:D2} again", 2600), T0.AddSeconds(100 + i));
        }

        var fresh = Enumerable.Range(0, 30).Select(i => $"new{i:D2}.img").ToArray();
        for (var i = 0; i < fresh.Length; i++)
        {
            _remote.Put(fresh[i], FakeRemote.ContentFor(fresh[i], 3000), T0.AddSeconds(200 + i));
        }

        rig = await StartAsync(Options());
        _remote.RangeReadHook = (_, _) =>
        {
            _time.Advance(TimeSpan.FromSeconds(2));
            return Task.CompletedTask;
        };
        _remote.DownloadedNames.Clear();

        // 1 回目の走査で新着を見つけ、2 回目の走査 (安定待ちの後) で転送に回る。補助の検査が詰まっていても、走査 1 回の時間は延びない。
        await Scan(rig);
        _time.Advance(TimeSpan.FromSeconds(11));
        var before = _time.GetTimestamp();
        await Scan(rig);
        var spent = _time.GetElapsedTime(before);
        Assert.True(spent <= TimeSpan.FromSeconds(5 + (2 * 4)), $"走査の後の補助の検査に {spent.TotalSeconds:F0} 秒かかりました");
        Assert.True(rig.Monitor.AuxiliaryChecksDeferred > 0); // 省いた (後回しにした) 検査は、件数に現れる
        Assert.True(rig.Tracker.GetCounts().Queued >= fresh.Length);

        // 新着 30 枚は、照合のための取得より先に転送され、全部が正しい内容で届く。
        await Transfer(rig);
        Assert.Equal(fresh, _remote.DownloadedNames.Take(fresh.Length).Order(StringComparer.Ordinal));
        Assert.All(fresh, name => Assert.Equal(FakeRemote.ContentFor(name, 3000), File.ReadAllBytes(_dir.File(name))));

        // 負荷が外れたら、残り (読み直し・取り直し・照合) も片付く。要確認に落ちたものは無い。
        _remote.RangeReadHook = null;
        for (var round = 0; round < 30; round++)
        {
            _time.Advance(TimeSpan.FromSeconds(31));
            await Scan(rig);
            await Transfer(rig);
            var now = rig.Tracker.GetCounts();
            if (now.Pending == 0 && now.ChangedAfterCompletion == 0 && rig.Tracker.GetContentRecheckBacklog().Count == 0)
            {
                break;
            }
        }

        var counts = rig.Tracker.GetCounts();
        Assert.Equal((80, 0, 0, 0, 0), (counts.Completed, counts.Unpublished, counts.Pending, counts.NeedsAttention, counts.ChangedAfterCompletion));
        Assert.Equal(0, rig.Tracker.GetContentRecheckBacklog().Count);
        for (var i = 0; i < 5; i++)
        {
            Assert.Equal(FakeRemote.ContentFor($"f{i:D2} again", 2600), File.ReadAllBytes(_dir.File($"f{i:D2}.img")));
        }
    }

    [Fact]
    public async Task 短い監視を繰り返しても_再開後の読み直しは_1回の走査の件数の上限に収まる()
    {
        // 100 枚を取得した直後に、監視を止めた (どれも、読み直しが済んでいない)。
        var rig = await StartAsync(Options() with { AutoRefetchChanged = false });
        await Scan(rig);
        var names = Enumerable.Range(0, 100).Select(i => $"f{i:D3}.img").ToArray();
        for (var i = 0; i < names.Length; i++)
        {
            _remote.Put(names[i], 1000, T0.AddSeconds(i));
        }

        await Fetch(rig);
        Assert.Equal(100, rig.Tracker.GetCounts().Completed);
        await rig.Session.DisposeAsync();

        // 再開。100 枚とも、読み直しをやり直す対象に戻る。
        var options = Options() with { AutoRefetchChanged = false };
        var restarted = await StartAsync(options);
        Assert.Equal(100, _store!.RechecksRestoredOnStart);
        _remote.RangeReadNames.Clear();
        await Scan(restarted);
        _time.Advance(TimeSpan.FromSeconds(11));

        // 1 回の走査で読むのは、設定の上限 (32 件) まで。残りは、以後の走査に回る (新しい画像の発見を遅らせない)。
        var reads = new List<int>();
        for (var scan = 0; scan < 8 && _remote.RangeReadNames.Distinct().Count() < names.Length; scan++)
        {
            var before = _remote.RangeReadNames.Count;
            await Scan(restarted);
            reads.Add(_remote.RangeReadNames.Count - before);
        }

        Assert.All(reads, count => Assert.InRange(count, 1, options.ContentRecheckPerScan));
        Assert.Equal(options.ContentRecheckPerScan, reads[0]);
        Assert.Equal(names, _remote.RangeReadNames.Distinct().Order(StringComparer.Ordinal));
        Assert.Equal(0, restarted.Tracker.GetCounts().ChangedAfterCompletion);
    }

    [Fact]
    public async Task 読み直しが済んだものは_閉じる直前に取得していても_再開の後で読み直さない()
    {
        // 2026-11-27 (codex2 r6 A4) までは「閉じる前の 75 秒」で見積もっていたので、ここは「取得からずっと後に閉じた」ことにして確かめていた。
        // いまは、読み直しを終えたことが履歴に残るので、閉じる直前 (実時間では数ミリ秒後) に閉じても読み直さない。
        var rig = await StartAsync(Options() with { AutoRefetchChanged = false });
        await Scan(rig);
        _remote.Put("a.img", 20000, T0);
        await Fetch(rig);
        _time.Advance(TimeSpan.FromSeconds(11));
        await Scan(rig);
        _time.Advance(TimeSpan.FromSeconds(50));
        await Scan(rig); // 60 秒後 (最後) の読み直し
        Assert.Equal(["a.img", "a.img"], _remote.RangeReadNames);
        Assert.False(_store!.HasOpenRecheckTarget("a.img"));
        await rig.Session.DisposeAsync();

        _store.Dispose();
        _store = new LocalFileStore(_dir.Path, "id");
        _store.Initialize();
        Assert.False(_store.PreviousRunUnclean);
        Assert.Equal(0, _store.RechecksRestoredOnStart);
    }

    [Fact]
    public async Task 取得の直後に回線が切れ_2分後に停止しても_再開の後で読み直して_中身の変化に気付き新しい版に戻す()
    {
        // codex2 r6 A4: 新着を取得した直後に回線が切れた (読み直しは 1 回も済んでいない)。2 分後に利用者が正常に停止した。
        var rig = await StartAsync(Options());
        await Scan(rig);
        var first = FakeRemote.ContentFor("first", 20000);
        _remote.Put("a.img", first, T0);
        await Fetch(rig);
        Assert.True(_store!.HasOpenRecheckTarget("a.img"));
        _time.Advance(TimeSpan.FromMinutes(2)); // 切れている間は、走査も読み直しも動かない
        await rig.Session.DisposeAsync();

        // 停止している間に、サーバー側で先頭が変わった (大きさも更新日時も同じまま)。
        var changed = (byte[])first.Clone();
        changed[0] ^= 0xFF;
        changed[1] ^= 0xFF;
        _remote.Put("a.img", changed, T0);

        // 閉じたのは取得の 2 分後 (読み直しの最後の予定 60 秒より後)。以前の見積もり (閉じる前の 75 秒) では対象から外れていた。
        // 実時間では閉じるのが取得の直後なので、見積もりの長さを 0 未満にして、見積もりだけでは対象にならないことにする。
        var restarted = await StartAsync(Options(), store => store.RecheckHorizon = TimeSpan.FromSeconds(-1));
        Assert.False(_store!.PreviousRunUnclean);
        Assert.Equal(1, _store.RechecksRestoredOnStart);

        // 再開の 10 秒後の読み直しで先頭の違いに気付き、自動で取り直して、新しい版を完成名に置く (古い版は退避)。
        await Scan(restarted);
        _time.Advance(TimeSpan.FromSeconds(11));
        await Scan(restarted);
        Assert.Equal(1, restarted.Tracker.GetCounts().ContentChangesDetected);
        await CompleteRefetch(restarted);
        Assert.Equal(changed, File.ReadAllBytes(_dir.File("a.img")));
        Assert.Equal(first, File.ReadAllBytes(Assert.Single(Replaced)));
        Assert.Equal(0, _store.UnresolvedChangeCount);
    }

    [Fact]
    public async Task 溜まっていた分のうち_読み直しの対象から外したものは_再開の後も読み直さない()
    {
        // 監視を始めたときに 15 枚溜まっていた。読み直すのは更新日時の新しい 10 枚だけ。
        for (var i = 0; i < 15; i++)
        {
            _remote.Put($"b{i:D2}.img", FakeRemote.ContentFor($"b{i:D2}", 2000), T0.AddSeconds(i));
        }

        var rig = await StartAsync(Options() with { AutoRefetchChanged = false });
        await Fetch(rig);
        Assert.Equal(15, rig.Tracker.GetCounts().Completed);
        await rig.Session.DisposeAsync();

        // すぐに停止して再開した (実時間では、閉じる前の 75 秒の中)。読み直しをやり直すのは、対象にした 10 枚だけ。
        await StartAsync(Options() with { AutoRefetchChanged = false });
        Assert.Equal(10, _store!.RechecksRestoredOnStart);
        for (var i = 0; i < 5; i++)
        {
            Assert.Null(_store.TakeRecheckOnStart($"b{i:D2}.img"));
        }

        for (var i = 5; i < 15; i++)
        {
            Assert.NotNull(_store.TakeRecheckOnStart($"b{i:D2}.img"));
        }
    }

    [Fact]
    public void 履歴は_見本つきの新しい行も_これまでの形の行も読める()
    {
        var store = CreateTrackerStore();
        var content = FakeRemote.ContentFor("a.img", 9000);
        ContentSample[] samples = [new(0, 4096, Sha(content[..4096])), new(4904, 4096, Sha(content[4904..]))];
        string temp;
        using (var stream = store.CreateTemp(content.Length, out temp))
        {
            stream.Write(content);
        }

        store.Commit(temp, "a.img", content.Length, T0, Sha(content), samples);
        var path = store.HistoryPath;
        store.Dispose();

        // これまでの形 (7 項目) の行を、手で足す。
        File.AppendAllText(path, $"F\told.img\t5\t{T0.Ticks}\t{T0:O}\tD\t{Sha([1, 2, 3, 4, 5])}\n");

        var seen = new Dictionary<string, ContentSample[]?>();
        var rows = LocalFileStore.ReadHistory(path, onSamples: (name, kept) => seen[name] = kept).ToDictionary(row => row.Name);
        Assert.Equal(['D', 'D'], [rows["a.img"].Kind, rows["old.img"].Kind]);
        Assert.Equal(Sha(content), rows["a.img"].Hash);
        Assert.Equal(samples, seen["a.img"]);
        Assert.Null(seen["old.img"]); // 見本の無い行は、無いと知らせる (前の行の見本を、この行のものとして使わせない)

        // 行の形: 8 番目は pending の中のファイル名 (無ければ -)、9 番目が見本。
        var line = File.ReadAllLines(path).Single(text => text.StartsWith("F\ta.img\t", StringComparison.Ordinal));
        Assert.EndsWith($"\tD\t{Sha(content)}\t-\t0:4096:{samples[0].Hash};4904:4096:{samples[1].Hash}", line);
    }

    private LocalFileStore CreateTrackerStore()
    {
        _store?.Dispose();
        _store = new LocalFileStore(_dir.Path, "id");
        _store.Initialize();
        return _store;
    }

    [Theory]
    [InlineData(false)] // 新しい画像の、通常の確定
    [InlineData(true)] // 取得後に変わった画像の、差し替え
    public async Task 転送の最後の確認を通った後で公開が閉じられたら_その古い転送は公開しない(bool refetch)
    {
        var rig = await StartAsync(Options());
        await Scan(rig);
        var first = FakeRemote.ContentFor("first", 20000);
        if (refetch)
        {
            _remote.Put("a.img", first, T0);
            await Fetch(rig);
            _remote.Put("a.img", FakeRemote.ContentFor("second", 30000), T0.AddSeconds(5));
            await Scan(rig);
            _time.Advance(TimeSpan.FromSeconds(31));
            await Scan(rig);
        }
        else
        {
            _remote.Put("a.img", first, T0);
            await Scan(rig);
            _time.Advance(TimeSpan.FromSeconds(3));
            await Scan(rig);
        }

        Assert.Equal(1, rig.Tracker.GetCounts().Queued);
        var before = lockedCount();
        int lockedCount()
        {
            lock (_notified)
            {
                return _notified.Count;
            }
        }

        // 転送の途中で、強制中断が入った (保存先への公開を閉じた)。転送そのものは、打ち切りの確認を通って最後まで進む。
        _remote.DuringDownload = _ => _store!.ClosePublishing();
        using var stop = new CancellationTokenSource();
        var run = rig.Worker.RunAsync(rig.Session, stop.Token, default);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(10)));

        // 公開していない: 完成名も、履歴も、通知も、そのまま。一時ファイルは片付けてある。転送待ちに戻っている。
        if (refetch)
        {
            Assert.Equal(first, File.ReadAllBytes(_dir.File("a.img")));
            Assert.Empty(Replaced);
        }
        else
        {
            Assert.False(File.Exists(_dir.File("a.img")));
            Assert.False(_store!.TryGetCompleted("a.img", out _));
        }

        Assert.Empty(Directory.GetFiles(Path.Combine(StateDirectory, "tmp")));
        Assert.Equal(before, lockedCount());
        Assert.Equal(1, rig.Tracker.GetCounts().Queued);
        Assert.Equal(0, _store!.PublishingInProgress);
    }

    [Fact]
    public async Task 全量が同じと確かめた記録を書けなければ_解決にせず_走査のたびに記録だけを書き直す()
    {
        // codex2 r6 B: 以前は S の行を書けなくても、メモリの上だけ解決にしていた (その窓では解決済み、起動し直すと未解決に戻る)。
        var rig = await StartAsync(Options() with { AutoRefetchChanged = false });
        await Scan(rig);
        var first = FakeRemote.ContentFor("first", 20000);
        _remote.Put("a.img", first, T0);
        await Fetch(rig);
        _remote.Put("a.img", FakeRemote.ContentFor("growing", 30000), T0.AddSeconds(5));
        await Scan(rig);
        _remote.Put("a.img", first, T0);
        await Scan(rig);
        Assert.Equal(1, _store!.UnresolvedChangeCount);
        await rig.Session.DisposeAsync();

        // 再開。自動の取り直しが全量を取得し、手元の版と同じだと確かめた。その S の行だけが、ディスクまで書き出せない。
        var restarted = await StartAsync(Options());
        await Scan(restarted);
        Assert.Equal(1, restarted.Tracker.GetCounts().AutoRefetchStarted);
        _store!.HistoryFlushToDiskHook = what => { if (what == "S") { throw new IOException("ディスクまで書き出せない (試験)"); } };
        await CompleteRefetch(restarted);
        Assert.Equal(2, _remote.Downloads);
        Assert.Empty(Replaced);

        // 解決にはしない: 「変わった」のまま、理由を添えて残す。未解決の記録も残る。
        var counts = restarted.Tracker.GetCounts();
        Assert.Equal((1, 1, 1), (counts.Completed, counts.ChangedAfterCompletion, counts.ChangeRecordFailures));
        Assert.Equal(1, _store.UnresolvedChangeCount);
        Assert.Equal(1, _store.UnwrittenSameCount);
        Assert.Contains("履歴に書けない", Assert.Single(restarted.Tracker.GetRefetchAttention()).Note);

        // 書けない間は、走査しても取り直さない (全量をもう一度転送しない)。
        _time.Advance(TimeSpan.FromMinutes(5));
        await Scan(restarted);
        await Transfer(restarted);
        Assert.Equal(2, _remote.Downloads);
        Assert.Equal(1, restarted.Tracker.GetCounts().ChangedAfterCompletion);

        // 書けるようになった。次の走査で S の行を書き、解決にする。
        _store.HistoryFlushToDiskHook = null;
        await Scan(restarted);
        counts = restarted.Tracker.GetCounts();
        Assert.Equal((1, 0, 0), (counts.Completed, counts.ChangedAfterCompletion, counts.ChangeRecordFailures));
        Assert.Equal(0, _store.UnresolvedChangeCount);
        Assert.Equal(0, _store.UnwrittenSameCount);
        await restarted.Session.DisposeAsync();

        // 起動し直しても、解決のまま (古い C の行から未解決に戻らない)。取り直しもしない。
        var third = await StartAsync(Options());
        Assert.Equal(0, _store!.UnresolvedChangeCount);
        await Scan(third);
        counts = third.Tracker.GetCounts();
        Assert.Equal((1, 0, 0), (counts.Completed, counts.ChangedAfterCompletion, counts.AutoRefetchStarted));
        Assert.Equal(2, _remote.Downloads);
    }

    /// <summary>履歴の行 (保存先が開いたままでも読めるように、書き込みを許して読む)。</summary>
    private string[] HistoryLines()
    {
        using var stream = new FileStream(Directory.GetFiles(StateDirectory, "history-*.tsv").Single(), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Split('\n');
    }

    /// <summary>
    /// a.img の最後の S の行 (ディスクまで届かなかっただけで、ファイルには入っている) の後ろに、C の行がある
    /// (起動し直して履歴を読むと、未解決に戻る)。
    /// </summary>
    private void AssertChangeAfterLastSame()
    {
        var lines = HistoryLines();
        var lastSame = Array.FindLastIndex(lines, line => line.StartsWith("S\ta.img\t", StringComparison.Ordinal));
        var lastChange = Array.FindLastIndex(lines, line => line.StartsWith("C\ta.img\t", StringComparison.Ordinal));
        Assert.True(lastChange > lastSame, $"S: {lastSame}, C: {lastChange}");
    }

    [Fact]
    public async Task 全量が同じと確かめた記録を書けないうちにサーバー側がまた変わったら_書けるようになっても終了しても古い同じの記録で変化を打ち消さず_変化は未解決に残り_新しい版を自動で取り直す()
    {
        // codex2 r10 A4: S の行を書けない → 次の走査でサーバー側がまた変わったのを観測 → その後で古い S を書けて、変化の記録まで消える、を起こさない。
        var rig = await StartAsync(Options() with { AutoRefetchChanged = false });
        await Scan(rig);
        var first = FakeRemote.ContentFor("first", 20000);
        _remote.Put("a.img", first, T0);
        await Fetch(rig);
        _remote.Put("a.img", FakeRemote.ContentFor("growing", 30000), T0.AddSeconds(5));
        await Scan(rig);
        _remote.Put("a.img", first, T0);
        await Scan(rig);
        Assert.Equal(1, _store!.UnresolvedChangeCount);
        await rig.Session.DisposeAsync();

        // 再開。自動の取り直しが全量を取得し、手元の版と同じだと確かめた。その S の行だけが、ディスクまで書き出せない。
        var restarted = await StartAsync(Options());
        await Scan(restarted);
        Assert.Equal(1, restarted.Tracker.GetCounts().AutoRefetchStarted);
        _store!.HistoryFlushToDiskHook = what => { if (what == "S") { throw new IOException("ディスクまで書き出せない (試験)"); } };
        await CompleteRefetch(restarted);
        Assert.Equal(2, _remote.Downloads);
        Assert.Equal(1, _store.UnwrittenSameCount);
        Assert.Contains("履歴に書けない", Assert.Single(restarted.Tracker.GetRefetchAttention()).Note);

        // 次の走査で、サーバー側の属性がまた変わったのを観測した (別の版を書いた)。古い「同じ」は捨てる。
        var third = FakeRemote.ContentFor("third", 25000);
        _remote.Put("a.img", third, T0.AddSeconds(30));
        await Scan(restarted);
        Assert.Equal(0, _store.UnwrittenSameCount);

        // 書き込みが直った。その後の走査でも、S の行を書き直さない (入っていた S の後ろに、C を書き直してある)。「取得後に変わった」に残り、未解決の C も残る。
        _store.HistoryFlushToDiskHook = null;
        await Scan(restarted);
        var counts = restarted.Tracker.GetCounts();
        Assert.Equal((1, 1, 0), (counts.Completed, counts.ChangedAfterCompletion, counts.ChangeRecordFailures));
        Assert.Equal(1, _store.UnresolvedChangeCount);
        AssertChangeAfterLastSame();
        Assert.DoesNotContain(restarted.Tracker.GetRefetchAttention(), item => item.Note.Contains("履歴に書けない", StringComparison.Ordinal));
        var changed = Assert.Single(restarted.Tracker.GetChangedAfterCompletion());
        Assert.Equal((20000L, 25000L), (changed.SizeAtDownload, changed.SizeNow));

        // 新しい版は、ふつうの自動の取り直しの対象になる (2 回目の取り直しまでの間隔を空けてから始める)。
        _time.Advance(TimeSpan.FromSeconds(301));
        await Scan(restarted);
        Assert.Equal(2, restarted.Tracker.GetCounts().AutoRefetchStarted);

        // 終了する (保存先を閉じる)。終了のときの書き出しでも、S の行を書き直さない。
        await restarted.Session.DisposeAsync();
        _store.Dispose();
        _store = null;
        AssertChangeAfterLastSame();

        // 起動し直しても、変化は未解決のまま。新しい版を自動で取り直して、完成名に置く。
        var again = await StartAsync(Options());
        Assert.Equal(1, _store!.UnresolvedChangeCount);
        await Scan(again);
        _time.Advance(TimeSpan.FromSeconds(301));
        await Scan(again);
        Assert.Equal(1, again.Tracker.GetCounts().AutoRefetchStarted);
        await Scan(again); // 待ちの始めの見本
        await CompleteRefetch(again);
        Assert.Equal(third, File.ReadAllBytes(_dir.File("a.img")));
        Assert.Equal(first, File.ReadAllBytes(Assert.Single(Replaced)));
        Assert.Equal(0, _store.UnresolvedChangeCount);
    }

    [Fact]
    public async Task まとめて取り直すを押し_ほかの名前の確認待ちを片付ける間に_同じと確かめた記録を書けなくなった名前は_取り直さない()
    {
        // codex2 r12 A3: 受付 (1 回目のロック) の後、確認待ちの片付け (ロックの外) の間に、b.img が「同じ」を書けない状態になった。
        // 取り直しを始める前 (2 回目のロック) にも確かめて、見送る。
        var rig = await StartAsync(Options() with { AutoRefetchChanged = false });
        await Scan(rig);
        var b = FakeRemote.ContentFor("b first", 20000);
        _remote.Put("a.img", FakeRemote.ContentFor("a old", 1000), T0);
        _remote.Put("b.img", b, T0);
        await Fetch(rig);

        // a.img: 取り直したが、完成名が開かれていたので手を引いた (確認待ち)。
        _remote.Put("a.img", FakeRemote.ContentFor("a new", 1500), T0.AddSeconds(5));
        await Scan(rig);
        Assert.Equal(1, rig.Tracker.RequestRefetch(["a.img"]));
        await Scan(rig);
        _time.Advance(TimeSpan.FromSeconds(31));
        await Scan(rig);
        using (new FileStream(_dir.File("a.img"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            await Transfer(rig);
        }

        Assert.NotNull(_store!.HeldNote("a.img"));

        // b.img: サーバー側が一度変わり、元の大きさと日時に戻った (取得後に変わったまま。中身は確かめていない)。
        _remote.Put("b.img", FakeRemote.ContentFor("b growing", 30000), T0.AddSeconds(5));
        await Scan(rig);
        _remote.Put("b.img", b, T0);
        await Scan(rig);
        Assert.Equal(2, rig.Tracker.GetCounts().ChangedAfterCompletion);

        // a.img の確認待ちを片付けている間に、b.img の取り直しが全量を取得して手元と同じと確かめ、その S を書けなかった。
        var interleaved = false;
        _store.ReleaseHeldHook = name =>
        {
            if (name != "a.img" || interleaved)
            {
                return;
            }

            interleaved = true;
            Task.Run(async () =>
            {
                Assert.Equal(1, rig.Tracker.RequestRefetch(["b.img"]));
                await Scan(rig);
                _time.Advance(TimeSpan.FromSeconds(31));
                await Scan(rig);
                _store.HistoryFlushToDiskHook = what => { if (what == "S") { throw new IOException("ディスクまで書き出せない (試験)"); } };
                await Transfer(rig);
            }).GetAwaiter().GetResult();
        };

        Assert.Equal(1, rig.Tracker.RequestRefetch(["a.img", "b.img"])); // a.img だけ
        Assert.True(interleaved);
        Assert.Equal(1, _store.UnwrittenSameCount);
        Assert.Contains(rig.Tracker.GetRefetchAttention(), item => item.Name == "b.img" && item.Note.Contains("履歴に書けない", StringComparison.Ordinal));
        Assert.Equal(b, File.ReadAllBytes(_dir.File("b.img")));
    }

    [Fact]
    public async Task 全量が同じと確かめた記録を書けない間は_取り直すを押しても取り直さず_書けたら解決になり_起動し直しても未解決に戻らない()
    {
        // codex2 r11 A4: 手動の受付で追跡の側の印だけを消すと、保存先の側に残った古い S が、その後の変化の C の後ろに書かれ、変化を打ち消す。
        var rig = await StartAsync(Options() with { AutoRefetchChanged = false });
        await Scan(rig);
        var first = FakeRemote.ContentFor("first", 20000);
        _remote.Put("a.img", first, T0);
        await Fetch(rig);
        _remote.Put("a.img", FakeRemote.ContentFor("growing", 30000), T0.AddSeconds(5));
        await Scan(rig);
        _remote.Put("a.img", first, T0);
        await Scan(rig);
        await rig.Session.DisposeAsync();

        var restarted = await StartAsync(Options());
        await Scan(restarted);
        _store!.HistoryFlushToDiskHook = what => { if (what == "S") { throw new IOException("ディスクまで書き出せない (試験)"); } };
        await CompleteRefetch(restarted);
        Assert.Equal(1, _store.UnwrittenSameCount);

        // S を書けない間の [取り直す] は、受け付けない (書けていない S は、そのまま走査のたびに書き直す)。
        Assert.Equal(0, restarted.Tracker.RequestRefetch(["a.img"]));
        await Scan(restarted);
        Assert.Equal(2, _remote.Downloads);
        Assert.Equal(1, _store.UnwrittenSameCount);
        Assert.Contains("履歴に書けない", Assert.Single(restarted.Tracker.GetRefetchAttention()).Note);

        // 書けるようになった。次の走査で S を書いて、解決にする。
        _store.HistoryFlushToDiskHook = null;
        await Scan(restarted);
        Assert.Equal((0, 0), (restarted.Tracker.GetCounts().ChangedAfterCompletion, _store.UnresolvedChangeCount));
        await restarted.Session.DisposeAsync();
        _store.Dispose();
        _store = null;

        var again = await StartAsync(Options());
        Assert.Equal(0, _store!.UnresolvedChangeCount);
        await Scan(again);
        Assert.Equal(0, again.Tracker.GetCounts().ChangedAfterCompletion);
        Assert.Equal(first, File.ReadAllBytes(_dir.File("a.img")));
    }

    [Fact]
    public async Task 全量が同じと確かめた記録を書けないまま再起動しても_その窓と再起動の後で扱いが食い違わない()
    {
        var rig = await StartAsync(Options() with { AutoRefetchChanged = false });
        await Scan(rig);
        var first = FakeRemote.ContentFor("first", 20000);
        _remote.Put("a.img", first, T0);
        await Fetch(rig);
        _remote.Put("a.img", FakeRemote.ContentFor("growing", 30000), T0.AddSeconds(5));
        await Scan(rig);
        _remote.Put("a.img", first, T0);
        await Scan(rig);
        await rig.Session.DisposeAsync();

        var restarted = await StartAsync(Options());
        await Scan(restarted);
        BreakHistory(); // S の行は、ファイルにも届かない
        await CompleteRefetch(restarted);

        // その窓では、未解決のまま (以前は、ここで解決済みと表示していた)。
        Assert.Equal(1, restarted.Tracker.GetCounts().ChangedAfterCompletion);
        Assert.Equal(1, _store!.UnresolvedChangeCount);
        await restarted.Session.DisposeAsync();

        // 書けないまま終わり、起動し直した。履歴の上でも未解決 (食い違わない)。全量が同じと確かめ直して、改めて解決する。
        var third = await StartAsync(Options());
        Assert.True(_store!.PreviousRunUnclean);
        Assert.Equal(1, _store.UnresolvedChangeCount);
        await Scan(third);
        await CompleteRefetch(third);
        Assert.Equal(0, _store.UnresolvedChangeCount);
        Assert.Equal(first, File.ReadAllBytes(_dir.File("a.img")));
        Assert.Empty(Replaced);
    }

    // ---- 画面に渡す口: 件数の 5 つの区分と、まだ取得していない名前の一覧 ----

    private static void AssertPartition(FileStateTracker tracker, int fetched, int unpublished, int notFetched, int verifying, int attention)
    {
        var c = tracker.GetCounts();
        Assert.Equal((fetched, unpublished, notFetched, verifying, attention), (c.Completed, c.Unpublished, c.NotFetched, c.VerificationPending, c.NeedsAttention));

        // 追跡している名前は、どれも 5 つの区分の 1 つだけに入る。
        Assert.Equal(c.Tracked, c.Completed + c.Unpublished + c.NotFetched + c.VerificationPending + c.NeedsAttention);
        Assert.Equal(c.NotFetched, tracker.GetNotFetched(0).Total);
    }

    [Fact]
    public async Task 件数の5つの区分は_どの場面でも_合計が追跡している総数と一致する()
    {
        var rig = await StartAsync(Options());
        await Scan(rig);
        AssertPartition(rig.Tracker, 0, 0, 0, 0, 0);

        // 取得済み 2 枚 (a・b)。
        _remote.Put("a.img", FakeRemote.ContentFor("a0", 20000), T0);
        _remote.Put("b.img", FakeRemote.ContentFor("b0", 20000), T0);
        await Scan(rig);
        AssertPartition(rig.Tracker, 0, 0, 2, 0, 0); // 安定待ち
        await Fetch(rig);
        AssertPartition(rig.Tracker, 2, 0, 0, 0, 0);

        // 起動し直す。保存先には、ほかの道具が置いた画像がある: 同じ大きさのもの (照合待ち) と、大きさの違うもの (要確認)。
        PlaceWithoutRecord("same.img", FakeRemote.ContentFor("same", 3000), T0);
        PlaceWithoutRecord("odd.img", FakeRemote.ContentFor("odd", 2999), T0);
        _remote.Put("same.img", FakeRemote.ContentFor("same", 3000), T0);
        _remote.Put("odd.img", FakeRemote.ContentFor("odd!", 3000), T0);
        _remote.Put("new.img", FakeRemote.ContentFor("new", 3000), T0.AddSeconds(1));
        rig = await StartAsync(Options());
        await Scan(rig);
        AssertPartition(rig.Tracker, 2, 0, 1, 1, 1);
        Assert.Equal(["new.img"], rig.Tracker.GetNotFetched().Files.Select(f => f.Name));

        // a がサーバー側で変わり、自動の取り直しが始まった。取り直しの途中のものは「未取得」に入る (新しい版を、まだ受け取っていない)。
        _remote.Put("a.img", FakeRemote.ContentFor("a1", 20000), T0.AddSeconds(5));
        await Scan(rig);
        AssertPartition(rig.Tracker, 1, 0, 2, 1, 1);
        Assert.Equal(["a.img", "new.img"], rig.Tracker.GetNotFetched().Files.Select(f => f.Name)); // 新しい順
        Assert.Contains(rig.Tracker.GetNotFetched().Files, f => f is { Name: "a.img", IsRefetch: true });
        Assert.Equal(1, _store!.UnresolvedChangeCount); // 「サーバー側で更新」は、区分にまたがる印 (ここでは「未取得」の中の 1 件)
        _time.Advance(TimeSpan.FromSeconds(31));
        await Scan(rig);
        AssertPartition(rig.Tracker, 1, 0, 2, 1, 1);

        // 解析ソフトが a を開いている間に転送した。a は入れ替えから手を引いて「差し替え待ち」、new と same は「取得済み」になる。
        using (new FileStream(_dir.File("a.img"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            await Transfer(rig);
            AssertPartition(rig.Tracker, 3, 1, 0, 0, 1);
            Assert.Equal(1, _store.UnresolvedChangeCount); // 「差し替え待ち」の中
        }

        // 開放されても、自動では入れ替えない (利用者の確認待ちのまま)。
        _time.Advance(TimeSpan.FromMinutes(2));
        await Scan(rig);
        AssertPartition(rig.Tracker, 3, 1, 0, 0, 1);

        // 利用者が [取り直す] を押した。取り直しの途中は「未取得」、置き換えたら「取得済み」。変化は解決。
        Assert.Equal(1, rig.Tracker.RequestRefetch(["a.img"]));
        AssertPartition(rig.Tracker, 3, 0, 1, 0, 1);
        await Scan(rig);
        _time.Advance(TimeSpan.FromSeconds(31));
        await Scan(rig);
        await Transfer(rig);
        AssertPartition(rig.Tracker, 4, 0, 0, 0, 1);
        Assert.Equal(0, _store.UnresolvedChangeCount);
        Assert.Empty(rig.Tracker.GetNotFetched().Files);
    }

    [Fact]
    public void まだ取得していない名前の一覧は_新しい順に求めた件数だけ返し_総数も返す_大量でも軽い()
    {
        var tracker = CreateTracker();
        tracker.CompleteScan(++_scan);

        // 5 万件が未取得 (更新日時は 1 秒ずつ違う。最後の 2 件だけ、同じ日時)。
        const int Count = 50000;
        var scan = ++_scan;
        for (var i = 0; i < Count; i++)
        {
            tracker.Observe(Entry($"f{i:D5}.img", 1000 + i, Math.Min(i, Count - 2)), scan);
        }

        tracker.CompleteScan(scan);
        var list = tracker.GetNotFetched(5);
        Assert.Equal(Count, list.Total);
        Assert.Equal(Count, tracker.GetCounts().NotFetched);
        Assert.Equal(["f49999.img", "f49998.img", "f49997.img", "f49996.img", "f49995.img"], list.Files.Select(f => f.Name));
        Assert.Equal((1000L + 49999, T0.AddSeconds(49998), false), (list.Files[0].Size, list.Files[0].LastWriteTimeUtc, list.Files[0].IsRefetch));
        Assert.All(list.Files, f => Assert.Contains(f.State, new[] { FileState.Stabilizing, FileState.Queued }));

        // 件数だけ (0 件) も、全件より多い数も、求められる。
        Assert.Empty(tracker.GetNotFetched(0).Files);
        Assert.Equal(Count, tracker.GetNotFetched(Count + 10).Files.Count);

        // 画面の更新のたびに呼んでも軽い: 200 件を 20 回求めて、合わせて 1 秒もかからない (並べ替えは、残す件数の分だけ)。
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        for (var i = 0; i < 20; i++)
        {
            Assert.Equal(200, tracker.GetNotFetched().Files.Count);
        }

        Assert.InRange(System.Diagnostics.Stopwatch.GetElapsedTime(started), TimeSpan.Zero, TimeSpan.FromSeconds(1));
    }

    [Fact]
    public void 履歴への書き込みが失敗した後の次の行は_途中で切れた行につながらない()
    {
        var tracker = CreateTracker();
        tracker.CompleteScan(++_scan);
        Complete(tracker, Entry("a.img", 100, 0));

        // 「変わった」の行を書こうとして失敗した。その書き込みは、行の途中まで媒体に届いていた (媒体の不調)。
        var repair = BreakHistory();
        var changed = Entry("a.img", 200, 1);
        tracker.Observe(changed, ++_scan);
        Assert.Equal(1, tracker.GetCounts().ChangeRecordFailures);
        File.AppendAllText(_store!.HistoryPath, "C\ta.img\t100");

        // 書けるようになった。書き直した行は、切れた行の続きにならず、独立した 1 行として読める。
        repair();
        tracker.Observe(changed, ++_scan);
        tracker.StartDueAutoRefetches();
        Assert.Equal(0, tracker.GetCounts().ChangeRecordFailures);
        _store.Dispose();
        var lines = File.ReadAllLines(_store.HistoryPath);
        Assert.Contains(lines, line => line.StartsWith("C\ta.img\t100\t", StringComparison.Ordinal) && line.Split('\t').Length == 8);

        // 起動し直しても、変わったことを覚えている。
        _store = new LocalFileStore(_dir.Path, "id");
        _store.Initialize();
        Assert.True(_store.TryGetUnresolvedChange("a.img", out _));
    }

    /// <summary>書き込みを、合図があるまで戻さない流れ (応答の遅い保存先の模擬)。</summary>
    private sealed class BlockingStream(Stream inner, ManualResetEventSlim open, ManualResetEventSlim entered) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => throw new NotSupportedException(); }
        public override void Flush() { entered.Set(); open.Wait(TimeSpan.FromSeconds(30)); inner.Flush(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) { entered.Set(); open.Wait(TimeSpan.FromSeconds(30)); inner.Write(buffer, offset, count); }
        protected override void Dispose(bool disposing) { if (disposing) { inner.Dispose(); } base.Dispose(disposing); }
    }

    [Fact]
    public async Task 自動の取り直しの回数を履歴に書くのが遅くても_取得の状態のロックは握らない()
    {
        var rig = await StartAsync(Options());
        await Scan(rig);
        _remote.Put("a.img", FakeRemote.ContentFor("old", 1000), T0);
        await Fetch(rig);
        _remote.Put("a.img", FakeRemote.ContentFor("new", 1500), T0.AddSeconds(5));
        await Scan(rig);
        _time.Advance(TimeSpan.FromSeconds(31));
        await Scan(rig);
        Assert.Equal(1, rig.Tracker.GetCounts().Queued);

        // 履歴の書き込みが、戻らなくなった (遅い NAS)。
        using var open = new ManualResetEventSlim(false);
        using var entered = new ManualResetEventSlim(false);
        var field = typeof(LocalFileStore).GetField("_historyWriter", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var writer = (StreamWriter)field.GetValue(_store)!;
        writer.Dispose();
        field.SetValue(_store, new StreamWriter(new BlockingStream(new FileStream(_store!.HistoryPath, FileMode.Append, FileAccess.Write, FileShare.Read), open, entered)));

        try
        {
            using var stop = new CancellationTokenSource();
            var run = Task.Run(() => rig.Worker.RunAsync(rig.Session, stop.Token, default));

            // 転送の側が、自動の取り直しの回数を履歴に書こうとして止まっている間も、取得の状態は読める (走査・取り出し・集計が止まらない)。
            Assert.True(entered.Wait(TimeSpan.FromSeconds(10)), "転送の側が、履歴の書き込みに入らなかった");
            var read = Task.Run(() => rig.Tracker.LongestQueueWait(liveOnly: false));
            Assert.True(await Task.WhenAny(read, Task.Delay(TimeSpan.FromSeconds(3))) == read, "取得の状態のロックが、履歴の書き込みの間じゅう握られている");

            open.Set();
            stop.Cancel();
            await run.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            open.Set();
        }
    }

    /// <summary>履歴に書けなくする (保存先の空きが無くなった、など)。返した操作を呼ぶと、また書けるようになる。</summary>
    private Action BreakHistory()
    {
        var field = typeof(LocalFileStore).GetField("_historyWriter", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var writer = (StreamWriter)field.GetValue(_store)!;
        var path = _store!.HistoryPath;
        writer.Dispose();
        return () => field.SetValue(_store, new StreamWriter(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read)));
    }

    [Fact]
    public void 変わったことを履歴に書けなかったら_取り直しを保留して知らせ_書けるようになったら進める()
    {
        var tracker = CreateTracker();
        tracker.CompleteScan(++_scan);
        Complete(tracker, Entry("a.img", 100, 0));
        var repair = BreakHistory();

        // サーバー側が変わった。「変わった」と履歴に残せないので、新しい版の公開 (自動の取り直し) へは進めない。
        var changed = Entry("a.img", 200, 1);
        Assert.Equal(ObserveOutcome.ChangedAfterCompletion, tracker.Observe(changed, ++_scan));
        Assert.Empty(tracker.StartDueAutoRefetches().Started);
        var counts = tracker.GetCounts();
        Assert.Equal(1, counts.ChangedAfterCompletion);
        Assert.Equal(1, counts.ChangeRecordFailures);
        Assert.Equal(0, counts.Stabilizing);
        Assert.Contains("履歴に書けない", Assert.Single(tracker.GetRefetchAttention()).Note);

        // 書けない間は、何度確かめても保留のまま。
        tracker.Observe(changed, ++_scan);
        Assert.Empty(tracker.StartDueAutoRefetches().Started);

        // 書けない間は、利用者が指示しても取り直さない (履歴に書けない保存先へ新しい版を置くと、次の起動で、その版の由来が分からなくなる)。
        Assert.Equal(0, tracker.RequestRefetch(["a.img"]));
        Assert.Equal(0, tracker.GetCounts().Stabilizing);
        Assert.Equal(1, tracker.GetCounts().ChangeRecordFailures);

        // 履歴に書けるようになった。記録してから、取り直しを始める。
        repair();
        Assert.Single(tracker.StartDueAutoRefetches().Started);
        Assert.Equal(0, tracker.GetCounts().ChangeRecordFailures);
        Assert.True(_store!.TryGetUnresolvedChange("a.img", out _));
        Assert.Contains(File.ReadAllLines(CopyOfHistory()), line => line.StartsWith("C\ta.img\t", StringComparison.Ordinal));
    }

    /// <summary>履歴を、監視が書き込み用に開いたままでも読めるよう、写しを取る。</summary>
    private string CopyOfHistory()
    {
        _store!.Dispose();
        return _store.HistoryPath;
    }

    /// <summary>このアプリの記録が無いファイルを、保存先に置く (WinSCP など、ほかの道具が取得したもの)。</summary>
    private void PlaceWithoutRecord(string name, byte[] content, DateTime modified)
    {
        File.WriteAllBytes(_dir.File(name), content);
        File.SetLastWriteTimeUtc(_dir.File(name), modified);
    }

    [Fact]
    public async Task 記録の無い既存ファイルは_大きさと日時が同じでも取得済みにせず_全量を照合してから数える()
    {
        // 実験の途中で、WinSCP からこのアプリへ切り替えた。手元には、WinSCP が置いた画像がある (このアプリの履歴は無い)。
        var a = FakeRemote.ContentFor("a.img", 3000);
        var c = FakeRemote.ContentFor("c.img", 3000);
        var staleB = FakeRemote.ContentFor("an older b", 3000);
        PlaceWithoutRecord("a.img", a, T0); // サーバーと同じ
        PlaceWithoutRecord("b.img", staleB, T0.AddSeconds(1)); // 大きさも日時もサーバーと同じだが、中身が違う
        PlaceWithoutRecord("c.img", c, T0.AddDays(-1)); // 中身は同じだが、日時が違う
        PlaceWithoutRecord("only-here.img", a, T0); // サーバーには無い
        _remote.Put("a.img", a, T0);
        _remote.Put("b.img", FakeRemote.ContentFor("b.img", 3000), T0.AddSeconds(1));
        _remote.Put("c.img", c, T0.AddSeconds(2));

        var rig = await StartAsync(Options());
        await Scan(rig);
        _time.Advance(TimeSpan.FromSeconds(3));
        await Scan(rig);

        // どれも、まだ取得済みには数えない。照合待ち (新着より後に、全量を取得して確かめる)。
        var counts = rig.Tracker.GetCounts();
        Assert.Equal(0, counts.Completed);
        Assert.Equal(0, counts.NeedsAttention);
        Assert.Equal(3, counts.VerificationPending);
        Assert.Equal(1, counts.LocalOnlyFiles); // サーバーに無い、手元だけの名前

        // 新しい画像が現れた。照合より先に取得する。
        var fresh = FakeRemote.ContentFor("n.img", 3000);
        _remote.Put("n.img", fresh, T0.AddSeconds(50));
        await Scan(rig);
        _time.Advance(TimeSpan.FromSeconds(3));
        await Scan(rig);
        await Transfer(rig);

        // 全量を取得して SHA-256 が一致したものだけを、取得済みにする。中身の違うものは、上書きせずに要確認。
        counts = rig.Tracker.GetCounts();
        Assert.Equal(3, counts.Completed); // a・c・n
        Assert.Equal(1, counts.NeedsAttention); // b
        Assert.Equal(0, counts.VerificationPending);
        Assert.Equal(4, _remote.Downloads);
        Assert.Equal(staleB, File.ReadAllBytes(_dir.File("b.img")));
        Assert.Equal(T0.AddDays(-1), File.GetLastWriteTimeUtc(_dir.File("c.img"))); // 既存のファイルには触れない
        Assert.Equal(fresh, File.ReadAllBytes(_dir.File("n.img")));

        // 採用は、SHA-256 つきで記録する。
        var rows = LocalFileStore.ReadHistory(_store!.HistoryPath).ToDictionary(row => row.Name);
        Assert.Equal(('A', Sha(a)), (rows["a.img"].Kind, rows["a.img"].Hash));
        Assert.Equal(('A', Sha(c)), (rows["c.img"].Kind, rows["c.img"].Hash));
        Assert.False(rows.ContainsKey("b.img"));
        lock (_notified)
        {
            Assert.Equal("n.img", Assert.Single(_notified).Name); // 新着として知らせるのは、新しく取得したものだけ
        }
    }

    private static string Sha(byte[] content) => Convert.ToHexStringLower(SHA256.HashData(content));

    /// <summary>ほかの道具が、この保存先へ既にファイルを置いていたことにする (このアプリの取得の記録は無いので、照合のための取得になる)。</summary>
    private void SeedOtherSource(string name, byte[] content, DateTime modified) => PlaceWithoutRecord(name, content, modified);

    private FileStateTracker CreateTracker(Func<WatchOptions, WatchOptions>? configure = null)
    {
        _store?.Dispose();
        _store = new LocalFileStore(_dir.Path, "id");
        _store.Initialize();
        var options = Options();
        return new FileStateTracker(configure?.Invoke(options) ?? options, _store, _time);
    }

    private static RemoteEntry Entry(string name, long size, int mtimeSeconds) => new(name, size, T0.AddSeconds(mtimeSeconds), RemoteEntryKind.File);

    /// <summary>与えた項目を、2 回の観測で完成とみなさせ、取得済みにする。</summary>
    private void Complete(FileStateTracker tracker, params RemoteEntry[] entries)
    {
        var first = ++_scan;
        Array.ForEach(entries, e => tracker.Observe(e, first));
        _time.Advance(TimeSpan.FromSeconds(3));
        var second = ++_scan;
        Array.ForEach(entries, e => tracker.Observe(e, second));
        while (tracker.TryDequeue(out var file, out _, out _))
        {
            tracker.MarkCompleted(file, _dir.File(file.Name), CompletionSamples);
        }
    }

    /// <summary>自動の取り直しで安定待ちにあるものに、サーバー側の内容の見本 (いつも同じ) を読んだことにする。</summary>
    private static void ConfirmRefetchContent(FileStateTracker tracker, ObserveOutcome expected)
    {
        var tickets = tracker.TakeRefetchProbes();
        Assert.NotEmpty(tickets);
        foreach (var ticket in tickets)
        {
            Assert.Equal(expected, tracker.ApplyRefetchProbe(ticket, [new ContentSample(0, 1, "same")]));
        }
    }

    [Theory]
    [InlineData(TransferOrder.NewestFirst)]
    [InlineData(TransferOrder.OldestFirst)]
    public void 取り直しの転送は_新しい画像の後_照合のための取得の前(TransferOrder order)
    {
        // 別の取得元でも使った名前 (照合のための取得になる)。
        var verified = FakeRemote.ContentFor("v.img", 100);
        SeedOtherSource("v.img", verified, T0.AddDays(2));
        // 取り出す順番だけを見る試験。急がない転送の同時実行の上限 (転送の本数 - 1) に掛からないよう、本数を多くしておく。
        var tracker = CreateTracker(o => o with { TransferOrder = order, TransferConcurrency = 16 });
        tracker.CompleteScan(++_scan);

        // 取り直しの対象は、更新日時が最も新しく (古い順でも不利にならないよう、最も古いものも)、しかも最も長く待っている。
        Complete(tracker, Entry("r_newest.img", 100, 100000), Entry("r_oldest.img", 100, -100000));
        var scan = ++_scan;
        tracker.Observe(Entry("r_newest.img", 200, 100001), scan);
        tracker.Observe(Entry("r_oldest.img", 200, -99999), scan);
        tracker.Observe(new RemoteEntry("v.img", 100, T0.AddDays(2), RemoteEntryKind.File), scan);
        Assert.Equal(2, tracker.StartDueAutoRefetches().Started.Count);
        ConfirmRefetchContent(tracker, ObserveOutcome.None); // 待ちの始めの見本
        _time.Advance(TimeSpan.FromSeconds(31));
        scan = ++_scan;
        tracker.Observe(Entry("r_newest.img", 200, 100001), scan);
        tracker.Observe(Entry("r_oldest.img", 200, -99999), scan);
        tracker.Observe(new RemoteEntry("v.img", 100, T0.AddDays(2), RemoteEntryKind.File), scan);
        ConfirmRefetchContent(tracker, ObserveOutcome.Queued); // 終わりの見本も同じ → 転送待ちへ

        // その後に現れた、新しい画像。
        var fresh = Enumerable.Range(0, 9).Select(i => Entry($"n{i}.img", 100, i)).ToArray();
        Array.ForEach(fresh, e => tracker.Observe(e, scan));
        _time.Advance(TimeSpan.FromSeconds(3));
        scan = ++_scan;
        Array.ForEach(fresh, e => tracker.Observe(e, scan));
        Assert.Equal(fresh.Length + 3, tracker.GetCounts().Queued);

        var taken = new List<string>();
        while (tracker.TryDequeue(out var file, out _, out _))
        {
            taken.Add(file.Name);
        }

        Assert.Equal(fresh.Length + 3, taken.Count);
        Assert.All(taken.Take(fresh.Length), name => Assert.StartsWith("n", name));
        Assert.All(taken.Skip(fresh.Length).Take(2), name => Assert.StartsWith("r_", name));
        Assert.Equal("v.img", taken[^1]);
    }

    [Theory]
    [InlineData(1, 1, 1)] // 1 本のときは、1 件ずつ
    [InlineData(3, 1, 2)] // 3 本なら、2 件まで (1 本は新しい画像のために空けておく)
    [InlineData(2, 2, 3)] // 接続 2 本 × 2 件ずつ = 4 本なら、3 件まで
    [InlineData(2, 4, 1, true)] // 監視と転送を 1 本にまとめると、保存した設定 (2 × 4) によらず実際は 2 件なので、1 件まで
    [InlineData(4, 1, 1, true)] // 1 本にまとめて同時 4 件の設定でも、実際は 2 件なので、1 件まで (ワンタイムコードの後に「自動」がまとめたときも)
    public void 取り直しと照合の同時実行は_転送の本数より1つ少なく_新しい画像のために1本を空ける(int concurrency, int connections, int limit, bool shared = false)
    {
        // 照合のための取得になるもの (別の取得元でも使った名前) を 2 件と、自動の取り直しを 4 件、転送待ちにする。
        SeedOtherSource("v1.img", FakeRemote.ContentFor("v1.img", 100), T0.AddDays(2));
        SeedOtherSource("v2.img", FakeRemote.ContentFor("v2.img", 100), T0.AddDays(2));
        var tracker = CreateTracker(o => o with { TransferConcurrency = concurrency, TransferConnections = connections });
        if (shared)
        {
            // 監視の制御は、接続のたびに実際の転送の数を知らせる。
            tracker.SetTransferWorkers(Math.Min(concurrency, WatcherController.MaxSingleConnectionTransfers));   // WatcherController.TransferWorkers(single: true) と同じ
        }

        tracker.CompleteScan(++_scan);
        var targets = Enumerable.Range(0, 4).Select(i => Entry($"r{i}.img", 100, i)).ToArray();
        Complete(tracker, targets);
        var changed = targets.Select(e => e with { Size = 200, LastWriteTimeUtc = e.LastWriteTimeUtc.AddSeconds(1) })
            .Append(new RemoteEntry("v1.img", 100, T0.AddDays(2), RemoteEntryKind.File))
            .Append(new RemoteEntry("v2.img", 100, T0.AddDays(2), RemoteEntryKind.File))
            .ToArray();
        var scan = ++_scan;
        Array.ForEach(changed, e => tracker.Observe(e, scan));
        Assert.Equal(4, tracker.StartDueAutoRefetches().Started.Count);
        ConfirmRefetchContent(tracker, ObserveOutcome.None);
        _time.Advance(TimeSpan.FromSeconds(31));
        scan = ++_scan;
        Array.ForEach(changed, e => tracker.Observe(e, scan));
        ConfirmRefetchContent(tracker, ObserveOutcome.Queued);
        Assert.Equal(6, tracker.GetCounts().Queued);

        // 上限までしか取り出せない (転送の本数ぶん取り出そうとしても)。
        var running = new List<TrackedFile>();
        while (tracker.TryDequeue(out var file, out _, out _))
        {
            running.Add(file);
        }

        Assert.Equal(limit, running.Count);
        Assert.All(running, file => Assert.StartsWith("r", file.Name)); // 取り直しが、照合より先

        // その間に現れた新しい画像は、すぐ取り出せる (上限は、急がない転送だけのもの)。
        var fresh = Entry("new.img", 100, 500);
        tracker.Observe(fresh, scan);
        _time.Advance(TimeSpan.FromSeconds(3));
        tracker.Observe(fresh, ++_scan);
        Assert.True(tracker.TryDequeue(out var urgent, out _, out _));
        Assert.Equal("new.img", urgent.Name);
        Assert.False(tracker.TryDequeue(out _, out _, out _));
        tracker.MarkCompleted(urgent, _dir.File(urgent.Name));
        Assert.False(tracker.TryDequeue(out _, out _, out _)); // 新しい画像が終わっても、急がない転送の枠は増えない

        // 1 件が終わる (成功でも失敗でも) たびに、次の 1 件を取り出せる。照合のための取得も、同じ枠で数える。
        tracker.MarkCompleted(running[0], _dir.File(running[0].Name));
        Assert.True(tracker.TryDequeue(out var next, out _, out _));
        Assert.False(tracker.TryDequeue(out _, out _, out _));
        tracker.MarkFailed(next, "一時的な失敗");
        var taken = 0;
        while (tracker.TryDequeue(out var more, out _, out _))
        {
            taken++;
            tracker.MarkCompleted(more, _dir.File(more.Name));
        }

        // 残り (取り直し 4 - limit - 1 件と、照合 2 件。失敗した 1 件は再試行待ち) を、1 件ずつ終えながら全部取り出せる。
        Assert.Equal(4 - limit - 1 + 2, taken);
    }

    [Theory]
    [InlineData(false)] // 自動の取り直しが待っている
    [InlineData(true)] // 別の取得元との照合が待っている
    public void 新しい画像が途切れなくても_長く待った急がない転送に_順番を回す(bool verification)
    {
        if (verification)
        {
            SeedOtherSource("low.img", FakeRemote.ContentFor("low.img", 100), T0.AddDays(-2));
        }

        var tracker = CreateTracker(o => o with { TransferConcurrency = 4 });
        tracker.CompleteScan(++_scan);
        var low = new RemoteEntry("low.img", 100, T0.AddDays(-2), RemoteEntryKind.File);
        if (verification)
        {
            tracker.Observe(low, ++_scan);
            _time.Advance(TimeSpan.FromSeconds(3));
            tracker.Observe(low, ++_scan);
        }
        else
        {
            Complete(tracker, low);
            low = low with { Size = 200, LastWriteTimeUtc = low.LastWriteTimeUtc.AddSeconds(1) };
            tracker.Observe(low, ++_scan);
            Assert.Single(tracker.StartDueAutoRefetches().Started);
            Assert.Equal(ObserveOutcome.Queued, RefetchChecks.Pass(tracker, _time, () => tracker.Observe(low, ++_scan)));
        }

        Assert.Equal(1, tracker.GetCounts().Queued);

        // 新しい画像が 3 秒に 1 枚現れ続け、転送待ちには、いつも 2 枚以上が残っている (転送が追いついていない)。
        var next = 0;
        void Arrive()
        {
            var entry = Entry($"n{next:D4}.img", 100, 1000 + next++);
            tracker.Observe(entry, ++_scan);
            _time.Advance(TimeSpan.FromSeconds(3));
            tracker.Observe(entry, ++_scan);
        }

        Arrive();
        Arrive();
        var taken = new List<string>();
        for (var i = 0; i < 300 && !taken.Contains("low.img"); i++)
        {
            Arrive();
            Assert.True(tracker.TryDequeue(out var file, out _, out _));
            taken.Add(file.Name);
            tracker.MarkCompleted(file, _dir.File(file.Name));
        }

        // 5 分 (100 枚ぶん) は新しい画像を優先し、その後は 8 件に 1 件の割で、待っていたものに順番を回す。
        var position = taken.IndexOf("low.img");
        Assert.InRange(position, 90, 120);
    }

    [Fact]
    public void 長く待った急がない転送の順番は_間を空けているフォルダの下を飛ばして_次に長く待っているものに回す()
    {
        // 最も長く待っている照合が、間を空けているフォルダ (読むと続けて接続が切れた) の下にある。順番を譲る枠をそれで塞ぐと、代わりに
        // 新しい画像を取り、ほかの Run の照合がいつまでも待っていた (codex2 m5 B)。間を空けているものを除いて、いつもの順番を当てる。
        string[] lows = ["100001/low.img", "100002/low.img"];
        foreach (var name in lows)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_dir.File(name))!);
            SeedOtherSource(name, FakeRemote.ContentFor(name, 100), T0.AddDays(-2));
        }

        var tracker = CreateTracker(o => o with { TransferConcurrency = 4 });
        tracker.CompleteScan(++_scan);
        foreach (var name in lows)
        {
            var low = new RemoteEntry(name, 100, T0.AddDays(-2), RemoteEntryKind.File);
            tracker.Observe(low, ++_scan);
            _time.Advance(TimeSpan.FromSeconds(3));
            tracker.Observe(low, ++_scan);
        }

        Assert.Equal(2, tracker.GetCounts().Queued);
        tracker.SetHeldFolders(["100001"]);

        // 新しい画像が 3 秒に 1 枚現れ続け、転送待ちには、いつも 2 枚以上が残っている (転送が追いついていない)。
        var next = 0;
        void Arrive()
        {
            var entry = Entry($"n{next:D4}.img", 100, 1000 + next++);
            tracker.Observe(entry, ++_scan);
            _time.Advance(TimeSpan.FromSeconds(3));
            tracker.Observe(entry, ++_scan);
        }

        Arrive();
        Arrive();
        var taken = new List<string>();
        for (var i = 0; i < 300 && !taken.Contains("100002/low.img"); i++)
        {
            Arrive();
            Assert.True(tracker.TryDequeue(out var file, out _, out _));
            taken.Add(file.Name);
            tracker.MarkCompleted(file, _dir.File(file.Name));
        }

        Assert.DoesNotContain("100001/low.img", taken);
        Assert.InRange(taken.IndexOf("100002/low.img"), 90, 120);
    }

    [Fact]
    public void 取り直しが途切れなくても_長く待った照合に_順番を回す()
    {
        SeedOtherSource("v.img", FakeRemote.ContentFor("v.img", 100), T0.AddDays(-2));
        var tracker = CreateTracker(o => o with { TransferConcurrency = 4 });
        tracker.CompleteScan(++_scan);
        var verify = new RemoteEntry("v.img", 100, T0.AddDays(-2), RemoteEntryKind.File);

        // 取り直しが 12 件、転送待ちにある (照合より先に選ばれる)。照合は、すでに 5 分より長く待っている。
        var files = Enumerable.Range(0, 12).Select(i => Entry($"r{i:D2}.img", 100, i)).ToArray();
        Complete(tracker, files);
        tracker.Observe(verify, ++_scan);
        Assert.Equal(12, Change(tracker, files).Started.Count);
        var changed = Changed(files);
        Assert.Equal(ObserveOutcome.Queued, RefetchChecks.Pass(tracker, _time, () =>
        {
            var scan = ++_scan;
            Array.ForEach(changed, entry => tracker.Observe(entry, scan));
            tracker.Observe(verify, scan);
        }));
        _time.Advance(TimeSpan.FromMinutes(6));

        var taken = new List<string>();
        while (tracker.TryDequeue(out var file, out _, out _))
        {
            taken.Add(file.Name);
            tracker.MarkCompleted(file, _dir.File(file.Name));
        }

        // 取り直しを全部終えるまで待たせない: 4 件に 1 件の割で、待っていた照合に順番を回す。
        Assert.True(taken.Count == 13, string.Join(" ", taken));
        Assert.InRange(taken.IndexOf("v.img"), 0, 4);
    }

    [Fact]
    public void 取り直しの見本は_最後に読んでから長いものから読む_変わり続けるものが枠を占めない()
    {
        var tracker = CreateTracker();
        tracker.CompleteScan(++_scan);
        var files = Enumerable.Range(0, 40).Select(i => Entry($"f{i:D2}.img", 100, i)).ToArray();
        Complete(tracker, [.. files, .. Enumerable.Range(0, 1000).Select(i => Entry($"other{i:D4}.img", 100, 100 + i))]);
        Assert.Equal(40, Change(tracker, files).Started.Count);
        var changed = Changed(files);

        // 走査が遅く (1 回に 40 秒)、どのファイルも、読むたびに内容の見本が違う (書き込みが続いている)。
        // 1 回の走査で読む見本は 16 件まで。3 回の走査 (48 件ぶん) で、40 件の全部に少なくとも 1 回は順番が回ること。
        var probed = new HashSet<string>(StringComparer.Ordinal);
        for (var round = 0; round < 3; round++)
        {
            var scan = ++_scan;
            Array.ForEach(changed, entry => tracker.Observe(entry, scan));
            var tickets = tracker.TakeRefetchProbes();
            Assert.Equal(FileStateTracker.RefetchProbesPerScan, tickets.Count);
            foreach (var ticket in tickets)
            {
                probed.Add(ticket.File.Name);
                tracker.ApplyRefetchProbe(ticket, [new ContentSample(0, 1, $"round {round}")]);
            }

            _time.Advance(TimeSpan.FromSeconds(40));
        }

        Assert.Equal(40, probed.Count);
    }

    [Theory]
    [InlineData(FileStateTracker.AutoRefetchStormLimit, false)]
    [InlineData(FileStateTracker.AutoRefetchStormLimit + 1, true)]
    public void 一度に多数が変わったと判定されたら_自動の取り直しを止めて残す(int changed, bool suspended)
    {
        var tracker = CreateTracker();
        tracker.CompleteScan(++_scan);
        // 取得済みは 1,100 件 (変わった 100 件は 1 割に届かないので、割合の歯止めには掛からない)。
        var files = Enumerable.Range(0, 1100).Select(i => Entry($"f{i:D4}.img", 100, i)).ToArray();
        Complete(tracker, files);

        // サーバー側で、日時がまとめて付け替えられた。
        var scan = ++_scan;
        foreach (var file in files.Take(changed))
        {
            tracker.Observe(file with { LastWriteTimeUtc = file.LastWriteTimeUtc.AddHours(9) }, scan);
        }

        var batch = tracker.StartDueAutoRefetches();
        var counts = tracker.GetCounts();
        if (suspended)
        {
            Assert.Equal(changed, batch.SuspendedCount);
            Assert.Contains("一度に", batch.SuspendReason);
            Assert.Empty(batch.Started);
            Assert.True(counts.AutoRefetchSuspended);
            Assert.Equal(batch.SuspendReason, counts.AutoRefetchSuspendReason);
            Assert.Equal(changed, counts.ChangedAfterCompletion); // 一覧に残る (利用者の指示では取り直せる)
            Assert.Equal(0, counts.Stabilizing);

            // 止めた後は、新しく見つけた変化も、自動では取り直さない。
            tracker.Observe(files[^1] with { Size = 999 }, ++_scan);
            Assert.Empty(tracker.StartDueAutoRefetches().Started);
            Assert.Equal(changed + 1, tracker.GetCounts().ChangedAfterCompletion);
            Assert.Contains("自動の取り直しを止めています", WatcherController.DescribeRefetch(0, 0, 0, tracker.GetCounts()));
            Assert.Equal(1, tracker.RequestRefetch([files[0].Name]));
        }
        else
        {
            Assert.Equal(0, batch.SuspendedCount);
            Assert.Equal(changed, batch.Started.Count);
            Assert.False(counts.AutoRefetchSuspended);
            Assert.Equal(0, counts.ChangedAfterCompletion);
            Assert.Equal(changed, counts.Stabilizing);
        }
    }

    /// <summary>サーバー側で変わった (大きさが増え、更新日時が進んだ) 後の項目。</summary>
    private static RemoteEntry[] Changed(IEnumerable<RemoteEntry> entries) =>
        [.. entries.Select(entry => entry with { Size = entry.Size + 50, LastWriteTimeUtc = entry.LastWriteTimeUtc.AddHours(9) })];

    /// <summary>与えた取得済みのファイルが、サーバー側で変わった (大きさが増えた) ことにして、自動の取り直しを進める。</summary>
    private AutoRefetchBatch Change(FileStateTracker tracker, IEnumerable<RemoteEntry> entries)
    {
        var scan = ++_scan;
        foreach (var entry in Changed(entries))
        {
            tracker.Observe(entry, scan);
        }

        return tracker.StartDueAutoRefetches();
    }

    /// <summary>自動の取り直しで安定待ちにあるもの全部に、サーバー側の内容の見本 (いつも同じ) を読んだことにする。</summary>
    private static void ApplyProbes(FileStateTracker tracker)
    {
        IReadOnlyList<RefetchProbeTicket> tickets;
        while ((tickets = tracker.TakeRefetchProbes()).Count > 0)
        {
            foreach (var ticket in tickets)
            {
                tracker.ApplyRefetchProbe(ticket, [new ContentSample(0, 1, "same")]);
            }
        }
    }

    /// <summary>始まっている自動の取り直しを、完成の確認から転送の完了まで進める。</summary>
    /// <param name="tracker">追跡。</param>
    /// <param name="current">サーバー側の、いまの項目 (変わった後のもの)。</param>
    private void FinishRefetches(FileStateTracker tracker, params RemoteEntry[] current)
    {
        ApplyProbes(tracker); // 待ちの始めの見本
        _time.Advance(TimeSpan.FromSeconds(31));
        var scan = ++_scan;
        Array.ForEach(current, entry => tracker.Observe(entry, scan));
        ApplyProbes(tracker); // 終わりの見本も同じ → 転送待ちへ
        while (tracker.TryDequeue(out var file, out _, out _))
        {
            tracker.NoteAutoRefetchTransfer(file); // 転送の側が、サーバーから読み始める直前に呼ぶ
            tracker.MarkCompleted(file, _dir.File(file.Name), CompletionSamples);
        }
    }

    [Fact]
    public void じわじわ変わり続けても_10分の累計が100件を超えたら_自動の取り直しを止める()
    {
        var tracker = CreateTracker();
        tracker.CompleteScan(++_scan);
        var files = Enumerable.Range(0, 3000).Select(i => Entry($"f{i:D4}.img", 100, i)).ToArray();
        Complete(tracker, files);

        // 50 秒ごとに 10 件ずつ変わる (「一度に多数」には当たらない)。10 回 = 100 件までは取り直す。
        for (var round = 0; round < 10; round++)
        {
            var batch = Change(tracker, files.Skip(round * 10).Take(10));
            Assert.Equal(10, batch.Started.Count);
            Assert.Equal(0, batch.SuspendedCount);
            _time.Advance(TimeSpan.FromSeconds(50));
        }

        // 10 分のうちに 100 件を超えるところで、止める。
        var last = Change(tracker, files.Skip(100).Take(10));
        Assert.Empty(last.Started);
        Assert.Equal(10, last.SuspendedCount);
        Assert.Contains("10 分間", last.SuspendReason);

        var counts = tracker.GetCounts();
        Assert.True(counts.AutoRefetchSuspended);
        Assert.Equal(last.SuspendReason, counts.AutoRefetchSuspendReason);
        Assert.Equal(10, counts.ChangedAfterCompletion); // 一覧に残る
        Assert.Equal(100, counts.Stabilizing); // 既に始めていた分は、そのまま続ける
        var note = WatcherController.DescribeRefetch(0, 0, 0, counts);
        Assert.Contains("自動の取り直しを止めています", note);
        Assert.Contains("10 分間", note);
        Assert.Contains("10 件", note);

        // 止めた後も、手動では取り直せる。以後に見つけた変化は、自動では取り直さない。
        Assert.Equal(1, tracker.RequestRefetch([files[100].Name]));
        _time.Advance(TimeSpan.FromHours(1));
        Assert.Empty(Change(tracker, files.Skip(200).Take(3)).Started);
        Assert.Equal(12, tracker.GetCounts().ChangedAfterCompletion);
    }

    [Fact]
    public void 間隔が空いていれば_累計の歯止めには掛からない()
    {
        var tracker = CreateTracker();
        tracker.CompleteScan(++_scan);
        var files = Enumerable.Range(0, 3000).Select(i => Entry($"f{i:D4}.img", 100, i)).ToArray();
        Complete(tracker, files);

        Assert.Equal(60, Change(tracker, files.Take(60)).Started.Count);
        FinishRefetches(tracker, Changed(files.Take(60))); // 60 件とも、転送して置き換えた
        Assert.Equal(60, _store!.GetAutoRefetchCounts().Count);
        _time.Advance(TimeSpan.FromMinutes(11));
        Assert.Equal(60, Change(tracker, files.Skip(60).Take(60)).Started.Count);
        Assert.False(tracker.GetCounts().AutoRefetchSuspended);
    }

    [Fact]
    public void 取りやめた取り直しは_回数にも量の歯止めにも数えない()
    {
        var tracker = CreateTracker();
        tracker.CompleteScan(++_scan);
        var files = Enumerable.Range(0, 3000).Select(i => Entry($"f{i:D4}.img", 100, i)).ToArray();
        Complete(tracker, files);

        // 数分のうちに、60 件ずつ 3 回 (合わせて 180 件) が、サーバー側で小さくなる (同じ名前で作り直している途中)。
        // 取り直しを始めるが、完成の確認で「手元の版より小さい」と分かって取りやめる。どれも転送していないので、
        // 「10 分で 100 件」の歯止めには掛からない。
        for (var round = 0; round < 3; round++)
        {
            var part = files.Skip(round * 60).Take(60)
                .Select(entry => entry with { Size = 40, LastWriteTimeUtc = entry.LastWriteTimeUtc.AddHours(9) }).ToArray();
            var scan = ++_scan;
            Array.ForEach(part, entry => tracker.Observe(entry, scan));
            Assert.Equal(60, tracker.StartDueAutoRefetches().Started.Count);
            _time.Advance(TimeSpan.FromSeconds(31));
            scan = ++_scan;
            Array.ForEach(part, entry => tracker.Observe(entry, scan));
            var batch = tracker.StartDueAutoRefetches();
            Assert.Equal(60, batch.Held.Count);
            Assert.Equal(0, batch.SuspendedCount);
        }

        var counts = tracker.GetCounts();
        Assert.False(counts.AutoRefetchSuspended);
        Assert.Equal(180, counts.ChangedAfterCompletion); // 置き換えずに、一覧に残してある
        Assert.Equal(0, counts.Stabilizing);
        Assert.Equal(3000, counts.Completed);
        Assert.Empty(_store!.GetAutoRefetchCounts()); // 同じ名前の回数 (上限 3 回) にも、数えていない
    }

    [Fact]
    public void サーバー側が取得したときの大きさと日時に戻り_内容の見本が同じでも_それだけでは取り直しを取り消さない()
    {
        _completeWithSamples = true;
        var tracker = CreateTracker();
        tracker.CompleteScan(++_scan);
        var original = Entry("a.img", 100, 0);
        Complete(tracker, original);
        tracker.Observe(Entry("a.img", 200, 1), ++_scan);
        Assert.Single(tracker.StartDueAutoRefetches().Started);
        Assert.True(_store!.TryGetUnresolvedChange("a.img", out _)); // 「変わった」と、履歴に残してある

        // 元の大きさと更新日時に戻り、3 か所の見本も、取得したときと同じ。
        // 見本は 3 か所だけなので、それ以外の場所が違うかもしれない。いったん「変わった」と記録したものは、
        // 全量を取得して SHA-256 が同じと確かめるまで、解決にしない。取り直しは、いつもの確認を通って転送待ちへ進む。
        tracker.Observe(original, ++_scan);
        Assert.Equal(ObserveOutcome.Queued, RefetchChecks.Pass(tracker, _time, () => tracker.Observe(original, ++_scan)));
        Assert.Empty(tracker.StartDueAutoRefetches().Reverted);
        Assert.True(_store.TryGetUnresolvedChange("a.img", out _));

        // 転送した全量が手元の版と同じだった、と転送の側が知らせたら、そこで解決する。
        Assert.True(tracker.TryDequeue(out var file, out _, out _));
        Assert.True(tracker.IsRefetchOfDownloadedVersion(file));
        tracker.MarkRefetchUnchanged(file, null);
        var counts = tracker.GetCounts();
        Assert.Equal((1, 0), (counts.Completed, counts.ChangedAfterCompletion));
        Assert.False(_store.TryGetUnresolvedChange("a.img", out _));
        Assert.Equal("a.img", tracker.Latest?.Name);
    }

    [Fact]
    public void 間を空けているフォルダの下は_取り直しの見本を読まず_読めるようになってから読む()
    {
        // 中を読むと続けて接続が切れるフォルダ (走査の側が間を空けている) の下へ見本を読みに行くと、また接続が切れ、
        // 別の Run の転送まで巻き添えになる (codex2 m2)。安定待ちはそのまま残し、フォルダを読めるようになってから選ぶ。
        var tracker = CreateTracker();
        tracker.CompleteScan(++_scan);
        Complete(tracker, Entry("100001/a.img", 100, 0), Entry("100002/b.img", 100, 0));
        var changed = ++_scan;
        tracker.Observe(Entry("100001/a.img", 200, 1), changed);
        tracker.Observe(Entry("100002/b.img", 200, 1), changed);
        Assert.Equal(2, tracker.StartDueAutoRefetches().Started.Count);

        tracker.SetHeldFolders(["100001"]);
        Assert.Equal(["100002/b.img"], tracker.TakeRefetchProbes().Select(t => t.File.Name));
        Assert.Equal(2, tracker.GetCounts().Stabilizing);

        tracker.SetHeldFolders([]);
        Assert.Equal(["100001/a.img", "100002/b.img"], tracker.TakeRefetchProbes().Select(t => t.File.Name).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void 大きさと日時が元に戻っても_内容の見本が取得したときと違えば_取り消さずに取り直しを続ける()
    {
        _completeWithSamples = true;
        var tracker = CreateTracker();
        tracker.CompleteScan(++_scan);
        var original = Entry("a.img", 100, 0);
        Complete(tracker, original);
        tracker.Observe(Entry("a.img", 200, 1), ++_scan);
        Assert.Single(tracker.StartDueAutoRefetches().Started);

        // 元の大きさと更新日時に戻ったが、読んでみると、内容は取得したときと違う。
        ContentSample[] different = [new ContentSample(0, 1, "different")];
        tracker.Observe(original, ++_scan);
        Assert.Equal(ObserveOutcome.None, tracker.ApplyRefetchProbe(Assert.Single(tracker.TakeRefetchProbes()), different));
        Assert.Empty(tracker.StartDueAutoRefetches().Reverted);
        Assert.Equal(1, tracker.GetCounts().Stabilizing);

        // 取り直しは、いつもの確認 (30 秒・見本 2 回) を通って、転送待ちへ進む。
        _time.Advance(TimeSpan.FromSeconds(31));
        tracker.Observe(original, ++_scan);
        Assert.Equal(ObserveOutcome.Queued, tracker.ApplyRefetchProbe(Assert.Single(tracker.TakeRefetchProbes()), different));
    }

    [Fact]
    public void 利用者が指示した取り直しにも_30秒と見本2回の確認を通し_回数と量の歯止めには数えない()
    {
        var tracker = CreateTracker(o => o with { AutoRefetchChanged = false });
        tracker.CompleteScan(++_scan);
        Complete(tracker, Entry("a.img", 100, 0));
        var changed = Entry("a.img", 200, 1);
        tracker.Observe(changed, ++_scan);
        Assert.Equal(1, tracker.RequestRefetch(["a.img"]));

        // ふつうの安定待ち (2 秒) が過ぎただけでは、転送待ちに進めない。
        _time.Advance(TimeSpan.FromSeconds(3));
        Assert.Equal(ObserveOutcome.None, tracker.Observe(changed, ++_scan));
        Assert.Equal(0, tracker.GetCounts().Queued);

        // 待ちの始めの見本 → 30 秒 → 終わりの見本も同じ、で初めて転送待ちへ。
        ApplyProbes(tracker);
        _time.Advance(TimeSpan.FromSeconds(31));
        tracker.Observe(changed, ++_scan);
        Assert.Equal(0, tracker.GetCounts().Queued);
        ApplyProbes(tracker);
        Assert.Equal(1, tracker.GetCounts().Queued);

        // 転送の側へ、確かめたときの見本を渡す。回数と量の歯止めには数えない (利用者が決めたこと)。
        Assert.True(tracker.TryDequeue(out var file, out _, out _));
        Assert.NotNull(tracker.GetVerifiedRefetchSamples(file));
        tracker.NoteAutoRefetchTransfer(file);
        tracker.MarkCompleted(file, _dir.File(file.Name));
        Assert.Empty(_store!.GetAutoRefetchCounts());
        Assert.Equal(1, tracker.GetCounts().Completed);
    }

    [Fact]
    public void 利用者が指示した取り直しでも_サーバー側が小さければ保留し_理由を見たうえでもう一度指示されたら進める()
    {
        var tracker = CreateTracker(o => o with { AutoRefetchChanged = false });
        tracker.CompleteScan(++_scan);
        Complete(tracker, Entry("a.img", 100, 0));
        var smaller = Entry("a.img", 40, 1);
        tracker.Observe(smaller, ++_scan);
        Assert.Equal(1, tracker.RequestRefetch(["a.img"]));
        _time.Advance(TimeSpan.FromSeconds(31));
        tracker.Observe(smaller, ++_scan);

        // 書いている途中かもしれないので、置き換えずに保留する。理由は一覧に出る。
        var counts = tracker.GetCounts();
        Assert.Equal(0, counts.Stabilizing + counts.Queued);
        Assert.Equal(1, counts.ChangedAfterCompletion);
        var note = Assert.Single(tracker.GetRefetchAttention()).Note;
        Assert.Contains("より小さくなっています", note);
        Assert.Contains("もう一度", note);

        // 理由を見たうえで、もう一度指示された。小さいことは承知のうえなので、ほかの確認 (30 秒・見本 2 回) だけを通す。
        Assert.Equal(1, tracker.RequestRefetch(["a.img"]));
        ApplyProbes(tracker);
        _time.Advance(TimeSpan.FromSeconds(31));
        tracker.Observe(smaller, ++_scan);
        ApplyProbes(tracker);
        Assert.Equal(1, tracker.GetCounts().Queued);
    }

    [Fact]
    public void 作り直して元に戻すことを繰り返されても_全量の取得は_同じ名前の回数の上限で止まる()
    {
        var tracker = CreateTracker();
        tracker.CompleteScan(++_scan);
        var original = Entry("a.img", 100, 0);
        Complete(tracker, original);

        // サーバー側で、画像を作り直しては元に戻す、を繰り返す。元に戻ったものも、全量を 1 回取得して確かめる (見本や属性だけでは解決にしない)。
        // その取得は「自動の取り直し」として数えるので、同じ名前については 3 回までで、4 回目からは自動では行わない。
        var transfers = 0;
        for (var cycle = 0; cycle < 6; cycle++)
        {
            tracker.Observe(Entry("a.img", 200, 1 + cycle), ++_scan); // 作り直した
            tracker.Observe(original, ++_scan); // 元に戻した
            _time.Advance(TimeSpan.FromSeconds(301)); // 2 回目・3 回目の取り直しまでの間隔 (60 秒・300 秒) を過ぎる
            tracker.Observe(original, ++_scan);
            if (tracker.StartDueAutoRefetches().Started.Count == 0)
            {
                continue;
            }

            Assert.Equal(ObserveOutcome.Queued, RefetchChecks.Pass(tracker, _time, () => tracker.Observe(original, ++_scan)));
            Assert.True(tracker.TryDequeue(out var file, out _, out _));
            tracker.NoteAutoRefetchTransfer(file); // 全量の転送を始めた
            transfers++;
            Assert.True(tracker.IsRefetchOfDownloadedVersion(file));
            tracker.MarkRefetchUnchanged(file, null); // 全量が手元の版と同じだった (置き換えない)
            Assert.Equal(0, tracker.GetCounts().ChangedAfterCompletion);
        }

        Assert.Equal(FileStateTracker.AutoRefetchLimit, transfers);
        var counts = tracker.GetCounts();
        Assert.Equal(1, counts.AutoRefetchGivenUp);
        Assert.Equal(1, counts.ChangedAfterCompletion); // 一覧に残り、手動では取り直せる
        Assert.Equal(FileStateTracker.AutoRefetchLimit, Assert.Single(_store!.GetAutoRefetchCounts()).Count);
        Assert.Contains("自動の取り直しをやめました", Assert.Single(tracker.GetRefetchAttention()).Note);
    }

    [Fact]
    public void 利用者が指示した取り直しは_サーバー側が元に戻っても取り消さない()
    {
        var tracker = CreateTracker(o => o with { AutoRefetchChanged = false });
        tracker.CompleteScan(++_scan);
        var original = Entry("a.img", 100, 0);
        Complete(tracker, original);
        tracker.Observe(Entry("a.img", 200, 1), ++_scan);
        Assert.Equal(1, tracker.RequestRefetch(["a.img"]));

        tracker.Observe(original, ++_scan);
        Assert.Equal(1, tracker.GetCounts().Stabilizing); // 取り直しは続ける (利用者が、取り直すと決めたもの)
        Assert.Empty(tracker.StartDueAutoRefetches().Reverted);
    }

    [Theory]
    [InlineData(true)] // 元に戻ったように見えて、中身は別のもの
    [InlineData(false)] // 本当に、元の内容に戻った
    public async Task 見本を捨てた後で_大きさと日時が一度変わって元に戻ったら_全量を取得して内容で判断する(bool differentContent)
    {
        var rig = await StartAsync(Options());
        await Scan(rig);
        var first = FakeRemote.ContentFor("first", 20000);
        _remote.Put("a.img", first, T0);
        await Fetch(rig);

        // 取得の 10 秒後と 60 秒後の読み直しが済み、取得時の内容の見本は、もう持っていない。
        _time.Advance(TimeSpan.FromSeconds(11));
        await Scan(rig);
        _time.Advance(TimeSpan.FromSeconds(61));
        await Scan(rig);
        Assert.Equal(0, rig.Tracker.GetCounts().ChangedAfterCompletion);

        // サーバー側が一度伸びて、自動の取り直しに入った。
        _remote.Put("a.img", FakeRemote.ContentFor("growing", 30000), T0.AddSeconds(5));
        await Scan(rig);
        Assert.Equal(1, rig.Tracker.GetCounts().AutoRefetchStarted);

        // その後、大きさも更新日時も、取得したときと同じになった。
        var second = differentContent ? FakeRemote.ContentFor("second", 20000) : first;
        _remote.Put("a.img", second, T0);
        await Scan(rig);

        // 見本が無いので、「元に戻った」とは決めつけない。取り直しを続け、全量を取得して、手元の版の SHA-256 と見比べる。
        Assert.Equal(1, rig.Tracker.GetCounts().Stabilizing);
        await CompleteRefetch(rig);
        Assert.Equal(2, _remote.Downloads);
        Assert.Equal(second, File.ReadAllBytes(_dir.File("a.img")));
        var counts = rig.Tracker.GetCounts();
        Assert.Equal(1, counts.Completed);
        Assert.Equal(0, counts.ChangedAfterCompletion);
        Assert.Empty(Directory.GetFiles(Path.Combine(StateDirectory, "tmp")));
        if (differentContent)
        {
            // 中身が違っていた。置き換える (古い方は退避)。
            Assert.Equal(first, File.ReadAllBytes(Assert.Single(Replaced)));
            lock (_notified)
            {
                Assert.Equal(2, _notified.Count);
                Assert.True(_notified[^1].IsRefetch);
            }
        }
        else
        {
            // 中身も同じだった。置き換えない (退避した版を増やさない。通知もしない)。
            Assert.Empty(Replaced);
            Assert.True(_log.Contains("内容は、手元の版と同じでした"));
            Assert.Equal("a.img", rig.Tracker.Latest?.Name);
            lock (_notified)
            {
                Assert.Single(_notified);
            }
        }
    }

    [Fact]
    public async Task 大きさと日時が元に戻っても_内容の見本が違っていれば_取り消さずに取り直す()
    {
        var rig = await StartAsync(Options());
        await Scan(rig);
        var first = FakeRemote.ContentFor("first", 20000);
        _remote.Put("a.img", first, T0);
        await Fetch(rig);

        // サーバー側で書き換えが始まり (大きさが変わった)、自動の取り直しに入る。
        _remote.Put("a.img", FakeRemote.ContentFor("growing", 30000), T0.AddSeconds(5));
        await Scan(rig);
        Assert.Equal(1, rig.Tracker.GetCounts().AutoRefetchStarted);

        // 書き換えが終わると、大きさも更新日時も、取得したときと同じになった。ただし内容は違う。
        // 属性だけを見れば「元に戻った」が、サーバー側の内容の見本を読むと、取得したときの見本と違う。取り直しは取り消さない。
        var second = FakeRemote.ContentFor("second", 20000);
        _remote.Put("a.img", second, T0);
        _time.Advance(TimeSpan.FromSeconds(11));
        await Scan(rig);
        Assert.False(_log.Contains("取り直しを取りやめました"));
        var counts = rig.Tracker.GetCounts();
        Assert.Equal(1, counts.Stabilizing);
        Assert.Equal(1, counts.AutoRefetchStarted);
        Assert.Equal(1, _remote.Downloads);

        await CompleteRefetch(rig);
        Assert.Equal(second, File.ReadAllBytes(_dir.File("a.img")));
        Assert.Equal(first, File.ReadAllBytes(Assert.Single(Replaced)));
        Assert.Equal(1, Assert.Single(_store!.GetAutoRefetchCounts()).Count); // 数えるのは、転送した 1 回だけ
    }

    [Theory]
    [InlineData(300, true)] // 51 件は、取得済み 300 件の 1 割を超える
    [InlineData(1000, false)] // 51 件は、取得済み 1,000 件の 1 割に届かない
    public void 自動で取り直したファイルが_50件を超え_取得済みの1割も超えたら_止める(int completed, bool suspended)
    {
        var tracker = CreateTracker();
        tracker.CompleteScan(++_scan);
        var files = Enumerable.Range(0, completed).Select(i => Entry($"f{i:D4}.img", 100, i)).ToArray();
        Complete(tracker, files);

        // 50 件までは、割合が高くても取り直す (件数が少ないうちは止めない)。
        Assert.Equal(50, Change(tracker, files.Take(50)).Started.Count);
        _time.Advance(TimeSpan.FromHours(1)); // 10 分の累計には掛からないように、間を空ける

        var batch = Change(tracker, files.Skip(50).Take(1));
        var counts = tracker.GetCounts();
        if (suspended)
        {
            Assert.Empty(batch.Started);
            Assert.Equal(1, batch.SuspendedCount);
            Assert.Contains("1 割", batch.SuspendReason);
            Assert.True(counts.AutoRefetchSuspended);
            Assert.Equal(1, counts.ChangedAfterCompletion);
            Assert.Equal(1, tracker.RequestRefetch([files[50].Name]));
        }
        else
        {
            Assert.Single(batch.Started);
            Assert.False(counts.AutoRefetchSuspended);
            Assert.Null(counts.AutoRefetchSuspendReason);
        }
    }

    [Fact]
    public void 自動で取り直した回数は_起動し直しても数え直さない_1日たてば忘れる()
    {
        var tracker = CreateTracker();
        tracker.CompleteScan(++_scan);
        Complete(tracker, Entry("a.img", 100, 0));
        tracker.Observe(Entry("a.img", 200, 1), ++_scan);
        Assert.Single(tracker.StartDueAutoRefetches().Started); // 1 回目は、すぐ始める
        Assert.Empty(_store!.GetAutoRefetchCounts()); // 数えるのは、転送を始めたとき
        FinishRefetches(tracker, Entry("a.img", 200, 1));

        // 起動し直す。回数は履歴に残っている。
        tracker = CreateTracker();
        var remembered = Assert.Single(_store!.GetAutoRefetchCounts());
        Assert.Equal(("a.img", 1), (remembered.Name, remembered.Count));
        tracker.CompleteScan(++_scan);
        Complete(tracker, Entry("a.img", 200, 1));
        tracker.Observe(Entry("a.img", 300, 2), ++_scan);

        // 2 回目なので、間隔を空けてから始める (数え直していたら、すぐ始めてしまう)。
        Assert.Empty(tracker.StartDueAutoRefetches().Started);
        _time.Advance(TimeSpan.FromSeconds(61));
        Assert.Single(tracker.StartDueAutoRefetches().Started);

        // 上限の 3 回まで取り直してあれば、起動し直しても、4 回目は自動では行わない。
        _store.NoteAutoRefetchCount("a.img", FileStateTracker.AutoRefetchLimit, _time.GetUtcNow().UtcDateTime);
        tracker = CreateTracker();
        tracker.CompleteScan(++_scan);
        Complete(tracker, Entry("a.img", 300, 2));
        tracker.Observe(Entry("a.img", 400, 3), ++_scan);
        var batch = tracker.StartDueAutoRefetches();
        Assert.Empty(batch.Started);
        Assert.Equal("a.img", Assert.Single(batch.GivenUp));
        Assert.Equal(1, tracker.GetCounts().AutoRefetchGivenUp);
        Assert.Equal(1, tracker.RequestRefetch(["a.img"])); // 手動では取り直せる

        // 最後の取り直しから 1 日たてば、忘れる (同じ名前を、日を改めて作り直す使い方を、いつまでも止めたままにしない)。
        _time.Advance(FileStateTracker.AutoRefetchCountMemory + TimeSpan.FromMinutes(1));
        tracker = CreateTracker();
        tracker.CompleteScan(++_scan);
        Complete(tracker, Entry("a.img", 400, 3));
        tracker.Observe(Entry("a.img", 500, 4), ++_scan);
        Assert.Single(tracker.StartDueAutoRefetches().Started);
    }

    [Fact]
    public async Task 空きが足りずに転送を止めたときは_いまの空きと_残しておく空きをログに出す()
    {
        // 受入の試験で「保存先の空き容量が足りません (空き 615.2 GB)」とだけ出て、何が足りないのかが分からなかった。
        const long GiB = 1024L * 1024 * 1024;
        _availableSpace = () => 3 * GiB;
        var rig = await StartAsync(Options() with { MinimumFreeSpace = 4 * GiB });
        await Scan(rig);
        _remote.Put("b.img", FakeRemote.ContentFor("b.img", 20000), T0);
        await Scan(rig);
        _time.Advance(rig.Tracker.CurrentStabilityInterval + TimeSpan.FromSeconds(1));
        await Scan(rig);

        await TransferUntil(rig, () => rig.Metrics.DiskSpaceLow);
        Assert.True(_log.Contains("保存先の空き容量が足りません (空き 3.0 GB。画像 0.0 MB を置いた後も、4.0 GB の空きを残します)"));
        Assert.Equal(3 * GiB, rig.Metrics.DiskFreeWhenLow);
    }

    [Theory]
    [InlineData(true)] // 自動の取り直し
    [InlineData(false)] // 利用者が指示した取り直し
    public async Task 空きが少ないときは_取り直しを保留し_新しい画像の取得は続ける(bool auto)
    {
        const long GiB = 1024L * 1024 * 1024;
        var available = 100 * GiB;
        _availableSpace = () => available;
        var rig = await StartAsync(Options() with { AutoRefetchChanged = auto });
        await Scan(rig);

        var full = FakeRemote.ContentFor("a.img", 20000);
        _remote.Put("a.img", HalfWritten(full), T0);
        await Fetch(rig);

        // 残りが書かれ、自動の取り直しが転送待ちまで進んだ。そこで、保存先の空きが 1 GB に減った
        // (取り直しには、新しい画像のための余裕 2 GB を別に残すので、足りない。新しい画像を置くには十分)。
        _remote.Put("a.img", full, T0);
        _time.Advance(TimeSpan.FromSeconds(11));
        await Scan(rig);
        if (!auto)
        {
            Assert.Equal(1, rig.Tracker.RequestRefetch(["a.img"]));
            await Scan(rig);
        }

        _time.Advance(TimeSpan.FromSeconds(31));
        await Scan(rig);
        Assert.Equal(1, rig.Tracker.GetCounts().Queued);
        available = 1 * GiB;

        // 新しい画像が現れる。
        var fresh = FakeRemote.ContentFor("b.img", 20000);
        _remote.Put("b.img", fresh, T0.AddSeconds(100));
        await Scan(rig);
        _time.Advance(rig.Tracker.CurrentStabilityInterval + TimeSpan.FromSeconds(1));
        await Scan(rig);
        Assert.Equal(2, rig.Tracker.GetCounts().Queued);

        // 新しい画像は取得する。取り直しは保留され、転送待ちに残る (手元の版はそのまま)。
        await TransferUntil(rig, () => rig.Tracker.GetCounts() is { Completed: 1, Downloading: 0, AutoRefetchHeldForSpace: 1 });
        Assert.Equal(fresh, File.ReadAllBytes(_dir.File("b.img")));
        Assert.Equal(HalfWritten(full), File.ReadAllBytes(_dir.File("a.img")));
        Assert.Empty(Replaced);
        Assert.Equal(1, rig.Tracker.GetCounts().Queued);
        Assert.False(rig.Metrics.DiskSpaceLow); // 「空きが無くて転送を止めている」とは別の扱い
        Assert.True(_log.Contains("取り直しを保留します"));
        Assert.Contains("取り直し 1 件を保留しています", WatcherController.DescribeRefetch(0, 0, 0, rig.Tracker.GetCounts()));

        // 保留の間に現れた画像も、取得する。
        var later = FakeRemote.ContentFor("c.img", 20000);
        _remote.Put("c.img", later, T0.AddSeconds(200));
        await Scan(rig);
        _time.Advance(rig.Tracker.CurrentStabilityInterval + TimeSpan.FromSeconds(1));
        await Scan(rig);
        await TransferUntil(rig, () => rig.Tracker.GetCounts() is { Completed: 2, Downloading: 0 });
        Assert.Equal(later, File.ReadAllBytes(_dir.File("c.img")));
        Assert.Equal(HalfWritten(full), File.ReadAllBytes(_dir.File("a.img")));
        Assert.Equal(1, rig.Tracker.GetCounts().AutoRefetchHeldForSpace);

        // 空きが戻ると、取り直しを再開して置き換える。
        available = 100 * GiB;
        _time.Advance(FileStateTracker.AutoRefetchSpaceRetry + TimeSpan.FromSeconds(1));
        await Transfer(rig);
        Assert.Equal(full, File.ReadAllBytes(_dir.File("a.img")));
        Assert.Equal(HalfWritten(full), File.ReadAllBytes(Assert.Single(Replaced)));
        Assert.Equal(0, rig.Tracker.GetCounts().AutoRefetchHeldForSpace);
        Assert.True(_log.Contains("取り直しを再開します"));
        Assert.Equal((1, 20000L), (_store!.ReplacedCount, _store.ReplacedBytes));
    }

    [Fact]
    public void 状況の文は_取り直した件数と_古い方の扱いを示す()
    {
        Assert.Null(WatcherController.DescribeRefetch(0, 0, 0, default));
        Assert.Equal(
            "取得した後でサーバー側が変わったファイルを、自動で取り直しました: 12 件 (古い方を .sftpwatcher\\replaced へ退避 11 件)。",
            WatcherController.DescribeRefetch(12, 11, 0, default));
        Assert.Contains("2 件は、保存先のファイルを入れ替えていません", WatcherController.DescribeRefetch(0, 0, 2, default));
    }
}
