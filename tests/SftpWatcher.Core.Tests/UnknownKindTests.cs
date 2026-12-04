using Microsoft.Extensions.Time.Testing;
using SftpWatcher.Core;
using SftpWatcher.Core.Sftp;

namespace SftpWatcher.Core.Tests;

/// <summary>
/// 一覧に種別や属性を含めない機器 (個別の LSTAT では分かる) を相手にしたときの、確かめる順番・上限・知らせ方。
/// </summary>
public sealed class UnknownKindTests : IDisposable
{
    private static readonly DateTime T0 = new(2026, 11, 25, 0, 0, 0, DateTimeKind.Utc);

    private readonly TempDirectory _dir = new();
    private readonly FakeRemote _remote = new();
    private readonly ListLog _log = new();
    private readonly FakeTimeProvider _time = new();
    private LocalFileStore? _store;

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
        FilePattern = "*.img", // 名前で絞る設定 (0.2.0 までの既定) のときの確かめ
        ScanInterval = TimeSpan.FromSeconds(10),
        StabilityInterval = TimeSpan.FromSeconds(2),
        MinimumFreeSpace = 0,
    };

    /// <summary>一覧では種別も大きさも日時も返さない機器にする (個別の問い合わせには、これまでどおり答える)。</summary>
    private void HideKindsInListing() =>
        _remote.ListingEntries = list => list.Select(e => e with { Kind = RemoteEntryKind.Unknown, Size = -1, LastWriteTimeUtc = DateTime.MinValue });

    private (FileStateTracker Tracker, RemoteMonitor Monitor) Create(WatchOptions options)
    {
        _store = new LocalFileStore(_dir.Path, "id");
        _store.Initialize();
        var tracker = new FileStateTracker(options, _store, _time);
        return (tracker, new RemoteMonitor(options, tracker, new WatcherMetrics(_time), _log, _time));
    }

    private async Task<ISftpSession> Connect(WatchOptions options)
    {
        var session = _remote.Create(options.Connection);
        await session.ConnectAsync(default);
        return session;
    }

    private int LogCount(string text) => _log.Entries.Count(e => e.Message.Contains(text, StringComparison.Ordinal));

    [Fact]
    public async Task 監視の間隔が長くても_フォルダか確かめる順番は_後ろの項目まで回る()
    {
        // 種別を返さない機器で、名前の条件に合わない項目 (ここでは、取得しないファイルの名前に合うファイル) が、1 回の走査で確かめる上限 (256 個) より多い。
        // ファイルと分かった項目を確かめ直すまでの間が、監視の間隔より短いと、毎回、名前順で前の 256 個を確かめ直すだけになり、
        // 後ろのフォルダ (z.tmp) の番が来ない (codex2 k12)。
        var remote = new FakeRemote { Root = "/data/run1", FolderKind = RemoteEntryKind.Unknown };
        for (var i = 0; i < 300; i++)
        {
            remote.Put($"a{i:D3}.tmp", FakeRemote.ContentFor($"a{i:D3}.tmp", 10), T0, RemoteEntryKind.Unknown);
        }

        remote.Put("z.tmp/data.img", 100);
        remote.SetFolderModified("z.tmp", T0.AddDays(-1)); // 確かめる順は、一覧で新しいものから。フォルダが最後に来る
        var options = Options() with { FilePattern = "*", ExcludePattern = "*.tmp", ScanInterval = TimeSpan.FromMinutes(15) };
        var (tracker, monitor) = Create(options);
        var session = remote.Create(options.Connection);
        await session.ConnectAsync(default);
        for (var scan = 0; scan < 4 && !tracker.IsTracked("z.tmp/data.img"); scan++)
        {
            await monitor.ScanOnceAsync(session, default);
            _time.Advance(options.ScanInterval);

            // 確かめる数の上限のために次の走査へ回した項目は、順番を待っているだけ。読めないフォルダには数えない (codex2 m2)。
            Assert.Equal(0, monitor.UnreadableFolders);
        }

        Assert.True(tracker.IsTracked("z.tmp/data.img"), "除外の名前のフォルダの中の画像を見つける");
        Assert.Equal(1, tracker.GetCounts().Tracked);
    }

    [Fact]
    public async Task ファイルと分かった項目の確かめ直しより_まだ確かめていない新しいRunを先に確かめる()
    {
        // 種別を返さない機器で、名前の条件 (*.img) に合わない項目が 300 個ある。ファイルと分かった項目は、確かめ直す時刻にまとめて戻る。
        // その走査で一覧の順に確かめ直すと、後から現れた Run (まだ確かめていない) に順番が回らず、順番待ちの間は数えないので、
        // 緑のまま取得が遅れた (codex2 m7 B)。確かめ直しは、まだ確かめていない項目の後に回す。
        var remote = new FakeRemote { Root = "/data/run1", FolderKind = RemoteEntryKind.Unknown };
        for (var i = 0; i < 300; i++)
        {
            remote.Put($"a{i:D3}.tmp", FakeRemote.ContentFor($"a{i:D3}.tmp", 10), T0, RemoteEntryKind.Unknown);
        }

        var options = Options();
        var (tracker, monitor) = Create(options);
        var session = remote.Create(options.Connection);
        await session.ConnectAsync(default);
        await monitor.ScanOnceAsync(session, default);
        _time.Advance(options.ScanInterval);
        await monitor.ScanOnceAsync(session, default);

        // 確かめ直す時刻の後に、新しい Run が現れる (一覧では、ファイルより古い日時に見える)。最初の走査で、その中の画像を見つける。
        _time.Advance(RemoteMonitor.NotFolderRetry);
        remote.Put("0001/data.img", 100);
        remote.SetFolderModified("0001", T0.AddDays(-1));
        remote.SelfLookupNames.Clear();
        await monitor.ScanOnceAsync(session, default);
        Assert.True(tracker.IsTracked("0001/data.img"), "まだ確かめていない Run を先に確かめる");

        // 確かめ直しも、残りの数で進む (Run に 1 つ使った残り)。
        Assert.Equal(RemoteMonitor.MaxFolderProbes - 1, remote.SelfLookupNames.Count(n => n.EndsWith(".tmp", StringComparison.Ordinal)));
        Assert.Equal(0, monitor.UnreadableFolders);
    }

    [Fact]
    public async Task 確かめられなかった項目が上限より多くても_まだ確かめていない新しいRunを先に確かめる()
    {
        // 種別を返さない機器で、LSTAT が権限で失敗する項目が 300 個 (確かめる数の上限より多い)。確かめ直しの時刻を過ぎた後、これを一覧の順に
        // 確かめ直すと、走査が 1 分より長くおきのとき、毎回それで上限を使い切り、後ろに現れた新しい Run (まだ確かめていない) に順番が
        // 回らなかった (codex2 m8 B)。確かめられなかった項目の確かめ直しも、まだ確かめていない項目の後に回す。
        var remote = new FakeRemote { Root = "/data/run1", FolderKind = RemoteEntryKind.Unknown };
        for (var i = 0; i < 300; i++)
        {
            var name = $"0000_{i:D3}";
            remote.Put(name, FakeRemote.ContentFor(name, 10), T0, RemoteEntryKind.Unknown);
            remote.SetAttributesUnreadable(name, true);
        }

        var options = Options();
        var (tracker, monitor) = Create(options);
        var session = remote.Create(options.Connection);
        await session.ConnectAsync(default);
        await monitor.ScanOnceAsync(session, default);
        _time.Advance(TimeSpan.FromSeconds(10));
        await monitor.ScanOnceAsync(session, default);
        Assert.Equal(300, monitor.UnreadableFolders);

        // 2 分後 (全部の確かめ直しの時刻が来ている) に、新しい Run が現れる (一覧では最も古く、確かめる順で最後)。その走査で、中の画像を見つける。
        _time.Advance(TimeSpan.FromMinutes(2));
        remote.Put("0001/data.img", 100);
        remote.SetFolderModified("0001", T0.AddDays(-1));
        await monitor.ScanOnceAsync(session, default);
        Assert.True(tracker.IsTracked("0001/data.img"), "まだ確かめていない Run を先に確かめる");

        // 確かめられなかった項目は、順番を待つ間も数え続ける。
        Assert.Equal(300, monitor.UnreadableFolders);
    }

    [Fact]
    public async Task 中へ入るフォルダの数の上限ちょうどでも_ファイルと分かる項目の確かめ直しを_入らなかったフォルダに数えない()
    {
        // 一覧に種別を含めない機器で、名前の条件 (*.img) に合わないファイル 000.dat と、Run のフォルダが 2 個。中へ入るフォルダの数の上限を 2 にする。
        // ファイルと分かった 000.dat の確かめ直しの時期が来た走査で、Run を 2 個読んだ後、確かめる前に数の上限で止め、「入らなかったフォルダ」に
        // 数えていた。フォルダを全部読めたのに、黄色が消えなかった (codex2 m8 B)。種別を確かめてから、数の上限を見る。
        var remote = new FakeRemote { Root = "/data/run1" };
        remote.ListingEntries = list => list.Select(e => e with { Kind = RemoteEntryKind.Unknown });
        remote.Put("000.dat", FakeRemote.ContentFor("000.dat", 10), T0);
        remote.Put("0001/data.img", 100);
        remote.Put("0002/data.img", 100);
        remote.SetFolderModified("0001", T0.AddDays(-1)); // 確かめる順は、一覧で新しいものから。000.dat を先に確かめる
        remote.SetFolderModified("0002", T0.AddDays(-1));
        var options = Options();
        var (tracker, monitor) = Create(options);
        monitor.FolderLimit = 2;
        var session = remote.Create(options.Connection);
        await session.ConnectAsync(default);
        await monitor.ScanOnceAsync(session, default);
        Assert.Equal(2, tracker.GetCounts().Tracked);
        Assert.Equal(0, monitor.UnreadableFolders);

        // 確かめ直す時期の後。Run を 2 個読んだ後で 000.dat を確かめ直し、ファイルと分かる。数えない。
        _time.Advance(RemoteMonitor.NotFolderRetry);
        remote.SelfLookupNames.Clear();
        await monitor.ScanOnceAsync(session, default);
        Assert.Contains("000.dat", remote.SelfLookupNames);
        Assert.Equal(0, monitor.UnreadableFolders);
    }

    [Fact]
    public async Task 中へ入るフォルダの数の上限に達した後も_列に残った項目の種別を確かめ_ファイルは入らなかったフォルダに数えない()
    {
        // 一覧に種別を含めない機器で、中へ入るフォルダの数の上限を 1 にする。名前順に Run のフォルダ 0001・0002 と、ファイル 0003.dat。
        // 上限に達した後、列に残った項目を確かめずに「入らなかったフォルダ」に数えると、ファイルまで数えていた。種別を確かめてから数える。
        var remote = new FakeRemote { Root = "/data/run1" };
        remote.ListingEntries = list => list.Select(e => e with { Kind = RemoteEntryKind.Unknown });
        remote.Put("0001/data.img", 100);
        remote.Put("0002/data.img", 100);
        remote.Put("0003.dat", FakeRemote.ContentFor("0003.dat", 10), T0);
        var options = Options();
        var (tracker, monitor) = Create(options);
        monitor.FolderLimit = 1;
        var session = remote.Create(options.Connection);
        await session.ConnectAsync(default);
        await monitor.ScanOnceAsync(session, default);
        Assert.True(tracker.IsTracked("0001/data.img"));
        Assert.Contains("0003.dat", remote.SelfLookupNames);
        Assert.Equal((1, "0002"), (monitor.UnreadableFolders, monitor.UnreadableFolderExample));
    }

    [Fact]
    public async Task 中へ入るフォルダの数の上限に当たる走査でも_後に回した項目を確かめ_いちばん新しいRunを次の走査で読む()
    {
        // 種別を返さない機器で、中へ入るフォルダの数の上限を 1 にし、Run のフォルダを 3 個置く。いちばん新しい 0001 だけ、最初の LSTAT が
        // 権限で失敗し、その後は答える。確かめ直しを後に回したまま、上限で走査を打ち切ると、0001 を確かめ直せず、いつまでも読まなかった
        // (codex2 m9 B)。上限に達した後も、後に回した項目は確かめ、フォルダと分かれば、次の走査で入る (上限を超える分は古いものから外すので、
        // いちばん新しい 0001 は外さない。0.3.6)。
        var remote = new FakeRemote { Root = "/data/run1", FolderKind = RemoteEntryKind.Unknown };
        remote.Put("0001/data.img", 100);
        remote.Put("0002/data.img", 100);
        remote.Put("0003/data.img", 100);
        remote.SetFolderModified("0001", DateTime.UtcNow.AddDays(1));
        remote.SetAttributesUnreadable("0001", true);
        var options = Options();
        var (tracker, monitor) = Create(options);
        monitor.FolderLimit = 1;
        var session = remote.Create(options.Connection);
        await session.ConnectAsync(default);
        await monitor.ScanOnceAsync(session, default);
        Assert.False(tracker.IsTracked("0001/data.img"));
        Assert.True(tracker.IsTracked("0002/data.img"));

        // 答えるようになる。確かめ直す時刻 (1 分後) の走査で確かめ直し、次の走査で、いちばん新しい 0001 を読む。
        remote.SetAttributesUnreadable("0001", false);
        for (var scan = 0; scan < 3 && !tracker.IsTracked("0001/data.img"); scan++)
        {
            _time.Advance(TimeSpan.FromMinutes(1));
            await monitor.ScanOnceAsync(session, default);
        }

        Assert.True(tracker.IsTracked("0001/data.img"), "いちばん新しい Run を読む");
    }

    [Fact]
    public async Task LSTATでも種別を答えない機器で_数の上限に当たる走査でも_ファイルからフォルダに変わった名前順で前の項目を開いて読む()
    {
        // 一覧でも LSTAT でも種別を返さない機器で、中へ入るフォルダの数の上限を 1 にする。名前順で先頭の 0001 は、初めはファイル
        // (開けないのでファイルとみなし、しばらく確かめ直さない)。後で同じ名前の Run のフォルダに変わる。確かめ直しを後に回すと、上限のある走査では
        // 毎回、開いて確かめる前に上限に当たり、名前順で前なのに、いつまでも読まなかった (codex2 m9 B)。次の走査では、後に回さずに開いて確かめる。
        var remote = new FakeRemote { Root = "/data/run1", FolderKind = RemoteEntryKind.Unknown, FolderAttributesUnknown = true };
        remote.Put("0001", FakeRemote.ContentFor("0001", 10), T0, RemoteEntryKind.Unknown);
        remote.Put("0002/data.img", 100);
        remote.Put("0003/data.img", 100);
        var options = Options();
        var (tracker, monitor) = Create(options);
        monitor.FolderLimit = 1;
        var session = remote.Create(options.Connection);
        await session.ConnectAsync(default);
        await monitor.ScanOnceAsync(session, default);
        Assert.True(tracker.IsTracked("0002/data.img"));

        // 0001 が Run のフォルダに変わる。確かめ直す時期の後の走査と、その次の走査で、0001 を開いて読む。
        remote.Remove("0001");
        remote.Put("0001/data.img", 100);
        _time.Advance(RemoteMonitor.NotFolderRetry);
        for (var scan = 0; scan < 2 && !tracker.IsTracked("0001/data.img"); scan++)
        {
            _time.Advance(TimeSpan.FromSeconds(10));
            await monitor.ScanOnceAsync(session, default);
        }

        Assert.True(tracker.IsTracked("0001/data.img"), "名前順で先頭の Run を開いて読む");
    }

    [Fact]
    public async Task 数の上限に当たる走査で_LSTATでも種別を答えないRunを後に回しても_次の走査で名前の順に開いて読む()
    {
        // 一覧でも LSTAT でもフォルダの種別を返さない機器で、中へ入るフォルダの数の上限を 1 にする。名前順で、種別を確かめる新しいファイル 240 個
        // (走査のたびに新しい名前に入れ替わる) の後に、種別を答えない Run の 0001、一覧でフォルダと分かる Run の 0002。0001 は確かめる順番が後に回り、
        // 確かめたときには 0002 が上限を使っていて、開いて確かめられなかった。次の走査でも同じで、名前順で前なのに、いつまでも読まなかった
        // (codex2 m10 B)。次の走査では、後に回さずに名前の順で確かめて開く。
        var remote = new FakeRemote { Root = "/data/run1", FolderAttributesUnknown = true };
        remote.ListingEntries = list => list.Select(e => e.Name == "0002" ? e : e with { Kind = RemoteEntryKind.Unknown });
        remote.Put("0001/data.img", 100);
        remote.Put("0002/data.img", 100);
        var options = Options();
        var (tracker, monitor) = Create(options);
        monitor.FolderLimit = 1;
        var session = remote.Create(options.Connection);
        await session.ConnectAsync(default);
        var flood = new List<string>();
        for (var scan = 1; !tracker.IsTracked("0001/data.img"); scan++)
        {
            Assert.True(scan <= 2, "名前順で先頭の Run を、次の走査で開いて読む");
            foreach (var name in flood)
            {
                remote.Remove(name);
            }

            flood.Clear();
            for (var i = 0; i < RemoteMonitor.MaxFolderProbes - RemoteMonitor.ReprobeShare; i++)
            {
                var name = $"0000_{scan}_{i:D3}.dat";
                remote.Put(name, FakeRemote.ContentFor(name, 10), T0);
                flood.Add(name);
            }

            _time.Advance(TimeSpan.FromSeconds(10));
            await monitor.ScanOnceAsync(session, default);
        }

        Assert.Equal((1, "0002"), (monitor.UnreadableFolders, monitor.UnreadableFolderExample));
    }

    [Fact]
    public async Task 数の上限に当たる走査で_続けて切れたので後に回したRunも_切れなくなれば読む()
    {
        // 中へ入るフォルダの数の上限を 1 にし、Run のフォルダを 3 個置く。いちばん新しい 0001 は、中を読むと 2 回続けて接続が切れた
        // (間を空け、ほかのフォルダの後に回して読む)。その後は切れない。後に回したままだと、上限に当たる走査では、毎回ほかのフォルダが
        // 上限を使い、0001 はいつまでも読まれなかった (codex2 m10 B)。上限を超えた分は古いものから外すので (0.3.6)、0001 は外さずに読む。
        var remote = new FakeRemote { Root = "/data/run1" };
        remote.Put("0001/data.img", 100);
        remote.Put("0002/data.img", 100);
        remote.Put("0003/data.img", 100);
        remote.SetFolderModified("0001", DateTime.UtcNow.AddDays(1));
        var dropping = true;
        remote.ListingHook = (path, _) => dropping && path == "0001" ? throw new SftpConnectionLostException("応答がありません") : Task.CompletedTask;
        var options = Options();
        var (tracker, monitor) = Create(options);
        monitor.FolderLimit = 1;
        var session = remote.Create(options.Connection);
        await session.ConnectAsync(default);
        // 続けて切れたフォルダとして間を空けるまで、走査を繰り返す (同時に読んでいた一覧で切れた回は、どのフォルダのせいか決めない)。
        // 間を空けている間の走査は、0001 を読まずに最後まで終える。その後は切れない。
        var finished = false;
        for (var i = 0; i < 5 && !finished; i++)
        {
            _time.Advance(TimeSpan.FromSeconds(10));
            try
            {
                await monitor.ScanOnceAsync(session, default);
                finished = true;
            }
            catch (SftpConnectionLostException)
            {
            }
        }

        Assert.True(finished, "続けて切れたフォルダは、間を空けて、走査を最後まで終える");
        Assert.False(tracker.IsTracked("0001/data.img"));
        dropping = false;
        for (var scan = 0; scan < 3 && !tracker.IsTracked("0001/data.img"); scan++)
        {
            _time.Advance(RemoteMonitor.FolderDropRetryLimit);
            await monitor.ScanOnceAsync(session, default);
        }

        Assert.True(tracker.IsTracked("0001/data.img"), "いちばん新しい Run を読む");
        Assert.Equal((2, "0003"), (monitor.UnreadableFolders, monitor.UnreadableFolderExample));
    }

    [Fact]
    public async Task 前に確かめられなかった項目は_確かめる順番を待つ間も_読めないフォルダに数え続ける()
    {
        // 種別を返さない機器で、LSTAT が権限で失敗する項目が、1 回の走査で確かめる上限 (256 個) より多い (300 個)。
        // 確かめ直しの時刻が来た後、上限のために順番を待つ間も、前に失敗した項目は数え続ける (警告が消えたり出たりしないように。codex2 m3 B)。
        var remote = new FakeRemote { Root = "/data/run1", FolderKind = RemoteEntryKind.Unknown };
        for (var i = 0; i < 300; i++)
        {
            var name = $"0000_{i:D3}";
            remote.Put(name, FakeRemote.ContentFor(name, 10), T0, RemoteEntryKind.Unknown);
            remote.SetAttributesUnreadable(name, true);
        }

        var options = Options();
        var (_, monitor) = Create(options);
        var session = remote.Create(options.Connection);
        await session.ConnectAsync(default);

        // 1 回目: 256 個を確かめて失敗。残りの 44 個は、まだ確かめていない (順番待ち) ので数えない。
        await monitor.ScanOnceAsync(session, default);
        Assert.Equal(256, monitor.UnreadableFolders);

        // 2 回目 (10 秒後): 失敗した 256 個は確かめ直すまで数え続け、残りの 44 個を確かめて失敗する。
        _time.Advance(TimeSpan.FromSeconds(10));
        await monitor.ScanOnceAsync(session, default);
        Assert.Equal(300, monitor.UnreadableFolders);

        // 3 回目 (2 分後。全部の確かめ直しの時刻が来ている): 256 個を確かめ直し、44 個は順番を待つ。前に失敗したので、数え続ける。
        _time.Advance(TimeSpan.FromMinutes(2));
        await monitor.ScanOnceAsync(session, default);
        Assert.Equal(300, monitor.UnreadableFolders);
        Assert.Equal(1, _log.Entries.Count(e => e.Level == LogLevel.Warning && e.Message.Contains("フォルダか確かめられませんでした", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task LSTATに失敗した項目も_答えるようになれば_確かめ直した走査で数から外れる()
    {
        // 一覧が種別を返さない機器で、LSTAT が失敗する項目は、読めないフォルダに数える (フォルダかもしれない)。
        // 答えるようになれば、確かめ直す時刻 (1 分後) の走査で、数から外れて緑に戻る (黄色が残り続けない)。
        var remote = new FakeRemote { Root = "/data/run1" };
        remote.ListingEntries = list => list.Select(e => e with { Kind = RemoteEntryKind.Unknown, Size = -1, LastWriteTimeUtc = DateTime.MinValue });
        var names = new[] { "note_a", "note_b", "note_c" };
        foreach (var name in names)
        {
            remote.Put(name, FakeRemote.ContentFor(name, 10), T0);
            remote.SetAttributesUnreadable(name, true);
        }

        var options = Options();
        var (_, monitor) = Create(options);
        var session = remote.Create(options.Connection);
        await session.ConnectAsync(default);
        await monitor.ScanOnceAsync(session, default);
        Assert.Equal((3, "note_c"), (monitor.UnreadableFolders, monitor.UnreadableFolderExample));
        Assert.Equal(
            ["note_c: フォルダかどうかを、確かめられません (間を空けて確かめ直します)", "note_b: フォルダかどうかを、確かめられません (間を空けて確かめ直します)", "note_a: フォルダかどうかを、確かめられません (間を空けて確かめ直します)"],
            monitor.UnreadableFolderReasons);

        // 答えるようになっても、確かめ直す時刻 (1 分後) までは、数え続ける (警告が出たり消えたりしないように)。
        foreach (var name in names)
        {
            remote.SetAttributesUnreadable(name, false);
        }

        _time.Advance(TimeSpan.FromSeconds(10));
        await monitor.ScanOnceAsync(session, default);
        Assert.Equal(3, monitor.UnreadableFolders);

        _time.Advance(TimeSpan.FromMinutes(1));
        await monitor.ScanOnceAsync(session, default);
        Assert.Equal((0, (string?)null), (monitor.UnreadableFolders, monitor.UnreadableFolderExample));
        Assert.Empty(monitor.UnreadableFolderReasons);
    }

    [Fact]
    public async Task 一覧が種別を省いても_LSTATで通常ファイルと分かれば取得する()
    {
        HideKindsInListing();
        _remote.Put("a.img", 1000);
        _remote.Put("b.img", 2000);
        _remote.Put("note.txt", 10);
        var options = Options() with { ScanInterval = TimeSpan.FromMilliseconds(100), StabilityInterval = TimeSpan.FromMilliseconds(150) };
        await using var controller = new WatcherController(options, _remote, _log);
        controller.Start();

        var deadline = Environment.TickCount64 + 10000;
        while (controller.GetStatus().Counts.Completed < 2)
        {
            Assert.True(Environment.TickCount64 < deadline, "種別不明の対象を、時間内に取得できませんでした");
            await Task.Delay(20);
        }

        Assert.Equal(FakeRemote.ContentFor("a.img", 1000), File.ReadAllBytes(_dir.File("a.img")));
        Assert.Equal(FakeRemote.ContentFor("b.img", 2000), File.ReadAllBytes(_dir.File("b.img")));
        Assert.False(File.Exists(_dir.File("note.txt")));
        Assert.Equal(0, controller.GetStatus().UnknownEntries);
        Assert.False(_log.Contains("種別または属性が不明"), "確かめて分かったものを、保留として知らせない");
    }

    [Fact]
    public async Task 種別不明の新着は_追跡済みが何件あっても次の走査で確かめる()
    {
        const int Existing = 600;
        HideKindsInListing();
        for (var i = 0; i < Existing; i++)
        {
            _remote.Put($"f{i:D4}.img", 100, T0);
        }

        var options = Options();
        var (tracker, monitor) = Create(options);
        await using var session = await Connect(options);

        // 最初の走査で全件を見つけ、安定待ちの後の走査で完成を確かめる (どちらも 1 回の走査の枠に収まる)。
        await monitor.ScanOnceAsync(session, default);
        Assert.Equal(Existing, tracker.GetCounts().Stabilizing);
        _time.Advance(TimeSpan.FromSeconds(3));
        await monitor.ScanOnceAsync(session, default);
        Assert.Equal(Existing, tracker.GetCounts().Queued);

        // 追跡済みで急がないものは、順繰りの枠の分しか問い合わせない (何も増えていない間、全件を問い合わせ続けない)。
        var before = _remote.SelfLookups;
        await monitor.ScanOnceAsync(session, default);
        Assert.Equal(RemoteMonitor.UnknownRotationMax, _remote.SelfLookups - before);

        // 新着は、名前順のどこにあっても、次の 1 回の走査で確かめられる (総数 ÷ 枠 回の走査を待たない)。
        string[] arrivals = ["a_first.img", "f0300x.img", "zzz_last.img"];
        foreach (var name in arrivals)
        {
            _remote.Put(name, 100, T0);
        }

        before = _remote.SelfLookups;
        await monitor.ScanOnceAsync(session, default);
        Assert.All(arrivals, name => Assert.Equal(1, tracker.UnknownProbePriority(name)));
        Assert.Equal(arrivals.Length, tracker.GetCounts().Stabilizing);
        Assert.Equal(arrivals.Length + RemoteMonitor.UnknownRotationMax, _remote.SelfLookups - before);
        Assert.Equal(0, monitor.UnknownEntries);
        Assert.Equal(0, monitor.UnknownDeferred);

        // 完成の確認も、次の走査で済む。
        _time.Advance(TimeSpan.FromSeconds(3));
        await monitor.ScanOnceAsync(session, default);
        Assert.Equal(Existing + arrivals.Length, tracker.GetCounts().Queued);
    }

    [Fact]
    public async Task 上限を超える種別不明は_次の走査へ回し_解消するまで間隔を空けて知らせる()
    {
        const int Over = 100;
        const int Total = RemoteMonitor.UnknownProbeLimit + Over;
        const int PerScan = RemoteMonitor.UnknownProbeLimit - RemoteMonitor.UnknownRotationMin;
        HideKindsInListing();
        for (var i = 0; i < Total; i++)
        {
            _remote.Put($"f{i:D4}.img", 100, T0);
        }

        var options = Options();
        var (tracker, monitor) = Create(options);
        await using var session = await Connect(options);

        // 1 回目: 枠の分だけ確かめ、残りは保留として知らせる。
        await monitor.ScanOnceAsync(session, default);
        Assert.Equal(PerScan, _remote.SelfLookups);
        Assert.Equal(PerScan, tracker.GetCounts().Stabilizing);
        Assert.Equal(Total - PerScan, monitor.UnknownEntries);
        Assert.Equal(Total - PerScan, monitor.UnknownDeferred);
        Assert.Equal(1, LogCount("個別に確認する上限"));

        // 2 回目: 残っていた新着を先に確かめる。確認待ちが枠からあふれているが、同じ知らせは繰り返さない。
        await monitor.ScanOnceAsync(session, default);
        Assert.Equal(Total, tracker.GetCounts().Stabilizing);
        Assert.Equal(0, monitor.UnknownEntries);
        Assert.Equal(Total - PerScan, monitor.UnknownDeferred);
        Assert.Equal(1, LogCount("個別に確認する上限"));

        // 解消しないまま時間がたったら、もう一度知らせる。
        _time.Advance(TimeSpan.FromMinutes(11));
        await monitor.ScanOnceAsync(session, default);
        Assert.Equal(PerScan, tracker.GetCounts().Queued);
        Assert.Equal(Total - PerScan, monitor.UnknownDeferred);
        Assert.Equal(2, LogCount("個別に確認する上限"));

        // 順繰りなので、あふれていた分は次の走査で確かめられ、取りこぼさない。
        await monitor.ScanOnceAsync(session, default);
        Assert.Equal(Total, tracker.GetCounts().Queued);
        Assert.Equal(0, monitor.UnknownDeferred);
    }

    [Fact]
    public async Task 個別の確認が遅い機器では_時間の区切りで打ち切り_残りは次の走査で確かめる()
    {
        const int Total = 60;
        HideKindsInListing();
        for (var i = 0; i < Total; i++)
        {
            _remote.Put($"f{i:D4}.img", 100, T0);
        }

        // 1 件の問い合わせに 1 秒かかる機器。区切りは走査間隔と同じ 5 秒。
        _remote.AttributeDelay = () =>
        {
            _time.Advance(TimeSpan.FromSeconds(1));
            return TimeSpan.Zero;
        };
        var options = Options() with { ScanInterval = TimeSpan.FromSeconds(5), ListPipelineDepth = 1 };
        var (tracker, monitor) = Create(options);
        await using var session = await Connect(options);

        await monitor.ScanOnceAsync(session, default);
        var first = _remote.SelfLookups;

        // 区切りまでの 5 件は必ず出る。区切りを過ぎた時点で出し終えていた分 (同時に出す本数まで) を超えては出さない。
        Assert.InRange(first, 5, 5 + 8);
        Assert.Equal(first, tracker.GetCounts().Stabilizing);
        Assert.Equal(Total - first, monitor.UnknownDeferred);
        Assert.True(_log.Contains("上限"));

        for (var scan = 0; scan < Total && tracker.GetCounts().Pending < Total; scan++)
        {
            await monitor.ScanOnceAsync(session, default);
        }

        Assert.Equal(Total, tracker.GetCounts().Pending);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task 前にリンクと分かった名前は_確かめなかった走査でもリンクとして扱う(bool follow)
    {
        // 順繰りの枠 (1 走査 256 件) を超える数のリンク。追う設定のときは、どれも先を読めない (リンク切れ)。
        const int Links = RemoteMonitor.UnknownRotationMax + 44;
        HideKindsInListing();
        for (var i = 0; i < Links; i++)
        {
            _remote.PutLink($"l{i:D4}.img", new byte[10], T0);
            _remote.SetTargetUnreadable($"l{i:D4}.img", true);
        }

        var options = Options() with { FollowSymlinks = follow };
        var (tracker, monitor) = Create(options);
        await using var session = await Connect(options);

        for (var scan = 0; scan < 3; scan++)
        {
            var lookups = _remote.TargetLookups;
            await monitor.ScanOnceAsync(session, default);

            // 2 回目以降は一部しか LSTAT しないが、件数は全件ぶんがリンクとして数えられ、「種別不明で保留」には入らない。
            Assert.Equal(0, monitor.UnknownEntries);
            Assert.Equal(follow ? 0 : Links, monitor.SkippedSymlinks);
            Assert.Equal(follow ? Links : 0, monitor.Symlinks);
            Assert.Equal(follow ? Links : 0, monitor.UnresolvedSymlinks);
            Assert.Equal(0, tracker.GetCounts().Pending);
            if (scan > 0)
            {
                // 先を読めなかったリンクは、間隔を空けて確かめ直す (走査のたびには問い合わせない)。
                Assert.Equal(lookups, _remote.TargetLookups);
            }
        }

        Assert.False(_log.Contains("種別または属性が不明"));
    }

    [Fact]
    public async Task 一覧が種別を省く機器でも_取得済みのリンクを確かめ直す()
    {
        _remote.PutLink("a.img", FakeRemote.ContentFor("a.img", 300), T0);
        var options = Options();
        var (tracker, monitor) = Create(options);
        await using var session = await Connect(options);

        await monitor.ScanOnceAsync(session, default);
        _time.Advance(TimeSpan.FromSeconds(3));
        await monitor.ScanOnceAsync(session, default);
        Assert.True(tracker.TryDequeue(out var file, out _, out _));
        tracker.MarkCompleted(file, _dir.File(file.Name));
        Assert.True(tracker.IsLink("a.img"));

        // 以後、一覧は種別を省き、個別の LSTAT も答えない。この走査では「リンク」を 1 件も数えられない。
        HideKindsInListing();
        _remote.AttributeDelay = () => throw new RemoteOperationException("LSTAT は使えません");
        var before = _remote.TargetLookups;
        await monitor.ScanOnceAsync(session, default);

        Assert.Equal(0, monitor.Symlinks);
        Assert.Equal(before + 1, _remote.TargetLookups);
        Assert.Equal("a.img", _remote.TargetLookupNames[^1]);
    }
}
