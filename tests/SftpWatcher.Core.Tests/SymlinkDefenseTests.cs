using Microsoft.Extensions.Time.Testing;
using SftpWatcher.Core;

namespace SftpWatcher.Core.Tests;

/// <summary>取得済みのシンボリックリンクを、どれだけ・どの順で確かめ直すか (状態管理だけの試験)。</summary>
public sealed class LinkRecheckTests : IDisposable
{
    private static readonly DateTime T0 = new(2026, 11, 25, 0, 0, 0, DateTimeKind.Utc);

    private readonly TempDirectory _dir = new();
    private readonly FakeTimeProvider _time = new();
    private LocalFileStore? _store;
    private long _scan;

    public void Dispose()
    {
        _store?.Dispose();
        _dir.Dispose();
    }

    private FileStateTracker Create(Func<WatchOptions, WatchOptions> configure)
    {
        var options = configure(new WatchOptions
        {
            Connection = new ConnectionSettings { Host = "h", UserName = "u", Password = "p" },
            RemoteDirectory = "/data",
            LocalDirectory = _dir.Path,
            ScanInterval = TimeSpan.FromSeconds(10), // 既定の値には頼らない
            StabilityInterval = TimeSpan.FromSeconds(2),
            TransferOrder = TransferOrder.OldestFirst,
        });
        _store = new LocalFileStore(_dir.Path, "id");
        _store.Initialize();
        return new FileStateTracker(options, _store, _time);
    }

    private static string Name(int i) => $"f{i:D2}.img";

    /// <summary>i 番目のファイル。更新日時は i 秒 (番号の大きいものほど新しい)。</summary>
    private static RemoteEntry Entry(int i, long size = 1000) => new(Name(i), size, T0.AddSeconds(i), RemoteEntryKind.File);

    /// <summary>1 番から count 番までを、番号順に 1 秒おきに取得済みにする。</summary>
    private void CompleteAll(FileStateTracker tracker, int count, bool asLinks)
    {
        var first = ++_scan;
        for (var i = 1; i <= count; i++)
        {
            Assert.Equal(ObserveOutcome.Discovered, tracker.Observe(Entry(i), first, asLinks));
        }

        _time.Advance(TimeSpan.FromSeconds(3));
        var second = ++_scan;
        for (var i = 1; i <= count; i++)
        {
            Assert.Equal(ObserveOutcome.Queued, tracker.Observe(Entry(i), second, asLinks));
        }

        for (var i = 1; i <= count; i++)
        {
            _time.Advance(TimeSpan.FromSeconds(1));
            Assert.True(tracker.TryDequeue(out var file, out _, out _));
            Assert.Equal(Name(i), file.Name);
            tracker.MarkCompleted(file, _dir.File(file.Name));
        }
    }

    /// <summary>走査 1 回ぶん: 一覧に全部のリンクが出たことにして、確かめ直す対象を取り出す。</summary>
    private IReadOnlyList<LinkRecheckTicket> Scan(FileStateTracker tracker, int count)
    {
        var scan = ++_scan;
        for (var i = 1; i <= count; i++)
        {
            Assert.False(tracker.NoteLinkSeen(Name(i), scan), "取得済みのリンクは、一覧の途中では問い合わせない");
        }

        return tracker.TakeLinkRechecks(scan);
    }

    private static string[] Names(IEnumerable<LinkRecheckTicket> tickets) => [.. tickets.Select(t => t.File.Name).Order(StringComparer.Ordinal)];

    private static string[] Names(params int[] numbers) => [.. numbers.Select(Name).Order(StringComparer.Ordinal)];

    private static void ApplyUnchanged(FileStateTracker tracker, IEnumerable<LinkRecheckTicket> tickets)
    {
        foreach (var ticket in tickets)
        {
            var entry = new RemoteEntry(ticket.File.Name, ticket.File.Size, ticket.File.LastWriteTimeUtc, RemoteEntryKind.File);
            Assert.Equal(ObserveOutcome.None, tracker.ApplyLinkRecheck(ticket, entry));
        }
    }

    [Fact]
    public void 既定では_リンクも対象にし_直近10件を毎回確かめる()
    {
        var options = new WatchOptions
        {
            Connection = new ConnectionSettings { Host = "h", UserName = "u", Password = "p" },
            RemoteDirectory = "/data",
            LocalDirectory = _dir.Path,
        };
        Assert.True(options.FollowSymlinks);
        Assert.Equal(TimeSpan.FromSeconds(5), options.ScanInterval); // 既定の監視の間隔 (画面の既定と同じ)
        Assert.Equal(10, options.LinkRecheckRecent);
        Assert.True(options.LinkRecheckPerScan > 0);
        Assert.True(options.LinkRecheckRotation > 0);
    }

