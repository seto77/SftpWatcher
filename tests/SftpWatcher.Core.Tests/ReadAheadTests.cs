using Microsoft.Extensions.Time.Testing;
using SftpWatcher.Core;
using SftpWatcher.Core.Sftp;

namespace SftpWatcher.Core.Tests;

/// <summary>
/// サブフォルダの中を、同時にいくつも読む (RemoteMonitor.ReadAhead.cs。2026-12-04 作者の決定)。
/// 同時に読むのは、読む順の列の先頭から続く、落ち着いたフォルダだけ。処理の順と後処理は、1 つずつ読むときと同じ。
/// </summary>
public sealed class ReadAheadTests : IDisposable
{
    private const string RootPath = "/xustrg0/2026A8001";

    private readonly TempDirectory _dir = new();
    private readonly FakeRemote _remote = new() { Root = RootPath };
    private readonly ListLog _log = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 4, 0, 0, 0, TimeSpan.Zero));
    private LocalFileStore? _store;

    public ReadAheadTests() => _remote.FolderClock = () => _time.GetUtcNow().UtcDateTime;

    public void Dispose()
    {
        _store?.Dispose();
        _dir.Dispose();
    }

    /// <summary>試験の既定: 変わっていないフォルダも毎回読む (同時に読むフォルダを、走査のたびに用意するため)。</summary>
    private WatchOptions Options(int readAhead = 8, bool skip = false) => new()
    {
        Connection = new ConnectionSettings { Host = "fake", UserName = "u", Password = "p" },
        RemoteDirectory = RootPath,
        LocalDirectory = _dir.Path,
        ScanInterval = TimeSpan.FromSeconds(5),
        StabilityInterval = TimeSpan.FromSeconds(2),
        MinimumFreeSpace = 0,
        AutoRefetchChanged = false,
        ContentRecheckDelays = [],
        SkipUnchangedFolders = skip,
        FolderReadAhead = readAhead,
    };

    private sealed record Rig(FileStateTracker Tracker, RemoteMonitor Monitor, DownloadWorker Worker, ISftpSession Session);

    private async Task<Rig> CreateAsync(WatchOptions options)
    {
        _store = new LocalFileStore(_dir.Path, "id");
        _store.Initialize();
        var tracker = new FileStateTracker(options, _store, _time);
        var metrics = new WatcherMetrics(_time);
        var monitor = new RemoteMonitor(options, tracker, metrics, _log, _time, _store)
        {
            FolderSkip = new RemoteMonitor.FolderSkipTuning { Newest = 0, Settle = TimeSpan.FromSeconds(5) },
        };
        var worker = new DownloadWorker(options, tracker, _store, metrics, _log, _time, monitor.PathOf, monitor.GetCurrentAttributesAsync, null);
        var session = _remote.Create(options.Connection);
        await session.ConnectAsync(default);
        return new Rig(tracker, monitor, worker, session);
    }

    /// <summary>走査を 1 回行う。終わった後に、一覧が 1 本も残っていないことを確かめる。</summary>
    private async Task Scan(Rig rig)
    {
        try
        {
            await rig.Monitor.ScanOnceAsync(rig.Session, default);
        }
        finally
        {
            Assert.Equal(0, _remote.ListingsInFlight);
        }
    }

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

    /// <summary>走査 → 安定待ち → 走査 → 取得 → 落ち着くまで待つ、までを進める。</summary>
    private async Task FetchAndSettle(Rig rig, int completed)
    {
        for (var i = 0; i < 6 && rig.Tracker.GetCounts().Queued + rig.Tracker.GetCounts().Completed < completed; i++)
        {
            await Scan(rig);
            _time.Advance(rig.Tracker.CurrentStabilityInterval + TimeSpan.FromSeconds(1));
        }

        await Download(rig, completed);
        _time.Advance(rig.Monitor.FolderSkip.Quiet + TimeSpan.FromSeconds(1));
    }

    private void PutRuns(int count, int first = 1)
    {
        for (var i = first; i < first + count; i++)
        {
            var run = (100000 + i).ToString(System.Globalization.CultureInfo.InvariantCulture);
            _remote.Put($"{run}/{run}.dat", 100);
            _remote.Put($"{run}/{run}.log", 50);
        }
    }

    /// <summary>どの一覧も、少し待ってから返す (同時に走っているかを、確かに見えるようにする)。</summary>
    private void SlowListings() => _remote.ListingHook = static (_, ct) => Task.Delay(20, ct);

    /// <summary>詳しいログ (Debug) に、この文を含む行があるか。</summary>
    private bool Noted(string text) => _log.DetailEntries.Any(e => e.Message.Contains(text, StringComparison.Ordinal));

    [Fact]
    public async Task Runのフォルダを_同時に8個まで読み_全部取得する()
    {
        PutRuns(20);
        var rig = await CreateAsync(Options());
        SlowListings();
        _remote.ResetListingsAtOnce();
        await Scan(rig);
        Assert.Equal(8, _remote.MostListingsAtOnce);
        Assert.Equal(40, rig.Tracker.GetCounts().Pending);

        // 中身は、1 つずつ読むときと同じに取得する。
        await FetchAndSettle(rig, 40);
        Assert.Equal(40, rig.Tracker.GetCounts().Completed);
        Assert.True(File.Exists(Path.Combine(_dir.Path, "100020", "100020.log")));
    }

    [Fact]
    public async Task アプリの既定の本数まで同時に読み_全部取得する()
    {
        // ほかの試験は 8 本で確かめている。既定 (2026-12-04 から 32 本) でも、上限どおりに始め、全部を取得することを確かめる。
        var limit = new WatchOptions
        {
            Connection = new ConnectionSettings { Host = "fake", UserName = "u", Password = "p" },
            RemoteDirectory = RootPath,
            LocalDirectory = _dir.Path,
        }.FolderReadAhead;
        Assert.True(limit > 8, $"既定の本数が {limit} です");
        var files = (limit + 10) * 2;
        PutRuns(limit + 10);
        var rig = await CreateAsync(Options(readAhead: limit));
        SlowListings();
        _remote.ResetListingsAtOnce();
        await Scan(rig);
        Assert.Equal(limit, _remote.MostListingsAtOnce);
        Assert.Equal(files, rig.Tracker.GetCounts().Pending);

        await FetchAndSettle(rig, files);
        Assert.Equal(files, rig.Tracker.GetCounts().Completed);
        var last = (100000 + limit + 10).ToString(System.Globalization.CultureInfo.InvariantCulture);
        Assert.True(File.Exists(Path.Combine(_dir.Path, last, $"{last}.log")));
    }

    [Fact]
    public async Task 同時に読む数を1にすると_これまでどおり1つずつ読む()
    {
        PutRuns(20);
        var rig = await CreateAsync(Options(readAhead: 1));
        SlowListings();
        _remote.ResetListingsAtOnce();
        await Scan(rig);
        Assert.Equal(1, _remote.MostListingsAtOnce);
        Assert.Equal(40, rig.Tracker.GetCounts().Pending);
    }

    [Fact]
    public async Task 一覧取得を高速化しない設定では_同時に読まない()
    {
        PutRuns(20);
        var rig = await CreateAsync(Options() with { ListPipelineDepth = 1 });
        SlowListings();
        _remote.ResetListingsAtOnce();
        await Scan(rig);
        Assert.Equal(1, _remote.MostListingsAtOnce);
    }

    [Fact]
    public async Task 変わっていないフォルダを省かない設定では_完成待ちのファイルのあるフォルダは_ほかの一覧と重ねずに読む()
    {
        // 初めの走査で見つけた 40 件は、どれも完成待ち。省かない設定では、前に読んだときのフォルダの記録が無く、フォルダが変わっていないかを
        // 見分けられないので、次の走査では、どのフォルダも、ほかと重ねずに読む (0.3.5 までと同じ)。
        PutRuns(20);
        var rig = await CreateAsync(Options());
        await Scan(rig);
        Assert.Equal(40, rig.Tracker.GetCounts().Pending);

        var overlapped = new List<string>();
        _remote.ListingHook = async (path, ct) =>
        {
            if (path.Length > 0 && _remote.ListingsInFlight > 1)
            {
                lock (overlapped)
                {
                    overlapped.Add(path);
                }
            }

            await Task.Delay(5, ct);
        };
        _time.Advance(TimeSpan.FromSeconds(1));
        _remote.ResetListingsAtOnce();
        await Scan(rig);
        Assert.Empty(overlapped);
        Assert.Equal(1, _remote.MostListingsAtOnce);

        // 取得して落ち着いた後は、また同時に読む。
        await FetchAndSettle(rig, 40);
        SlowListings();
        _remote.ResetListingsAtOnce();
        await Scan(rig);
        Assert.Equal(8, _remote.MostListingsAtOnce);
    }

    [Fact]
    public async Task 完成待ちや転送待ちだけのフォルダは_変わっていなければ_ほかと同時に読む()
    {
        // 0.3.6 (2026-12-05 作者の決定): 書き込みの終わりや転送を待っているだけのフォルダは、フォルダの更新日時が前に読んだときと
        // 同じなら、ほかの一覧と同時に読む (0.3.5 までは 1 つずつ読み、こうしたフォルダが多いと走査が長くなった)。
        // ファイルを見た時刻は読み始めた時刻なので、安定待ちを早く満たしたことにはならない。
        PutRuns(20);
        var rig = await CreateAsync(Options(skip: true));
        await Scan(rig);
        Assert.Equal(40, rig.Tracker.GetCounts().Stabilizing);

        SlowListings();
        _time.Advance(TimeSpan.FromSeconds(1));
        _remote.ResetListingsAtOnce();
        await Scan(rig);
        Assert.Equal(8, _remote.MostListingsAtOnce);
        Assert.Equal(40, rig.Tracker.GetCounts().Stabilizing); // 見つけてから 1 秒。まだ完成とみなさない

        // 転送待ちになっても、同時に読む。中身は、1 つずつ読むときと同じに取得する。
        _time.Advance(rig.Tracker.CurrentStabilityInterval);
        _remote.ResetListingsAtOnce();
        await Scan(rig);
        Assert.Equal(8, _remote.MostListingsAtOnce);
        Assert.Equal(40, rig.Tracker.GetCounts().Queued);
        await FetchAndSettle(rig, 40);
        Assert.Equal(40, rig.Tracker.GetCounts().Completed);
        Assert.True(File.Exists(Path.Combine(_dir.Path, "100020", "100020.log")));
    }

    [Fact]
    public async Task 更新日時の変わったフォルダと_要確認のファイルのあるフォルダは_ほかと重ねずに読む()
    {
        // 完成待ちだけのフォルダでも、更新日時が変わった (名前が増えた・消えた) ものは、これまでどおり 1 つずつ読む。待っているだけではない
        // 追跡 (要確認・再試行待ち・取り直しや照合の途中など) のあるフォルダも、同じ。
        PutRuns(20);
        Directory.CreateDirectory(Path.Combine(_dir.Path, "100005"));
        File.WriteAllBytes(Path.Combine(_dir.Path, "100005", "100005.dat"), new byte[5]); // 保存先に、大きさの違う同じ名前のファイルがある
        var rig = await CreateAsync(Options(skip: true));
        await Scan(rig);
        Assert.Equal(1, rig.Tracker.GetCounts().NeedsAttention);

        _time.Advance(TimeSpan.FromSeconds(1));
        _remote.Put("100007/100007.txt", 10); // 新しい名前ができ、100007 の更新日時が変わる

        // 変わった日時を、ほかより古くして、読む順の最後に回す (読む順の先頭の一覧は、始めた時点では 1 本だけなので、重なったかを見分けられない)。
        _remote.SetFolderModified("100007", _time.GetUtcNow().UtcDateTime.AddHours(-1));
        var overlapped = new List<string>();
        _remote.ListingHook = async (path, ct) =>
        {
            if (path.Length > 0 && _remote.ListingsInFlight > 1)
            {
                lock (overlapped)
                {
                    overlapped.Add(path);
                }
            }

            await Task.Delay(20, ct);
        };
        _remote.ResetListingsAtOnce();
        await Scan(rig);
        Assert.Equal(8, _remote.MostListingsAtOnce);
        Assert.DoesNotContain("100005", overlapped);
        Assert.DoesNotContain("100007", overlapped);
        // ほかの 18 個は、ほかと重ねて読む (1 つずつ読むフォルダの直後に始める一覧は、始めた時点では 1 本だけのことがある)。
        Assert.True(overlapped.Count >= 10, string.Join(", ", overlapped));
        Assert.True(rig.Tracker.IsTracked("100007/100007.txt"));
    }

    [Fact]
    public async Task 新しく増えたRunのフォルダも_取得済みのフォルダと同時に読み_見つける()
    {
        PutRuns(10);
        var rig = await CreateAsync(Options());
        await FetchAndSettle(rig, 20);

        PutRuns(10, first: 11);
        SlowListings();
        _remote.ResetListingsAtOnce();
        await Scan(rig);
        Assert.Equal(8, _remote.MostListingsAtOnce);
        Assert.Equal(20, rig.Tracker.GetCounts().Pending);
        await FetchAndSettle(rig, 40);
        Assert.Equal(40, rig.Tracker.GetCounts().Completed);
    }

    [Fact]
    public async Task 同時に読んだフォルダが読めなくても_ほかは読み_中の取得済みは消えたとみなさない()
    {
        PutRuns(12);
        var rig = await CreateAsync(Options());
        await FetchAndSettle(rig, 24);

        _remote.SetFolderUnreadable("100006", true);
        PutRuns(1, first: 13);
        SlowListings();
        await Scan(rig);
        Assert.Equal(2, rig.Tracker.GetCounts().Pending);
        Assert.Equal(24, rig.Tracker.GetCounts().Completed);
        Assert.True(_log.Contains("100006"), "読めないフォルダを知らせる");

        // ログの警告は 1 回だけ。画面に出し続けるため、読めないフォルダの数を、走査のたびに持つ (codex2 m1)。
        Assert.Equal((1, "100006"), (rig.Monitor.UnreadableFolders, rig.Monitor.UnreadableFolderExample));
        await Scan(rig);
        Assert.Equal((1, "100006"), (rig.Monitor.UnreadableFolders, rig.Monitor.UnreadableFolderExample));

        // 読めるようになれば、0 に戻る。
        _remote.SetFolderUnreadable("100006", false);
        await Scan(rig);
        Assert.Equal((0, (string?)null), (rig.Monitor.UnreadableFolders, rig.Monitor.UnreadableFolderExample));
    }

    [Fact]
    public async Task 同時に読んでいた一覧が接続断で終わったら_どのフォルダにも数えず_しばらく1つずつ読んで_切れるフォルダを数える()
    {
        PutRuns(12);
        var rig = await CreateAsync(Options());
        await FetchAndSettle(rig, 24);

        // 100006 の中を読むと応答が返らず、接続が切れる。1 つずつ処理するサーバーでは、同時に出していたほかの一覧も、巻き添えで切れる。
        var broken = true;
        var seen = new List<(string Path, int Running)>();
        _remote.ListingHook = async (path, ct) =>
        {
            lock (seen)
            {
                seen.Add((path, _remote.ListingsInFlight));
            }

            if (broken && path == "100006")
            {
                await Task.Delay(5, ct);
                _remote.Offline = true;
                throw new SftpConnectionLostException("応答がありません");
            }

            await Task.Delay(30, ct);
        };

        await Assert.ThrowsAsync<SftpConnectionLostException>(() => Scan(rig));
        Assert.True(Noted("10 分の間、サブフォルダを 1 つずつ読みます"), "同時に読むのを休むことを、詳しい記録に残す");

        // 休みの間は 1 つずつ読む。100006 で切れたら、そのフォルダで切れたと数え、2 回続けば間を空ける (これまでと同じ)。
        for (var i = 0; i < 2; i++)
        {
            Assert.False(_log.Contains("続けて接続が切れました"));
            _remote.Offline = false;
            _time.Advance(TimeSpan.FromSeconds(5));
            _remote.ResetListingsAtOnce();
            await Assert.ThrowsAsync<SftpConnectionLostException>(() => Scan(rig));
            Assert.Equal(1, _remote.MostListingsAtOnce);
        }

        Assert.True(_log.Contains("続けて接続が切れました"), "1 つずつ読んで 2 回続けて切れたら、間を空けて読むことを知らせる");

        // その次は、100006 を読まずに最後まで終える。
        _remote.Offline = false;
        _time.Advance(TimeSpan.FromSeconds(5));
        _remote.ClearListedPaths();
        await Scan(rig);
        Assert.Equal(0, _remote.ListingsOf("100006"));
        Assert.Equal(24, rig.Tracker.GetCounts().Completed);

        // 休みが明けたら、ほかのフォルダは、また同時に読む (100006 は、間を空けて、ほかを読んだ後で 1 つずつ読む)。
        broken = false;
        _time.Advance(RemoteMonitor.ReadAheadPauses[0]);
        _remote.ClearListedPaths();
        _remote.ResetListingsAtOnce();
        lock (seen)
        {
            seen.Clear();
        }

        await Scan(rig);
        Assert.Equal(8, _remote.MostListingsAtOnce);
        Assert.Equal(1, _remote.ListingsOf("100006"));
        lock (seen)
        {
            Assert.Equal(1, seen.Single(s => s.Path == "100006").Running);
        }

        Assert.True(_log.Contains("100006 を読めるようになりました"));
    }

    [Fact]
    public async Task 同時に読むとエラーを返すサーバーでは_そのフォルダを単独で読み直し_しばらく1つずつ読む()
    {
        PutRuns(12);
        var rig = await CreateAsync(Options());
        await FetchAndSettle(rig, 24);

        // 同時に開けるフォルダの数に限りがあるサーバー (2 つ目からはエラー)。
        _remote.ListingHook = async (path, ct) =>
        {
            if (path.Length > 0 && _remote.ListingsInFlight > 1)
            {
                throw new RemoteOperationException("too many open handles");
            }

            await Task.Delay(5, ct);
        };
        PutRuns(1, first: 13);
        await Scan(rig);

        // エラーになったフォルダは、その場で単独で読み直すので、読めないフォルダとは扱わない。新しい Run も見つける。
        Assert.Equal(2, rig.Tracker.GetCounts().Pending);
        Assert.Equal(24, rig.Tracker.GetCounts().Completed);
        Assert.False(_log.Contains("を読めません"));
        Assert.True(Noted("10 分の間、サブフォルダを 1 つずつ読みます"));

        // 休みの間は 1 つずつ読む。
        _time.Advance(TimeSpan.FromSeconds(5));
        _remote.ResetListingsAtOnce();
        await Scan(rig);
        Assert.Equal(1, _remote.MostListingsAtOnce);
    }

    [Fact]
    public async Task 同時に読んで3回失敗したら_この監視の間は1つずつ読む()
    {
        PutRuns(12);
        var rig = await CreateAsync(Options());
        await FetchAndSettle(rig, 24);
        _remote.ListingHook = (path, _) =>
            path.Length > 0 && _remote.ListingsInFlight > 1 ? throw new RemoteOperationException("too many open handles") : Task.CompletedTask;

        await Scan(rig);
        _time.Advance(RemoteMonitor.ReadAheadPauses[0]);
        await Scan(rig);
        _time.Advance(RemoteMonitor.ReadAheadPauses[1]);
        await Scan(rig);
        Assert.Contains(rig.Monitor.Adjustments, note => note.Contains("サブフォルダを 1 つずつ読んでいます", StringComparison.Ordinal));
        Assert.Contains(_log.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("この監視の間は、サブフォルダを 1 つずつ読みます", StringComparison.Ordinal));

        _time.Advance(TimeSpan.FromDays(1));
        _remote.ResetListingsAtOnce();
        await Scan(rig);
        Assert.Equal(1, _remote.MostListingsAtOnce);
        Assert.Equal(24, rig.Tracker.GetCounts().Completed);
    }

    [Fact]
    public async Task 同時に読んでいて切れた接続は_処理の番だったフォルダにも数えない()
    {
        PutRuns(12);
        var rig = await CreateAsync(Options());
        await FetchAndSettle(rig, 24);

        // 同時に読んでいる間に、100006 の中で接続が切れる。処理の番だった 100001 の一覧も、巻き添えで切れる。
        var culprit = "100006";
        _remote.ListingHook = async (path, ct) =>
        {
            if (path == culprit)
            {
                await Task.Delay(5, ct);
                _remote.Offline = true;
                throw new SftpConnectionLostException("応答がありません");
            }

            await Task.Delay(30, ct);
        };
        await Assert.ThrowsAsync<SftpConnectionLostException>(() => Scan(rig));

        // 次の走査 (1 つずつ読む) では、100001 の中で切れる。100001 で切れたのは、これが 1 回目 (続けて切れたとは知らせない)。
        culprit = "100001";
        _remote.Offline = false;
        _time.Advance(TimeSpan.FromSeconds(5));
        _remote.ResetListingsAtOnce();
        await Assert.ThrowsAsync<SftpConnectionLostException>(() => Scan(rig));
        Assert.Equal(1, _remote.MostListingsAtOnce);
        Assert.False(_log.Contains("続けて接続が切れました"));
    }

    [Fact]
    public async Task 一度切れたフォルダは_次に読めるまで_ほかの一覧と重ねずに読む()
    {
        PutRuns(12);
        var rig = await CreateAsync(Options());
        await FetchAndSettle(rig, 24);

        // 1 回目の走査: 同時の要求にエラーを返すので、同時に読むのを休む。2 回目 (1 つずつ): 100006 の中で 1 回だけ切れる。
        var mode = 1;
        var seen = new List<(string Path, int Running)>();
        _remote.ListingHook = async (path, ct) =>
        {
            lock (seen)
            {
                seen.Add((path, _remote.ListingsInFlight));
            }

            if (mode == 1 && path.Length > 0 && _remote.ListingsInFlight > 1)
            {
                throw new RemoteOperationException("too many open handles");
            }

            if (mode == 2 && path == "100006")
            {
                _remote.Offline = true;
                throw new SftpConnectionLostException("応答がありません");
            }

            await Task.Delay(5, ct);
        };
        await Scan(rig);
        Assert.True(Noted("10 分の間、サブフォルダを 1 つずつ読みます"));
        mode = 2;
        _time.Advance(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<SftpConnectionLostException>(() => Scan(rig));

        // 休みが明けた。100006 は、切れた記録が残っているので、ほかの一覧と重ねずに読む (ほかは同時に読む)。
        mode = 0;
        _remote.Offline = false;
        _time.Advance(RemoteMonitor.ReadAheadPauses[0]);
        _remote.ResetListingsAtOnce();
        lock (seen)
        {
            seen.Clear();
        }

        await Scan(rig);
        Assert.True(_remote.MostListingsAtOnce > 1);
        lock (seen)
        {
            Assert.Equal(1, seen.Single(s => s.Path == "100006").Running);
        }
    }

    [Fact]
    public async Task 一覧の先行発行が働かない接続では_同時に読まない()
    {
        PutRuns(12);
        _remote.PipelineRefused = true;
        var rig = await CreateAsync(Options());
        SlowListings();
        await Scan(rig);
        Assert.Equal(1, _remote.MostListingsAtOnce);
        Assert.Equal(24, rig.Tracker.GetCounts().Pending);
    }

    [Fact]
    public async Task 同時に読む失敗が1日無ければ_回数を数え直す()
    {
        PutRuns(12);
        var rig = await CreateAsync(Options());
        await FetchAndSettle(rig, 24);
        var failing = true;
        _remote.ListingHook = async (path, ct) =>
        {
            if (failing && path.Length > 0 && _remote.ListingsInFlight > 1)
            {
                throw new RemoteOperationException("too many open handles");
            }

            await Task.Delay(5, ct);
        };

        // 2 回失敗する (10 分、次は 1 時間休む)。
        await Scan(rig);
        _time.Advance(RemoteMonitor.ReadAheadPauses[0]);
        await Scan(rig);
        Assert.True(Noted("60 分の間、サブフォルダを 1 つずつ読みます"));

        // 休みが明けてから 1 日、同時に読んで失敗しなかった。
        failing = false;
        _time.Advance(RemoteMonitor.ReadAheadPauses[1]);
        _remote.ResetListingsAtOnce();
        await Scan(rig);
        Assert.Equal(8, _remote.MostListingsAtOnce);
        _time.Advance(RemoteMonitor.ReadAheadForgive);

        // 3 回目の失敗は、数え直して 1 回目と同じに扱う (この監視の間ずっと 1 つずつ、にはしない)。
        failing = true;
        await Scan(rig);
        Assert.DoesNotContain(rig.Monitor.Adjustments, note => note.Contains("サブフォルダを 1 つずつ読んでいます", StringComparison.Ordinal));
        Assert.Equal(2, _log.DetailEntries.Count(e => e.Message.Contains("10 分の間、サブフォルダを 1 つずつ読みます", StringComparison.Ordinal)));
        Assert.Equal(24, rig.Tracker.GetCounts().Completed);
    }

    [Fact]
    public async Task 項目の多いフォルダは_受けておかずに_単独で読み直し_次からは同時に読まない()
    {
        PutRuns(6);
        for (var i = 0; i < RemoteMonitor.ReadAheadEntryLimit + 10; i++)
        {
            _remote.Put($"100003/img_{i:D5}.img", 1);
        }

        var rig = await CreateAsync(Options());
        var seen = new List<(string Path, int Running)>();
        _remote.ListingHook = async (path, ct) =>
        {
            lock (seen)
            {
                seen.Add((path, _remote.ListingsInFlight));
            }

            await Task.Delay(20, ct);
        };
        _remote.ClearListedPaths();
        await Scan(rig);
        Assert.Equal(12 + RemoteMonitor.ReadAheadEntryLimit + 10, rig.Tracker.GetCounts().Pending);

        // 同時に読み始めた一覧は、最後まで読んだが受けておかず、番が来たら単独で読み直した。
        Assert.Equal(2, _remote.ListingsOf("100003"));
        Assert.Equal(1, _remote.ListingsOf("100004"));

        // 取得して落ち着いた後も、100003 は、ほかの一覧と重ねずに読む (走査のたびに 2 回は読まない)。
        await FetchAndSettle(rig, 12 + RemoteMonitor.ReadAheadEntryLimit + 10);
        _remote.ClearListedPaths();
        lock (seen)
        {
            seen.Clear();
        }

        await Scan(rig);
        Assert.Equal(1, _remote.ListingsOf("100003"));
        lock (seen)
        {
            Assert.Equal(1, seen.Single(s => s.Path == "100003").Running);
            Assert.True(seen.Max(s => s.Running) > 1, "ほかのフォルダは同時に読む");
        }

        // 中が減って、受けておく量に収まったら (1 つずつ読んで分かったら)、また同時に読む。
        for (var i = 0; i < 20; i++)
        {
            _remote.Remove($"100003/img_{i:D5}.img");
        }

        _time.Advance(TimeSpan.FromSeconds(5));
        await Scan(rig);
        _time.Advance(rig.Monitor.FolderSkip.Quiet + TimeSpan.FromSeconds(1));
        lock (seen)
        {
            seen.Clear();
        }

        await Scan(rig);
        lock (seen)
        {
            Assert.True(seen.Single(s => s.Path == "100003").Running > 1);
        }
    }

    [Fact]
    public async Task 先に受けた一覧で同じ大きさを見ても_読み始めた時刻より後に測り直した安定待ちは満たさない()
    {
        var options = Options();
        _store = new LocalFileStore(_dir.Path, "id");
        _store.Initialize();
        var tracker = new FileStateTracker(options, _store, _time);
        var file = new RemoteEntry("100001/a.img", 100, new DateTime(2026, 12, 4, 0, 0, 0, DateTimeKind.Utc), RemoteEntryKind.File);
        tracker.Observe(file, 1);

        // 3 秒後に、大きさが変わったのを見た (ここから安定待ちを測り直す)。
        _time.Advance(TimeSpan.FromSeconds(3));
        var grown = file with { Size = 200 };
        tracker.Observe(grown, 2);
        var changedAt = _time.GetTimestamp();

        // その 3 秒後に処理した一覧は、変わったのを見るより前に読み始めていた。同じ大きさでも、完成とはみなさない。
        _time.Advance(TimeSpan.FromSeconds(3));
        var outcome = tracker.Observe(grown, 3, seenAt: changedAt - _time.TimestampFrequency / 2);
        Assert.Equal(ObserveOutcome.None, outcome);
        Assert.Equal(1, tracker.GetCounts().Stabilizing);

        // いまの時刻の観測なら、完成とみなす。
        Assert.Equal(ObserveOutcome.Queued, tracker.Observe(grown, 4));
    }

    [Fact]
    public async Task 走査を取り消したら_同時に読んでいた一覧も取り消して_終わるのを待つ()
    {
        PutRuns(12);
        var rig = await CreateAsync(Options());
        await FetchAndSettle(rig, 24);

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _remote.ListingHook = async (path, ct) =>
        {
            if (path.Length > 0)
            {
                started.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct);
            }
        };

        using var stop = new CancellationTokenSource();
        var scan = rig.Monitor.ScanOnceAsync(rig.Session, stop.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => scan.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(0, _remote.ListingsInFlight);
    }

    [Fact]
    public async Task フォルダが多すぎるときも_入らなかったフォルダの取得待ちを残し_一覧を残さない()
    {
        PutRuns(12);
        var rig = await CreateAsync(Options());
        rig.Monitor.FolderLimit = 5;
        SlowListings();
        await Scan(rig);
        Assert.Equal(10, rig.Tracker.GetCounts().Pending);

        // 入らなかったフォルダの取得待ちを、消えたとはみなさない。
        rig.Monitor.FolderLimit = 100;
        _time.Advance(TimeSpan.FromSeconds(3));
        await Scan(rig);
        Assert.Equal(24, rig.Tracker.GetCounts().Pending);
    }
}
