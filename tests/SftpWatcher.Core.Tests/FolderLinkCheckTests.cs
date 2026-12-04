using Microsoft.Extensions.Time.Testing;
using SftpWatcher.Core;
using SftpWatcher.Core.Sftp;

namespace SftpWatcher.Core.Tests;

/// <summary>
/// フォルダを指すシンボリックリンクの中も取得する設定 (既定はオフ) の、リンクを確かめる順番と間隔 (2026-12-04。codex2 k2 A4〜A6)。
/// 時間は、試験の時計で進める。リンクの中へ入る・入らないの基本は、SubfolderTests で確かめる。
/// </summary>
public sealed class FolderLinkCheckTests : IDisposable
{
    private const string RootPath = "/xustrg0/2026A8001";

    /// <summary>取得元の外の場所 (リンクの先を置く)。</summary>
    private const string Elsewhere = "/xustrg1/shared";

    private readonly TempDirectory _dir = new();
    private readonly FakeRemote _remote = new() { Root = RootPath };
    private readonly ListLog _log = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 4, 0, 0, 0, TimeSpan.Zero));
    private LocalFileStore? _store;

    public FolderLinkCheckTests() => _remote.FolderClock = () => _time.GetUtcNow().UtcDateTime;

    public void Dispose()
    {
        _store?.Dispose();
        _dir.Dispose();
    }

    private sealed record Rig(FileStateTracker Tracker, RemoteMonitor Monitor, DownloadWorker Worker, ISftpSession Session, WatcherMetrics Metrics);

    private async Task<Rig> CreateAsync(string pattern = "*.img", bool folderLinks = true, bool fileLinks = true)
    {
        var options = new WatchOptions
        {
            Connection = new ConnectionSettings { Host = "fake", UserName = "u", Password = "p" },
            RemoteDirectory = RootPath,
            LocalDirectory = _dir.Path,
            FilePattern = pattern,
            FollowSymlinks = fileLinks,
            FollowFolderSymlinks = folderLinks,
            ScanInterval = TimeSpan.FromSeconds(5),
            StabilityInterval = TimeSpan.FromSeconds(2),
            MinimumFreeSpace = 0,
            AutoRefetchChanged = false,
            ContentRecheckDelays = [],
        };
        _store = new LocalFileStore(_dir.Path, "id");
        _store.Initialize();
        var tracker = new FileStateTracker(options, _store, _time);
        var metrics = new WatcherMetrics(_time);
        var monitor = new RemoteMonitor(options, tracker, metrics, _log, _time, _store);
        var worker = new DownloadWorker(options, tracker, _store, metrics, _log, _time, monitor.PathOf, monitor.GetCurrentAttributesAsync, null);
        var session = _remote.Create(options.Connection);
        await session.ConnectAsync(default);
        return new Rig(tracker, monitor, worker, session, metrics);
    }

    /// <summary>時計を 5 秒進めて、走査を 1 回行う。</summary>
    private async Task Scan(Rig rig)
    {
        _time.Advance(TimeSpan.FromSeconds(5));
        _remote.ClearListedPaths();
        await rig.Monitor.ScanOnceAsync(rig.Session, default);
    }

    /// <summary>取得済みが completed 件になるまで、走査と転送を進める。</summary>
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
        }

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

    private string Local(string relative) => Path.Combine(_dir.Path, relative.Replace('/', Path.DirectorySeparatorChar));

    /// <summary>リンクの先から取得したファイル。保存先での名前はリンクの名前の下、中身はリンクの先のファイルのもの。</summary>
    private void AssertFetchedFrom(string relative, string remoteName, int size)
    {
        var path = Local(relative);
        Assert.True(File.Exists(path), "保存先に無い: " + path);
        Assert.Equal(FakeRemote.ContentFor(remoteName, size), File.ReadAllBytes(path));
    }

    private int Logged(string text) => _log.Entries.Count(e => e.Message.Contains(text, StringComparison.Ordinal));

    private int TargetLookupsOf(string name) => _remote.TargetLookupNames.Count(n => n == name);

    [Fact]
    public async Task 確かめられないリンクが多くても_後ろのフォルダのリンクに順番が回り_毎回は問い合わせない()
    {
        // 先を確かめられないリンクが 300 個 (権限が無い、など)。1 回の走査で確かめるのは 256 個まで。
        for (var i = 0; i < 300; i++)
        {
            _remote.PutFolderLink($"bad{i:000}", Elsewhere + $"/x{i:000}");
            _remote.SetTargetUnreadable($"bad{i:000}", true);
        }

        _remote.Put(Elsewhere + "/run7/b.img", 110);
        _remote.PutFolderLink("zzz", Elsewhere + "/run7"); // 読む順で最後
        var rig = await CreateAsync();
        await Scan(rig);
        Assert.Equal(256, _remote.TargetLookups);
        Assert.Equal(0, _remote.ListingsOf("zzz"));

        // 小窓の「読めないフォルダ」には、確かめられなかった 256 個を数える。確かめる順番を待っている 44 個と zzz は、数えない。
        Assert.Equal((256, "bad255"), (rig.Monitor.UnreadableFolders, rig.Monitor.UnreadableFolderExample));
        Assert.Equal("bad255: フォルダへのリンクの先を、確かめられません (間を空けて確かめ直します)", rig.Monitor.UnreadableFolderReasons[0]);
        Assert.Equal(RemoteMonitor.UnreadableReasonsShown, rig.Monitor.UnreadableFolderReasons.Count);

        // 次の走査では、確かめられなかった 256 個は問い合わせず、残りの 44 個と zzz を確かめる。zzz の中へ入る。
        await Scan(rig);
        Assert.Equal(256 + 44 + 1, _remote.TargetLookups);
        Assert.Equal(1, _remote.ListingsOf("zzz"));
        Assert.Equal((300, "bad299"), (rig.Monitor.UnreadableFolders, rig.Monitor.UnreadableFolderExample)); // 中へ入った zzz は数えない
        await Fetch(rig, 1);
        AssertFetchedFrom("zzz/b.img", Elsewhere + "/run7/b.img", 110);

        // 確かめられなかったリンクは、1 分たつまで問い合わせない (入ると決めた zzz だけを、毎回確かめる)。その間も数え続ける。
        var before = _remote.TargetLookups;
        await Scan(rig);
        Assert.Equal(before + 1, _remote.TargetLookups);
        Assert.Equal(300, rig.Monitor.UnreadableFolders);

        // 知らせは、初めの 10 個と、まとめの 1 行だけ。
        Assert.Equal(RemoteMonitor.LinkNoticeLimit, Logged("サーバーに確かめられませんでした"));
        Assert.Equal(1, Logged("先を確かめられないシンボリックリンクが多いため"));
    }

    [Fact]
    public async Task 確かめ直す時刻が来たリンクが多くても_まだ確かめていないリンクを先に確かめる()
    {
        // 先を確かめられないリンクが 600 個。走査の間隔が長く、次の走査のときには、前に確かめたリンクの確かめ直しの時刻が来ている。
        for (var i = 0; i < 600; i++)
        {
            _remote.PutFolderLink($"bad{i:000}", Elsewhere + $"/x{i:000}");
            _remote.SetTargetUnreadable($"bad{i:000}", true);
        }

        _remote.Put(Elsewhere + "/run7/b.img", 110);
        _remote.PutFolderLink("zzz", Elsewhere + "/run7"); // 読む順で最後
        var rig = await CreateAsync();
        await Scan(rig);
        Assert.Equal(1, TargetLookupsOf("bad000"));
        Assert.Equal(0, TargetLookupsOf("bad256"));

        // 確かめられなかったリンクは、読めないフォルダに数える。まだ確かめていないもの (順番待ち) は数えない。
        Assert.Equal(256, rig.Monitor.UnreadableFolders);

        // 15 分後 (どのリンクも、確かめ直しの時刻が来ている)。まだ確かめていないリンクが先。
        _time.Advance(TimeSpan.FromMinutes(15));
        await Scan(rig);
        Assert.Equal(1, TargetLookupsOf("bad000"));
        Assert.Equal(1, TargetLookupsOf("bad256"));
        Assert.Equal(0, _remote.ListingsOf("zzz"));

        // 前に確かめられなかった 256 個は、順番を待つ間も数え続ける (順番が回らない間に、警告が消えないように。codex2 m3 B)。
        Assert.Equal(512, rig.Monitor.UnreadableFolders);

        // その次の走査で、残り (88 個と zzz) に順番が回る。
        _time.Advance(TimeSpan.FromMinutes(15));
        await Scan(rig);
        Assert.Equal(1, TargetLookupsOf("bad599"));
        Assert.Equal(1, _remote.ListingsOf("zzz"));
        Assert.Equal(600, rig.Monitor.UnreadableFolders); // 中へ入った zzz は数えない
        await Fetch(rig, 1);
        AssertFetchedFrom("zzz/b.img", Elsewhere + "/run7/b.img", 110);
    }

    [Fact]
    public async Task リンクの先の種別をサーバーが答えないときは_中へ入らないが_中の取得待ちは残す()
    {
        _remote.Put(Elsewhere + "/run7/b.img", 110);
        _remote.PutFolderLink("latest", Elsewhere + "/run7");
        var rig = await CreateAsync();
        await Scan(rig);
        Assert.Equal(1, _remote.ListingsOf("latest"));
        Assert.Equal(1, rig.Tracker.GetCounts().Pending);

        // リンクの先の問い合わせに、種別の無い答えが返るようになる。フォルダでなくなった、とは決めない。
        _remote.TargetAnswer = (name, entry) => name == "latest" && entry is { } found ? found with { Kind = RemoteEntryKind.Unknown } : entry;
        for (var i = 0; i < 3; i++)
        {
            await Scan(rig);
            Assert.Equal(0, _remote.ListingsOf("latest"));
            Assert.Equal(1, rig.Tracker.GetCounts().Pending); // 中の取得待ちは、消えたとはみなさない
            Assert.Equal((1, "latest"), (rig.Monitor.UnreadableFolders, rig.Monitor.UnreadableFolderExample)); // 小窓に出し続ける (codex2 m2 B)
        }

        Assert.Equal(1, Logged("リンクの先の種別を、サーバーが答えませんでした"));

        // 答えるようになれば、確かめ直して (1 分後)、また中へ入る。
        _remote.TargetAnswer = null;
        _time.Advance(TimeSpan.FromMinutes(1));
        await Scan(rig);
        Assert.Equal(1, _remote.ListingsOf("latest"));
        Assert.Equal(0, rig.Monitor.UnreadableFolders);
        await Fetch(rig, 1);
        AssertFetchedFrom("latest/b.img", Elsewhere + "/run7/b.img", 110);
    }

    [Fact]
    public async Task 取得元の中を指すリンクは_毎回は問い合わせない()
    {
        _remote.Put("123456/a.img", 100);
        _remote.PutFolderLink("in", RootPath + "/123456");
        var rig = await CreateAsync();
        for (var i = 0; i < 5; i++)
        {
            await Scan(rig);
            Assert.Equal(0, rig.Monitor.UnreadableFolders); // 取得元の中を指すリンク (中は、ふつうのフォルダとして読む) は、読めないフォルダに数えない
        }

        Assert.Equal(1, TargetLookupsOf("in"));
        Assert.Equal(0, _remote.ListingsOf("in"));
        Assert.Equal(1, Logged("取得元のフォルダと重なっています"));

        // 10 分たてば、確かめ直す (付け替えられて、取得元の外を指すようになったら、中へ入る)。
        _remote.Put(Elsewhere + "/run7/b.img", 110);
        _remote.PutFolderLink("in", Elsewhere + "/run7");
        _time.Advance(TimeSpan.FromMinutes(10));
        await Scan(rig);
        Assert.Equal(2, TargetLookupsOf("in"));
        Assert.Equal(1, _remote.ListingsOf("in"));
        await Fetch(rig, 2);
        AssertFetchedFrom("in/b.img", Elsewhere + "/run7/b.img", 110);
    }

    [Fact]
    public async Task 中へ入るリンクが多くても_知らせは初めの数個だけ()
    {
        for (var i = 0; i < 12; i++)
        {
            _remote.Put(Elsewhere + $"/run{i:00}/b.img", 110);
            _remote.PutFolderLink($"run{i:00}", Elsewhere + $"/run{i:00}");
        }

        var rig = await CreateAsync();
        await Fetch(rig, 12);
        Assert.Equal(RemoteMonitor.LinkNoticeLimit, Logged("の中も取得します"));
        Assert.Equal(1, Logged("中も取得するシンボリックリンクが多いため"));
        AssertFetchedFrom("run11/b.img", Elsewhere + "/run11/b.img", 110);
    }

    [Fact]
    public async Task 種別を省くサーバーで_リンクの先の下のフォルダがリンクに置き換わったら_入らない()
    {
        _remote.FolderKind = RemoteEntryKind.Unknown;
        _remote.ListingEntries = list => list.Select(e => e with { Kind = RemoteEntryKind.Unknown });
        _remote.Put(Elsewhere + "/run7/sub/d.img", 100);
        _remote.PutFolderLink("latest", Elsewhere + "/run7");
        var rig = await CreateAsync();
        await Fetch(rig, 1);
        AssertFetchedFrom("latest/sub/d.img", Elsewhere + "/run7/sub/d.img", 100);

        // リンクの先の下のフォルダ sub が、別の場所を指すリンクに置き換わる (一覧では、種別が分からない)。
        _remote.Remove(Elsewhere + "/run7/sub/d.img");
        _remote.Put("/xustrg2/other/e.img", 90);
        _remote.PutFolderLink(Elsewhere + "/run7/sub", "/xustrg2/other");
        for (var i = 0; i < 4; i++)
        {
            await Scan(rig);
            Assert.Equal(0, _remote.ListingsOf("latest/sub")); // リンクの先の中のリンクには、入らない
        }

        Assert.Equal(0, rig.Tracker.GetCounts().Pending);
        Assert.False(File.Exists(Local("latest/sub/e.img")));
    }

    [Fact]
    public async Task 種別を省くサーバーで_リンクの先の下の_前にフォルダと確かめた項目を確かめられない間は_読めないフォルダに数える()
    {
        // リンクの先の下のフォルダ sub は、LSTAT でフォルダと確かめて中を読んだ。その後、LSTAT でも種別が分からなくなる。
        // リンクの先の下では、開いて確かめないので、中に画像が増えても取得できない。数えないと、緑のまま気付かない (codex2 m3 B)。
        _remote.FolderKind = RemoteEntryKind.Unknown;
        _remote.ListingEntries = list => list.Select(e => e with { Kind = RemoteEntryKind.Unknown });
        _remote.Put(Elsewhere + "/run7/sub/d.img", 100);
        _remote.PutFolderLink("latest", Elsewhere + "/run7");
        var rig = await CreateAsync();
        await Fetch(rig, 1);
        AssertFetchedFrom("latest/sub/d.img", Elsewhere + "/run7/sub/d.img", 100);
        Assert.Equal(0, rig.Monitor.UnreadableFolders);

        _remote.FolderAttributesUnknown = true;
        _remote.Put(Elsewhere + "/run7/sub/e.img", 90);
        for (var i = 0; i < 2; i++)
        {
            await Scan(rig);
            Assert.Equal(0, _remote.ListingsOf("latest/sub"));
            Assert.Equal((1, "latest/sub"), (rig.Monitor.UnreadableFolders, rig.Monitor.UnreadableFolderExample));
        }

        // 確かめられるようになれば、中へ入って取得し、数から外れる。
        _remote.FolderAttributesUnknown = false;
        await Fetch(rig, 2);
        AssertFetchedFrom("latest/sub/e.img", Elsewhere + "/run7/sub/e.img", 90);
        Assert.Equal(0, rig.Monitor.UnreadableFolders);
    }

    /// <summary>監視を始め直す (記録を作り直す: 前の監視の確かめた記録は残らず、取得の履歴だけが残る。WatcherController.StartAsync と同じ)。</summary>
    private async Task<Rig> RestartAsync(string pattern = "*.img")
    {
        _store?.Dispose();
        _store = null;
        return await CreateAsync(pattern);
    }

    [Fact]
    public async Task 種別を省くサーバーで_リンクの先の下の項目を確かめられないとき_監視を始め直しても_取得の履歴でフォルダと分かれば数える()
    {
        // 前にフォルダと確かめた記録は、監視を始め直すと消える。取得の履歴に、その下のファイルがあれば、前にフォルダだったと分かる。
        // 履歴を見ないと、再開した後は数えず、緑のまま、中に増えた画像を取得しない (codex2 m4 B)。
        _remote.FolderKind = RemoteEntryKind.Unknown;
        _remote.ListingEntries = list => list.Select(e => e with { Kind = RemoteEntryKind.Unknown });
        _remote.Put(Elsewhere + "/run7/sub/d.img", 100);
        _remote.PutFolder(Elsewhere + "/run7/empty"); // 取得したファイルの無いフォルダ (履歴からは、フォルダと分からない)
        _remote.PutFolderLink("latest", Elsewhere + "/run7");
        var first = await CreateAsync();
        await Fetch(first, 1);
        AssertFetchedFrom("latest/sub/d.img", Elsewhere + "/run7/sub/d.img", 100);
        Assert.Equal(0, first.Monitor.UnreadableFolders);

        // サーバーが LSTAT でも種別を答えなくなり、監視を始め直す。sub の中に画像が増える。
        _remote.FolderAttributesUnknown = true;
        _remote.Put(Elsewhere + "/run7/sub/e.img", 90);
        var rig = await RestartAsync();
        for (var i = 0; i < 2; i++)
        {
            await Scan(rig);
            Assert.Equal(0, _remote.ListingsOf("latest/sub"));
            Assert.Equal((1, "latest/sub"), (rig.Monitor.UnreadableFolders, rig.Monitor.UnreadableFolderExample)); // empty は数えない
        }

        // 確かめられるようになれば、中へ入って取得し、数から外れる。
        _remote.FolderAttributesUnknown = false;
        await Fetch(rig, 2);
        AssertFetchedFrom("latest/sub/e.img", Elsewhere + "/run7/sub/e.img", 90);
        Assert.Equal(0, rig.Monitor.UnreadableFolders);
    }

    [Fact]
    public async Task 種別を省くサーバーで_確かめる数の上限をほかの項目が使い切っても_再開した後_履歴でフォルダと分かる項目は数える()
    {
        // リンクの先の下に、種別の答えの無い項目 (名前が対象に合わない) が多いと、それを確かめるだけで上限 (256 個) を使い切り、
        // 後ろの Run のフォルダは、確かめる順番を待つ。再開すると、前にフォルダと確かめた記録は消える。取得の履歴に、その下の
        // ファイルがあれば、順番待ちでも数える (緑にしない。codex2 m5 B)。
        _remote.FolderKind = RemoteEntryKind.Unknown;
        _remote.ListingEntries = list => list.Select(e => e with { Kind = RemoteEntryKind.Unknown });
        _remote.Put(Elsewhere + "/run7/sub/d.img", 100);
        _remote.PutFolderLink("latest", Elsewhere + "/run7");
        var first = await CreateAsync();
        await Fetch(first, 1);
        AssertFetchedFrom("latest/sub/d.img", Elsewhere + "/run7/sub/d.img", 100);

        // sub に画像が増える。リンクの先に、種別の答えの無い項目が 300 個増え (sub より新しい)、監視を始め直す。
        _remote.Put(Elsewhere + "/run7/sub/e.img", 90);
        _time.Advance(TimeSpan.FromMinutes(1));
        for (var i = 0; i < 300; i++)
        {
            var name = $"{Elsewhere}/run7/x{i:D3}.dat";
            _remote.Put(name, FakeRemote.ContentFor(name, 10), _time.GetUtcNow().UtcDateTime, RemoteEntryKind.Unknown);
        }

        var rig = await RestartAsync();
        await Scan(rig);
        Assert.Equal(0, _remote.ListingsOf("latest/sub"));
        Assert.Equal((1, "latest/sub"), (rig.Monitor.UnreadableFolders, rig.Monitor.UnreadableFolderExample));

        // 確かめた項目は、しばらく確かめ直さないので、項目が残ったままでも、次の走査で順番が回る。中へ入って取得し、数から外れる (codex2 m6 B)。
        await Fetch(rig, 2);
        AssertFetchedFrom("latest/sub/e.img", Elsewhere + "/run7/sub/e.img", 90);
        Assert.Equal(0, rig.Monitor.UnreadableFolders);
    }

    [Fact]
    public async Task 種別を省くサーバーで_リンクの先の下に種別の答えの無い項目が上限より多くても_後ろの履歴の無いRunに順番が回る()
    {
        // リンクの先の下に、一覧でも LSTAT でも種別の答えの無い項目 (名前が対象に合わない) が、確かめる数の上限 (256 個) より多く、
        // Run のフォルダより新しい。毎回それを確かめ直すと、毎回同じ項目で上限を使い切り、後ろの Run に順番が回らない。取得の履歴の無い
        // Run は、順番待ちの間は数えないので、緑のまま、いつまでも取得しなかった (codex2 m6 B)。
        _remote.FolderKind = RemoteEntryKind.Unknown;
        _remote.ListingEntries = list => list.Select(e => e with { Kind = RemoteEntryKind.Unknown });
        _remote.Put(Elsewhere + "/run7/sub/a.img", 100);
        _time.Advance(TimeSpan.FromMinutes(1));
        for (var i = 0; i < 300; i++)
        {
            var name = $"{Elsewhere}/run7/x{i:D3}.dat";
            _remote.Put(name, FakeRemote.ContentFor(name, 10), _time.GetUtcNow().UtcDateTime, RemoteEntryKind.Unknown);
        }

        _remote.PutFolderLink("latest", Elsewhere + "/run7");
        var rig = await CreateAsync();
        await Scan(rig);
        Assert.Equal(0, _remote.ListingsOf("latest/sub")); // 1 回目は、新しい方の項目で上限を使い切る

        // 項目が残ったままでも、次の走査で順番が回り、中へ入って取得する。
        await Fetch(rig, 1);
        AssertFetchedFrom("latest/sub/a.img", Elsewhere + "/run7/sub/a.img", 100);
        Assert.Equal(0, rig.Monitor.UnreadableFolders);

        // 種別の答えの無い項目は、走査のたびには確かめ直さない。
        _remote.SelfLookupNames.Clear();
        await Scan(rig);
        Assert.DoesNotContain(_remote.SelfLookupNames, n => n.EndsWith(".dat", StringComparison.Ordinal));
    }

    [Fact]
    public async Task 種別を省くサーバーで_リンクの先の下の項目が上限より多く_走査の間が長くても_後ろの履歴の無いRunに順番が回る()
    {
        // 種別の答えの無い項目が 3,000 個あり、走査が 1 分おき (設定より遅い走査など)。確かめ直す時期を一覧の順に回すと、先頭の項目の時期が
        // 先に来て上限を使い、後ろの Run に順番が回らなかった (codex2 m7 B)。確かめ直しは、まだ確かめていない項目の後に回す。
        _remote.FolderKind = RemoteEntryKind.Unknown;
        _remote.ListingEntries = list => list.Select(e => e with { Kind = RemoteEntryKind.Unknown });
        _remote.Put(Elsewhere + "/run7/sub/a.img", 100);
        _time.Advance(TimeSpan.FromMinutes(1));
        for (var i = 0; i < 3000; i++)
        {
            var name = $"{Elsewhere}/run7/x{i:D4}.dat";
            _remote.Put(name, FakeRemote.ContentFor(name, 10), _time.GetUtcNow().UtcDateTime, RemoteEntryKind.Unknown);
        }

        _remote.PutFolderLink("latest", Elsewhere + "/run7");
        var rig = await CreateAsync();
        var scans = 0;
        while (!rig.Tracker.IsTracked("latest/sub/a.img"))
        {
            Assert.True(++scans <= 13, "3,000 個を 256 個ずつ確かめた後で、Run に順番が回る");
            _time.Advance(TimeSpan.FromSeconds(55));
            await Scan(rig);
        }

        Assert.True(scans >= 12, $"まだ確かめていない項目を、一覧の順に確かめる ({scans} 回目)");
        Assert.Equal(0, rig.Monitor.UnreadableFolders);
    }

    [Fact]
    public async Task 種別を省くサーバーで_リンクの先の下の新しいRunが一度だけ種別を答えなくても_少し後に確かめ直して取得する()
    {
        // リンクの先の下の新しい Run を確かめた LSTAT が、一度だけ種別を答えなかった。中へは入らない。確かめ直すまで長く待つと、
        // その間、画像の取得が遅れる (10 分。codex2 m7 B)。1 分ほど後に確かめ直して、中へ入る。
        _remote.FolderKind = RemoteEntryKind.Unknown;
        _remote.ListingEntries = list => list.Select(e => e with { Kind = RemoteEntryKind.Unknown });
        _remote.Put(Elsewhere + "/run7/new/a.img", 100);
        _remote.PutFolderLink("latest", Elsewhere + "/run7");
        _remote.FolderAttributesUnknown = true;
        var rig = await CreateAsync();
        await Scan(rig);
        Assert.Equal(0, _remote.ListingsOf("latest/new"));
        Assert.Contains("latest/new", _remote.SelfLookupNames);

        // 確かめ直す時期の前は、確かめ直さない。
        _remote.FolderAttributesUnknown = false;
        _remote.SelfLookupNames.Clear();
        await Scan(rig);
        Assert.DoesNotContain("latest/new", _remote.SelfLookupNames);

        _time.Advance(TimeSpan.FromMinutes(1));
        await Fetch(rig, 1);
        AssertFetchedFrom("latest/new/a.img", Elsewhere + "/run7/new/a.img", 100);
    }

    [Fact]
    public async Task 種別を省くサーバーで_確かめ直しは_時期の古いものから回す()
    {
        // リンクの先の下に、種別の答えの無い項目が 1,000 個と、新しい Run がある。Run を確かめた最初の LSTAT だけ、種別を答えなかった。
        // 間が空いて、全部の確かめ直しの時期が同時に来た後、確かめ直しを時期の新しいものから回すと、走査ごとに、少し前に確かめ直した項目の
        // 時期がまた来て先に回り、時期の古い Run の確かめ直しに、いつまでも順番が回らない。時期の古いものから回す (codex2 m7 B)。
        _remote.FolderKind = RemoteEntryKind.Unknown;
        _remote.ListingEntries = list => list.Select(e => e with { Kind = RemoteEntryKind.Unknown });
        for (var i = 0; i < 1000; i++)
        {
            var name = $"{Elsewhere}/run7/x{i:D4}.dat";
            _remote.Put(name, FakeRemote.ContentFor(name, 10), _time.GetUtcNow().UtcDateTime, RemoteEntryKind.Unknown);
        }

        _time.Advance(TimeSpan.FromMinutes(1));
        _remote.Put(Elsewhere + "/run7/new/a.img", 100); // Run は、ほかの項目より新しい (最初に確かめる)
        _remote.PutFolderLink("latest", Elsewhere + "/run7");
        _remote.FolderAttributesUnknown = true;
        var rig = await CreateAsync();
        await Scan(rig);
        Assert.Contains("latest/new", _remote.SelfLookupNames);

        // 10 秒おきに 3 回走査して、残りの項目を確かめる (確かめ直す時期は、走査ごとに 10 秒ずつ後になる)。
        _remote.FolderAttributesUnknown = false;
        for (var i = 0; i < 3; i++)
        {
            _time.Advance(TimeSpan.FromSeconds(5));
            await Scan(rig);
        }

        // 間が空き、全部の確かめ直しの時期が同時に来る。その後は 30 秒おき (確かめ直した項目の時期が、2 回後の走査でまた来る)。
        // 時期の古い Run から確かめ直す。
        _time.Advance(TimeSpan.FromMinutes(2));
        var scans = 0;
        while (!rig.Tracker.IsTracked("latest/new/a.img"))
        {
            Assert.True(++scans <= 2, "確かめ直す時期の古い Run に、順番が回る");
            await Scan(rig);
            _time.Advance(TimeSpan.FromSeconds(25));
        }
    }

    [Fact]
    public async Task 種別を省くサーバーで_新しい項目が毎回上限の近くまで入れ替わっても_一覧で後ろの古いRunに順番が回る()
    {
        // リンクの先の下に、1 分ごとに確かめ直す種別の答えの無い項目が 16 個 (確かめ直しに残す数と同じ)。走査は 70 秒おきで、そのたびに、
        // 一覧で Run より前に来る新しい項目 (名前が対象に合わない) が 240 個ずつ、新しい名前に入れ替わる。初めて見た項目を一覧の順に確かめると、
        // 確かめる数を毎回それと確かめ直しで使い切り、一覧で後ろの (古い) Run に、いつまでも順番が回らなかった。順番待ちの間は数えないので、
        // 緑のまま取得しなかった (codex2 m9 B)。順番を待った項目は、次の走査から、待ち始めた時刻の古いものから回す。
        _remote.FolderKind = RemoteEntryKind.Unknown;
        _remote.ListingEntries = list => list.Select(e => e with { Kind = RemoteEntryKind.Unknown });
        for (var i = 0; i < RemoteMonitor.ReprobeShare; i++)
        {
            var name = $"{Elsewhere}/run7/u{i:D2}.dat";
            _remote.Put(name, FakeRemote.ContentFor(name, 10), _time.GetUtcNow().UtcDateTime, RemoteEntryKind.Unknown);
        }

        _remote.PutFolderLink("latest", Elsewhere + "/run7");
        var rig = await CreateAsync();
        await Scan(rig);

        // Run が現れる (一覧では、入れ替わる新しい項目より古い)。
        _remote.Put(Elsewhere + "/run7/new/a.img", 100);
        var flood = new List<string>();
        for (var scans = 1; !rig.Tracker.IsTracked("latest/new/a.img"); scans++)
        {
            Assert.True(scans <= 2, "順番を待った Run に、次の走査で順番が回る");
            foreach (var name in flood)
            {
                _remote.Remove(name);
            }

            flood.Clear();
            _time.Advance(TimeSpan.FromSeconds(65));
            for (var i = 0; i < RemoteMonitor.MaxFolderProbes - RemoteMonitor.ReprobeShare; i++)
            {
                var name = $"{Elsewhere}/run7/s{scans}_{i:D3}.dat";
                _remote.Put(name, FakeRemote.ContentFor(name, 10), _time.GetUtcNow().UtcDateTime);
                flood.Add(name);
            }

            _remote.SelfLookupNames.Clear();
            await Scan(rig);

            // 1 回の走査で種別を確かめる数は、これまでどおり上限 (256) ちょうど。候補は .dat 256 個 (新しい 240 個と確かめ直し 16 個) と
            // Run のフォルダ (latest/new) で、上限より 1 つ多い。Run の中の画像 (a.img) を見た分は、種別の確かめではないので数えない。
            Assert.Equal(RemoteMonitor.MaxFolderProbes, _remote.SelfLookupNames.Count(n => n.EndsWith(".dat", StringComparison.Ordinal) || n == "latest/new"));
            Assert.Equal(0, rig.Monitor.UnreadableFolders);
        }
    }

    [Fact]
    public async Task 種別を省くサーバーで_新しい項目が毎回入れ替わり_親の一覧を一回おきに読めなくても_一覧で後ろの古いRunに順番が回る()
    {
        // 上の試験と同じ形で、Run の親 (リンクの先) の一覧が、一回おきに権限で読めない。読めない回に、順番を待ち始めた時刻を捨てると、
        // 読める回には毎回、初めて見た項目として後ろに戻り、Run にいつまでも順番が回らなかった (codex2 m10 B)。親を読めて、見えなくなったと
        // 分かったときだけ捨てる。
        _remote.FolderKind = RemoteEntryKind.Unknown;
        _remote.ListingEntries = list => list.Select(e => e with { Kind = RemoteEntryKind.Unknown });
        for (var i = 0; i < RemoteMonitor.ReprobeShare; i++)
        {
            var name = $"{Elsewhere}/run7/u{i:D2}.dat";
            _remote.Put(name, FakeRemote.ContentFor(name, 10), _time.GetUtcNow().UtcDateTime, RemoteEntryKind.Unknown);
        }

        _remote.PutFolderLink("latest", Elsewhere + "/run7");
        var rig = await CreateAsync();
        await Scan(rig);

        _remote.Put(Elsewhere + "/run7/new/a.img", 100);
        var flood = new List<string>();
        for (var scans = 1; !rig.Tracker.IsTracked("latest/new/a.img"); scans++)
        {
            Assert.True(scans <= 3, "順番を待った Run に、親を次に読めた走査で順番が回る");
            foreach (var name in flood)
            {
                _remote.Remove(name);
            }

            flood.Clear();
            _time.Advance(TimeSpan.FromSeconds(65));
            for (var i = 0; i < RemoteMonitor.MaxFolderProbes - RemoteMonitor.ReprobeShare; i++)
            {
                var name = $"{Elsewhere}/run7/s{scans}_{i:D3}.dat";
                _remote.Put(name, FakeRemote.ContentFor(name, 10), _time.GetUtcNow().UtcDateTime);
                flood.Add(name);
            }

            // 2 回目は、親の一覧を読めない (読めないフォルダとして数え、その下の取得待ちは残す)。
            var denied = scans % 2 == 0;
            _remote.SetFolderUnreadable("latest", denied);
            await Scan(rig);
            Assert.Equal(denied ? 1 : 0, rig.Monitor.UnreadableFolders);
        }
    }

    [Fact]
    public async Task 種別を省くサーバーで_まだ確かめていない項目が毎回上限の数だけ現れても_一度だけ種別を答えなかったRunを確かめ直して取得する()
    {
        // リンクの先の下の新しい Run を確かめた LSTAT が、一度だけ種別を答えなかった。その後、まだ確かめていない項目 (名前が対象に合わない) が、
        // 走査のたびに確かめる数の上限 (256 個) ずつ新しく現れる。確かめる数を、まだ確かめていない項目が毎回使い切ると、Run の確かめ直しに
        // 順番が回らず、数えないので緑のまま、いつまでも取得しなかった (codex2 m8 B)。確かめ直しにも、確かめる数を分ける。
        _remote.FolderKind = RemoteEntryKind.Unknown;
        _remote.ListingEntries = list => list.Select(e => e with { Kind = RemoteEntryKind.Unknown });
        _remote.Put(Elsewhere + "/run7/new/a.img", 100);
        _remote.PutFolderLink("latest", Elsewhere + "/run7");
        _remote.FolderAttributesUnknown = true;
        var rig = await CreateAsync();
        await Scan(rig);
        Assert.Contains("latest/new", _remote.SelfLookupNames);
        _remote.FolderAttributesUnknown = false;

        for (var scans = 1; !rig.Tracker.IsTracked("latest/new/a.img"); scans++)
        {
            Assert.True(scans <= 3, "確かめ直す時期の後の走査で、Run を確かめ直す");

            // 走査は 30 秒おき。そのたびに、まだ確かめていない項目が上限の数だけ新しく現れる (一覧では、Run より新しい)。
            for (var i = 0; i < RemoteMonitor.MaxFolderProbes; i++)
            {
                var name = $"{Elsewhere}/run7/s{scans}_{i:D3}.dat";
                _remote.Put(name, FakeRemote.ContentFor(name, 10), _time.GetUtcNow().UtcDateTime);
            }

            _time.Advance(TimeSpan.FromSeconds(25));
            _remote.SelfLookupNames.Clear();
            await Scan(rig);

            // 1 回の走査で確かめる数は、これまでどおり上限まで。順番を待つ新しい項目は、数えない。
            Assert.True(_remote.SelfLookupNames.Count(n => n.EndsWith(".dat", StringComparison.Ordinal)) <= RemoteMonitor.MaxFolderProbes);
            Assert.Equal(0, rig.Monitor.UnreadableFolders);
        }

        await Fetch(rig, 1);
        AssertFetchedFrom("latest/new/a.img", Elsewhere + "/run7/new/a.img", 100);
    }

    [Fact]
    public async Task 種別を省くサーバーで_確かめ直すと毎回確かめられない項目が上限の数だけあっても_時期の後の確かめ直しに順番が回る()
    {
        // リンクの先の下に、ファイルと分かった項目が 256 個 (確かめる数の上限と同じ)。確かめ直す時期の後は、その LSTAT が毎回権限で失敗する。
        // 失敗しても確かめ直す時期を変えずに並べると、走査が 1 分より長くおきのとき、毎回その 256 個が先に来て上限を使い切り、一度だけ種別を
        // 答えなかった Run (確かめ直す時期が後) に順番が回らなかった (codex2 m8 B)。確かめられなかった試みも、順番に反映する。
        _remote.FolderKind = RemoteEntryKind.Unknown;
        _remote.ListingEntries = list => list.Select(e => e with { Kind = RemoteEntryKind.Unknown });
        for (var i = 0; i < RemoteMonitor.MaxFolderProbes; i++)
        {
            var name = $"{Elsewhere}/run7/x{i:D3}.dat";
            _remote.Put(name, FakeRemote.ContentFor(name, 10), _time.GetUtcNow().UtcDateTime);
        }

        _remote.PutFolderLink("latest", Elsewhere + "/run7");
        var rig = await CreateAsync();
        await Scan(rig);

        // 確かめ直す時期の後。ファイルの LSTAT は、毎回権限で失敗する。新しい Run が現れ、最初の LSTAT だけ種別を答えない。
        _time.Advance(RemoteMonitor.NotFolderRetry);
        for (var i = 0; i < RemoteMonitor.MaxFolderProbes; i++)
        {
            _remote.SetAttributesUnreadable($"latest/x{i:D3}.dat", true);
        }

        _remote.Put(Elsewhere + "/run7/new/a.img", 100);
        _remote.FolderAttributesUnknown = true;
        _remote.SelfLookupNames.Clear();
        await Scan(rig);
        Assert.Contains("latest/new", _remote.SelfLookupNames);
        _remote.FolderAttributesUnknown = false;

        // 走査は 70 秒おき (確かめられなかった項目の確かめ直しの時刻を、毎回過ぎている)。Run の確かめ直しに順番が回り、取得する。
        var scans = 0;
        while (!rig.Tracker.IsTracked("latest/new/a.img"))
        {
            Assert.True(++scans <= 2, "確かめ直す時期の後の Run に、順番が回る");
            _time.Advance(TimeSpan.FromSeconds(65));
            await Scan(rig);
        }

        // 確かめられない項目は、数え続ける。
        Assert.True(rig.Monitor.UnreadableFolders >= RemoteMonitor.MaxFolderProbes - 1);
    }

    [Theory]
    [InlineData("*.img")]
    [InlineData("*")]
    public async Task リンクの先の下のRunの中を読む途中で切れた後_種別の答えが無くても_追跡中の画像を消さずに数える(string pattern)
    {
        // リンクの先の下の新しい Run は、一覧ではフォルダと分かり、中を読み始めて画像を 1 件返した直後に接続が切れた。画像の追跡は始まったが、
        // フォルダと確かめた記録も、取得の履歴もまだ無い。その後、一覧も LSTAT も種別を答えなくなる。確かめ直しを休むと、その下の取得待ちを守らず、
        // 追跡中の画像を「消えた」とみなしていた (codex2 m7 A)。前にフォルダと分かった項目として数え、画像は追跡したまま残す。
        // 名前の条件が既定の「*」でも同じ (読み終えた後でしかフォルダと覚えなかったので、Run をファイルの候補として扱い、守りが効かなかった。点検の指摘)。
        _remote.Put(Elsewhere + "/run7/new/a.img", 100);
        _remote.Put(Elsewhere + "/run7/new/b.img", 100);
        _remote.PutFolderLink("latest", Elsewhere + "/run7");
        _remote.ListingEntries = list => DropAfter(list, "a.img");
        var rig = await CreateAsync(pattern);
        _time.Advance(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<SftpConnectionLostException>(() => rig.Monitor.ScanOnceAsync(rig.Session, default));
        Assert.True(rig.Tracker.IsTracked("latest/new/a.img"));

        // その後、一覧も LSTAT も種別を答えなくなる。
        _remote.FolderKind = RemoteEntryKind.Unknown;
        _remote.ListingEntries = list => list.Select(e => e with { Kind = RemoteEntryKind.Unknown });
        _remote.FolderAttributesUnknown = true;
        for (var i = 0; i < 3; i++)
        {
            await Scan(rig);
            Assert.True(rig.Tracker.IsTracked("latest/new/a.img"), "追跡中の画像を、消えたとみなさない");
            Assert.Equal((1, "latest/new"), (rig.Monitor.UnreadableFolders, rig.Monitor.UnreadableFolderExample));
        }

        // 種別を答えるようになれば、中を読んで取得し、数から外れる。
        _remote.FolderAttributesUnknown = false;
        await Fetch(rig, 2);
        AssertFetchedFrom("latest/new/a.img", Elsewhere + "/run7/new/a.img", 100);
        AssertFetchedFrom("latest/new/b.img", Elsewhere + "/run7/new/b.img", 100);
        Assert.Equal(0, rig.Monitor.UnreadableFolders);
    }

    [Fact]
    public async Task 種別を省くようになったサーバーで_Runの中を読む途中で切れた後_全部の名前を取得する設定でも_追跡中の画像を消さずに中を読む()
    {
        // 一覧でフォルダと分かる新しい Run の中を読み始め、画像を 1 件返した直後に接続が切れた。その後、一覧も LSTAT もフォルダの種別を答えなくなる。
        // 名前の条件が「*」だと、フォルダと確かめた記録の無い Run は、ファイルの候補として扱われて中へ入らず、追跡中の画像を「消えた」とみなしていた
        // (点検の指摘)。中の一覧を受け始めた時点でフォルダと覚え、次の走査でも中へ入る。
        _remote.Put("run1/a.img", 100);
        _remote.Put("run1/b.img", 100);
        _remote.ListingEntries = list => DropAfter(list, "a.img");
        var rig = await CreateAsync("*");
        _time.Advance(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<SftpConnectionLostException>(() => rig.Monitor.ScanOnceAsync(rig.Session, default));
        Assert.True(rig.Tracker.IsTracked("run1/a.img"));

        _remote.FolderKind = RemoteEntryKind.Unknown;
        _remote.ListingEntries = null;
        _remote.FolderAttributesUnknown = true;
        await Scan(rig);
        Assert.True(rig.Tracker.IsTracked("run1/a.img"), "追跡中の画像を、消えたとみなさない");
        Assert.True(rig.Tracker.IsTracked("run1/b.img"), "次の走査でも中へ入る");
        Assert.Equal(0, rig.Monitor.UnreadableFolders);
        await Fetch(rig, 2);
        AssertFetchedFrom("run1/b.img", "run1/b.img", 100);
    }

    [Fact]
    public async Task LSTATでも種別を答えないサーバーで_中を読む途中で切れたRunを次に開けなくても_ファイルとみなさず_読めないフォルダに数えて画像を残す()
    {
        // 一覧でも LSTAT でもフォルダの種別を返さないサーバー。Run の中を読み始め、画像を 1 件返した直後に接続が切れた。次の走査で Run を開くと、
        // 権限で失敗する (一時的に権限を外された、など)。開けなかった項目をファイルとみなすと、数えずに緑のまま、追跡中の画像を「消えた」とみなし、
        // 10 分は読み直さなかった (点検の指摘)。中の一覧を受け始めた Run はフォルダと覚え、開けなければ読めないフォルダとして数える。
        _remote.FolderKind = RemoteEntryKind.Unknown;
        _remote.FolderAttributesUnknown = true;
        _remote.Put("run1/a.img", 100);
        _remote.Put("run1/b.img", 100);
        _remote.ListingEntries = list => DropAfter(list, "a.img");
        var rig = await CreateAsync();
        _time.Advance(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<SftpConnectionLostException>(() => rig.Monitor.ScanOnceAsync(rig.Session, default));
        Assert.True(rig.Tracker.IsTracked("run1/a.img"));

        _remote.ListingEntries = null;
        _remote.SetFolderUnreadable("run1", true);
        await Scan(rig);
        Assert.True(rig.Tracker.IsTracked("run1/a.img"), "追跡中の画像を、消えたとみなさない");
        Assert.Equal((1, "run1"), (rig.Monitor.UnreadableFolders, rig.Monitor.UnreadableFolderExample));

        // 読めるようになれば、中を読んで取得し、数から外れる。
        _remote.SetFolderUnreadable("run1", false);
        await Fetch(rig, 2);
        Assert.Equal(0, rig.Monitor.UnreadableFolders);
    }

    [Fact]
    public async Task LSTATでも種別を答えないサーバーで_監視を始め直した後_取得の履歴のあるRunを開けなければ_読めないフォルダに数える()
    {
        // 一覧でも LSTAT でもフォルダの種別を返さないサーバー。前の監視で Run の中を取得した。監視を始め直すと、前に開けた記録は消える。
        // その Run を開くと権限で失敗するとき、ファイルとみなすと、数えずに緑のまま、中に増えた画像を取得しなかった (点検の指摘)。
        // 取得の履歴に、その下のファイルがあれば、読めないフォルダとして数える。
        _remote.FolderKind = RemoteEntryKind.Unknown;
        _remote.FolderAttributesUnknown = true;
        _remote.Put("run1/a.img", 100);
        var first = await CreateAsync();
        await Fetch(first, 1);
        Assert.Equal(0, first.Monitor.UnreadableFolders);

        _remote.Put("run1/b.img", 100);
        _remote.SetFolderUnreadable("run1", true);
        var rig = await RestartAsync();
        for (var i = 0; i < 2; i++)
        {
            await Scan(rig);
            Assert.Equal((1, "run1"), (rig.Monitor.UnreadableFolders, rig.Monitor.UnreadableFolderExample));
        }

        // 読めるようになれば、中を読んで取得し、数から外れる。
        _remote.SetFolderUnreadable("run1", false);
        await Fetch(rig, 2);
        AssertFetchedFrom("run1/b.img", "run1/b.img", 100);
        Assert.Equal(0, rig.Monitor.UnreadableFolders);
    }

    /// <summary>一覧で、この名前を返した直後に接続が切れる。</summary>
    private static IEnumerable<RemoteEntry> DropAfter(IEnumerable<RemoteEntry> entries, string name)
    {
        foreach (var entry in entries)
        {
            yield return entry;
            if (entry.Name == name)
            {
                throw new SftpConnectionLostException("応答がありません");
            }
        }
    }

    [Fact]
    public async Task 種別を省くサーバーで_リンクの先の下の前にフォルダと分かったRunは_中を読めるまで間を空けたままにし_その下を転送しない()
    {
        // リンクの先の下の Run のフォルダで、中を読むと 2 回続けて接続が切れた (間を空け、その下の転送も選ばない)。間を空けた後に確かめると、
        // LSTAT が種別を答えない。中を読まないまま間を空けるのをやめると、その下の転送でまた切れ、ほかの Run の転送まで打ち切る (codex2 m5 B)。
        _remote.FolderKind = RemoteEntryKind.Unknown;
        _remote.ListingEntries = list => list.Select(e => e with { Kind = RemoteEntryKind.Unknown });
        _remote.Put(Elsewhere + "/run7/sub/a.img", 100);
        _remote.PutFolderLink("latest", Elsewhere + "/run7");
        var rig = await CreateAsync();
        await Fetch(rig, 1);

        // sub に画像が増え、転送待ちになる。その後、sub の中を読むと接続が切れるようになる。
        _remote.Put(Elsewhere + "/run7/sub/b.img", 100);
        await Scan(rig);
        await Scan(rig);
        Assert.Equal(1, rig.Tracker.GetCounts().Queued);
        _remote.ListingHook = (path, _) => path == "latest/sub" ? throw new SftpConnectionLostException("応答がありません") : Task.CompletedTask;
        for (var i = 0; i < 2; i++)
        {
            _time.Advance(TimeSpan.FromSeconds(5));
            await Assert.ThrowsAsync<SftpConnectionLostException>(() => rig.Monitor.ScanOnceAsync(rig.Session, default));
        }

        Assert.True(_log.Contains("続けて接続が切れました"));
        await Scan(rig);
        Assert.Equal((1, "latest/sub"), (rig.Monitor.UnreadableFolders, rig.Monitor.UnreadableFolderExample));
        Assert.False(rig.Tracker.TryDequeue(out _, out _, out _)); // その下の b.img は、転送に選ばない

        // 間を空けた後で確かめると、LSTAT が種別を答えない。中を読めていないので、間を空けたまま (数え続け、転送もしない)。
        _remote.ListingHook = null;
        _remote.FolderAttributesUnknown = true;
        _time.Advance(RemoteMonitor.FolderDropRetry);
        await Scan(rig);
        await Scan(rig);
        Assert.Equal(1, rig.Monitor.UnreadableFolders);
        Assert.False(rig.Tracker.TryDequeue(out _, out _, out _));

        // 種別を答えるようになれば、中を読み、間を空けるのをやめて、取得する。
        _remote.FolderAttributesUnknown = false;
        await Fetch(rig, 2);
        AssertFetchedFrom("latest/sub/b.img", Elsewhere + "/run7/sub/b.img", 100);
        Assert.Equal(0, rig.Monitor.UnreadableFolders);
    }

    [Fact]
    public async Task 種別を省くサーバーで_確かめると続けて接続が切れた項目も_後でファイルと分かれば_読めないフォルダに数え続けない()
    {
        // 名前が対象に合わない項目 (ファイルかフォルダか分からない) を LSTAT で確かめる途中で、2 回続けて接続が切れた。間を空けた後で、
        // 確かめるとファイルと分かった。続けて切れた記録を残すと、「読めないフォルダ 1 個」のまま消えなかった (点検の指摘)。
        _remote.FolderKind = RemoteEntryKind.Unknown;
        _remote.ListingEntries = list => list.Select(e => e with { Kind = RemoteEntryKind.Unknown });
        _remote.Put("123456/a.img", 100);
        _remote.Put("notes.txt", 10);
        var rig = await CreateAsync();
        await Fetch(rig, 1);

        _remote.AttributeFailure = path => path.EndsWith("/notes.txt", StringComparison.Ordinal) ? new SftpConnectionLostException("応答がありません") : null;
        for (var i = 0; i < 2; i++)
        {
            _time.Advance(TimeSpan.FromMinutes(10)); // ファイルと分かった項目は、10 分たつと確かめ直す
            await Assert.ThrowsAsync<SftpConnectionLostException>(() => rig.Monitor.ScanOnceAsync(rig.Session, default));
        }

        Assert.True(_log.Contains("続けて接続が切れました"));
        await Scan(rig);
        Assert.Equal((1, "notes.txt"), (rig.Monitor.UnreadableFolders, rig.Monitor.UnreadableFolderExample)); // 間を空けている間は、数える

        // 間を空けた後で確かめると、ファイルと分かる。確かめたその走査で、数から外れる (次の走査の片付けを待たない)。
        _remote.AttributeFailure = null;
        _time.Advance(RemoteMonitor.FolderDropRetry);
        await Scan(rig);
        Assert.Equal(0, rig.Monitor.UnreadableFolders);
        await Scan(rig);
        Assert.Equal(0, rig.Monitor.UnreadableFolders);
    }

    [Fact]
    public async Task 種別を省くサーバーで_リンクの先の下の項目を確かめると続けて接続が切れても_後で種別の答えが無ければ_数え続けない()
    {
        // リンクの先の下の、種別の分からない項目 (名前が対象に合わない) を LSTAT で確かめる途中で、2 回続けて接続が切れた。間を空けた後で確かめると、
        // 種別の答えが無い (サーバーが答えない。ファイルのことが多い)。中は読まないので、続けて切れた記録を消す。残すと、「読めないフォルダ 1 個」の
        // まま消えなかった (点検の指摘)。
        _remote.FolderKind = RemoteEntryKind.Unknown;
        _remote.ListingEntries = list => list.Select(e => e with { Kind = RemoteEntryKind.Unknown });
        _remote.Put(Elsewhere + "/run7/a.img", 100);
        _remote.Put(Elsewhere + "/run7/notes.txt", FakeRemote.ContentFor("notes.txt", 10), null, RemoteEntryKind.Unknown); // LSTAT でも種別を答えない
        _remote.PutFolderLink("latest", Elsewhere + "/run7");
        var rig = await CreateAsync();
        await Fetch(rig, 1);
        AssertFetchedFrom("latest/a.img", Elsewhere + "/run7/a.img", 100);
        Assert.Equal(0, rig.Monitor.UnreadableFolders);

        // 種別の答えの無い項目は、しばらく確かめ直さない (codex2 m6 B)。確かめ直す時刻の後で、確かめると接続が切れるようになる。
        _remote.AttributeFailure = path => path.EndsWith("/latest/notes.txt", StringComparison.Ordinal) ? new SftpConnectionLostException("応答がありません") : null;
        _time.Advance(RemoteMonitor.NotFolderRetry);
        for (var i = 0; i < 2; i++)
        {
            _time.Advance(TimeSpan.FromSeconds(5));
            await Assert.ThrowsAsync<SftpConnectionLostException>(() => rig.Monitor.ScanOnceAsync(rig.Session, default));
        }

        Assert.True(_log.Contains("続けて接続が切れました"));
        await Scan(rig);
        Assert.Equal((1, "latest/notes.txt"), (rig.Monitor.UnreadableFolders, rig.Monitor.UnreadableFolderExample)); // 間を空けている間は、数える

        // 間を空けた後で確かめると、種別の答えが無い。数から外れる。
        _remote.AttributeFailure = null;
        _time.Advance(RemoteMonitor.FolderDropRetry);
        await Scan(rig);
        await Scan(rig);
        Assert.Equal(0, rig.Monitor.UnreadableFolders);
    }

    [Fact]
    public async Task リンクの先の下で_同じ名前が種別の無い項目とフォルダとして2回出たら_フォルダとして読む()
    {
        // 同じ名前を一覧で 2 回返す機器で、1 回目は種別が無く、2 回目はフォルダと返す。サーバーは LSTAT でもフォルダの種別を答えない。
        // 名前を 1 つにまとめるとき、先に出た種別の無い方を採ると、リンクの先の下では確かめても種別が分からず、中へ一度も入らなかった
        // (取得の履歴も無いので、黄色にも出ない。codex2 f4 A)。
        _remote.FolderAttributesUnknown = true;
        _remote.ListingEntries = list => list.SelectMany(static e => e.Name == "sub" && e.Kind == RemoteEntryKind.Directory
            ? new[] { e with { Kind = RemoteEntryKind.Unknown }, e }
            : [e]).ToList();
        _remote.Put(Elsewhere + "/run7/sub/a.img", 100);
        _remote.PutFolderLink("latest", Elsewhere + "/run7");
        var rig = await CreateAsync();
        await Fetch(rig, 1);
        AssertFetchedFrom("latest/sub/a.img", Elsewhere + "/run7/sub/a.img", 100);
        Assert.Equal(0, rig.Monitor.UnreadableFolders);
    }

    [Fact]
    public async Task フォルダの数の上限で確かめ切れなかったリンクは_読めないフォルダに数える()
    {
        // 数の上限まで読んだところで走査を切り上げると、確かめていないリンクが残る。その先は読んでいないので、数える (緑にしない)。
        // 理由は、上限で入らなかったフォルダと同じ。取得元と重なると確かめたリンクは、上限が無くても入らないので、数えない。
        for (var i = 1; i <= 3; i++)
        {
            _remote.Put($"10000{i}/a.img", 100);
        }

        _remote.PutFolderLink("in", RootPath + "/100001");
        var rig = await CreateAsync();
        await Scan(rig);
        Assert.Equal(1, TargetLookupsOf("in"));
        Assert.Equal(0, rig.Monitor.UnreadableFolders);

        // 新しいリンク zzz ができ、Run のフォルダにも画像が増えた (3 個とも読み直す)。上限で切り上げると、zzz と in は確かめないまま残る。
        // Run のフォルダは、いちばん古いもの (同じ日時なので、名前の小さい 100001) に入らない。
        _remote.Put(Elsewhere + "/run7/b.img", 110);
        _remote.PutFolderLink("zzz", Elsewhere + "/run7");
        for (var i = 1; i <= 3; i++)
        {
            _remote.Put($"10000{i}/c.img", 100);
        }

        rig.Monitor.FolderLimit = 2;
        await Scan(rig);
        Assert.Equal(0, _remote.ListingsOf("zzz"));
        Assert.Equal(1, TargetLookupsOf("in"));
        Assert.Equal(2, rig.Monitor.UnreadableFolders); // 入らなかった Run のフォルダ 1 個と、確かめなかった zzz (in は数えない)
        Assert.Equal("zzz", rig.Monitor.UnreadableFolderExample);
        Assert.StartsWith("zzz: サブフォルダが多すぎるので (2 個まで)", rig.Monitor.UnreadableFolderReasons[0], StringComparison.Ordinal); // 理由は、リンクの先ではなく上限
        Assert.Contains(rig.Monitor.UnreadableFolderReasons, reason => reason.StartsWith("100001: サブフォルダが多すぎるので (2 個まで)", StringComparison.Ordinal));

        rig.Monitor.FolderLimit = 100;
        await Fetch(rig, 7);
        Assert.Equal(0, rig.Monitor.UnreadableFolders);
    }

    [Fact]
    public async Task 種別を省くサーバーで_リンクだった名前がふつうのフォルダに置き換わったら_フォルダとして読む()
    {
        _remote.FolderKind = RemoteEntryKind.Unknown;
        _remote.ListingEntries = list => list.Select(e => e with { Kind = RemoteEntryKind.Unknown });
        _remote.Put(Elsewhere + "/run7/b.img", 110);
        _remote.PutFolderLink("latest", Elsewhere + "/run7");
        var rig = await CreateAsync();
        await Fetch(rig, 1);
        AssertFetchedFrom("latest/b.img", Elsewhere + "/run7/b.img", 110);

        // リンクが消え、同じ名前の、ふつうのフォルダができる (一覧では、種別が分からない)。
        _remote.Remove("latest");
        _remote.Put("latest/c.img", 120);
        await Fetch(rig, 2);
        Assert.Equal(FakeRemote.ContentFor("latest/c.img", 120), File.ReadAllBytes(Local("latest/c.img")));
        Assert.False(_log.Contains("サーバーに確かめられませんでした"));
    }

    [Fact]
    public async Task ファイルを指していたリンクが_フォルダを指すようになったら_フォルダのリンクとして確かめる()
    {
        // 「*」(すべて) では、リンクの名前も対象の決まりに合う。初めは、ファイルを指すリンクとして取得する。
        _remote.PutLink("data", FakeRemote.ContentFor("data-target", 50));
        var rig = await CreateAsync(pattern: "*");
        await Fetch(rig, 1);
        Assert.True(File.Exists(Local("data")));

        // リンクが付け替えられ、取得元の外のフォルダを指すようになる。
        _remote.Remove("data");
        _remote.Put(Elsewhere + "/run7/b.img", 110);
        _remote.PutFolderLink("data", Elsewhere + "/run7");
        for (var i = 0; i < 4; i++)
        {
            await Scan(rig);
        }

        // フォルダのリンクとして確かめ、中を読む (保存先には、前に取得した同じ名前のファイルがある。それは消さない)。
        Assert.True(_log.Contains("の中も取得します"), "フォルダのリンクとして、中へ入る");
        Assert.True(File.Exists(Local("data")));
        // 保存先の同じ名前のファイルは、そのまま。中のファイルは、置けないので取得待ちに残る (知らせが出る)。
        Assert.Equal(1, rig.Tracker.GetCounts().Pending);
    }

    [Fact]
    public async Task 完成の確認を待っているファイルのリンクが_フォルダを指すようになったら_フォルダのリンクとして確かめる()
    {
        // 「*」(すべて) では、リンクの名前も対象の決まりに合う。見つけただけで、まだ取得していない (完成の確認を待っている)。
        _remote.PutLink("data", FakeRemote.ContentFor("data-target", 50));
        var rig = await CreateAsync(pattern: "*");
        await Scan(rig);
        Assert.Equal(0, rig.Tracker.GetCounts().Completed);
        Assert.Empty(_remote.RealPathLookups);

        // 取得する前に、リンクが付け替えられ、取得元の外のフォルダを指すようになる。
        _remote.Remove("data");
        _remote.Put(Elsewhere + "/run7/b.img", 110);
        _remote.PutFolderLink("data", Elsewhere + "/run7");
        for (var i = 0; i < 4; i++)
        {
            await Scan(rig);
        }

        // 取得済みのリンクの確かめ直しを通らなくても、フォルダのリンクとして確かめ、中へ入る。
        Assert.True(_log.Contains("の中も取得します"), "フォルダのリンクとして、中へ入る");
        await Fetch(rig, 1);
        AssertFetchedFrom("data/b.img", Elsewhere + "/run7/b.img", 110);
        Assert.Equal(1, rig.Tracker.GetCounts().Completed);
    }

    [Theory]
    [InlineData(0)] // 問い合わせが失敗する
    [InlineData(1)] // 答えない
    public async Task リンクの中の取得待ちは_先の場所を確かめられない間も_消えたとはみなさない(int mode)
    {
        _remote.Put(Elsewhere + "/run7/b.img", 110);
        _remote.PutFolderLink("latest", Elsewhere + "/run7");
        var rig = await CreateAsync();
        await Scan(rig);
        Assert.Equal(1, rig.Tracker.GetCounts().Pending);

        _remote.RealPathAnswer = mode == 0 ? _ => throw new RemoteOperationException("failure") : _ => null;
        for (var i = 0; i < 3; i++)
        {
            await Scan(rig);
            Assert.Equal(0, _remote.ListingsOf("latest"));
            Assert.Equal(1, rig.Tracker.GetCounts().Pending);
        }

        Assert.Equal(1, Logged("サーバーに確かめられませんでした"));
        Assert.True(_log.Contains("リンクの先のフォルダを取得元に指定してください"), "利用者のすることを添える");

        _remote.RealPathAnswer = null;
        _time.Advance(TimeSpan.FromMinutes(1));
        await Scan(rig);
        Assert.Equal(1, _remote.ListingsOf("latest"));
        await Fetch(rig, 1);
        AssertFetchedFrom("latest/b.img", Elsewhere + "/run7/b.img", 110);
    }

    [Fact]
    public async Task 取得元がリンクを通るパスでも_取得元の実体の中を指すリンクには入らない()
    {
        // 設定した取得元のパスは、サーバーでは別の場所 (/real/2026A8001) の別名。リンクの先は、その実体の中。
        _remote.Put("123456/a.img", 100);
        _remote.Put(Elsewhere + "/run7/b.img", 110);
        _remote.PutFolderLink("latest", Elsewhere + "/run7");
        _remote.RealPathAnswer = path => path == RootPath ? "/real/2026A8001" : path == RootPath + "/latest" ? "/real/2026A8001/123456" : null;
        var rig = await CreateAsync();
        for (var i = 0; i < 3; i++)
        {
            await Scan(rig);
            Assert.Equal(0, _remote.ListingsOf("latest"));
        }

        Assert.Equal(1, Logged("取得元のフォルダと重なっています"));
        Assert.False(Path.Exists(Local("latest")));
    }

    [Theory]
    [InlineData("*")]
    [InlineData("*.img")]
    public async Task リンクの先のフォルダの下のフォルダにあるリンクにも入らない(string pattern)
    {
        // 本物のフォルダを 1 段はさんだ輪: latest -> run7、run7/sub/back -> run7。
        _remote.Put(Elsewhere + "/run7/sub/c.img", 120);
        _remote.PutFolderLink("latest", Elsewhere + "/run7");
        _remote.PutFolderLink(Elsewhere + "/run7/sub/back", Elsewhere + "/run7");
        var rig = await CreateAsync(pattern);
        await Fetch(rig, 1);
        AssertFetchedFrom("latest/sub/c.img", Elsewhere + "/run7/sub/c.img", 120);
        for (var i = 0; i < 4; i++)
        {
            await Scan(rig);
            Assert.Equal(0, _remote.ListingsOf("latest/sub/back"));
        }

        Assert.False(Path.Exists(Local("latest/sub/back")));
        Assert.Equal(1, rig.Tracker.GetCounts().Completed);
        Assert.Equal(0, rig.Tracker.GetCounts().Pending);
    }

    [Theory]
    [InlineData("*")]
    [InlineData("*.img")]
    public async Task 種別を省くサーバーでも_リンクの先のフォルダの中のリンクには入らない(string pattern)
    {
        _remote.FolderKind = RemoteEntryKind.Unknown;
        _remote.ListingEntries = list => list.Select(e => e with { Kind = RemoteEntryKind.Unknown });
        _remote.Put(Elsewhere + "/run7/b.img", 110);
        _remote.PutFolderLink("latest", Elsewhere + "/run7");
        _remote.PutFolderLink(Elsewhere + "/run7/loop", Elsewhere + "/run7"); // 自分のいるフォルダを指す (輪)
        var rig = await CreateAsync(pattern);
        await Fetch(rig, 1);
        AssertFetchedFrom("latest/b.img", Elsewhere + "/run7/b.img", 110);
        for (var i = 0; i < 4; i++)
        {
            await Scan(rig);
            Assert.Equal(0, _remote.ListingsOf("latest/loop"));
        }

        Assert.False(Path.Exists(Local("latest/loop")));
        Assert.Equal(1, rig.Tracker.GetCounts().Completed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // 一覧に種別の無いサーバー
    public async Task 既定_オフ_では_名前が決まりに合わないリンクの先を_問い合わせもしない(bool omitKinds)
    {
        if (omitKinds)
        {
            _remote.FolderKind = RemoteEntryKind.Unknown;
            _remote.ListingEntries = list => list.Select(e => e with { Kind = RemoteEntryKind.Unknown });
        }

        _remote.Put("123456/a.img", 100);
        _remote.Put(Elsewhere + "/run7/b.img", 110);
        _remote.PutFolderLink("latest", Elsewhere + "/run7");
        var rig = await CreateAsync(folderLinks: false);
        await Fetch(rig, 1);
        for (var i = 0; i < 3; i++)
        {
            await Scan(rig);
            Assert.Equal(0, _remote.ListingsOf("latest"));
        }

        Assert.Equal(0, _remote.TargetLookups);
        Assert.Empty(_remote.RealPathLookups);
        Assert.False(Path.Exists(Local("latest")));
        Assert.Equal(1, rig.Tracker.GetCounts().Completed);
    }

    [Fact]
    public async Task 一度入ったリンクの先が無くなったら_知らせて_毎回は調べ直さず_先が戻ったらまた中を取得する()
    {
        _remote.Put(Elsewhere + "/run7/b.img", 110);
        _remote.PutFolderLink("latest", Elsewhere + "/run7");
        var rig = await CreateAsync();
        await Fetch(rig, 1);

        // リンクが、まだ無いフォルダを指すように付け替えられる。
        _remote.PutFolderLink("latest", "/xustrg9/nowhere");
        await Scan(rig);
        Assert.Equal(1, Logged("の先が、無くなりました"));
        var lookups = TargetLookupsOf("latest");
        for (var i = 0; i < 3; i++)
        {
            await Scan(rig);
            Assert.Equal(0, _remote.ListingsOf("latest"));
            Assert.Equal(0, rig.Monitor.UnreadableFolders); // 先が無いリンクは、消えたフォルダと同じ (読めないフォルダには数えない。ログで知らせる)
        }

        Assert.Equal(lookups, TargetLookupsOf("latest")); // 1 分たつまでは、調べ直さない

        // 先が戻る。1 分後に確かめ直して、また中へ入る。
        _remote.PutFolderLink("latest", Elsewhere + "/run7");
        _remote.Put(Elsewhere + "/run7/c.img", 120);
        _time.Advance(TimeSpan.FromMinutes(1));
        await Scan(rig);
        Assert.Equal(1, _remote.ListingsOf("latest"));
        await Fetch(rig, 2);
        AssertFetchedFrom("latest/c.img", Elsewhere + "/run7/c.img", 120);
        Assert.Equal(2, Logged("の中も取得します"));
        Assert.Equal(0, rig.Monitor.UnreadableFolders);
    }

    [Theory]
    [InlineData("*")]
    [InlineData("*.img")]
    public async Task Runのフォルダの中にあるフォルダのリンクの中も取得し_親のフォルダは省かない(string pattern)
    {
        _remote.Put("123456/a.img", 100);
        _remote.Put(Elsewhere + "/raw/b.img", 110);
        _remote.PutFolderLink("123456/raw", Elsewhere + "/raw");
        var rig = await CreateAsync(pattern);
        await Fetch(rig, 2);
        AssertFetchedFrom("123456/raw/b.img", Elsewhere + "/raw/b.img", 110);

        // 落ち着くまで待つ (ふつうのフォルダなら、ここで中身を覚えて、読まなくなる)。
        for (var i = 0; i < 4; i++)
        {
            _time.Advance(TimeSpan.FromMinutes(1));
            await Scan(rig);
        }

        Assert.Equal(1, _remote.ListingsOf("123456"));
        Assert.Equal(1, _remote.ListingsOf("123456/raw"));

        // リンクの先に、ファイルが増える (親の Run のフォルダの更新日時は、変わらない)。次の走査で見つける。
        _remote.PutPreservingFolderTime(Elsewhere + "/raw/c.img", 120);
        await Scan(rig);
        Assert.Equal(1, rig.Tracker.GetCounts().Pending);
        await Fetch(rig, 3);
        AssertFetchedFrom("123456/raw/c.img", Elsewhere + "/raw/c.img", 120);
    }

    [Fact]
    public async Task リンクの先のフォルダを読めない間も_中の取得待ちは_消えたとはみなさない()
    {
        _remote.Put(Elsewhere + "/run7/b.img", 110);
        _remote.PutFolderLink("latest", Elsewhere + "/run7");
        var rig = await CreateAsync();
        await Scan(rig);
        Assert.Equal(1, rig.Tracker.GetCounts().Pending);

        _remote.SetFolderUnreadable(Elsewhere + "/run7", true);
        for (var i = 0; i < 3; i++)
        {
            await Scan(rig);
            Assert.Equal(1, rig.Tracker.GetCounts().Pending);
            Assert.Equal((1, "latest"), (rig.Monitor.UnreadableFolders, rig.Monitor.UnreadableFolderExample));
        }

        Assert.True(_log.Contains("latest を読めませんでした"));
        Assert.Equal(["latest: 読む権限がありません (施設に確かめてください)"], rig.Monitor.UnreadableFolderReasons);
        _remote.SetFolderUnreadable(Elsewhere + "/run7", false);
        await Fetch(rig, 1);
        AssertFetchedFrom("latest/b.img", Elsewhere + "/run7/b.img", 110);
        Assert.Equal(0, rig.Monitor.UnreadableFolders);
        Assert.Empty(rig.Monitor.UnreadableFolderReasons);
    }

    [Fact]
    public async Task リンクの先を確かめている途中で接続が切れても_中の取得待ちは残り_次の走査で続ける()
    {
        _remote.Put(Elsewhere + "/run7/b.img", 110);
        _remote.PutFolderLink("latest", Elsewhere + "/run7");
        var rig = await CreateAsync();
        await Scan(rig);
        Assert.Equal(1, rig.Tracker.GetCounts().Pending);

        _remote.RealPathAnswer = _ => throw new SftpConnectionLostException("応答がありません");
        _time.Advance(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<SftpConnectionLostException>(() => rig.Monitor.ScanOnceAsync(rig.Session, default));
        Assert.Equal(1, rig.Tracker.GetCounts().Pending);

        _remote.RealPathAnswer = null;
        await Fetch(rig, 1);
        AssertFetchedFrom("latest/b.img", Elsewhere + "/run7/b.img", 110);
    }

    [Fact]
    public async Task 先を確かめると続けて接続が切れるリンクは_間を空け_その間の走査は最後まで終わる()
    {
        _remote.Put(Elsewhere + "/run7/b.img", 110);
        _remote.PutFolderLink("bad", Elsewhere + "/run7");
        var rig = await CreateAsync();
        _remote.TargetAnswer = (name, entry) => name == "bad" ? throw new SftpConnectionLostException("応答がありません") : entry;
        for (var i = 0; i < 2; i++)
        {
            _time.Advance(TimeSpan.FromSeconds(5));
            await Assert.ThrowsAsync<SftpConnectionLostException>(() => rig.Monitor.ScanOnceAsync(rig.Session, default));
        }

        Assert.True(_log.Contains("続けて接続が切れました"), "間を空けて確かめることを知らせる");

        // 3 回目からは、そのリンクを確かめずに、走査を最後まで終える (毎回確かめて切れると、走査が一度も最後まで終わらない)。
        var lookups = TargetLookupsOf("bad");
        for (var i = 0; i < 3; i++)
        {
            await Scan(rig);
            Assert.Equal((1, "bad"), (rig.Monitor.UnreadableFolders, rig.Monitor.UnreadableFolderExample)); // 間を空けている間も、数える
        }

        Assert.Equal(lookups, TargetLookupsOf("bad"));
        Assert.Equal(["bad: 中を読んでいる途中で、続けて接続が切れました (間を空けて読み直します)"], rig.Monitor.UnreadableFolderReasons);

        // 30 秒たったら、また確かめる。確かめられれば、中へ入る。
        _remote.TargetAnswer = null;
        _time.Advance(RemoteMonitor.FolderDropRetry);
        await Fetch(rig, 1);
        AssertFetchedFrom("bad/b.img", Elsewhere + "/run7/b.img", 110);
        Assert.Equal(0, rig.Monitor.UnreadableFolders);
    }

    [Fact]
    public async Task 種別を省くサーバーで_確かめられないリンクが多くても_後ろのふつうのフォルダに順番が回る()
    {
        _remote.FolderKind = RemoteEntryKind.Unknown;
        _remote.ListingEntries = list => list.Select(e => e with { Kind = RemoteEntryKind.Unknown });

        // 先を確かめられないリンクが 300 個。一覧からは種別が分からないので、1 個ずつ LSTAT で確かめる (1 回の走査で 256 個まで)。
        for (var i = 0; i < 300; i++)
        {
            _remote.PutFolderLink($"bad{i:000}", Elsewhere + $"/x{i:000}");
            _remote.SetTargetUnreadable($"bad{i:000}", true);
        }

        // ふつうの Run のフォルダ。確かめる順で、リンクの後ろになる。
        _remote.Put("zzz/b.img", 110);
        _remote.SetFolderModified("zzz", new DateTime(2019, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        var rig = await CreateAsync();
        await Scan(rig);
        Assert.Equal(0, _remote.ListingsOf("zzz"));
        Assert.Equal(256, rig.Monitor.UnreadableFolders); // 確かめる順番を待っている 44 個と zzz は、数えない

        // 次の走査では、リンクと分かった 256 個を LSTAT し直さない。残りの 44 個と zzz を確かめ、zzz の中を読む。
        await Scan(rig);
        Assert.Equal(1, _remote.ListingsOf("zzz"));
        Assert.Equal(300, rig.Monitor.UnreadableFolders);
        await Fetch(rig, 1);
        Assert.Equal(FakeRemote.ContentFor("zzz/b.img", 110), File.ReadAllBytes(Local("zzz/b.img")));
    }

    [Fact]
    public async Task 種別を省くサーバーで_確かめられないリンクだった名前が_ふつうのフォルダに置き換わったら_次の走査でフォルダとして読む()
    {
        _remote.FolderKind = RemoteEntryKind.Unknown;
        _remote.ListingEntries = list => list.Select(e => e with { Kind = RemoteEntryKind.Unknown });
        _remote.PutFolderLink("x", Elsewhere + "/secret");
        _remote.SetTargetUnreadable("x", true);
        var rig = await CreateAsync();
        await Scan(rig);
        Assert.Equal(1, Logged("サーバーに確かめられませんでした")); // 1 分は、確かめ直さない

        // リンクが消え、同じ名前の、ふつうのフォルダができる (一覧では、種別が分からない。更新日時は変わる)。
        _remote.SetTargetUnreadable("x", false);
        _remote.Remove("x");
        _remote.Put("x/b.img", 110);
        await Scan(rig);

        // リンクとして待たずに、LSTAT で確かめ直して、フォルダとして読む。
        Assert.Equal(1, _remote.ListingsOf("x"));
        Assert.Equal(1, rig.Tracker.GetCounts().Pending);
    }

    [Fact]
    public async Task 取得元と重なるリンクだった名前が_ふつうのフォルダを経て_外を指すリンクになっても_前の判断を引き継がない()
    {
        _remote.Put("123456/a.img", 100);
        _remote.PutFolderLink("x", RootPath + "/123456"); // 取得元の中を指す
        var rig = await CreateAsync();
        await Scan(rig);
        Assert.Equal(1, Logged("取得元のフォルダと重なっています"));

        // リンクが消え、同じ名前の、ふつうのフォルダができる。中のファイルを見つける (取得待ち)。
        _remote.Remove("x");
        _remote.Put("x/b.img", 110);
        await Scan(rig);
        Assert.Equal(2, rig.Tracker.GetCounts().Pending);

        // 10 分たたないうちに、そのフォルダが取得元の外へ移され、x は、移した先へのリンクになる。
        _remote.Remove("x/b.img");
        _remote.Put(Elsewhere + "/moved/b.img", 110);
        _remote.PutFolderLink("x", Elsewhere + "/moved");
        await Scan(rig);

        // 前の「取得元と重なる」の判断のまま待たずに、確かめ直して、中へ入る。x/b.img を、消えたとはみなさない。
        Assert.Equal(2, rig.Tracker.GetCounts().Pending);
        Assert.Equal(1, Logged("の中も取得します"));
    }

    [Fact]
    public async Task 要確認になったファイルのリンクが_フォルダを指すようになったら_フォルダのリンクとして確かめる()
    {
        // 「*」(すべて) では、リンクの名前も対象の決まりに合う。ファイルを指すリンクの転送が失敗を重ね、要確認になっている。
        _remote.PutLink("data", FakeRemote.ContentFor("data-target", 50));
        var rig = await CreateAsync(pattern: "*");
        for (var i = 0; i < 6 && rig.Tracker.GetCounts().Queued == 0; i++)
        {
            await Scan(rig);
        }

        Assert.True(rig.Tracker.TryDequeue(out var file, out _, out _));
        rig.Tracker.MarkNeedsAttention(file, "転送に失敗しました (試験)");
        Assert.Equal(1, rig.Tracker.GetCounts().NeedsAttention);

        // リンクが付け替えられ、取得元の外のフォルダを指すようになる。ファイルの側は、要確認のリンクの先を調べ直さない。
        _remote.Remove("data");
        _remote.Put(Elsewhere + "/run7/b.img", 110);
        _remote.PutFolderLink("data", Elsewhere + "/run7");

        // 最初の走査で「先はフォルダではない」と確かめたリンクなので、調べ直すのは 10 分後。
        _time.Advance(TimeSpan.FromMinutes(10));
        for (var i = 0; i < 4; i++)
        {
            await Scan(rig);
        }

        // サブフォルダを歩く側が先を調べ、フォルダのリンクとして、中へ入る。
        Assert.True(_log.Contains("の中も取得します"), "フォルダのリンクとして、中へ入る");
        Assert.Equal(1, _remote.ListingsOf("data"));
    }

    [Fact]
    public async Task ファイルのリンクを取得しない設定でも_中へ入るフォルダのリンクは_取得していないリンクに数えない()
    {
        _remote.Put(Elsewhere + "/run7/b.img", 110);
        _remote.PutFolderLink("latest", Elsewhere + "/run7");
        _remote.PutLink("alias.img", FakeRemote.ContentFor("alias", 50));
        var rig = await CreateAsync(pattern: "*", fileLinks: false);
        await Scan(rig);
        Assert.Equal(1, rig.Monitor.SkippedSymlinks); // ファイルのリンクの 1 件だけ
        Assert.True(_log.Contains("シンボリックリンクが 1 件ありますが、取得していません"));
        await Fetch(rig, 1);
        AssertFetchedFrom("latest/b.img", Elsewhere + "/run7/b.img", 110);
        Assert.Equal(1, rig.Monitor.SkippedSymlinks);
    }

    [Fact]
    public async Task 最初の走査で入ったリンクの中のファイルは_監視の前からあったものとして扱う()
    {
        // 「*」(すべて) では、リンクの名前も対象の決まりに合う。最初の走査の中で、先を調べて入る。
        _remote.Put(Elsewhere + "/run7/b.img", 110);
        _remote.PutFolderLink("latest", Elsewhere + "/run7");
        var rig = await CreateAsync(pattern: "*");
        await Scan(rig);
        Assert.Equal(1, _remote.ListingsOf("latest"));
        Assert.Equal(1, rig.Tracker.GetCounts().Pending);
        Assert.Equal(0, rig.Tracker.GetCounts().PendingLive); // 監視中の新着には数えない
    }

    [Fact]
    public void SSHのライブラリの内部の形が想定どおりで_パスの正規の形を問い合わせられる()
    {
        // ライブラリを更新して形が変わったら、ここで気付く (そのときは、設定をオンにしても、どのリンクの中へも入らなくなる)。
        var session = typeof(Renci.SshNet.SftpClient).Assembly.GetType("Renci.SshNet.Sftp.SftpSession");
        Assert.NotNull(session);
        var method = session.GetMethod(
            "RequestRealPathAsync",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic,
            [typeof(string), typeof(bool), typeof(CancellationToken)]);
        Assert.NotNull(method);
        Assert.Equal(typeof(Task<KeyValuePair<string, Renci.SshNet.Sftp.SftpFileAttributes>[]>), method.ReturnType);
    }
}