    [Fact]
    public void 直近のものは毎回_取得して日の浅いものは上限の件数ずつ新しい順に確かめる()
    {
        var tracker = Create(o => o with
        {
            LinkRecheckRecent = 2,
            LinkRecheckPerScan = 3,
            LinkRecheckRotation = 0,
            LinkRecheckDelays = [TimeSpan.Zero, TimeSpan.FromSeconds(10)],
        });
        CompleteAll(tracker, 8, asLinks: true);

        // 期限の最も古い 1 件と、リモートの更新日時が新しい 2 件を選ぶ。
        // 直近に取得した 2 件 (7, 8) と更新日時の新しい 2 件 (7, 8) は、その中に含まれている。
        var first = Scan(tracker, 8);
        Assert.Equal(Names(1, 7, 8), Names(first));
        ApplyUnchanged(tracker, first);

        // 次の走査: 直近の 2 件は予定に関係なく毎回。予定の残りから期限順に 1 件、新しい順に 2 件。
        var second = Scan(tracker, 8);
        Assert.Equal(Names(2, 5, 6, 7, 8), Names(second));
        ApplyUnchanged(tracker, second);

        var third = Scan(tracker, 8);
        Assert.Equal(Names(3, 4, 7, 8), Names(third));
        ApplyUnchanged(tracker, third);

        // 1 回目の予定は全件済んだ。次の予定 (10 秒後) までは、直近の 2 件だけ。
        var quiet = Scan(tracker, 8);
        Assert.Equal(Names(7, 8), Names(quiet));
        ApplyUnchanged(tracker, quiet);

        // 10 秒たつと、2 回目の予定が来る。
        _time.Advance(TimeSpan.FromSeconds(11));
        var later = Scan(tracker, 8);
        Assert.Equal(Names(1, 7, 8), Names(later));
    }

    [Fact]
    public void 遅れた確認の後も次の期限は取得時刻を基準にする()
    {
        var tracker = Create(o => o with { LinkRecheckRecent = 0, LinkRecheckRotation = 0 });
        CompleteAll(tracker, 1, asLinks: true);
        _time.Advance(TimeSpan.FromSeconds(20));
        ApplyUnchanged(tracker, Scan(tracker, 1));
        Assert.Single(Scan(tracker, 1));
    }

    [Fact]
    public void 更新日時上位は取得後に観測した更新を反映する()
    {
        var tracker = Create(o => o with { LinkRecheckRecent = 1, LinkRecheckPerScan = 0, LinkRecheckRotation = 0 });
        CompleteAll(tracker, 3, asLinks: true);
        tracker.Observe(Entry(1) with { LastWriteTimeUtc = T0.AddHours(1) }, ++_scan, viaLink: true);
        Assert.Equal(Names(1, 3), Names(Scan(tracker, 3)));
    }

    [Fact]
    public void 予定を終えたリンクは_順繰りに全件が確かめられる()
    {
        var tracker = Create(o => o with { LinkRecheckRecent = 0, LinkRecheckPerScan = 0, LinkRecheckRotation = 2 });
        CompleteAll(tracker, 6, asLinks: true);

        var seen = new List<string>();
        for (var round = 0; round < 3; round++)
        {
            _time.Advance(TimeSpan.FromSeconds(1));
            var tickets = Scan(tracker, 6);
            Assert.Equal(2, tickets.Count);
            seen.AddRange(tickets.Select(t => t.File.Name));
            ApplyUnchanged(tracker, tickets);
        }

        // 3 回の走査で、6 件すべてがちょうど 1 回ずつ確かめられた。
        string[] all = [.. seen.Order(StringComparer.Ordinal)];
        Assert.Equal(Names(1, 2, 3, 4, 5, 6), all);

        // その次は、最初に確かめた 2 件 (最後に確かめてから最も時間の経ったもの) へ戻る。
        _time.Advance(TimeSpan.FromSeconds(1));
        string[] firstTwo = [.. seen.Take(2).Order(StringComparer.Ordinal)];
        Assert.Equal(firstTwo, Names(Scan(tracker, 6)));
    }

    [Fact]
    public void 確かめ直しで違いが見つかれば_取得後の変化として一度だけ知らせる()
    {
        var tracker = Create(o => o);
        CompleteAll(tracker, 1, asLinks: true);

        var ticket = Assert.Single(Scan(tracker, 1));
        var grown = new RemoteEntry(Name(1), 4000, T0.AddSeconds(30), RemoteEntryKind.File);
        Assert.Equal(ObserveOutcome.ChangedAfterCompletion, tracker.ApplyLinkRecheck(ticket, grown));
        Assert.Equal(1, tracker.GetCounts().ChangedAfterCompletion);

        // 次の走査でも違ったままなら、重ねては知らせない (一覧の「現在の大きさ」は更新する)。
        var again = Assert.Single(Scan(tracker, 1));
        var grownMore = grown with { Size = 5000 };
        Assert.Equal(ObserveOutcome.None, tracker.ApplyLinkRecheck(again, grownMore));
        var changed = Assert.Single(tracker.GetChangedAfterCompletion());
        Assert.Equal((1000L, 5000L), (changed.SizeAtDownload, changed.SizeNow));
        Assert.Equal(1, tracker.GetCounts().Completed); // 自動では取り直さない
    }

