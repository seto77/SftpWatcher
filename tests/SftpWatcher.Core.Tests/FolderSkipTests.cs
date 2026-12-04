using Microsoft.Extensions.Time.Testing;
using SftpWatcher.Core;
using SftpWatcher.Core.Sftp;

namespace SftpWatcher.Core.Tests;

/// <summary>
/// 変わっていないフォルダの中は、毎回は読まない (RemoteMonitor.FolderSkip.cs。2026-12-03 作者の指示: 標準の形 — 実験のフォルダの中に
/// Run のフォルダが何千個も並び、それぞれに 2 件 — で、WinSCP より速くする)。時間はすべて試験の時計で進める。
/// サーバー側のフォルダの更新日時は、本物のファイルシステムと同じく、中に名前を作る・消すと変わる (FakeRemote.FolderClock)。
/// </summary>
public sealed class FolderSkipTests : IDisposable
{
    private const string RootPath = "/xustrg0/2026A8001";

    private readonly TempDirectory _dir = new();
    private readonly FakeRemote _remote = new() { Root = RootPath };
    private readonly ListLog _log = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 3, 0, 0, 0, TimeSpan.Zero));
    private LocalFileStore? _store;

    public FolderSkipTests() => _remote.FolderClock = () => _time.GetUtcNow().UtcDateTime;

    public void Dispose()
    {
        _store?.Dispose();
        _dir.Dispose();
    }

    private WatchOptions Options() => new()
    {
        Connection = new ConnectionSettings { Host = "fake", UserName = "u", Password = "p" },
        RemoteDirectory = RootPath,
        LocalDirectory = _dir.Path,
        ScanInterval = TimeSpan.FromSeconds(5),
        StabilityInterval = TimeSpan.FromSeconds(2),
        MinimumFreeSpace = 0,
        AutoRefetchChanged = false,
        ContentRecheckDelays = [], // 取得した後の内容の読み直しは、ここでは使わない (「内容の読み直しが済むまでのフォルダは_毎回読む」で確かめる)
    };

    /// <summary>
    /// 試験での既定: 「新しい方から数個は毎回読む」は使わない (それは、専用の試験で確かめる)。
    /// 更新日時を初めて見てから覚えるまでの時間は、5 秒に縮める (既定は 90 秒)。
    /// </summary>
    private static readonly RemoteMonitor.FolderSkipTuning Tuning = new() { Newest = 0, Settle = TimeSpan.FromSeconds(5) };

    private sealed record Rig(WatchOptions Options, FileStateTracker Tracker, RemoteMonitor Monitor, DownloadWorker Worker, ISftpSession Session, WatcherMetrics Metrics);

    private async Task<Rig> CreateAsync(WatchOptions? options = null, RemoteMonitor.FolderSkipTuning? tuning = null)
    {
        options ??= Options();
        _store = new LocalFileStore(_dir.Path, "id");
        _store.Initialize();
        var tracker = new FileStateTracker(options, _store, _time);
        var metrics = new WatcherMetrics(_time);
        var monitor = new RemoteMonitor(options, tracker, metrics, _log, _time, _store) { FolderSkip = tuning ?? Tuning };
        var worker = new DownloadWorker(options, tracker, _store, metrics, _log, _time, monitor.PathOf, monitor.GetCurrentAttributesAsync, null);
        var session = _remote.Create(options.Connection);
        await session.ConnectAsync(default);
        return new Rig(options, tracker, monitor, worker, session, metrics);
    }

    private static Task Scan(Rig rig) => rig.Monitor.ScanOnceAsync(rig.Session, default);

    /// <summary>走査を 1 回行い、その走査で、このフォルダの中を読んだ回数を返す。</summary>
    private async Task<int> ScanCounting(Rig rig, string folder)
    {
        _remote.ClearListedPaths();
        await Scan(rig);
        return _remote.ListingsOf(folder);
    }

    /// <summary>いま転送待ちにあるものを、すべて取得し終えるまで転送を動かす。</summary>
    private static async Task Download(Rig rig, int completed)
    {
        using var stop = new CancellationTokenSource();
        var run = rig.Worker.RunAsync(rig.Session, stop.Token, default);
        var deadline = Environment.TickCount64 + 10000;
        while (rig.Tracker.GetCounts().Completed < completed)
        {
            Assert.True(Environment.TickCount64 < deadline, "時間内に取得が終わりませんでした");
            await Task.Delay(10);
        }

        stop.Cancel();
        await run.WaitAsync(TimeSpan.FromSeconds(5));
    }

    /// <summary>走査 → 安定待ち → 走査 → 取得、までを進める (取得済みが completed 件になるまで)。</summary>
    private async Task Fetch(Rig rig, int completed)
    {
        for (var i = 0; i < 6; i++)
        {
            await Scan(rig);
            var counts = rig.Tracker.GetCounts();
            if (counts.Queued + counts.Completed >= completed)
            {
                break;
            }

            _time.Advance(rig.Tracker.CurrentStabilityInterval + TimeSpan.FromSeconds(1));
        }

        await Download(rig, completed);
    }

    /// <summary>取得した後、落ち着くまで待ち、中身を覚えさせる (この後の走査では、変わっていないフォルダの中を読まない)。</summary>
    private async Task Settle(Rig rig)
    {
        _time.Advance(rig.Monitor.FolderSkip.Quiet + TimeSpan.FromSeconds(1));
        await Scan(rig);
        _time.Advance(TimeSpan.FromSeconds(5));
        await Scan(rig);
    }

    private string Local(string relative) => Path.Combine(_dir.Path, relative.Replace('/', Path.DirectorySeparatorChar));

    private void AssertFetched(string relative, int size)
    {
        var path = Local(relative);
        Assert.True(File.Exists(path), "保存先に無い: " + path);
        Assert.Equal(FakeRemote.ContentFor(relative, size), File.ReadAllBytes(path));
    }

    [Fact]
    public async Task 変わっていないフォルダの中は_読まない()
    {
        _remote.Put("100001/a.img", 100);
        _remote.Put("100001/b.img", 100);
        _remote.Put("100002/a.img", 100);
        var rig = await CreateAsync();
        await Fetch(rig, 3);
        await Settle(rig);

        _remote.ClearListedPaths();
        for (var i = 0; i < 3; i++)
        {
            _time.Advance(TimeSpan.FromSeconds(5));
            await Scan(rig);
        }

        Assert.Equal(0, _remote.ListingsOf("100001"));
        Assert.Equal(0, _remote.ListingsOf("100002"));
        Assert.Equal(3, _remote.ListedPaths.Count); // 実験のフォルダ (親) だけは、毎回読む
        Assert.Equal(2, rig.Monitor.SkippedFolders);

        // 読まなかったフォルダの中のファイルも、数に入ったまま (消えたとはみなさない)。
        Assert.Equal(3, rig.Metrics.LastScanMatched);
        Assert.Equal(3, rig.Tracker.GetCounts().Completed);
        Assert.True(_log.Contains("読まずに済ませました"), "省き始めたことを、1 回知らせる");
    }

    [Fact]
    public async Task ファイルが増えたフォルダは_読んで取得する()
    {
        _remote.Put("100001/a.img", 100);
        _remote.Put("100002/a.img", 100);
        var rig = await CreateAsync();
        await Fetch(rig, 2);
        await Settle(rig);
        Assert.Equal(2, rig.Monitor.SkippedFolders);

        // 古い Run のフォルダに、後からファイルが増える (フォルダの更新日時が変わる)。
        _time.Advance(TimeSpan.FromSeconds(5));
        _remote.Put("100001/b.img", 120);
        Assert.Equal(1, await ScanCounting(rig, "100001"));
        Assert.Equal(0, _remote.ListingsOf("100002"));

        await Fetch(rig, 3);
        AssertFetched("100001/b.img", 120);
    }

    [Fact]
    public async Task 新しいRunのフォルダは_すぐ読んで取得する()
    {
        _remote.Put("100001/a.img", 100);
        var rig = await CreateAsync();
        await Fetch(rig, 1);
        await Settle(rig);

        _time.Advance(TimeSpan.FromSeconds(5));
        _remote.Put("100002/a.img", 130);
        Assert.Equal(1, await ScanCounting(rig, "100002"));
        Assert.Equal(0, _remote.ListingsOf("100001"));
        await Fetch(rig, 2);
        AssertFetched("100002/a.img", 130);
    }

    [Fact]
    public async Task 同じ1秒の中で後から増えたファイルも_見落とさない()
    {
        // フォルダの更新日時は 1 秒刻み。フォルダを読んだ直後、同じ 1 秒の中でファイルが増えても、フォルダの更新日時は変わらない。
        // 対象外のファイルだけのフォルダにする (追跡するファイルが無いので、「取得待ちがあるから読む」には当たらない)。
        var rig = await CreateAsync(Options() with { FilePattern = "*.img" });
        await Scan(rig);
        _remote.Put("100001/note.txt", 10);
        Assert.Equal(1, await ScanCounting(rig, "100001"));
        _remote.Put("100001/x.img", 100); // 同じ 1 秒 (時計を進めていない)

        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(1, await ScanCounting(rig, "100001"));
        Assert.Equal(1, rig.Tracker.GetCounts().Pending);
        await Fetch(rig, 1);
        AssertFetched("100001/x.img", 100);
    }

    [Fact]
    public async Task 更新日時を初めて見てから間もない読み取りでは_まだ省かない()
    {
        var rig = await CreateAsync(Options() with { FilePattern = "*.img" });
        await Scan(rig);
        _remote.Put("100001/note.txt", 10);
        Assert.Equal(1, await ScanCounting(rig, "100001")); // 初めて見た。読むが、まだ覚えない
        _time.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(1, await ScanCounting(rig, "100001")); // 2 秒後。まだ覚えない
        _time.Advance(TimeSpan.FromSeconds(4));
        Assert.Equal(1, await ScanCounting(rig, "100001")); // 6 秒後。読んで、覚える
        _time.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(0, await ScanCounting(rig, "100001")); // 以後は読まない
    }

    [Fact]
    public async Task 取得したばかりのフォルダは_しばらく毎回読む()
    {
        _remote.Put("100001/a.img", 100);
        var rig = await CreateAsync();
        await Fetch(rig, 1);

        _time.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal(1, await ScanCounting(rig, "100001"));
        _time.Advance(TimeSpan.FromSeconds(60));
        Assert.Equal(1, await ScanCounting(rig, "100001"));

        // 取得から 2 分たつと、読まなくなる。
        _time.Advance(TimeSpan.FromSeconds(40));
        Assert.Equal(0, await ScanCounting(rig, "100001"));
    }

    [Fact]
    public async Task 取得の済んでいないファイルのあるフォルダは_毎回読む()
    {
        _remote.Put("100001/a.img", 100);
        _remote.Put("100002/a.img", 100);
        _remote.Put("100002/empty.img", 0); // 0 バイトは未完成として待ち続ける
        var rig = await CreateAsync();
        await Fetch(rig, 2);
        await Settle(rig);

        for (var i = 0; i < 3; i++)
        {
            _time.Advance(TimeSpan.FromSeconds(30));
            _remote.ClearListedPaths();
            await Scan(rig);
            Assert.Equal(0, _remote.ListingsOf("100001"));
            Assert.Equal(1, _remote.ListingsOf("100002"));
        }

        // 中身が入れば (同じ名前の書き換えなので、フォルダの更新日時は変わらない)、次の走査で気付いて取得する。
        _remote.Put("100002/empty.img", 90);
        await Fetch(rig, 3);
        AssertFetched("100002/empty.img", 90);
    }

    [Fact]
    public async Task 更新日時の新しい方から数個のフォルダは_変わっていなくても毎回読む()
    {
        _remote.Put("100001/a.img", 100);
        _time.Advance(TimeSpan.FromSeconds(10));
        _remote.Put("100002/a.img", 100);
        _time.Advance(TimeSpan.FromSeconds(10));
        _remote.Put("100003/a.img", 100);
        var rig = await CreateAsync(tuning: Tuning with { Newest = 2 });
        await Fetch(rig, 3);
        await Settle(rig);

        _time.Advance(TimeSpan.FromSeconds(5));
        _remote.ClearListedPaths();
        await Scan(rig);
        Assert.Equal(0, _remote.ListingsOf("100001"));
        Assert.Equal(1, _remote.ListingsOf("100002"));
        Assert.Equal(1, _remote.ListingsOf("100003"));
        Assert.Equal(1, rig.Monitor.SkippedFolders);
    }

    [Fact]
    public async Task 省いているフォルダも_順繰りに読み直し_同じ名前の書き換えに気付く()
    {
        _remote.Put("100001/a.img", 100);
        _remote.Put("100002/a.img", 100);
        var rig = await CreateAsync();
        await Fetch(rig, 2);
        await Settle(rig);

        // 同じ名前のまま書き換える (フォルダの更新日時は変わらない)。次の走査では、読まないので気付かない。
        _time.Advance(TimeSpan.FromSeconds(5));
        _remote.Put("100001/a.img", 150);
        Assert.Equal(0, await ScanCounting(rig, "100001"));
        Assert.Equal(0, rig.Tracker.GetCounts().ChangedAfterCompletion);

        // 最後に読んでから 10 分たつと、読み直す。そこで気付く (取りこぼしにはならない)。
        _time.Advance(rig.Monitor.FolderSkip.SweepPeriod);
        Assert.Equal(1, await ScanCounting(rig, "100001"));
        Assert.Equal(1, _remote.ListingsOf("100002"));
        Assert.Equal(1, rig.Tracker.GetCounts().ChangedAfterCompletion);

        // 変わったファイルのあるフォルダは、落ち着くまで毎回読む。変わっていない方は、また読まなくなる。
        _time.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(1, await ScanCounting(rig, "100001"));
        Assert.Equal(0, _remote.ListingsOf("100002"));
    }

    [Fact]
    public async Task 順繰りの読み直しは_時間の枠の中で_古いものから少しずつ進める()
    {
        for (var i = 0; i < 6; i++)
        {
            _remote.Put($"10000{i}/a.img", 100);
        }

        var rig = await CreateAsync();
        await Fetch(rig, 6);
        await Settle(rig);
        Assert.Equal(6, rig.Monitor.SkippedFolders);

        // 一覧 1 回に、試験の時計で 0.7 秒かかるサーバー (時間の枠は、走査の間隔 5 秒の 1/4 = 1.25 秒)。
        _time.Advance(rig.Monitor.FolderSkip.SweepPeriod);
        _remote.ListingEntries = entries =>
        {
            _time.Advance(TimeSpan.FromMilliseconds(700));
            return entries;
        };

        // 6 個とも読み直す時期だが、1 回の走査で読むのは 2 個まで (2 個目を読み始めるときは、まだ枠の中)。残りは次の走査で。
        _remote.ClearListedPaths();
        await Scan(rig);
        Assert.Equal(3, _remote.ListedPaths.Count); // 親と、2 個
        Assert.Equal(4, rig.Monitor.SkippedFolders);
        Assert.Equal(6, rig.Metrics.LastScanMatched);

        await Scan(rig);
        await Scan(rig);
        Assert.Equal(9, _remote.ListedPaths.Count);
        for (var i = 0; i < 6; i++)
        {
            Assert.Equal(1, _remote.ListingsOf($"10000{i}")); // どのフォルダも、1 回ずつ読み直された
        }

        // 読み直しが済めば、また読まない。
        _remote.ClearListedPaths();
        await Scan(rig);
        Assert.Single(_remote.ListedPaths);
    }

    [Fact]
    public async Task フォルダの更新日時が変わらないサーバーでは_省くのをやめる()
    {
        _remote.Put("100001/a.img", 100);
        _remote.Put("100002/a.img", 100);
        var rig = await CreateAsync();
        await Fetch(rig, 2);
        await Settle(rig);

        // ファイルが増えても、フォルダの更新日時が変わらないサーバー。読まないので、すぐには気付かない。
        _time.Advance(TimeSpan.FromSeconds(5));
        _remote.PutPreservingFolderTime("100001/b.img", 120);
        Assert.Equal(0, await ScanCounting(rig, "100001"));

        // 順繰りの読み直しで見つけ、取得する (取りこぼしにはならない)。
        _time.Advance(rig.Monitor.FolderSkip.SweepPeriod);
        Assert.Equal(1, await ScanCounting(rig, "100001"));
        await Fetch(rig, 3);
        AssertFetched("100001/b.img", 120);
        Assert.False(_log.Contains("フォルダの更新日時が変わりませんでした"));

        // 2 分たってもフォルダの更新日時が変わらなければ、このサーバーでは当てにできない。以後は、全部のフォルダを毎回読む。
        for (var i = 0; i < 5; i++)
        {
            _time.Advance(TimeSpan.FromSeconds(30));
            await Scan(rig);
        }

        Assert.True(_log.Contains("フォルダの更新日時が変わりませんでした"), "省くのをやめたことを知らせる");
        Assert.Contains(rig.Monitor.Adjustments, note => note.Contains("全部のフォルダの中を読んでいます", StringComparison.Ordinal));
        for (var i = 0; i < 3; i++)
        {
            _time.Advance(rig.Monitor.FolderSkip.Quiet);
            _remote.ClearListedPaths();
            await Scan(rig);
            Assert.Equal(1, _remote.ListingsOf("100001"));
            Assert.Equal(1, _remote.ListingsOf("100002"));
            Assert.Equal(0, rig.Monitor.SkippedFolders);
        }
    }

    [Fact]
    public async Task フォルダの更新日時が遅れて変わるだけなら_省くのをやめない()
    {
        _remote.Put("100001/a.img", 100);
        _remote.Put("100002/a.img", 100);
        var rig = await CreateAsync();
        await Fetch(rig, 2);
        await Settle(rig);

        // ファイルが増えたが、フォルダの更新日時は、すぐには変わらない (サーバーが日時を遅れて知らせる)。
        _time.Advance(rig.Monitor.FolderSkip.SweepPeriod);
        _remote.PutPreservingFolderTime("100001/b.img", 120);
        Assert.Equal(1, await ScanCounting(rig, "100001"));
        await Fetch(rig, 3);

        // 1 分後に、フォルダの更新日時が変わる。
        _time.Advance(TimeSpan.FromSeconds(60));
        _remote.SetFolderModified("100001", _time.GetUtcNow().UtcDateTime);
        for (var i = 0; i < 6; i++)
        {
            _time.Advance(TimeSpan.FromSeconds(30));
            await Scan(rig);
        }

        Assert.False(_log.Contains("フォルダの更新日時が変わりませんでした"));
        _time.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(0, await ScanCounting(rig, "100001"));
        Assert.Equal(2, rig.Monitor.SkippedFolders);
    }

    [Fact]
    public async Task 一覧から名前が一時的に欠けても_省くのをやめず_取得待ちは見つけ直す()
    {
        // サーバーが、属性を読めなかった項目を一覧から黙って落とすことがある (OpenSSH)。フォルダの更新日時は変わらない。
        _remote.Put("100001/a.img", 100);
        _remote.Put("100002/a.img", 100);
        var rig = await CreateAsync();
        await Fetch(rig, 2);
        await Settle(rig);

        // 0 バイトのファイル (未完成として待ち続ける) ができる。その中身を覚えるところまで進める。
        _time.Advance(TimeSpan.FromSeconds(5));
        _remote.Put("100001/b.img", 0);
        for (var i = 0; i < 3; i++)
        {
            await Scan(rig);
            _time.Advance(TimeSpan.FromSeconds(5));
        }

        Assert.Equal(1, rig.Tracker.GetCounts().Pending);

        // 1 回だけ、一覧から b.img が欠ける。取得待ちの追跡は、消えたものとして外れる (これまでと同じ)。
        var omit = 1;
        _remote.ListingEntries = entries => entries.Any(e => e.Name == "b.img") && omit-- > 0 ? entries.Where(e => e.Name != "b.img") : entries;
        await Scan(rig);
        Assert.Equal(0, rig.Tracker.GetCounts().Pending);

        // 次の走査で、そのフォルダをまた読み、見つけ直す (フォルダの更新日時は変わっていないが、省かない)。
        _time.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(1, await ScanCounting(rig, "100001"));
        Assert.Equal(1, rig.Tracker.GetCounts().Pending);

        // 名前が元に戻ったので、「このサーバーの更新日時は当てにならない」とは判断しない。
        for (var i = 0; i < 6; i++)
        {
            _time.Advance(TimeSpan.FromSeconds(30));
            await Scan(rig);
        }

        Assert.False(_log.Contains("フォルダの更新日時が変わりませんでした"));
        Assert.Equal(1, rig.Monitor.SkippedFolders); // 100002 は省いたまま

        _remote.Put("100001/b.img", 90);
        await Fetch(rig, 3);
        AssertFetched("100001/b.img", 90);
    }

    [Fact]
    public async Task 一覧から名前が減ったままなら_省くのをやめずに_そのフォルダだけ毎回読む()
    {
        _remote.Put("100001/a.img", 100);
        _remote.Put("100001/note.txt", 10);
        _remote.Put("100002/a.img", 100);
        var rig = await CreateAsync(Options() with { FilePattern = "*.img" });
        await Fetch(rig, 2);
        await Settle(rig);
        Assert.Equal(2, rig.Monitor.SkippedFolders);

        // note.txt が、一覧に出なくなる (フォルダの更新日時は変わらない)。順繰りの読み直しで気付く。
        var hide = true;
        _remote.ListingEntries = entries => hide ? entries.Where(e => e.Name != "note.txt") : entries;
        _time.Advance(rig.Monitor.FolderSkip.SweepPeriod);
        Assert.Equal(1, await ScanCounting(rig, "100001"));
        for (var i = 0; i < 6; i++)
        {
            _time.Advance(TimeSpan.FromSeconds(30));
            Assert.Equal(1, await ScanCounting(rig, "100001")); // 名前が戻るまで、毎回読む (2 分を過ぎても、減った中身では覚え直さない)
        }

        // 名前が増えたのではないので、省くのはやめない。ほかのフォルダは、省いたまま。
        Assert.False(_log.Contains("フォルダの更新日時が変わりませんでした"));
        Assert.Equal(1, rig.Monitor.SkippedFolders);

        // 名前が戻る (欠けてから 2 分以上後)。「名前が増えた」とは取り違えず、また省く。
        hide = false;
        _time.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(1, await ScanCounting(rig, "100001"));
        for (var i = 0; i < 5; i++)
        {
            _time.Advance(TimeSpan.FromSeconds(30));
            Assert.Equal(0, await ScanCounting(rig, "100001"));
        }

        Assert.False(_log.Contains("フォルダの更新日時が変わりませんでした"));
        Assert.Equal(2, rig.Monitor.SkippedFolders);
    }

    [Fact]
    public async Task 覚える前に一覧から欠けた名前があれば_欠けた中身では覚えず_毎回読む()
    {
        // 覚える前の読み取りでは見えていた名前が、その後の読み取りでは、続けて欠けている (フォルダの更新日時は変わらない)。
        var rig = await CreateAsync(Options() with { FilePattern = "*.img" });
        await Scan(rig);
        _remote.Put("100001/note.txt", 10);
        _remote.Put("100001/memo.txt", 10);
        Assert.Equal(1, await ScanCounting(rig, "100001")); // note・memo を見た (まだ覚えない)

        var hide = true;
        _remote.ListingEntries = entries => hide ? entries.Where(e => e.Name != "memo.txt") : entries;

        // 前の読み取りと同じ中身が続いても、欠けた中身では覚えない (毎回読む)。
        for (var i = 0; i < 8; i++)
        {
            _time.Advance(TimeSpan.FromSeconds(30));
            Assert.Equal(1, await ScanCounting(rig, "100001"));
        }

        // memo が戻る (フォルダの更新日時は変わらない)。毎回読んでいるので、すぐ気付く。戻った中身で覚えて、省く。
        hide = false;
        _time.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(1, await ScanCounting(rig, "100001"));
        _time.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(1, await ScanCounting(rig, "100001")); // 前と同じ。戻った中身で覚える
        for (var i = 0; i < 5; i++)
        {
            _time.Advance(TimeSpan.FromSeconds(30));
            Assert.Equal(0, await ScanCounting(rig, "100001"));
        }

        Assert.False(_log.Contains("フォルダの更新日時が変わりませんでした"));
    }

    [Fact]
    public async Task 覚える前に欠けた名前が長く戻らなければ_欠けた中身で覚え_後で戻っても_省くのをやめない()
    {
        // 更新日時の刻みが粗いサーバーでは、同じ刻みの中で名前が消えても、フォルダの更新日時が変わらない。いつまでも毎回読み続けない。
        var hold = TimeSpan.FromMinutes(2);
        var rig = await CreateAsync(Options() with { FilePattern = "*.img" }, Tuning with { MissingHold = hold });
        await Scan(rig);
        _remote.Put("100001/note.txt", 10);
        _remote.Put("100001/memo.txt", 10);
        Assert.Equal(1, await ScanCounting(rig, "100001")); // note・memo を見た (まだ覚えない)

        var hide = true;
        _remote.ListingEntries = entries => hide ? entries.Where(e => e.Name != "memo.txt") : entries;
        _time.Advance(TimeSpan.FromSeconds(6));
        Assert.Equal(1, await ScanCounting(rig, "100001")); // memo が欠けたのに、気付いた
        for (var i = 0; i < 3; i++)
        {
            _time.Advance(TimeSpan.FromSeconds(30));
            Assert.Equal(1, await ScanCounting(rig, "100001")); // 2 分たつまでは、欠けた中身では覚えない
        }

        _time.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal(1, await ScanCounting(rig, "100001")); // 2 分たった。欠けた中身で覚える
        for (var i = 0; i < 3; i++)
        {
            _time.Advance(TimeSpan.FromSeconds(30));
            Assert.Equal(0, await ScanCounting(rig, "100001"));
        }

        // memo が戻る (フォルダの更新日時は変わらない)。順繰りの読み直しで気付くが、いまの更新日時のもとで前に見た名前なので、
        // 「フォルダの更新日時を当てにできない」の証拠にはしない。
        hide = false;
        _time.Advance(rig.Monitor.FolderSkip.SweepPeriod);
        Assert.Equal(1, await ScanCounting(rig, "100001"));
        _time.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(1, await ScanCounting(rig, "100001")); // 戻った中身で覚え直す
        for (var i = 0; i < 5; i++)
        {
            _time.Advance(TimeSpan.FromSeconds(30));
            Assert.Equal(0, await ScanCounting(rig, "100001"));
        }

        Assert.False(_log.Contains("フォルダの更新日時が変わりませんでした"));
    }

    [Fact]
    public async Task 覚える前に_欠けた名前が後から増えたら_その名前についても待ってから覚える()
    {
        var hold = TimeSpan.FromMinutes(2);
        var rig = await CreateAsync(Options() with { FilePattern = "*.img" }, Tuning with { MissingHold = hold });
        await Scan(rig);
        _remote.Put("100001/note.txt", 10);
        _remote.Put("100001/memo.txt", 10);
        _remote.Put("100001/list.txt", 10);
        Assert.Equal(1, await ScanCounting(rig, "100001")); // 3 つとも見た (まだ覚えない)

        // memo が、一覧から欠ける。
        var hidden = new HashSet<string> { "memo.txt" };
        _remote.ListingEntries = entries => entries.Where(e => !hidden.Contains(e.Name));
        _time.Advance(TimeSpan.FromSeconds(6));
        Assert.Equal(1, await ScanCounting(rig, "100001")); // memo が欠けたのに、気付いた
        _time.Advance(TimeSpan.FromSeconds(90));
        Assert.Equal(1, await ScanCounting(rig, "100001")); // 1 分 30 秒

        // memo の 2 分が過ぎる直前に、list も欠ける。
        hidden.Add("list.txt");
        _time.Advance(TimeSpan.FromSeconds(20));
        Assert.Equal(1, await ScanCounting(rig, "100001")); // 1 分 50 秒。list が欠けたのに、気付いた
        _time.Advance(TimeSpan.FromSeconds(20));
        Assert.Equal(1, await ScanCounting(rig, "100001")); // memo の 2 分は過ぎたが、list はまだ 20 秒。覚えない
        _time.Advance(TimeSpan.FromSeconds(20));
        Assert.Equal(1, await ScanCounting(rig, "100001")); // 覚えていないので、読む (memo の待ち時間で、list の無い中身を覚えない)

        // list が欠けてから 2 分たてば、欠けた中身で覚える。
        _time.Advance(TimeSpan.FromSeconds(80));
        Assert.Equal(1, await ScanCounting(rig, "100001"));
        for (var i = 0; i < 3; i++)
        {
            _time.Advance(TimeSpan.FromSeconds(30));
            Assert.Equal(0, await ScanCounting(rig, "100001"));
        }
    }

    [Fact]
    public async Task 欠けた中身で覚えた後で_戻った名前がまた欠けたら_もう一度待ってから覚える()
    {
        var hold = TimeSpan.FromMinutes(2);
        var rig = await CreateAsync(Options() with { FilePattern = "*.img" }, Tuning with { MissingHold = hold });
        await Scan(rig);
        _remote.Put("100001/note.txt", 10);
        _remote.Put("100001/memo.txt", 10);
        Assert.Equal(1, await ScanCounting(rig, "100001")); // 2 つとも見た (まだ覚えない)

        // memo が、一覧から欠けたまま 2 分たつ。欠けた中身で覚える。
        var hide = true;
        _remote.ListingEntries = entries => hide ? entries.Where(e => e.Name != "memo.txt") : entries;
        _time.Advance(TimeSpan.FromSeconds(6));
        Assert.Equal(1, await ScanCounting(rig, "100001"));
        _time.Advance(hold);
        Assert.Equal(1, await ScanCounting(rig, "100001"));
        _time.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal(0, await ScanCounting(rig, "100001")); // 覚えた

        // 順繰りの読み直しで、memo が戻っているのを見る (覚えを外して、毎回読む)。
        hide = false;
        _time.Advance(rig.Monitor.FolderSkip.SweepPeriod);
        Assert.Equal(1, await ScanCounting(rig, "100001"));

        // すぐ、また欠ける。前に欠けていたときの 2 分は使わない: 欠けてから 2 分たつまでは、覚えずに毎回読む
        // (覚えると、次に戻ったとき、順繰りの読み直しまで気付けない)。
        hide = true;
        for (var i = 0; i < 4; i++)
        {
            _time.Advance(TimeSpan.FromSeconds(6));
            Assert.Equal(1, await ScanCounting(rig, "100001"));
        }

        // 欠けてから 2 分たてば、欠けた中身で覚える。
        _time.Advance(hold);
        Assert.Equal(1, await ScanCounting(rig, "100001"));
        for (var i = 0; i < 3; i++)
        {
            _time.Advance(TimeSpan.FromSeconds(30));
            Assert.Equal(0, await ScanCounting(rig, "100001"));
        }
    }

    [Fact]
    public async Task 取得待ちのファイルが_一覧から続けて欠けた後で戻ったら_次の走査で見つけ直す()
    {
        // 古い Run のフォルダ。a.img は取得済みで、落ち着いている。
        _remote.Put("100001/a.img", 100);
        _remote.Put("100002/a.img", 100);
        var rig = await CreateAsync();
        await Fetch(rig, 2);
        await Settle(rig);
        Assert.Equal(2, rig.Monitor.SkippedFolders);

        // そこへ b.img が増える。1 回見えた (取得待ち) 後、一覧から 2 回続けて欠ける (サーバーが、属性を読めなかった項目を落とした)。
        _time.Advance(TimeSpan.FromSeconds(5));
        _remote.Put("100001/b.img", 120);
        Assert.Equal(1, await ScanCounting(rig, "100001"));
        Assert.Equal(1, rig.Tracker.GetCounts().Pending);

        var hide = true;
        _remote.ListingEntries = entries => hide ? entries.Where(e => e.Name != "b.img") : entries;
        for (var i = 0; i < 2; i++)
        {
            _time.Advance(TimeSpan.FromSeconds(6));
            Assert.Equal(1, await ScanCounting(rig, "100001"));
        }

        Assert.Equal(0, rig.Tracker.GetCounts().Pending); // 見えなくなった取得待ちは、追跡を外す

        // b.img が、一覧に戻る (フォルダの更新日時は変わらない)。欠けた中身で覚えていないので、次の走査で読んで、見つけ直す
        // (覚えてしまうと、順繰りの読み直しまで気付けない)。
        hide = false;
        _time.Advance(TimeSpan.FromSeconds(6));
        Assert.Equal(1, await ScanCounting(rig, "100001"));
        Assert.Equal(1, rig.Tracker.GetCounts().Pending);
        await Fetch(rig, 3);
        AssertFetched("100001/b.img", 120);
    }

    [Fact]
    public async Task 同じ数のまま名前が入れ替わっても_フォルダの更新日時が変わらなければ_省くのをやめる()
    {
        // 標準の形: Run のフォルダに 2 件。そのうち 1 件が別の名前に入れ替わったのに、フォルダの更新日時が変わらないサーバー。
        _remote.Put("100001/a.img", 100);
        _remote.Put("100001/b.img", 100);
        _remote.Put("100002/a.img", 100);
        var rig = await CreateAsync();
        await Fetch(rig, 3);
        await Settle(rig);
        Assert.Equal(2, rig.Monitor.SkippedFolders);

        _time.Advance(TimeSpan.FromSeconds(5));
        _remote.ListingEntries = entries => entries.Where(e => e.Name != "b.img"); // b.img は、もう一覧に出ない
        _remote.PutPreservingFolderTime("100001/c.img", 120);
        Assert.Equal(0, await ScanCounting(rig, "100001"));

        // 順繰りの読み直しで見つけ、取得する (取りこぼしにはならない)。
        _time.Advance(rig.Monitor.FolderSkip.SweepPeriod);
        Assert.Equal(1, await ScanCounting(rig, "100001"));
        await Fetch(rig, 4);
        AssertFetched("100001/c.img", 120);
        Assert.False(_log.Contains("フォルダの更新日時が変わりませんでした"));

        // 名前の数は 2 件のままだが、覚えたときに無かった名前がある。2 分たっても更新日時が変わらなければ、省くのをやめる。
        for (var i = 0; i < 5; i++)
        {
            _time.Advance(TimeSpan.FromSeconds(30));
            await Scan(rig);
        }

        Assert.True(_log.Contains("フォルダの更新日時が変わりませんでした"), "省くのをやめたことを知らせる");
        _time.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(1, await ScanCounting(rig, "100002"));
        Assert.Equal(0, rig.Monitor.SkippedFolders);
    }

    [Fact]
    public async Task 続けて2回_同じ中身を読めるまでは_覚えない()
    {
        var rig = await CreateAsync(Options() with { FilePattern = "*.img" });
        await Scan(rig);
        _remote.Put("100001/note.txt", 10);
        Assert.Equal(1, await ScanCounting(rig, "100001"));

        // 5 秒以上たった読み取りでも、前の読み取りと中身が違えば、まだ覚えない。
        _time.Advance(TimeSpan.FromSeconds(10));
        _remote.PutPreservingFolderTime("100001/note2.txt", 10);
        Assert.Equal(1, await ScanCounting(rig, "100001"));
        _time.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(1, await ScanCounting(rig, "100001")); // 前と同じ。ここで覚える
        _time.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(0, await ScanCounting(rig, "100001"));
    }

    [Fact]
    public async Task 追跡を外した名前のあるフォルダは_中を読み直すまで_毎回読む対象にする()
    {
        _remote.Put("100001/a.img", 100);
        _remote.Put("100001/x.img", 0); // 未完成として待ち続ける
        _remote.Put("100002/y.img", 0);
        var rig = await CreateAsync();
        await Fetch(rig, 1);
        Assert.Equal(2, rig.Tracker.GetCounts().Pending);

        // 1 回だけ、一覧から x.img が欠ける。取得待ちの追跡が外れる (フォルダの更新日時は変わらない)。
        var omit = 1;
        _remote.ListingEntries = entries => entries.Any(e => e.Name == "x.img") && omit-- > 0 ? entries.Where(e => e.Name != "x.img") : entries;
        await Scan(rig);
        Assert.Equal(1, rig.Tracker.GetCounts().Pending);

        // そのフォルダは、残りの追跡が落ち着いていても、中を読み直すまで「落ち着いていない」に入れる。時間がたっても外さない
        // (次の走査が、何分も後になることがある: 走査の間隔の設定・つなぎ直しの待ち・長い走査)。
        _time.Advance(TimeSpan.FromMinutes(30));
        Assert.Contains("100001", rig.Tracker.BusyFolders(TimeSpan.FromMinutes(2)));

        // 次の走査で読み直し、見つけ直す。
        Assert.Equal(1, await ScanCounting(rig, "100001"));
        Assert.Equal(2, rig.Tracker.GetCounts().Pending);

        // フォルダごと無くなったときは、その次の走査で、印を片付ける。
        _remote.Remove("100002/y.img");
        await Scan(rig); // y.img の追跡が外れ、印が付く
        Assert.Equal(1, rig.Tracker.GetCounts().Pending);
        Assert.Contains("100002", rig.Tracker.BusyFolders(TimeSpan.FromMinutes(2)));
        await Scan(rig); // 100002 は、もう無い
        Assert.DoesNotContain("100002", rig.Tracker.BusyFolders(TimeSpan.FromMinutes(2)));
    }

    [Fact]
    public async Task 追跡を外した後_次の走査が何分も後でも_そのフォルダを読んで見つけ直す()
    {
        // 覚え済みのフォルダの中の取得待ちが、転送のときの問い合わせで一時的に「無い」とされ、追跡が外れた。
        // ファイルはサーバーに残っていて、フォルダの更新日時も変わらない。
        _remote.Put("100001/a.img", 100);
        _remote.Put("100002/a.img", 100);
        var rig = await CreateAsync();
        await Fetch(rig, 2);
        await Settle(rig);

        // 新しいファイルができ、転送待ちになる。そのフォルダの中身を覚えるところまで進める (転送は、まだしない)。
        _time.Advance(TimeSpan.FromSeconds(5));
        var created = _time.GetUtcNow().UtcDateTime;
        _remote.Put("100001/x.img", 100);
        for (var i = 0; i < 3; i++)
        {
            await Scan(rig);
            _time.Advance(TimeSpan.FromSeconds(4));
        }

        Assert.Equal(1, rig.Tracker.GetCounts().Queued);

        // 転送のときだけ、サーバーが「無い」と答える (フォルダの更新日時は、元のまま)。
        _remote.Remove("100001/x.img");
        _remote.SetFolderModified("100001", created);
        using (var stop = new CancellationTokenSource())
        {
            var run = rig.Worker.RunAsync(rig.Session, stop.Token, default);
            var deadline = Environment.TickCount64 + 10000;
            while (rig.Tracker.GetCounts().Pending > 0)
            {
                Assert.True(Environment.TickCount64 < deadline, "時間内に、追跡が外れませんでした");
                await Task.Delay(10);
            }

            stop.Cancel();
            await run.WaitAsync(TimeSpan.FromSeconds(5));
        }

        _remote.PutPreservingFolderTime("100001/x.img", 100);

        // 次の走査は 5 分後 (取得してからしばらく = 2 分より後、順繰りの読み直し = 10 分より前)。それでも、そのフォルダは読んで、見つけ直す。
        _time.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(1, await ScanCounting(rig, "100001"));
        Assert.Equal(0, _remote.ListingsOf("100002"));
        Assert.Equal(1, rig.Tracker.GetCounts().Pending);
        await Fetch(rig, 3);
        AssertFetched("100001/x.img", 100);
    }

    [Fact]
    public async Task 中を読むと続けて接続が切れるフォルダは_間を空けて_ほかのフォルダを読んだ後で読む()
    {
        _remote.Put("100001/a.img", 100);
        var rig = await CreateAsync();
        await Fetch(rig, 1);

        // いちばん新しい Run のフォルダ。初めは読めて、first.img を見つける (取得待ち)。
        _time.Advance(TimeSpan.FromSeconds(10));
        _remote.Put("100003/first.img", 100);
        await Scan(rig);
        Assert.Equal(1, rig.Tracker.GetCounts().Pending);

        // その後、中を読むと応答が返らず、接続が切れるようになる (ストレージの一部の不調など)。
        _time.Advance(TimeSpan.FromSeconds(1));
        _remote.Put("100002/b.img", 100);
        _remote.SetFolderModified("100003", _time.GetUtcNow().UtcDateTime.AddSeconds(1));
        var broken = true;
        _remote.ListingEntries = entries => broken && entries.Any(e => e.Name == "first.img") ? throw new SftpConnectionLostException("応答がありません") : entries;

        // 新しいものから読むので、初めの 2 回は 100003 で切れ、ほかの Run に届かない。
        for (var i = 0; i < 2; i++)
        {
            _remote.ClearListedPaths();
            await Assert.ThrowsAsync<SftpConnectionLostException>(() => Scan(rig));
            Assert.Equal(0, _remote.ListingsOf("100002"));
            _time.Advance(TimeSpan.FromSeconds(5));
        }

        Assert.True(_log.Contains("続けて接続が切れました"), "間を空けて読むことを、1 回知らせる");

        // 3 回目からは、100003 を読まずに、走査を最後まで終える。ほかの Run の画像は見つけて取得できる。
        // 100003 の中の取得待ちは、読まない間も、消えたとはみなさない。
        for (var i = 0; i < 3; i++)
        {
            _remote.ClearListedPaths();
            await Scan(rig);
            Assert.Equal(0, _remote.ListingsOf("100003"));
            Assert.Equal(1, _remote.ListingsOf("100002"));
            _time.Advance(rig.Tracker.CurrentStabilityInterval + TimeSpan.FromSeconds(1));
        }

        await Download(rig, 2);
        AssertFetched("100002/b.img", 100);
        Assert.Equal(1, rig.Tracker.GetCounts().Pending);

        // 30 秒空けた後、ほかのフォルダを読んだ後で、読んでみる。また切れたら、次は 1 分空ける。
        _time.Advance(RemoteMonitor.FolderDropRetry);
        _remote.ClearListedPaths();
        await Assert.ThrowsAsync<SftpConnectionLostException>(() => Scan(rig));
        Assert.Equal(RootPath + "/100003", _remote.ListedPaths[^1]);
        Assert.Equal(1, _remote.ListingsOf("100002"));
        _time.Advance(RemoteMonitor.FolderDropRetry + TimeSpan.FromSeconds(5));
        _remote.ClearListedPaths();
        await Scan(rig);
        Assert.Equal(0, _remote.ListingsOf("100003"));
        Assert.Equal(1, rig.Tracker.GetCounts().Pending);

        // 読めるようになれば、次に読んでみたときに読めて、中の画像を取得する。その後は、元の順 (新しいものから) に戻る。
        broken = false;
        _time.Advance(RemoteMonitor.FolderDropRetry);
        _remote.ClearListedPaths();
        await Scan(rig);
        Assert.Equal(RootPath + "/100003", _remote.ListedPaths[^1]);
        Assert.True(_log.Contains("100003 を読めるようになりました"), "読めるようになったことを知らせる");
        await Fetch(rig, 3);
        AssertFetched("100003/first.img", 100);
        _time.Advance(TimeSpan.FromSeconds(5));
        _remote.ClearListedPaths();
        await Scan(rig);
        Assert.Equal(RootPath + "/100003", _remote.ListedPaths[1]);
    }

    [Fact]
    public async Task 続けて接続が切れたフォルダは_時間が来ても_そこを読まずに最後まで終わった走査があるまで_読み直さない()
    {
        _remote.Put("100001/a.img", 100);
        var rig = await CreateAsync();
        await Fetch(rig, 1);
        _time.Advance(TimeSpan.FromSeconds(10));
        _remote.Put("100003/first.img", 100);
        await Scan(rig);
        Assert.Equal(1, rig.Tracker.GetCounts().Pending);

        // 100003 の中を読むと、接続が切れるようになる。2 回続けて切れる。
        _time.Advance(TimeSpan.FromSeconds(1));
        _remote.SetFolderModified("100003", _time.GetUtcNow().UtcDateTime.AddSeconds(1));
        _remote.ListingEntries = entries => entries.Any(e => e.Name == "first.img") ? throw new SftpConnectionLostException("応答がありません") : entries;
        for (var i = 0; i < 2; i++)
        {
            await Assert.ThrowsAsync<SftpConnectionLostException>(() => Scan(rig));
            _time.Advance(TimeSpan.FromSeconds(5));
        }

        // 次の走査が 100003 に届くのが、間を空ける時間 (最長 10 分) より後になった (走査に長くかかる取得元・つなぎ直しに手間取った、など)。
        // 時間は来ているが、切れた後に、最後まで終わった走査がまだ無い。読まずに、この走査を最後まで終える
        // (時間だけで決めると、毎回読んでは切れ、走査が一度も最後まで終わらない)。
        _time.Advance(RemoteMonitor.FolderDropRetryLimit + TimeSpan.FromMinutes(1));
        Assert.Equal(0, await ScanCounting(rig, "100003"));
        Assert.Equal(1, rig.Tracker.GetCounts().Pending); // 中の取得待ちは、消えたとはみなさない

        // 最後まで終わった走査が 1 回あったので、次は、ほかのフォルダを読んだ後で読んでみる。
        _time.Advance(TimeSpan.FromSeconds(5));
        _remote.ClearListedPaths();
        await Assert.ThrowsAsync<SftpConnectionLostException>(() => Scan(rig));
        Assert.Equal(RootPath + "/100003", _remote.ListedPaths[^1]);
    }

    [Fact]
    public async Task 途中で終わった走査で_消えたのを見た_指定の日時より前のファイルは_省いた走査でも数えない()
    {
        var since = _time.GetUtcNow().UtcDateTime.AddHours(-1);
        _remote.Put("100001/a.img", FakeRemote.ContentFor("100001/a.img", 100), since.AddMinutes(10));
        _remote.Put("100001/old.img", FakeRemote.ContentFor("100001/old.img", 100), since.AddDays(-1));
        _remote.Put("100002/a.img", FakeRemote.ContentFor("100002/a.img", 100), since.AddMinutes(10));
        // 1 つずつ読むときの、切れたフォルダの数え方を確かめる (同時に読んでいた一覧の接続断は、どのフォルダにも数えない。ReadAheadTests)。
        var rig = await CreateAsync(Options() with { ModifiedSinceUtc = since, FolderReadAhead = 1 });
        await Fetch(rig, 2);
        await Settle(rig);
        Assert.Equal(1, rig.Tracker.GetCounts().OlderThanSince);

        // old.img が、サーバーから消える。その後の走査は、100001 の中を読んだ後、別の Run で接続が切れて、最後まで終わらない。
        _time.Advance(TimeSpan.FromSeconds(5));
        _remote.Remove("100001/old.img");
        _remote.Put("100002/drop.img", FakeRemote.ContentFor("100002/drop.img", 100), since.AddMinutes(10));
        _remote.SetFolderModified("100001", _time.GetUtcNow().UtcDateTime.AddSeconds(1));
        _remote.ListingEntries = entries => entries.Any(e => e.Name == "drop.img") ? throw new SftpConnectionLostException("応答がありません") : entries;
        for (var i = 0; i < 2; i++)
        {
            _remote.ClearListedPaths();
            await Assert.ThrowsAsync<SftpConnectionLostException>(() => Scan(rig));
            Assert.Equal(1, _remote.ListingsOf("100001"));
            _time.Advance(TimeSpan.FromSeconds(6));
        }

        // 次の走査は、100001 を省いて、最後まで終わる。消えた old.img を、「指定の日時より前のファイル」の数に戻さない。
        Assert.Equal(0, await ScanCounting(rig, "100001"));
        Assert.Equal(0, rig.Tracker.GetCounts().OlderThanSince);
    }

    [Fact]
    public async Task 途中で終わった走査で_消えたのを見た取得済みの名前は_省いた走査でも数えない()
    {
        _remote.Put("100001/a.img", 100);
        _remote.Put("100001/b.img", 100);
        _remote.Put("100002/a.img", 100);
        // 1 つずつ読むときの、切れたフォルダの数え方を確かめる (同時に読んでいた一覧の接続断は、どのフォルダにも数えない。ReadAheadTests)。
        var rig = await CreateAsync(Options() with { FolderReadAhead = 1 });
        await Fetch(rig, 3);
        await Settle(rig);
        Assert.Equal(3, rig.Metrics.LastScanMatched);

        // b.img が、サーバーから消える (フォルダの更新日時が変わる)。その後の走査は、100001 の中を読んだ後、別の Run で接続が切れて、
        // 最後まで終わらない (100001 は、更新日時の新しい方なので、先に読む)。
        _time.Advance(TimeSpan.FromSeconds(5));
        _remote.Remove("100001/b.img");
        _remote.Put("100002/drop.img", 100);
        _remote.SetFolderModified("100001", _time.GetUtcNow().UtcDateTime.AddSeconds(1));
        _remote.ListingEntries = entries => entries.Any(e => e.Name == "drop.img") ? throw new SftpConnectionLostException("応答がありません") : entries;
        for (var i = 0; i < 2; i++)
        {
            _remote.ClearListedPaths();
            await Assert.ThrowsAsync<SftpConnectionLostException>(() => Scan(rig));
            Assert.Equal(1, _remote.ListingsOf("100001"));
            _time.Advance(TimeSpan.FromSeconds(6));
        }

        // 次の走査は、100001 を省いて、最後まで終わる (100002 は、間を空ける)。消えた b.img を、「見えた」に戻さない
        // (数えるのは、100001/a.img と、読まなかった 100002 の下の a.img)。
        Assert.Equal(0, await ScanCounting(rig, "100001"));
        Assert.Equal(0, _remote.ListingsOf("100002"));
        Assert.Equal(1, rig.Metrics.LastScanMatched);
        Assert.Equal(2, rig.Tracker.GetCounts().RemoteCountAtLastScan);
        Assert.Equal(3, rig.Tracker.GetCounts().Completed);
    }

    [Fact]
    public async Task サーバーから消えた取得済みのファイルは_省いた走査でも数えない()
    {
        _remote.Put("100001/a.img", 100);
        _remote.Put("100001/b.img", 100);
        var rig = await CreateAsync();
        await Fetch(rig, 2);
        await Settle(rig);
        Assert.Equal(2, rig.Metrics.LastScanMatched);

        // b.img が、サーバーから消える (フォルダの更新日時が変わる)。取得済みの追跡は、消えても外さない。
        _time.Advance(TimeSpan.FromSeconds(5));
        _remote.Remove("100001/b.img");
        Assert.Equal(1, await ScanCounting(rig, "100001"));
        Assert.Equal(1, rig.Metrics.LastScanMatched);

        // 覚え直して、また省く。省いた走査でも、消えた名前は「見えた」に戻さない (件数が、走査ごとに増減しない)。
        await Settle(rig);
        for (var i = 0; i < 3; i++)
        {
            _time.Advance(TimeSpan.FromSeconds(5));
            Assert.Equal(0, await ScanCounting(rig, "100001"));
            Assert.Equal(1, rig.Metrics.LastScanMatched);
            Assert.Equal(1, rig.Tracker.GetCounts().RemoteCountAtLastScan);
            Assert.Equal(2, rig.Tracker.GetCounts().Completed);
        }
    }

    [Fact]
    public async Task サーバーから消えた取得済みのリンクのために_そのフォルダを読み続けない()
    {
        _remote.Put("100001/a.img", 100);
        _remote.PutLink("100001/link.img", FakeRemote.ContentFor("target", 50));
        var rig = await CreateAsync();
        await Fetch(rig, 2);

        // リンクが、サーバーから消える (確かめ直しの予定が、まだ残っているうちに)。
        _time.Advance(TimeSpan.FromSeconds(30));
        _remote.Remove("100001/link.img");
        Assert.Equal(1, await ScanCounting(rig, "100001"));

        // 落ち着けば、省く。消えたリンクを確かめに行かない (「確かめ直せないもの」に数えない)。
        _time.Advance(rig.Monitor.FolderSkip.Quiet + TimeSpan.FromSeconds(1));
        await Scan(rig);
        _time.Advance(TimeSpan.FromSeconds(5));
        await Scan(rig);
        for (var i = 0; i < 3; i++)
        {
            _time.Advance(TimeSpan.FromSeconds(30));
            Assert.Equal(0, await ScanCounting(rig, "100001"));
            Assert.Equal(0, rig.Tracker.UnverifiedCompletedLinks);
            Assert.Equal(1, rig.Metrics.LastScanMatched);
        }
    }

    [Fact]
    public async Task 更新日時が変わったのを見た後_読む前に接続が切れ_更新日時が元に戻っていても_読む()
    {
        var original = _time.GetUtcNow().UtcDateTime;
        _remote.Put("100001/a.img", 100);
        _remote.Put("100002/a.img", 100);
        var rig = await CreateAsync();
        await Fetch(rig, 2);
        await Settle(rig);
        Assert.Equal(2, rig.Monitor.SkippedFolders);

        // ファイルが増える (フォルダの更新日時が変わる)。親の一覧では見えたが、中を読む途中で接続が切れる。
        _time.Advance(TimeSpan.FromSeconds(5));
        _remote.Put("100001/b.img", 120);
        _remote.ListingEntries = entries => entries.Any(e => e.Name == "b.img") ? throw new SftpConnectionLostException("切れました") : entries;
        await Assert.ThrowsAsync<SftpConnectionLostException>(() => Scan(rig));

        // 失敗した走査では、省いたフォルダの下の追跡も、そのまま残る。
        Assert.Equal(2, rig.Tracker.GetCounts().Completed);

        // つなぎ直すまでの間に、フォルダの更新日時が元に戻る (日時を保つ写し直しなど)。前の覚えでは省かず、読んで取得する。
        _remote.ListingEntries = null;
        _remote.SetFolderModified("100001", original);
        _time.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(1, await ScanCounting(rig, "100001"));
        Assert.Equal(0, _remote.ListingsOf("100002"));
        await Fetch(rig, 3);
        AssertFetched("100001/b.img", 120);
    }

    [Fact]
    public async Task 取得元のフォルダが無くなって作り直されたら_前の覚えを引き継がない()
    {
        _remote.Put("100001/a.img", 100);
        var rig = await CreateAsync();
        await Fetch(rig, 1);
        await Settle(rig);
        Assert.Equal(1, rig.Monitor.SkippedFolders);

        _remote.DirectoryExists = false;
        _time.Advance(TimeSpan.FromSeconds(5));
        await Scan(rig);
        Assert.Equal(RemoteDirectoryState.Missing, rig.Monitor.DirectoryState);

        // 同じ名前・同じ更新日時のフォルダが戻っても、中を読む。
        _remote.DirectoryExists = true;
        _time.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(1, await ScanCounting(rig, "100001"));
    }

    [Fact]
    public async Task 親の一覧の後で増えたファイルは_次の走査が遅れても_更新日時を当てにできない証拠にしない()
    {
        _remote.Put("100001/a.img", 100);
        _remote.Put("100002/a.img", 100);
        var rig = await CreateAsync();
        await Fetch(rig, 2);
        await Settle(rig);

        // 順繰りの読み直しの走査で、親の一覧を返した後・100001 の中を読む前に、100001 にファイルが増える (ふつうの競合)。
        _time.Advance(rig.Monitor.FolderSkip.SweepPeriod);
        var added = false;
        _remote.ListingEntries = entries =>
        {
            if (!added && entries.Any(e => e.Name == "100001"))
            {
                added = true;
                _time.Advance(TimeSpan.FromSeconds(1));
                _remote.Put("100001/b.img", 120);
            }

            return entries;
        };
        Assert.Equal(1, await ScanCounting(rig, "100001"));
        Assert.True(added);

        // 次の走査は、3 分後 (つなぎ直しの待ち・PC のスリープなど)。親の一覧に新しい更新日時が出ているので、証拠にはしない。
        _time.Advance(rig.Monitor.FolderSkip.LagLimit + TimeSpan.FromMinutes(1));
        await Fetch(rig, 3);
        AssertFetched("100001/b.img", 120);
        Assert.False(_log.Contains("フォルダの更新日時が変わりませんでした"));
        await Settle(rig);
        Assert.Equal(2, rig.Monitor.SkippedFolders);
    }

    [Fact]
    public async Task 省くのをやめた走査に_順繰り待ちが残っていても_走査は最後まで終わる()
    {
        for (var i = 1; i <= 4; i++)
        {
            _remote.Put($"10000{i}/a.img", 100);
        }

        // 順繰りの読み直しの間隔を、見分けの猶予と同じ 2 分にする (やめる走査で、ほかのフォルダが読み直しの時期になるように)。
        var rig = await CreateAsync(tuning: Tuning with { SweepPeriod = TimeSpan.FromMinutes(2) });
        await Fetch(rig, 4);
        await Settle(rig);
        Assert.Equal(4, rig.Monitor.SkippedFolders);

        // 100001 に、フォルダの更新日時が変わらないままファイルが増える。順繰りの読み直しで見つけて取得する。
        _time.Advance(TimeSpan.FromMinutes(2));
        _remote.PutPreservingFolderTime("100001/b.img", 120);
        await Fetch(rig, 5);

        // 2 分後。100001 を読んだところで省くのをやめる。同じ走査に、読み直しの時期の来たフォルダが 3 個残っている
        // (一覧 1 回に 0.7 秒かかるので、時間の枠 1.25 秒の中で読めるのは 2 個)。
        _time.Advance(TimeSpan.FromMinutes(2));
        _remote.ListingEntries = entries =>
        {
            _time.Advance(TimeSpan.FromMilliseconds(700));
            return entries;
        };
        _remote.ClearListedPaths();
        await Scan(rig);
        Assert.True(_log.Contains("フォルダの更新日時が変わりませんでした"));
        Assert.Equal(4, _remote.ListedPaths.Count); // 親・100001・読み直しの 2 個
        Assert.Equal(1, rig.Monitor.SkippedFolders);
        Assert.Equal(5, rig.Tracker.GetCounts().Completed);
        Assert.Equal(5, rig.Metrics.LastScanMatched);

        // 次の走査からは、全部読む。
        _remote.ListingEntries = null;
        _time.Advance(TimeSpan.FromSeconds(5));
        _remote.ClearListedPaths();
        await Scan(rig);
        Assert.Equal(5, _remote.ListedPaths.Count);
        Assert.Equal(0, rig.Monitor.SkippedFolders);
    }

    [Fact]
    public async Task 順繰りの読み直しで接続が切れるフォルダは_次の走査では選び直さない()
    {
        _remote.Put("100001/only1.img", 100);
        _remote.Put("100002/a.img", 100);
        var rig = await CreateAsync();
        await Fetch(rig, 2);
        await Settle(rig);

        // 100001 は、中を読むと応答が返らず、接続が切れる (ストレージの一部の不調など)。
        _remote.ListingEntries = entries => entries.Any(e => e.Name == "only1.img") ? throw new SftpConnectionLostException("応答がありません") : entries;
        _time.Advance(rig.Monitor.FolderSkip.SweepPeriod);
        var failed = 0;
        for (var i = 0; i < 2; i++)
        {
            try
            {
                await Scan(rig);
            }
            catch (SftpConnectionLostException)
            {
                failed++;
            }
        }

        // 切れるのは 1 回だけ。読もうとしたことを覚えているので、次の走査では選び直さず、走査は最後まで終わる。
        Assert.Equal(1, failed);
        _time.Advance(TimeSpan.FromSeconds(5));
        _remote.Put("100003/a.img", 100);
        _remote.ClearListedPaths();
        await Fetch(rig, 3); // 新しい Run の取得は止まらない
        Assert.Equal(0, _remote.ListingsOf("100001"));
        AssertFetched("100003/a.img", 100);
    }

    [Fact]
    public async Task 順繰りの読み直しで続けて接続が切れる_変わっていないフォルダは_読めるまで読めないフォルダに数える()
    {
        // 変わっていないので省いているフォルダが、順繰りの読み直しのたびに接続を切る。読もうとした時刻が新しいので、次の読み直しまで省かれる。
        // 数えないと、中を読めないまま、小窓が緑に戻る (codex2 m2 A)。1 回切れただけなら、偶然の切断とみて数えない。
        _remote.Put("100001/only1.img", 100);
        _remote.Put("100002/a.img", 100);
        var rig = await CreateAsync();
        await Fetch(rig, 2);
        await Settle(rig);
        Assert.Equal(0, rig.Monitor.UnreadableFolders);

        var hang = true;
        _remote.ListingEntries = entries => hang && entries.Any(e => e.Name == "only1.img") ? throw new SftpConnectionLostException("応答がありません") : entries;
        Assert.Equal(1, await ScansCountingDrops(rig, rig.Monitor.FolderSkip.SweepPeriod));
        Assert.Equal(0, rig.Monitor.UnreadableFolders);

        // 次の読み直しでも切れる。その後の走査では、省いている間も数える。
        Assert.Equal(1, await ScansCountingDrops(rig, rig.Monitor.FolderSkip.SweepPeriod));
        Assert.True(_log.Contains("続けて接続が切れました"));
        for (var i = 0; i < 2; i++)
        {
            _time.Advance(TimeSpan.FromSeconds(5));
            _remote.ClearListedPaths();
            await Scan(rig);
            Assert.Equal(0, _remote.ListingsOf("100001"));
            Assert.Equal((1, "100001"), (rig.Monitor.UnreadableFolders, rig.Monitor.UnreadableFolderExample));
        }

        // 読めるようになれば、次の読み直しで読めて、数から外れる。
        hang = false;
        _time.Advance(rig.Monitor.FolderSkip.SweepPeriod);
        _remote.ClearListedPaths();
        await Scan(rig);
        Assert.Equal(1, _remote.ListingsOf("100001"));
        Assert.Equal((0, (string?)null), (rig.Monitor.UnreadableFolders, rig.Monitor.UnreadableFolderExample));
    }

    [Fact]
    public async Task 親のフォルダが読めなくなっても_続けて接続が切れた子のフォルダは_間を空けたまま数え続ける()
    {
        // 実験のフォルダ A の下の Run のフォルダ A/100001 が、順繰りの読み直しのたびに接続を切る (2 回で間を空ける)。その後、A が読めなくなる。
        // A/100001 が見えないからといって切れた記録を捨てると、間を空けるのが外れ、その下へ個別の問い合わせが出て、また切れる (codex2 m3 B)。
        _remote.Put("A/100001/only1.img", 100);
        _remote.Put("A/100002/a.img", 100);
        var rig = await CreateAsync();
        await Fetch(rig, 2);
        await Settle(rig);

        var hang = true;
        _remote.ListingEntries = entries => hang && entries.Any(e => e.Name == "only1.img") ? throw new SftpConnectionLostException("応答がありません") : entries;
        Assert.Equal(1, await ScansCountingDrops(rig, rig.Monitor.FolderSkip.SweepPeriod));
        Assert.Equal(1, await ScansCountingDrops(rig, rig.Monitor.FolderSkip.SweepPeriod));
        Assert.Equal(["A/100001"], rig.Tracker.HeldFolders);

        _remote.SetFolderUnreadable("A", true);
        _time.Advance(TimeSpan.FromSeconds(5));
        await Scan(rig);
        Assert.Equal(["A/100001"], rig.Tracker.HeldFolders);
        Assert.Equal(2, rig.Monitor.UnreadableFolders); // A と、間を空けている A/100001

        // A を読めるようになり、A/100001 も読めるようになれば、外れる。
        _remote.SetFolderUnreadable("A", false);
        hang = false;
        _time.Advance(rig.Monitor.FolderSkip.SweepPeriod);
        await Scan(rig);
        Assert.Empty(rig.Tracker.HeldFolders);
        Assert.Equal(0, rig.Monitor.UnreadableFolders);
    }

    /// <summary>時間を進めて、走査を 2 回 (1 回目で接続が切れても続けて) 行い、接続の切れた回数を返す。</summary>
    private async Task<int> ScansCountingDrops(Rig rig, TimeSpan advance)
    {
        _time.Advance(advance);
        var failed = 0;
        for (var i = 0; i < 2; i++)
        {
            try
            {
                await Scan(rig);
            }
            catch (SftpConnectionLostException)
            {
                failed++;
            }
        }

        return failed;
    }

    [Fact]
    public async Task 指定した日時より前のファイルのあるフォルダを省いても_数は変わらない()
    {
        var since = _time.GetUtcNow().UtcDateTime.AddHours(-1);
        _remote.Put("100001/old.img", FakeRemote.ContentFor("100001/old.img", 100), since.AddDays(-1));
        _remote.Put("100002/new.img", FakeRemote.ContentFor("100002/new.img", 100), since.AddMinutes(10));
        var rig = await CreateAsync(Options() with { ModifiedSinceUtc = since });
        await Fetch(rig, 1);
        await Settle(rig);
        Assert.Equal(2, rig.Monitor.SkippedFolders);

        for (var i = 0; i < 3; i++)
        {
            _time.Advance(TimeSpan.FromSeconds(5));
            Assert.Equal(0, await ScanCounting(rig, "100001"));
            var counts = rig.Tracker.GetCounts();
            Assert.Equal(1, counts.OlderThanSince);
            Assert.Equal(1, counts.Completed);
            Assert.Equal(2, rig.Metrics.LastScanMatched);
        }
    }

    [Fact]
    public async Task 読めなくなったフォルダは_覚えを捨て_読めるようになったら読み直す()
    {
        _remote.Put("100001/a.img", 100);
        var rig = await CreateAsync();
        await Fetch(rig, 1);
        await Settle(rig);

        // 順繰りの読み直しのときに、読めなかった。
        _remote.SetFolderUnreadable("100001", true);
        _time.Advance(rig.Monitor.FolderSkip.SweepPeriod);
        Assert.Equal(1, await ScanCounting(rig, "100001"));
        Assert.True(_log.Contains("読めませんでした"));
        Assert.Equal(1, rig.Tracker.GetCounts().Completed);

        // 読めない間は、毎回試す (覚えを捨てたので、省かない)。
        _time.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(1, await ScanCounting(rig, "100001"));

        // 読めるようになったら読み、覚え直してから (更新日時を見てから 5 秒以上後の読み取りで)、また省く。
        _remote.SetFolderUnreadable("100001", false);
        _time.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(1, await ScanCounting(rig, "100001"));
        Assert.True(_log.Contains("読めるようになりました"));
        _time.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(1, await ScanCounting(rig, "100001"));
        _time.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(0, await ScanCounting(rig, "100001"));
    }

    [Fact]
    public async Task 種別を返さないサーバーでは_省かない()
    {
        _remote.FolderKind = RemoteEntryKind.Unknown;
        _remote.Put("100001/a.img", 100);
        var rig = await CreateAsync(Options() with { FilePattern = "*.img" });
        await Fetch(rig, 1);
        await Settle(rig);

        for (var i = 0; i < 3; i++)
        {
            _time.Advance(TimeSpan.FromSeconds(5));
            Assert.Equal(1, await ScanCounting(rig, "100001"));
            Assert.Equal(0, rig.Monitor.SkippedFolders);
        }
    }

    [Fact]
    public async Task 更新日時を返さないサーバーでは_省かない()
    {
        _remote.Put("100001/a.img", 100);
        _remote.SetFolderModified("100001", DateTime.MinValue);
        var rig = await CreateAsync();
        await Fetch(rig, 1);
        await Settle(rig);

        for (var i = 0; i < 3; i++)
        {
            _time.Advance(TimeSpan.FromSeconds(5));
            Assert.Equal(1, await ScanCounting(rig, "100001"));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task 一覧取得を高速化しない設定では_省かない(bool sequential)
    {
        _remote.Put("100001/a.img", 100);
        var options = sequential ? Options() with { ListPipelineDepth = 1 } : Options() with { SkipUnchangedFolders = false };
        var rig = await CreateAsync(options);
        await Fetch(rig, 1);
        await Settle(rig);

        for (var i = 0; i < 3; i++)
        {
            _time.Advance(TimeSpan.FromSeconds(5));
            Assert.Equal(1, await ScanCounting(rig, "100001"));
            Assert.Equal(0, rig.Monitor.SkippedFolders);
        }
    }

    [Fact]
    public async Task サブフォルダのあるフォルダは毎回読み_その下の変わっていないフォルダは省く()
    {
        _remote.Put("groupA/100001/a.img", 100);
        _remote.Put("groupA/100002/a.img", 100);
        _remote.Put("groupB/100003/a.img", 100);
        var rig = await CreateAsync();
        await Fetch(rig, 3);
        await Settle(rig);

        _time.Advance(TimeSpan.FromSeconds(5));
        _remote.ClearListedPaths();
        await Scan(rig);
        Assert.Equal(1, _remote.ListingsOf("groupA"));
        Assert.Equal(1, _remote.ListingsOf("groupB"));
        Assert.Equal(0, _remote.ListingsOf("groupA/100001"));
        Assert.Equal(0, _remote.ListingsOf("groupA/100002"));
        Assert.Equal(0, _remote.ListingsOf("groupB/100003"));
        Assert.Equal(3, rig.Monitor.SkippedFolders);

        // 下の階層に新しい Run のフォルダができれば、見つけて取得する。
        _time.Advance(TimeSpan.FromSeconds(5));
        _remote.Put("groupB/100004/a.img", 110);
        await Fetch(rig, 4);
        AssertFetched("groupB/100004/a.img", 110);
    }

    [Fact]
    public async Task 空のフォルダも保存先に作り_その後は省く()
    {
        _remote.PutFolder("100001");
        _remote.Put("100002/a.img", 100);
        var rig = await CreateAsync();
        await Fetch(rig, 1);
        Assert.True(Directory.Exists(Local("100001")));
        await Settle(rig);

        _time.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(0, await ScanCounting(rig, "100001"));
        Assert.Equal(2, rig.Monitor.SkippedFolders);

        // 空だったフォルダにファイルができれば、読んで取得する。
        _time.Advance(TimeSpan.FromSeconds(5));
        _remote.Put("100001/a.img", 140);
        await Fetch(rig, 2);
        AssertFetched("100001/a.img", 140);
    }

    [Fact]
    public async Task 対象外のリンクのあるフォルダは_省かない()
    {
        // リンクを取得しない設定。フォルダの中のリンクは、数えて知らせるだけ。そのフォルダは、これまでどおり毎回読む。
        _remote.Put("100001/a.img", 100);
        _remote.PutLink("100001/link.img", FakeRemote.ContentFor("target", 50));
        var rig = await CreateAsync(Options() with { FollowSymlinks = false });
        await Fetch(rig, 1);
        await Settle(rig);

        for (var i = 0; i < 3; i++)
        {
            _time.Advance(TimeSpan.FromSeconds(5));
            Assert.Equal(1, await ScanCounting(rig, "100001"));
            Assert.Equal(1, rig.Monitor.SkippedSymlinks);
        }
    }

    [Theory]
    [InlineData(false, 0)] // フォルダへのリンクをたどらない (既定): 取得も中へ入りもしないリンクなので、省く判断に入れない
    [InlineData(true, 1)]  // たどる設定: フォルダを指すリンクかもしれないので、これまでどおり毎回読む
    public async Task 取得しないファイルの名前に合うリンクだけでは_省くのをやめない(bool folderLinks, int listings)
    {
        _remote.Put("100001/a.img", 100);
        _remote.PutLink("100001/log.tmp", FakeRemote.ContentFor("target", 50));
        var rig = await CreateAsync(Options() with { ExcludePattern = "*.tmp", FollowFolderSymlinks = folderLinks });
        await Fetch(rig, 1);
        await Settle(rig);

        for (var i = 0; i < 3; i++)
        {
            _time.Advance(TimeSpan.FromSeconds(5));
            Assert.Equal(listings, await ScanCounting(rig, "100001"));
        }

        Assert.Equal(1, rig.Tracker.GetCounts().Tracked);
        Assert.Equal(0, rig.Monitor.SkippedSymlinks);
        Assert.False(File.Exists(Local("100001/log.tmp")));
    }

    [Fact]
    public async Task 取得済みのリンクだけのフォルダは省き_リンクの先が変わったら気付く()
    {
        _remote.PutLink("100001/link.img", FakeRemote.ContentFor("target", 50));
        _remote.Put("100002/a.img", 100);
        var rig = await CreateAsync();
        await Fetch(rig, 2);

        // 取得してから日の浅いリンクは、間隔を広げながら確かめ直す (最後は 10 分後)。その間は、フォルダも毎回読む。
        for (var i = 0; i < 24; i++)
        {
            _time.Advance(TimeSpan.FromSeconds(30));
            var read = await ScanCounting(rig, "100001");
            if (i < 10)
            {
                Assert.Equal(1, read);
            }
        }

        _time.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(0, await ScanCounting(rig, "100001"));
        Assert.Equal(2, rig.Monitor.SkippedFolders);
        Assert.Equal(1, rig.Monitor.Symlinks);
        Assert.Equal(2, rig.Metrics.LastScanMatched);

        // リンクの先が変わる (フォルダの更新日時は変わらない)。フォルダの中は読まないが、リンクの先の確かめ直しで気付く。
        _remote.PutLink("100001/link.img", FakeRemote.ContentFor("target2", 70));
        _time.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(0, await ScanCounting(rig, "100001"));
        Assert.Equal(1, rig.Tracker.GetCounts().ChangedAfterCompletion);
    }

    [Fact]
    public async Task つなぎ直しても_覚えは残る()
    {
        _remote.Put("100001/a.img", 100);
        var rig = await CreateAsync();
        await Fetch(rig, 1);
        await Settle(rig);

        var session = _remote.Create(rig.Options.Connection);
        await session.ConnectAsync(default);
        _time.Advance(TimeSpan.FromSeconds(5));
        _remote.ClearListedPaths();
        await rig.Monitor.ScanOnceAsync(session, default);
        Assert.Equal(0, _remote.ListingsOf("100001"));
        Assert.Equal(1, rig.Monitor.SkippedFolders);
    }

    [Fact]
    public async Task 消えたフォルダが同じ名前で作り直されたら_読む()
    {
        _remote.Put("100001/a.img", 100);
        _remote.Put("100002/a.img", 100);
        var rig = await CreateAsync();
        await Fetch(rig, 2);
        await Settle(rig);

        _time.Advance(TimeSpan.FromSeconds(5));
        _remote.Remove("100001/a.img"); // フォルダごと無くなる
        await Scan(rig);
        _time.Advance(TimeSpan.FromSeconds(5));
        _remote.Put("100001/b.img", 100);
        Assert.Equal(1, await ScanCounting(rig, "100001"));
        Assert.Equal(0, _remote.ListingsOf("100002"));
        await Fetch(rig, 3);
        AssertFetched("100001/b.img", 100);
    }

    [Fact]
    public async Task 監視を始めた直後は_更新日時の新しいフォルダから読む()
    {
        // Run の番号は増えていくので、名前順に読むと、いま測っている Run が最後になる。
        _remote.Put("100001/a.img", 100);
        _time.Advance(TimeSpan.FromSeconds(10));
        _remote.Put("100002/a.img", 100);
        _time.Advance(TimeSpan.FromSeconds(10));
        _remote.Put("100003/a.img", 100);
        var rig = await CreateAsync();
        await Scan(rig);
        Assert.Equal([RootPath, RootPath + "/100003", RootPath + "/100002", RootPath + "/100001"], _remote.ListedPaths);
    }

    [Fact]
    public async Task 指定した日時より前のファイルが後から更新されたら_順繰りの読み直しで気付いて取得する()
    {
        // 弱くなった点 (受け入れ済み): 同じ名前のままの更新ではフォルダの更新日時が変わらないので、気付くのは順繰りの読み直しの後。
        var since = _time.GetUtcNow().UtcDateTime.AddHours(-1);
        _remote.Put("100001/old.img", FakeRemote.ContentFor("100001/old.img", 100), since.AddDays(-1));
        _remote.Put("100002/new.img", FakeRemote.ContentFor("100002/new.img", 100), since.AddMinutes(10));
        var rig = await CreateAsync(Options() with { ModifiedSinceUtc = since });
        await Fetch(rig, 1);
        await Settle(rig);
        Assert.Equal(2, rig.Monitor.SkippedFolders);

        _time.Advance(TimeSpan.FromSeconds(5));
        _remote.Put("100001/old.img", FakeRemote.ContentFor("100001/old.img", 120), _time.GetUtcNow().UtcDateTime);
        Assert.Equal(0, await ScanCounting(rig, "100001"));
        Assert.Equal(1, rig.Tracker.GetCounts().OlderThanSince);

        _time.Advance(rig.Monitor.FolderSkip.SweepPeriod);
        Assert.Equal(1, await ScanCounting(rig, "100001"));
        await Fetch(rig, 2);
        AssertFetched("100001/old.img", 120);
    }

    [Fact]
    public async Task 内容の読み直しが済むまでのフォルダは_毎回読む()
    {
        // 取得した後の内容の読み直し (10 秒後と 60 秒後) を使う。「取得してからしばらく」は 5 秒に縮め、読み直しの予定だけが効く形にする。
        _remote.Put("100001/a.img", 100);
        var options = Options() with { ContentRecheckDelays = [TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(60)] };
        var rig = await CreateAsync(options, Tuning with { Quiet = TimeSpan.FromSeconds(5) });
        await Fetch(rig, 1);

        for (var i = 0; i < 5; i++)
        {
            _time.Advance(TimeSpan.FromSeconds(10));
            Assert.Equal(1, await ScanCounting(rig, "100001")); // 取得から 50 秒まで。読み直しが残っているので、毎回読む
        }

        // 60 秒後の読み直しが済めば、省く。
        var skipped = false;
        for (var i = 0; i < 6 && !skipped; i++)
        {
            _time.Advance(TimeSpan.FromSeconds(10));
            skipped = await ScanCounting(rig, "100001") == 0;
        }

        Assert.True(skipped, "内容の読み直しが済んだ後は、省く");
    }

    [Fact]
    public async Task 順繰りの読み直しで気付いた書き換えを_自動で取り直し_済めばまた省く()
    {
        _remote.Put("100001/a.img", 100);
        _remote.Put("100002/a.img", 100);
        var rig = await CreateAsync(Options() with { AutoRefetchChanged = true });
        await Fetch(rig, 2);
        await Settle(rig);

        // 同じ名前のまま書き換える (フォルダの更新日時は変わらない)。順繰りの読み直しで気付く。
        _time.Advance(TimeSpan.FromSeconds(5));
        _remote.Put("100001/a.img", 150);
        _time.Advance(rig.Monitor.FolderSkip.SweepPeriod);
        Assert.Equal(1, await ScanCounting(rig, "100001"));

        // 気付いた後は、取り直しが済むまで、そのフォルダを毎回読む (安定待ち → 転送)。
        var path = Local("100001/a.img");
        for (var i = 0; i < 12 && new FileInfo(path).Length != 150; i++)
        {
            _time.Advance(rig.Tracker.CurrentStabilityInterval + TimeSpan.FromSeconds(1));
            Assert.Equal(1, await ScanCounting(rig, "100001"));
            if (rig.Tracker.GetCounts().Queued > 0)
            {
                await Download(rig, 2);
            }
        }

        AssertFetched("100001/a.img", 150);

        // 落ち着けば、また省く。
        await Settle(rig);
        _time.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(0, await ScanCounting(rig, "100001"));
        Assert.Equal(2, rig.Monitor.SkippedFolders);
    }

    [Fact]
    public async Task 順繰りの読み直しの時間は_新しい画像の発見が遅れるかの判定に入れない()
    {
        for (var i = 1; i <= 6; i++)
        {
            _remote.Put($"10000{i}/a.img", 100);
        }

        // 順繰りの読み直しが、毎回の走査で時間の枠を使い切る形にする (読み直しの間隔 10 秒、フォルダの一覧 1 回に 0.7 秒)。
        var rig = await CreateAsync(tuning: Tuning with { SweepPeriod = TimeSpan.FromSeconds(10) });
        _remote.ListingEntries = entries =>
        {
            if (entries.Any(e => e.Name.EndsWith(".img", StringComparison.Ordinal)))
            {
                _time.Advance(TimeSpan.FromMilliseconds(700));
            }

            return entries;
        };

        // 取得が済むまでは、全部のフォルダを読む (一覧に 4.2 秒)。「サーバーのフォルダの確認に時間がかかっている」と判定される。
        await Fetch(rig, 6);
        Assert.Equal(FastDiscoveryMode.SlowWithoutShortcut, rig.Monitor.FastDiscoveryStatus.Mode);

        // 省き始めた後。毎回、順繰りの読み直しに 1.4 秒使うが、読むと決めたフォルダは無く、新しい画像の発見は遅れない。
        // 判定は「速くなった」に戻る (1 秒未満が 10 回続く)。
        _time.Advance(rig.Monitor.FolderSkip.Quiet + TimeSpan.FromSeconds(1));
        var rotated = 0;
        for (var i = 0; i < 14; i++)
        {
            _time.Advance(TimeSpan.FromSeconds(5));
            _remote.ClearListedPaths();
            await Scan(rig);
            rotated += _remote.ListedPaths.Count - 1;
        }

        Assert.True(rotated >= 20, $"順繰りの読み直しが、ほぼ毎回動いている (読んだ数 {rotated})");
        Assert.Equal(FastDiscoveryMode.Off, rig.Monitor.FastDiscoveryStatus.Mode);
    }

    [Fact]
    public async Task フォルダが多すぎるときは_更新日時の古いものから外し_残りは省いたまま_外したフォルダの取得待ちを残す()
    {
        // 古い順に 100001・100002 (取得済みにする)・100003 (未完成として待ち続ける)。
        _remote.Put("100001/a.img", 100);
        _time.Advance(TimeSpan.FromSeconds(10));
        _remote.Put("100002/a.img", 100);
        _time.Advance(TimeSpan.FromSeconds(10));
        _remote.Put("100003/x.img", 0);
        var rig = await CreateAsync();
        rig.Monitor.FolderLimit = 3;
        await Fetch(rig, 2);
        await Settle(rig);

        // 上限ちょうど。省く (取得待ちのある 100003 は、毎回読む)。
        _time.Advance(TimeSpan.FromSeconds(5));
        _remote.ClearListedPaths();
        await Scan(rig);
        Assert.Equal(2, rig.Monitor.SkippedFolders);
        Assert.Equal(1, _remote.ListingsOf("100003"));
        Assert.False(_log.Contains("サブフォルダが多すぎる"));
        Assert.Equal(0, rig.Monitor.UnreadableFolders);

        // 新しい Run 100004 ができ、上限を超える。いちばん古い 100001 に入らない (0.3.5 までは、名前順の最後を外し、省かずに全部読んでいた)。
        // 残りは、これまでどおり省く・新しい順に読む。
        _time.Advance(TimeSpan.FromSeconds(5));
        _remote.Put("100004/a.img", 100);
        for (var i = 0; i < 3; i++)
        {
            _remote.ClearListedPaths();
            await Scan(rig);
            Assert.Equal([RootPath, RootPath + "/100004", RootPath + "/100003"], _remote.ListedPaths);
            Assert.Equal(1, rig.Monitor.SkippedFolders); // 100002

            // 入らなかったフォルダの下の取得済み (100001/a.img) は、消えたとはみなさない。取得待ちは、未完成の 100003/x.img と、新しい 100004/a.img。
            Assert.Equal(2, rig.Tracker.GetCounts().Completed);
            Assert.True(rig.Tracker.IsTracked("100001/a.img"));

            // 入らなかったフォルダは、読めないフォルダとして小窓に出し続ける (ログの警告は 1 回だけ。codex2 m2 B)。
            Assert.Equal((1, "100001"), (rig.Monitor.UnreadableFolders, rig.Monitor.UnreadableFolderExample));
            Assert.StartsWith("100001: サブフォルダが多すぎるので (3 個まで)", rig.Monitor.UnreadableFolderReasons[0], StringComparison.Ordinal);
            _time.Advance(TimeSpan.FromSeconds(5));
        }

        Assert.Equal(1, _log.Entries.Count(e => e.Level == LogLevel.Warning && e.Message.Contains("サブフォルダが多すぎるため (3 個まで)、1 個のフォルダの中を見ていません (更新日時の古いものから外しています。例: ", StringComparison.Ordinal)));
        await Fetch(rig, 3);
        Assert.Equal(1, rig.Tracker.GetCounts().Pending);

        // 上限に収まれば、外していたフォルダも読み、覚え直して、また省く。
        _remote.Remove("100004/a.img");
        _time.Advance(TimeSpan.FromSeconds(5));
        _remote.ClearListedPaths();
        await Scan(rig);
        Assert.Equal(1, _remote.ListingsOf("100001"));
        Assert.Equal(0, rig.Monitor.UnreadableFolders);
        await Settle(rig);
        _time.Advance(TimeSpan.FromSeconds(5));
        _remote.ClearListedPaths();
        await Scan(rig);
        Assert.Equal(0, _remote.ListingsOf("100001"));
        Assert.Equal(0, _remote.ListingsOf("100002"));
        Assert.Equal(1, _remote.ListingsOf("100003"));
        Assert.Equal(2, rig.Monitor.SkippedFolders);
        Assert.Equal(1, rig.Tracker.GetCounts().Pending);
        Assert.Equal(0, rig.Monitor.UnreadableFolders);
    }

    [Fact]
    public async Task 階層が深すぎるフォルダは_読めないフォルダに数え_理由は数の上限と別にログに出す()
    {
        // 階層の上限 (32 階層) より下のフォルダには入らない。中を読んでいないので、読めないフォルダとして小窓に出し続ける (緑にしない)。
        // 数の上限の警告を先に出していても、階層の上限の理由は別にログに出す (小窓は、理由をログで見るよう案内するので)。
        var deep = string.Join("/", Enumerable.Repeat("d", RemoteFolders.MaxDepth + 1)); // 33 階層目のフォルダ (入らない)
        var shallow = deep[..deep.LastIndexOf('/')]; // 32 階層目のフォルダ (ここまでは入る)
        _remote.Put("100001/a.img", 100);
        _remote.Put("100002/a.img", 100);
        _remote.Put(shallow + "/b.img", 100);
        _remote.Put(deep + "/c.img", 100);
        var rig = await CreateAsync();

        // 先に数の上限に当たり、その警告を出しておく。
        rig.Monitor.FolderLimit = 1;
        await Scan(rig);
        Assert.Equal(1, _log.Entries.Count(e => e.Message.Contains("サブフォルダが多すぎる", StringComparison.Ordinal)));
        Assert.False(_log.Contains("階層が深すぎる"));

        rig.Monitor.FolderLimit = 100;
        await Fetch(rig, 3);
        Assert.False(rig.Tracker.IsTracked(deep + "/c.img"));
        Assert.Equal((1, deep), (rig.Monitor.UnreadableFolders, rig.Monitor.UnreadableFolderExample));
        Assert.Equal([$"{deep}: 階層が深すぎるので (32 階層まで)、中を見ていません (取得元のフォルダを見直してください)"], rig.Monitor.UnreadableFolderReasons);
        Assert.Equal(1, _log.Entries.Count(e => e.Level == LogLevel.Warning && e.Message.Contains("階層が深すぎる", StringComparison.Ordinal)));

        // 深いフォルダが無くなれば、数から外れる。
        _remote.Remove(deep + "/c.img");
        _time.Advance(TimeSpan.FromSeconds(5));
        await Scan(rig);
        Assert.Equal((0, (string?)null), (rig.Monitor.UnreadableFolders, rig.Monitor.UnreadableFolderExample));
        Assert.Empty(rig.Monitor.UnreadableFolderReasons);
        Assert.Equal(1, _log.Entries.Count(e => e.Message.Contains("階層が深すぎる", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task フォルダが多すぎて_読み直し待ちのフォルダに入れなくても_その下の追跡は残る()
    {
        for (var i = 1; i <= 3; i++)
        {
            _remote.Put($"10000{i}/a.img", 100);
        }

        var rig = await CreateAsync();
        rig.Monitor.FolderLimit = 4;
        await Fetch(rig, 3);
        await Settle(rig);
        Assert.Equal(3, rig.Monitor.SkippedFolders);

        // 3 個とも読み直しの時期。そこへ新しい Run が 2 個増える: 合計 5 個で上限 (4 個) を超えるので、いちばん古い 1 個に入らない
        // (同じ日時なら、名前の小さい方を古いとみなす)。新しい Run は 2 個とも読む。
        _time.Advance(rig.Monitor.FolderSkip.SweepPeriod);
        _remote.Put("100004/a.img", 100);
        _remote.Put("100005/a.img", 100);
        _remote.ClearListedPaths();
        await Scan(rig);
        Assert.Equal(0, _remote.ListingsOf("100001"));
        Assert.Equal(1, _remote.ListingsOf("100004"));
        Assert.Equal(1, _remote.ListingsOf("100005"));
        Assert.Equal((1, "100001"), (rig.Monitor.UnreadableFolders, rig.Monitor.UnreadableFolderExample));

        // 入らなかったフォルダの下の取得済みは、消えたとはみなさない。
        Assert.True(rig.Tracker.IsTracked("100001/a.img"));
        Assert.Equal(3, rig.Tracker.GetCounts().Completed);
        Assert.Equal(2, rig.Tracker.GetCounts().Pending);
    }

    [Fact]
    public async Task フォルダが多すぎる取得元が2段のときは_更新日時の新しい親の下を先に読み_古いRunから外す()
    {
        // 実験のフォルダ A・B の下に、Run のフォルダが 2 個ずつ。上限は 5 個 (A・B と、Run 3 個まで)。
        _remote.Put("A/100001/a.img", 100);
        _remote.Put("A/100002/a.img", 100);
        _time.Advance(TimeSpan.FromSeconds(10));
        _remote.Put("B/100003/a.img", 100);
        _remote.Put("B/100004/a.img", 100);
        var rig = await CreateAsync();
        rig.Monitor.FolderLimit = 5;

        // B の方が新しい。B の下を先に読み、A の下の古い方 (同じ日時なので、名前の小さい A/100001) に入らない。
        for (var i = 0; i < 2; i++)
        {
            _remote.ClearListedPaths();
            await Scan(rig);
            Assert.Equal(1, _remote.ListingsOf("B/100003"));
            Assert.Equal(1, _remote.ListingsOf("B/100004"));
            Assert.Equal(0, _remote.ListingsOf("A/100001"));
            Assert.Equal(1, _remote.ListingsOf("A/100002"));
            Assert.Equal((1, "A/100001"), (rig.Monitor.UnreadableFolders, rig.Monitor.UnreadableFolderExample));
            _time.Advance(TimeSpan.FromSeconds(5));
        }

        // A が新しくなる (いま測っている実験が A に移った)。今度は A の下を先に読み、B の下の古い方 (B/100003) に入らない。
        _remote.SetFolderModified("A", _time.GetUtcNow().UtcDateTime);
        _remote.ClearListedPaths();
        await Scan(rig);
        Assert.Equal(1, _remote.ListingsOf("A/100001"));
        Assert.Equal(1, _remote.ListingsOf("A/100002"));
        Assert.Equal(0, _remote.ListingsOf("B/100003"));
        Assert.Equal(1, _remote.ListingsOf("B/100004"));
        Assert.Equal((1, "B/100003"), (rig.Monitor.UnreadableFolders, rig.Monitor.UnreadableFolderExample));
    }

    [Fact]
    public async Task フォルダが多すぎて外すときも_一覧に同じ名前が2回出たフォルダは_1つに数える()
    {
        // 同じ名前を 2 回返す機器がある。上限は 2 個で、フォルダは 2 個 (上限ちょうど)。古い方の名前が一覧に 2 回出ても、2 個とも読む
        // (名前ごとに数えないと、上限を超えるとみなし、2 回目を外すときに、残すはずの 1 回目まで外していた。codex2 f3 A)。
        _remote.Put("100001/a.img", 100);
        _time.Advance(TimeSpan.FromSeconds(10));
        _remote.Put("100002/a.img", 100);
        _remote.ListingEntries = entries => entries.Concat(entries.Where(static e => e.Name == "100001").ToList());
        var rig = await CreateAsync();
        rig.Monitor.FolderLimit = 2;
        await Scan(rig);
        Assert.True(_remote.ListingsOf("100001") >= 1);
        Assert.Equal(1, _remote.ListingsOf("100002"));
        Assert.Equal(2, rig.Tracker.GetCounts().Pending);
        Assert.False(_log.Contains("サブフォルダが多すぎる"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task フォルダが多すぎて外すときも_同じ名前が日時の無い行と日時のある行の2回出たら_新しい日時で決める(bool dateOnFolderRow)
    {
        // 上限は 2 個で、フォルダは 3 個。いちばん新しい 100003 は、一覧に種別が無かったので、確かめてフォルダと覚えた。その後、一覧が 100003 を
        // 「種別の無い行」と「フォルダの行」の 2 回返し、片方には日時が無い。日時の無い方を使うと、いちばん古いとみなして外し、新しい画像を
        // 取得しなかった (日時がフォルダの行にあるとき codex2 f5 A、種別の無い行にあるとき f6 A)。
        _remote.Put("100001/a.img", 100);
        _time.Advance(TimeSpan.FromSeconds(10));
        _remote.Put("100002/a.img", 100);
        _time.Advance(TimeSpan.FromSeconds(10));
        _remote.Put("100003/a.img", 100);
        var twice = false;
        _remote.ListingEntries = entries => entries.SelectMany(e => e.Name != "100003" ? [e]
            : twice && dateOnFolderRow ? new[] { e with { Kind = RemoteEntryKind.Unknown, LastWriteTimeUtc = DateTime.UnixEpoch }, e }
            : twice ? new[] { e with { Kind = RemoteEntryKind.Unknown }, e with { LastWriteTimeUtc = DateTime.UnixEpoch } }
            : [e with { Kind = RemoteEntryKind.Unknown }]).ToList();
        var rig = await CreateAsync(Options() with { FilePattern = "*.img" });
        await Scan(rig);
        Assert.True(rig.Tracker.IsTracked("100003/a.img"));

        twice = true;
        _remote.Put("100003/b.img", 100);
        rig.Monitor.FolderLimit = 2;
        await Scan(rig);
        Assert.True(rig.Tracker.IsTracked("100003/b.img"));
        Assert.True(_log.Contains("/100001)"), "外すのは、いちばん古い 100001");
    }

    [Fact]
    public async Task 一覧に同じ名前が食い違う行で2回出るフォルダは_省かずに読み_片方の行だけの変化も見逃さない()
    {
        // 同じ名前を 2 回返す機器で、種別の無い行の日時だけが中の変化で進み、フォルダの行の日時は前のまま。フォルダの行の日時で省くと、
        // 新しいファイルに、順繰りの読み直しまで気付かなかった (codex2 f6 B)。食い違う行のフォルダは、省かずに毎回読む。
        _remote.Put("100001/a.img", 100);
        _remote.Put("100002/a.img", 100);
        var frozen = _time.GetUtcNow().UtcDateTime;
        _remote.ListingEntries = entries => entries.SelectMany(e => e.Name != "100001" ? [e]
            : new[] { e with { Kind = RemoteEntryKind.Unknown }, e with { LastWriteTimeUtc = frozen } }).ToList();
        var rig = await CreateAsync(Options() with { FilePattern = "*.img" });
        await Fetch(rig, 2);
        await Settle(rig);
        Assert.Equal(1, rig.Monitor.SkippedFolders); // 省くのは 100002 だけ

        _time.Advance(TimeSpan.FromSeconds(5));
        _remote.Put("100001/b.img", 120);
        Assert.Equal(1, await ScanCounting(rig, "100001"));
        await Fetch(rig, 3);
        AssertFetched("100001/b.img", 120);
    }

    [Fact]
    public async Task フォルダが多すぎるか決めるときに_種別をまだ確かめていない項目の枠は空けておかない()
    {
        // 上限は 2 個。取得元の直下に、実験のフォルダ P (中に Run が 1 個) と、一覧では種別の分からない項目 zz.dat (実はファイル)。
        // P を先に読む (新しい)。P の下の Run を足すとき、まだ確かめていない zz.dat の枠を空けておくと、Run を外していた
        // (zz.dat がファイルと分かっても、外した Run は読み直さない。codex2 f3 A)。
        _remote.Put("zz.dat", 10, _time.GetUtcNow().UtcDateTime);
        _time.Advance(TimeSpan.FromSeconds(10));
        _remote.Put("P/100001/a.img", 100);
        _remote.ListingEntries = entries => entries.Select(static e => e.Name == "zz.dat" ? e with { Kind = RemoteEntryKind.Unknown } : e).ToList();
        var rig = await CreateAsync(Options() with { FilePattern = "*.img" });
        rig.Monitor.FolderLimit = 2;
        await Scan(rig);
        Assert.Equal(1, _remote.ListingsOf("P/100001"));
        Assert.True(rig.Tracker.IsTracked("P/100001/a.img"));
        Assert.Equal(0, rig.Monitor.UnreadableFolders);
        Assert.False(_log.Contains("サブフォルダが多すぎる"));
    }

    [Fact]
    public async Task 順繰りの読み直しで接続が切れたら_次の走査は読み直しを休んで_最後まで終わる()
    {
        _remote.Put("100001/hang1.img", 100);
        _remote.Put("100002/hang2.img", 100);
        _remote.Put("100003/hang3.img", 100);
        _remote.Put("100004/a.img", 100);
        var rig = await CreateAsync();
        await Fetch(rig, 4);
        await Settle(rig);

        // 3 つのフォルダが、中を読むと応答が返らず、接続が切れるようになる (置き場の一部が固まった、など)。順繰りの読み直しの時期が来る。
        _remote.ListingEntries = entries =>
            entries.Any(e => e.Name.StartsWith("hang", StringComparison.Ordinal)) ? throw new SftpConnectionLostException("応答がありません") : entries;
        _time.Advance(rig.Monitor.FolderSkip.SweepPeriod);

        // 切れる走査と、最後まで終わる走査が、交互になる (休まないと、固まったフォルダの数だけ続けて切れ、その間、新しい Run を見つけても
        // 走査が最後まで終わらない。codex2 k4 A1)。
        var outcome = "";
        for (var i = 0; i < 6; i++)
        {
            if (i == 1)
            {
                _remote.Put("100005/new.img", 100);
            }

            try
            {
                await Scan(rig);
                outcome += "o";
            }
            catch (SftpConnectionLostException)
            {
                outcome += "x";
            }

            if (i == 1)
            {
                // 読み直しを休んだ走査は、最後まで終わり、新しい Run を見つける。
                Assert.Equal(1, rig.Tracker.GetCounts().Pending);
            }

            _time.Advance(TimeSpan.FromSeconds(5));
        }

        Assert.Equal("xoxoxo", outcome);

        // 固まったフォルダを一通り試した後は、切れない。新しい Run の取得は止まらない。
        await Fetch(rig, 5);
        AssertFetched("100005/new.img", 100);
    }

    [Fact]
    public async Task 間を空けていたフォルダの読み直しで切れたら_次の走査は_ほかの間を空けたフォルダも読まずに_最後まで終わる()
    {
        _remote.Put("100001/a.img", 100);
        // 1 つずつ読むときの、切れたフォルダの数え方を確かめる (取得待ちのあるフォルダも、待っているだけなら同時に読む (0.3.6)。
        // 同時に読んで切れたときは、どのフォルダにも数えず、同時に読むのを休んでから数える。ReadAheadTests)。
        var rig = await CreateAsync(Options() with { FolderReadAhead = 1 });
        await Fetch(rig, 1);
        _time.Advance(TimeSpan.FromSeconds(10));
        _remote.Put("100003/hangA.img", 100);
        _remote.Put("100004/hangB.img", 100);
        await Scan(rig);
        Assert.Equal(2, rig.Tracker.GetCounts().Pending);

        // 2 つのフォルダが、中を読むと応答が返らず、接続が切れるようになる。それぞれ 2 回続けて切れて (4 回)、間を空けるようになる。
        _time.Advance(TimeSpan.FromSeconds(1));
        _remote.ListingEntries = entries =>
            entries.Any(e => e.Name.StartsWith("hang", StringComparison.Ordinal)) ? throw new SftpConnectionLostException("応答がありません") : entries;
        for (var i = 0; i < 4; i++)
        {
            await Assert.ThrowsAsync<SftpConnectionLostException>(() => Scan(rig));
            _time.Advance(TimeSpan.FromSeconds(5));
        }

        _remote.ClearListedPaths();
        await Scan(rig);
        Assert.Equal(0, _remote.ListingsOf("100003") + _remote.ListingsOf("100004"));

        // 間を空ける時間が過ぎて、どちらも読み直してよい時期になる。1 つを読み直して切れたら、次の走査は、もう 1 つも読まずに、
        // 最後まで終える (休まないと、間を空けていたフォルダの数だけ、続けて切れる)。
        _time.Advance(RemoteMonitor.FolderDropRetry);
        var outcome = "";
        for (var i = 0; i < 4; i++)
        {
            try
            {
                await Scan(rig);
                outcome += "o";
            }
            catch (SftpConnectionLostException)
            {
                outcome += "x";
            }

            _time.Advance(TimeSpan.FromSeconds(5));
        }

        Assert.Equal("xoxo", outcome);
        Assert.Equal(2, rig.Tracker.GetCounts().Pending); // 中の取得待ちは、読まない間も、消えたとはみなさない
    }

    [Fact]
    public async Task 間を空けているフォルダの下のファイルには_個別の確認をしない()
    {
        _remote.Put("100001/a.img", 100);
        var rig = await CreateAsync();
        await Fetch(rig, 1);
        _time.Advance(TimeSpan.FromSeconds(10));
        _remote.Put("100002/b.img", 100);
        _time.Advance(TimeSpan.FromSeconds(1));
        _remote.Put("100003/first.img", 100);
        await Scan(rig);
        Assert.Equal(2, rig.Tracker.GetCounts().Pending);

        // 100003 の中を読むと、応答が返らず、接続が切れるようになる。2 回続けて切れて、間を空ける (新しいものから読むので、100002 には届かない)。
        _remote.SetFolderModified("100003", _time.GetUtcNow().UtcDateTime.AddSeconds(1));
        var broken = true;
        _remote.ListingEntries = entries => broken && entries.Any(e => e.Name == "first.img") ? throw new SftpConnectionLostException("応答がありません") : entries;
        for (var i = 0; i < 2; i++)
        {
            await Assert.ThrowsAsync<SftpConnectionLostException>(() => Scan(rig));
        }

        // 完成の個別の確認の時期が来る。間を空けているフォルダの下の名前は、選ばない (一覧を休んでも、個別の問い合わせが同じ場所へ出ると、
        // また応答が返らずに接続が切れ、走査も巻き添えで止まる。codex2 k4 A2)。ほかのフォルダの名前は、これまでどおり選ぶ。
        _time.Advance(rig.Tracker.CurrentStabilityInterval + TimeSpan.FromSeconds(1));
        Assert.Equal(["100002/b.img"], rig.Tracker.TakeDueConfirmations().Select(ticket => ticket.File.Name));

        // 読めるようになったら (そこを読まずに最後まで終わった走査の後、間を空けて読み直す)、その下の名前も、また個別に確かめる。
        Assert.Equal(0, await ScanCounting(rig, "100003"));
        broken = false;
        _time.Advance(RemoteMonitor.FolderDropRetry);
        _remote.Put("100003/second.img", 100);
        await Scan(rig);
        Assert.True(_log.Contains("100003 を読めるようになりました"), "読めるようになったことを知らせる");
        _time.Advance(rig.Tracker.CurrentStabilityInterval + TimeSpan.FromSeconds(1));
        Assert.Contains("100003/second.img", rig.Tracker.TakeDueConfirmations().Select(ticket => ticket.File.Name));
    }

    [Fact]
    public async Task 間を空けているフォルダの下の取得済みのリンクは_確かめ直さない()
    {
        _remote.Put("100001/a.img", 100);
        _remote.PutLink("100003/link.img", FakeRemote.ContentFor("target", 50));
        var rig = await CreateAsync();
        await Fetch(rig, 2);

        // ふだんは、取得済みのリンクの先を、走査のたびに確かめ直す (取得してすぐの間)。
        _time.Advance(TimeSpan.FromSeconds(5));
        _remote.TargetLookupNames.Clear();
        await Scan(rig);
        Assert.Contains(_remote.TargetLookupNames, name => name.EndsWith("link.img", StringComparison.Ordinal));

        // 100003 の中を読むと、応答が返らず、接続が切れるようになる。2 回続けて切れて、間を空ける。
        _time.Advance(TimeSpan.FromSeconds(1));
        _remote.SetFolderModified("100003", _time.GetUtcNow().UtcDateTime.AddSeconds(1));
        _remote.ListingEntries = entries => entries.Any(e => e.Name == "link.img") ? throw new SftpConnectionLostException("応答がありません") : entries;
        for (var i = 0; i < 2; i++)
        {
            await Assert.ThrowsAsync<SftpConnectionLostException>(() => Scan(rig));
            _time.Advance(TimeSpan.FromSeconds(5));
        }

        // 間を空けている間の走査は、その下のリンクの先を問い合わせない (同じ場所へ問い合わせると、また応答が返らない)。
        for (var i = 0; i < 3; i++)
        {
            _remote.TargetLookupNames.Clear();
            Assert.Equal(0, await ScanCounting(rig, "100003"));
            Assert.DoesNotContain(_remote.TargetLookupNames, name => name.EndsWith("link.img", StringComparison.Ordinal));
            _time.Advance(TimeSpan.FromSeconds(5));
        }

        Assert.Equal(2, rig.Tracker.GetCounts().Completed);
    }

    [Fact]
    public async Task 間を空けたフォルダが2つあり_片方だけ読めるようになったら_待ち時間が長くなっても_そちらに届く()
    {
        _remote.Put("100001/a.img", 100);
        // 1 つずつ読むときの、切れたフォルダの数え方を確かめる (取得待ちのあるフォルダも、待っているだけなら同時に読む (0.3.6)。
        // 同時に読んで切れたときは、どのフォルダにも数えず、同時に読むのを休んでから数える。ReadAheadTests)。
        var rig = await CreateAsync(Options() with { FolderReadAhead = 1 });
        await Fetch(rig, 1);
        _time.Advance(TimeSpan.FromSeconds(10));
        _remote.Put("100003/hangY.img", 100);
        _time.Advance(TimeSpan.FromSeconds(1));
        _remote.Put("100004/hangX.img", 100); // 100004 の方が新しい (並びを固定すると、いつも先に読む)
        await Scan(rig);
        Assert.Equal(2, rig.Tracker.GetCounts().Pending);

        // 2 つのフォルダが、中を読むと応答が返らず、接続が切れるようになる。それぞれ 2 回続けて切れて、間を空ける。
        var yBroken = true;
        _remote.ListingEntries = entries =>
            entries.Any(e => e.Name == "hangX.img") || (yBroken && entries.Any(e => e.Name == "hangY.img"))
                ? throw new SftpConnectionLostException("応答がありません")
                : entries;
        for (var i = 0; i < 4; i++)
        {
            await Assert.ThrowsAsync<SftpConnectionLostException>(() => Scan(rig));
            _time.Advance(TimeSpan.FromSeconds(5));
        }

        await Scan(rig);

        // 100003 だけ、読めるようになる。100004 は固まったまま。読み直すたびに 100004 の待ち時間も過ぎている (長い間隔の取得元など) としても、
        // 最後に切れたのが古い 100003 から先に読み直すので、100003 に届く (並びを固定すると、毎回 100004 で切れ、次の走査は読み直しを休み、
        // 100003 には、いつまでも届かない。codex2 k5 B)。
        yBroken = false;
        for (var cycle = 0; cycle < 3 && !_log.Contains("100003 を読めるようになりました"); cycle++)
        {
            _time.Advance(RemoteMonitor.FolderDropRetryLimit + TimeSpan.FromMinutes(1));
            for (var i = 0; i < 2; i++)
            {
                try
                {
                    await Scan(rig);
                }
                catch (SftpConnectionLostException)
                {
                }

                _time.Advance(TimeSpan.FromSeconds(5));
            }
        }

        Assert.True(_log.Contains("100003 を読めるようになりました"), "読めるようになったフォルダに届く");
        await Fetch(rig, 2);
        AssertFetched("100003/hangY.img", 100);
    }

    [Fact]
    public async Task 間を空けているフォルダの下の名前は_個別の確認の件数の上限に数えない()
    {
        _remote.Put("100001/a.img", 100);
        var rig = await CreateAsync(Options() with { IndividualConfirmLimit = 1 });
        await Fetch(rig, 1);
        _time.Advance(TimeSpan.FromSeconds(10));
        _remote.Put("100002/b.img", 100);
        _time.Advance(TimeSpan.FromSeconds(1));
        _remote.Put("100003/first.img", 100);
        _remote.Put("100003/second.img", 100);
        await Scan(rig);
        Assert.Equal(3, rig.Tracker.GetCounts().Pending);

        // 100003 の中を読むと、応答が返らず、接続が切れるようになる。2 回続けて切れて、間を空ける。
        _remote.SetFolderModified("100003", _time.GetUtcNow().UtcDateTime.AddSeconds(1));
        _remote.ListingEntries = entries => entries.Any(e => e.Name == "first.img") ? throw new SftpConnectionLostException("応答がありません") : entries;
        for (var i = 0; i < 2; i++)
        {
            await Assert.ThrowsAsync<SftpConnectionLostException>(() => Scan(rig));
        }

        // 安定待ちは 3 件だが、間を空けているフォルダの下の 2 件は選ばないので、数えない。残りの 1 件は上限 (1 件) に収まり、個別に確かめる。
        _time.Advance(rig.Tracker.CurrentStabilityInterval + TimeSpan.FromSeconds(1));
        Assert.Equal(["100002/b.img"], rig.Tracker.TakeDueConfirmations().Select(ticket => ticket.File.Name));
    }
}