    [Fact]
    public void 失敗中のリンクは枠を渡し_成功するまで予定を進めない()
    {
        var tracker = Create(o => o with { LinkRecheckRecent = 0, LinkRecheckPerScan = 1, LinkRecheckRotation = 0 });
        CompleteAll(tracker, 2, asLinks: true);
        var first = Assert.Single(Scan(tracker, 2));
        tracker.ApplyLinkRecheck(first, null);
        tracker.CompleteScan(_scan);
        Assert.Equal(0, first.File.LinkRecheckRound);
        Assert.NotEqual(first.File.Name, Assert.Single(Scan(tracker, 2)).File.Name);
        Assert.Equal(1, tracker.UnverifiedCompletedLinks);
        _time.Advance(TimeSpan.FromMinutes(1));
        ApplyUnchanged(tracker, Scan(tracker, 2));
        tracker.CompleteScan(_scan);
        Assert.Equal(0, tracker.UnverifiedCompletedLinks);
    }

    [Fact]
    public void 未取得の解決失敗は間隔を広げ_消失したら予定を捨てる()
    {
        var tracker = Create(o => o);
        tracker.LinkResolutionFailed("broken.img", 1);
        Assert.True(tracker.DeferUnresolvedLink("broken.img", 2));
        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.False(tracker.DeferUnresolvedLink("broken.img", 3));
        tracker.LinkResolutionFailed("broken.img", 3);
        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.True(tracker.DeferUnresolvedLink("broken.img", 4));
        tracker.CompleteScan(5);
        Assert.False(tracker.DeferUnresolvedLink("broken.img", 6));
    }

    [Fact]
    public void 先が読めなくなったリンクは_変わったとはみなさない()
    {
        var tracker = Create(o => o);
        CompleteAll(tracker, 1, asLinks: true);

        var ticket = Assert.Single(Scan(tracker, 1));
        Assert.Equal(ObserveOutcome.None, tracker.ApplyLinkRecheck(ticket, null));
        Assert.Equal(0, tracker.GetCounts().ChangedAfterCompletion);
        Assert.Equal(1, tracker.GetCounts().Completed);
    }

    [Fact]
    public void 取り直しの前に出した確かめ直しの応答は_取り直した後には反映しない()
    {
        var tracker = Create(o => o);
        CompleteAll(tracker, 1, asLinks: true);

        // 確かめ直しを 2 つ出した。1 つ目の応答で変化が分かり、利用者が取り直しを指示した。
        var scanA = Assert.Single(Scan(tracker, 1));
        var stale = Assert.Single(Scan(tracker, 1));
        var grown = new RemoteEntry(Name(1), 4000, T0.AddSeconds(30), RemoteEntryKind.File);
        Assert.Equal(ObserveOutcome.ChangedAfterCompletion, tracker.ApplyLinkRecheck(scanA, grown));
        Assert.Equal(1, tracker.RequestRefetch([Name(1)]));

        // 取り直しの最中に届いた応答は、取得済みではないので捨てる。
        Assert.Equal(ObserveOutcome.None, tracker.ApplyLinkRecheck(stale, grown));

        tracker.Observe(grown, ++_scan, viaLink: true);
        Assert.Equal(ObserveOutcome.Queued, RefetchChecks.Pass(tracker, _time, () => tracker.Observe(grown, ++_scan, viaLink: true)));
        Assert.True(tracker.TryDequeue(out var file, out _, out _));
        tracker.MarkCompleted(file, _dir.File(file.Name));

        // 取り直しが終わった後で、古い問い合わせの応答 (取り直す前の大きさ) が遅れて届いた。
        // これを反映すると「また変わった」と誤って知らせてしまう。
        var old = new RemoteEntry(Name(1), 1000, T0.AddSeconds(1), RemoteEntryKind.File);
        Assert.Equal(ObserveOutcome.None, tracker.ApplyLinkRecheck(stale, old));
        Assert.Equal(0, tracker.GetCounts().ChangedAfterCompletion);
    }

    [Fact]
    public void 名前を見た後に届いた古い個別確認は取り直しを取り消さない()
    {
        var tracker = Create(o => o);
        CompleteAll(tracker, 1, asLinks: true);
        var grown = Entry(1, 1500);
        tracker.ApplyLinkRecheck(Assert.Single(Scan(tracker, 1)), grown);
        Assert.Equal(1, tracker.RequestRefetch([Name(1)]));
        _time.Advance(TimeSpan.FromSeconds(3));
        var stale = Assert.Single(tracker.TakeDueConfirmations());
        Assert.True(tracker.NoteLinkSeen(Name(1), ++_scan, out var batch));
        tracker.ApplyConfirmation(stale, null);
        Assert.Equal(1, tracker.GetCounts().Stabilizing);

        // 取り直しの完成の確認 (30 秒以上の待ちと、内容の見本 2 回) を通す。
        Assert.Equal(ObserveOutcome.Queued, RefetchChecks.Pass(tracker, _time, () => tracker.ApplyLinkResolution(batch, grown, out _)));
        tracker.ApplyLinkResolution(batch, null, out var failed);
        Assert.False(failed);
        Assert.True(tracker.TryDequeue(out var file, out _, out _));
        Assert.True(file.IsRefetch);
    }

    [Fact]
    public void 一覧がリンクの種類だけを返しても先を調べる()
    {
        // SFTP v3 の ATTRS。permissions のフラグとリンクの種類だけを載せる。
        byte[] packet = [0, 0, 0, 4, 0, 0, 0xA0, 0];
        var decode = typeof(Renci.SshNet.Sftp.SftpFileAttributes).GetMethod("FromBytes",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static, [typeof(byte[])]);
        var attributes = Assert.IsType<Renci.SshNet.Sftp.SftpFileAttributes>(decode!.Invoke(null, [packet]));
        Assert.Equal(RemoteEntryKind.Symlink, SftpWatcher.Core.Sftp.SshNetSftpSession.ToEntry("a.img", attributes).Kind);
    }

    [Fact]
    public void 先の属性が不明でも一覧に出た名前は追跡し続ける()
    {
        var tracker = Create(o => o);
        tracker.Observe(Entry(1), ++_scan, viaLink: true);
        Assert.True(tracker.NoteLinkSeen(Name(1), ++_scan, out var ticket));
        tracker.ApplyLinkResolution(ticket, Entry(1) with { Kind = RemoteEntryKind.Unknown }, out var failed);
        Assert.True(failed);
        Assert.Equal(0, tracker.CompleteScan(_scan));
        Assert.Equal(1, tracker.GetCounts().Stabilizing);
    }

    [Fact]
    public void 先を読めない安定待ちのリンクが溜まっても_ほかのファイルの個別確認は止まらない()
    {
        const int Broken = 70; // 個別確認の上限 (既定 64 件) を超える数
        var tracker = Create(o => o);
        var first = ++_scan;
        for (var i = 1; i <= Broken; i++)
        {
            tracker.Observe(Entry(i), first, viaLink: true);
        }

        // 次の走査では、どのリンクも先を読めなくなっていた。名前は一覧に残っているので、追跡は続ける。
        var second = ++_scan;
        for (var i = 1; i <= Broken; i++)
        {
            Assert.True(tracker.NoteLinkSeen(Name(i), second, out var ticket));
            tracker.ApplyLinkResolution(ticket, null, out var failed);
            Assert.True(failed);
        }

        tracker.Observe(Entry(99), second);
        Assert.Equal(0, tracker.CompleteScan(second));
        Assert.Equal(Broken + 1, tracker.GetCounts().Stabilizing);

        // 読めないリンクは数えない: 走査を早める理由にならず、ふつうのファイル 1 件は個別に確かめられる。
        Assert.False(tracker.HasBulkConfirmationsPending());
        _time.Advance(TimeSpan.FromSeconds(3));
        var due = Assert.Single(tracker.TakeDueConfirmations());
        Assert.Equal(Name(99), due.File.Name);
        Assert.Equal(ObserveOutcome.Queued, tracker.ApplyConfirmation(due, Entry(99)));

        // ふつうの安定待ちが上限を超えたときは、これまでどおり走査に任せる。
        var third = ++_scan;
        for (var i = 1; i <= Broken; i++)
        {
            tracker.MarkSeen(Name(i), third);
        }

        for (var i = 100; i < 100 + Broken; i++)
        {
            tracker.Observe(new RemoteEntry($"g{i}.img", 1000, T0, RemoteEntryKind.File), third);
        }

        _time.Advance(TimeSpan.FromSeconds(3));
        Assert.True(tracker.HasBulkConfirmationsPending());
        Assert.Empty(tracker.TakeDueConfirmations());
    }

    [Theory]
    [InlineData(0, 8, 0, true, 8, 2)] // 予定の枠 8 件 → 2 件
    [InlineData(0, 2, 0, true, 2, 1)] // 有効な枠は、1 件より小さくしない
    [InlineData(0, 0, 8, false, 8, 2)] // 順繰りの枠 8 件 → 2 件
    [InlineData(3, 0, 0, false, 3, 3)] // 直近の枠は減らさない (無効にした枠は、無効のまま)
    public void 一覧を作るのが遅いサーバーでは_予定の枠と順繰りの枠だけを4分の1にする(int recent, int perScan, int rotation, bool scheduled, int normal, int reduced)
    {
        var tracker = Create(o => o with
        {
            LinkRecheckRecent = recent,
            LinkRecheckPerScan = perScan,
            LinkRecheckRotation = rotation,
            LinkRecheckDelays = scheduled ? [TimeSpan.Zero] : [],
        });
        CompleteAll(tracker, 40, asLinks: true);
        Assert.Equal(normal, Scan(tracker, 40).Count);

        tracker.SetLinkRecheckDivisor(4);
        Assert.Equal(reduced, Scan(tracker, 40).Count);

        tracker.SetLinkRecheckDivisor(1);
        Assert.Equal(normal, Scan(tracker, 40).Count);
    }

    [Fact]
    public void 通常のファイルだけなら_確かめ直す対象は選ばれない()
    {
        var tracker = Create(o => o);
        CompleteAll(tracker, 5, asLinks: false);

        var scan = ++_scan;
        for (var i = 1; i <= 5; i++)
        {
            tracker.Observe(Entry(i), scan);
        }

        Assert.Empty(tracker.TakeLinkRechecks(scan));
        Assert.False(tracker.IsLink(Name(1)));
    }

    [Fact]
    public void 履歴の取得順と次の期限を起動時に復元する()
    {
        using (var seed = new LocalFileStore(_dir.Path, "id"))
        {
            seed.Initialize();
            for (var i = 1; i <= 3; i++)
            {
                File.WriteAllBytes(_dir.File(Name(i)), new byte[1000]);
                File.SetLastWriteTimeUtc(_dir.File(Name(i)), Entry(i).LastWriteTimeUtc);
            }
        }
        using var path = new LocalFileStore(_dir.Path, "id");
        var now = _time.GetUtcNow().UtcDateTime;
        File.WriteAllLines(path.HistoryPath, Enumerable.Range(1, 3).Select(i =>
            $"F\t{Name(i)}\t1000\t{Entry(i).LastWriteTimeUtc.Ticks}\t{now.AddSeconds(-i):O}\tA\t-"));
        var tracker = Create(o => o with { LinkRecheckRecent = 1, LinkRecheckRotation = 0 });
        for (var i = 1; i <= 3; i++)
        {
            Assert.Equal(ObserveOutcome.AlreadyCompleted, tracker.Observe(Entry(i), 1, true));
        }
        Assert.Equal(Names(1, 3), Names(tracker.TakeLinkRechecks(1)));
        _time.Advance(TimeSpan.FromSeconds(9));
        Assert.Equal(3, tracker.TakeLinkRechecks(1).Count);
    }

    [Fact]
    public void 再出現した取得済みリンクは順繰りの先頭に入る()
    {
        var tracker = Create(o => o with { LinkRecheckPerScan = 0, LinkRecheckRecent = 0, LinkRecheckRotation = 1 });
        CompleteAll(tracker, 3, asLinks: true);
        tracker.NoteLinkSeen(Name(1), ++_scan);
        tracker.NoteLinkSeen(Name(2), _scan);
        tracker.CompleteScan(_scan);
        Assert.Equal(Names(3), Names(Scan(tracker, 3)));
    }

    [Fact]
    public void 一覧から消えたリンクは_確かめ直さない()
    {
        var tracker = Create(o => o);
        CompleteAll(tracker, 3, asLinks: true);

        // 3 番は、この走査の一覧に出なかった (リモートから消えた)。
        var scan = ++_scan;
        tracker.NoteLinkSeen(Name(1), scan);
        tracker.NoteLinkSeen(Name(2), scan);
        Assert.Equal(Names(1, 2), Names(tracker.TakeLinkRechecks(scan)));
    }

    [Fact]
    public void 通常のファイルがリンクに置き換わったら_すぐに先を確かめる対象になる()
    {
        var tracker = Create(o => o with { LinkRecheckRecent = 0, LinkRecheckRotation = 0 });
        CompleteAll(tracker, 2, asLinks: false);

        // 予定の確かめが済むだけの時間がたった後で、1 番がリンクに置き換わった。
        _time.Advance(TimeSpan.FromHours(1));
        var scan = ++_scan;
        Assert.False(tracker.NoteLinkSeen(Name(1), scan));
        tracker.Observe(Entry(2), scan);

        Assert.True(tracker.IsLink(Name(1)));
        Assert.Equal(Names(1), Names(tracker.TakeLinkRechecks(scan)));
    }
}

/// <summary>監視全体での、シンボリックリンクに対する備えの試験。</summary>
public sealed class SymlinkDefenseTests : IDisposable
{
    private readonly TempDirectory _dir = new();
    private readonly FakeRemote _remote = new();
    private readonly ListLog _log = new();

    public void Dispose() => _dir.Dispose();

    /// <summary>リンクについての設定は既定のまま (= 対象にする、確かめ直す)。</summary>
    private WatchOptions Options() => new()
    {
        Connection = new ConnectionSettings { Host = "fake", UserName = "u", Password = "p" },
        RemoteDirectory = "/data/run1",
        LocalDirectory = _dir.Path,
        ScanInterval = TimeSpan.FromMilliseconds(100),
        StabilityInterval = TimeSpan.FromMilliseconds(150),
        MinimumFreeSpace = 0,
        AutoRefetchChanged = false, // ここでは検出と知らせだけを見る (自動の取り直しは AutoRefetchTests で確かめる)
        AutoRefetchStability = TimeSpan.FromMilliseconds(300), // 取り直しの完成の確認 (既定は 30 秒) を、試験の間だけ短くする
    };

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
    public async Task 途中の状態で取得してしまったリンクも_後からの変化を検出し_指示で取り直せる()
    {
        var full = FakeRemote.ContentFor("a.img", 4000);
        var partial = full[..1500];
        _remote.PutLink("a.img", partial, new DateTime(2026, 11, 25, 1, 0, 0, DateTimeKind.Utc));

        await using var controller = new WatcherController(Options(), _remote, _log);
        controller.Start();
        await Until(() => controller.GetStatus().Counts.Completed == 1, "途中の状態での取得");
        Assert.Equal(partial, File.ReadAllBytes(_dir.File("a.img")));

        // 書き込みが再開して、リンクの先のファイルが完成した。一覧に出るリンクそのものの属性は何も変わらない。
        _remote.PutLink("a.img", full, new DateTime(2026, 11, 25, 1, 0, 9, DateTimeKind.Utc));
        await Until(() => controller.GetStatus().Counts.ChangedAfterCompletion == 1, "取得後の変化の検出");
        await Until(() => _log.Contains("取得済みの a.img が、リモートで後から変わっています"), "変化のログ");

        // 自動では取り直さない。
        var completedScans = controller.Metrics.ScanCount;
        await Until(() => controller.Metrics.ScanCount >= completedScans + 2, "変化後の走査");
        Assert.Equal(partial, File.ReadAllBytes(_dir.File("a.img")));

        var changed = Assert.Single(controller.GetChangedAfterCompletion());
        Assert.Equal((1500L, 4000L), (changed.SizeAtDownload, changed.SizeNow));
        Assert.Equal(1, controller.RefetchChanged([changed.Name]));
        await Until(() => controller.GetStatus().Counts is { Completed: 1, ChangedAfterCompletion: 0 }
                          && new FileInfo(_dir.File("a.img")).Length == 4000, "取り直し");
        Assert.Equal(full, File.ReadAllBytes(_dir.File("a.img")));
    }

    [Fact]
    public async Task 予定サイズを超える書込みは一時ファイルに届かない()
    {
        using var store = new LocalFileStore(_dir.Path, "id");
        using var reservation = store.ReserveSpace(4, 0, out _);
        Assert.NotNull(reservation);
        using var output = new MemoryStream();
        using var stream = new DownloadWorker.CountingStream(output, new WatcherMetrics(), reservation);
        await stream.WriteAsync(new byte[3]);
        await Assert.ThrowsAsync<DownloadWorker.RemoteSizeExceededException>(() => stream.WriteAsync(new byte[2]).AsTask());
        Assert.Equal(3, output.Length);
        Assert.Equal(1, reservation.Remaining);
    }

    [Fact]
    public void 容量予約は桁あふれを拒み_同時転送と残り容量を共有する()
    {
        using var store = new LocalFileStore(_dir.Path, "id", () => 100);
        Assert.False(store.HasFreeSpace(long.MaxValue, 1, out _));
        using var first = store.ReserveSpace(60, 0, out _);
        Assert.NotNull(first);
        Assert.Null(store.ReserveSpace(50, 0, out _));
        first.Dispose();
        using var next = store.ReserveSpace(50, 0, out _);
        Assert.NotNull(next);
    }

    [Fact]
    public async Task 実行中と待機中のSTATを通信の応答前に取り消し_破棄で回収する()
    {
        using var release = new ManualResetEventSlim();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var pool = new SftpWatcher.Core.Sftp.StatDispatcher<int>(_ =>
        {
            Interlocked.Increment(ref calls);
            started.TrySetResult();
            release.Wait();
            return 1;
        }, limit: 1);
        using var cancel = new CancellationTokenSource();
        try
        {
            var active = pool.RunAsync("a", cancel.Token);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var queued = pool.RunAsync("b", CancellationToken.None);
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => active.WaitAsync(TimeSpan.FromSeconds(5)));
            var stopped = pool.DisposeAsync().AsTask();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.False(stopped.IsCompleted);
            Assert.Throws<ObjectDisposedException>(() => { _ = pool.RunAsync("c", default); });
        }
        finally
        {
            release.Set();
            await pool.DisposeAsync();
        }

        Assert.Equal(1, calls);
        var unused = new SftpWatcher.Core.Sftp.StatDispatcher<int>(_ => 0);
        await unused.DisposeAsync();
        Assert.Throws<ObjectDisposedException>(() => { _ = unused.RunAsync("first", default); });
    }

    [Fact]
    public async Task 応答の来ないSTATが残っていても_接続の後始末は期限内に戻る()
    {
        // SSH.NET の同期 STAT は、通信を閉じても起きない (OperationTimeout まで戻らない)。その模擬として、試験が放すまで戻らない要求を使う。
        using var release = new ManualResetEventSlim();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pool = new SftpWatcher.Core.Sftp.StatDispatcher<int>(_ =>
        {
            started.TrySetResult();
            release.Wait();
            return 1;
        });
        var closed = false;
        try
        {
            var active = pool.RunAsync("a", CancellationToken.None);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var clock = System.Diagnostics.Stopwatch.StartNew();
            await SftpWatcher.Core.Sftp.SshNetSftpSession
                .CloseInOrderAsync(pool.StopAsync, () => closed = true, TimeSpan.FromMilliseconds(300))
                .WaitAsync(TimeSpan.FromSeconds(10));

            Assert.True(closed, "期限が切れたら、STAT 用スレッドを待たずに通信を閉じる");
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), $"後始末に {clock.Elapsed.TotalSeconds:F1} 秒かかった");
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => active.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Throws<ObjectDisposedException>(() => { _ = pool.RunAsync("b", default); });
            Assert.False(await pool.StopAsync(TimeSpan.FromMilliseconds(50)), "要求が戻るまでは、スレッドは回収できていない");
        }
        finally
        {
            release.Set();
        }

        // 置いていったスレッドは、要求が戻りしだい自分で終わる (漏れない)。
        await pool.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task 応答待ちのSTATは_通信を閉じる前に回収する()
    {
        // 応答は、通信が開いている間だけ届く (閉じた後は、試験の最後に放すまで届かない)。
        using var response = new ManualResetEventSlim();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closed = 0;
        var pool = new SftpWatcher.Core.Sftp.StatDispatcher<int>(_ =>
        {
            started.TrySetResult();
            response.Wait();
            return 1;
        });
        try
        {
            var active = pool.RunAsync("a", CancellationToken.None);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            _ = Task.Delay(100).ContinueWith(_ =>
            {
                if (Volatile.Read(ref closed) == 0)
                {
                    response.Set();
                }
            }, TaskScheduler.Default);

            var drainedBeforeClose = false;
            await SftpWatcher.Core.Sftp.SshNetSftpSession.CloseInOrderAsync(
                pool.StopAsync,
                () =>
                {
                    // 閉じる時点で、STAT 用スレッドは回収済みのはず (もう一度待っても即座に終わる)。
                    drainedBeforeClose = pool.DisposeAsync().IsCompletedSuccessfully;
                    Volatile.Write(ref closed, 1);
                },
                TimeSpan.FromSeconds(10)).WaitAsync(TimeSpan.FromSeconds(20));

            Assert.True(drainedBeforeClose, "応答が届くまで待ってから閉じる");
            Assert.Equal(1, Volatile.Read(ref closed));

            // 待っていた側は、受付を止めた時点でキャンセルとして解放されている (遅れて届いた応答は使わない)。
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => active.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        finally
        {
            response.Set();
            await pool.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task 同名の一覧は一度だけ解決し_通常ファイルの属性があれば優先する(bool mixed, bool regularFirst)
    {
        _remote.PutLink("a.img", new byte[10]);
        _remote.ListingEntries = list =>
        {
            var link = Assert.Single(list);
            var other = mixed ? link with { Kind = RemoteEntryKind.File, Size = 10 } : link;
            return regularFirst ? [other, link] : [link, other];
        };
        var options = Options();
        using var store = new LocalFileStore(_dir.Path, "id");
        store.Initialize();
        var tracker = new FileStateTracker(options, store);
        var monitor = new RemoteMonitor(options, tracker, new WatcherMetrics(), _log, TimeProvider.System);
        await using var session = _remote.Create(options.Connection);
        await session.ConnectAsync(default);
        await monitor.ScanOnceAsync(session, default);
        Assert.Equal(mixed ? 0 : 1, _remote.TargetLookups);
        Assert.Equal(mixed ? 0 : 1, monitor.Symlinks);
        Assert.Equal(1, tracker.GetCounts().Stabilizing);
        Assert.Equal(!mixed, tracker.IsLink("a.img"));
    }

    [Fact]
    public async Task 通常のファイルだけのフォルダでは_既定のままでも_リンクのための問い合わせを一切しない()
    {
        for (var i = 0; i < 5; i++)
        {
            _remote.Put($"file{i}.img", 300 + i);
        }

        await using var controller = new WatcherController(Options(), _remote, _log);
        controller.Start();
        await Until(() => controller.GetStatus().Counts.Completed == 5, "通常ファイルの取得");

        var scans = controller.Metrics.ScanCount;
        await Until(() => controller.Metrics.ScanCount >= scans + 5, "その後の走査");

        Assert.Equal(0, _remote.TargetLookups);
        Assert.True(_remote.SelfLookups > 0, "通常のファイルは、これまでどおりリンクをたどらない問い合わせで確かめる");
        Assert.Equal(0, controller.GetStatus().Symlinks);
    }

    [Fact]
    public async Task 先を読めないリンクが混ざっていても_走査は失敗せず_ほかのファイルは取得する()
    {
        _remote.PutLink("good1.img", FakeRemote.ContentFor("good1.img", 400));
        _remote.PutLink("good2.img", FakeRemote.ContentFor("good2.img", 500));
        _remote.PutLink("loop.img", FakeRemote.ContentFor("loop.img", 600));
        _remote.SetTargetUnreadable("loop.img", true);
        _remote.Put("file.img", 300);

        await using var controller = new WatcherController(Options(), _remote, _log);
        controller.Start();
        await Until(() => controller.GetStatus().Counts.Completed == 3, "読めるもの 3 件の取得");

        var status = controller.GetStatus();
        Assert.Equal(RemoteDirectoryState.Ok, status.DirectoryState);
        Assert.Equal(1, status.UnresolvedSymlinks);
        Assert.False(File.Exists(_dir.File("loop.img")));
        Assert.False(_log.Contains("一覧取得に失敗"));
        await Until(() => _log.Contains("リンクの先を読めないか"), "読めないリンクの知らせ");

        // 読めるようになれば、ふつうに取得する。
        _remote.SetTargetUnreadable("loop.img", false);
        await Until(() => controller.GetStatus().Counts.Completed == 4, "読めるようになった後の取得");
        Assert.Equal(0, controller.GetStatus().UnresolvedSymlinks);
    }

    [Fact]
    public async Task 取得済みの通常ファイルがリンクに置き換わったら_先を確かめて変化を知らせる()
    {
        _remote.Put("a.img", FakeRemote.ContentFor("a.img", 300), new DateTime(2026, 11, 25, 1, 0, 0, DateTimeKind.Utc));

        await using var controller = new WatcherController(Options(), _remote, _log);
        controller.Start();
        await Until(() => controller.GetStatus().Counts.Completed == 1, "通常ファイルの取得");

        _remote.PutLink("a.img", FakeRemote.ContentFor("other", 900), new DateTime(2026, 11, 25, 2, 0, 0, DateTimeKind.Utc));
        await Until(() => controller.GetStatus().Counts.ChangedAfterCompletion == 1, "置き換わったことの検出");
        Assert.Equal(FakeRemote.ContentFor("a.img", 300), File.ReadAllBytes(_dir.File("a.img")));
    }

    [Fact]
    public async Task 個別に保留したSTATだけが古い観測を返す()
    {
        _remote.PutLink("a.img", new byte[7]);
        await using var session = _remote.Create(Options().Connection);
        await session.ConnectAsync(default);
        var held = _remote.HoldNextTarget("a.img");
        var old = session.GetTargetAttributesAsync("/a.img", default);
        await held.Started.WaitAsync(TimeSpan.FromSeconds(5));
        _remote.PutLink("a.img", new byte[9]);
        Assert.Equal(9, (await session.GetTargetAttributesAsync("/a.img", default))!.Value.Size);
        Assert.False(old.IsCompleted);
        held.Release();
        Assert.Equal(7, (await old)!.Value.Size);
    }

    [Fact]
    public async Task 取得済みのリンクが多くても_1回の走査で確かめ直す件数は上限を超えない()
    {
        const int Count = 60;
        for (var i = 0; i < Count; i++)
        {
            _remote.PutLink($"link{i:D2}.img", FakeRemote.ContentFor($"link{i:D2}.img", 200), new DateTime(2026, 11, 25, 1, 0, i, DateTimeKind.Utc));
        }

        var options = Options() with
        {
            TransferConcurrency = 8,
            LinkRecheckRecent = 3,
            LinkRecheckPerScan = 5,
            LinkRecheckRotation = 2,
            LinkRecheckDelays = [TimeSpan.Zero],
        };
        var time = new FakeTimeProvider();
        using var store = new LocalFileStore(_dir.Path, "id");
        store.Initialize();
        var tracker = new FileStateTracker(options, store, time);
        var monitor = new RemoteMonitor(options, tracker, new WatcherMetrics(), _log, time);
        await using var session = _remote.Create(options.Connection);
        await session.ConnectAsync(default);
        await monitor.ScanOnceAsync(session, default);
        time.Advance(TimeSpan.FromSeconds(1));
        await monitor.ScanOnceAsync(session, default);
        while (tracker.TryDequeue(out var file, out _, out _))
        {
            tracker.MarkCompleted(file, _dir.File(file.Name));
        }
        Assert.Equal(Count, tracker.GetCounts().Completed);
        for (var scan = 0; scan < 30; scan++)
        {
            time.Advance(TimeSpan.FromSeconds(1));
            var before = _remote.TargetLookups;
            await monitor.ScanOnceAsync(session, default);
            Assert.InRange(_remote.TargetLookups - before, 1, scan < 20 ? 13 : 8);
        }
        Assert.Equal(0, tracker.GetCounts().ChangedAfterCompletion);
    }
}
