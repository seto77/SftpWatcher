using Microsoft.Extensions.Time.Testing;
using SftpWatcher.Core;
using SftpWatcher.Core.Sftp;

namespace SftpWatcher.Core.Tests;

/// <summary>設計レビューで見つかった穴を塞いだ箇所の回帰試験。</summary>
public sealed class ReviewRegressionTests : IDisposable
{
    private static readonly DateTime T0 = new(2026, 11, 25, 0, 0, 0, DateTimeKind.Utc);

    private readonly TempDirectory _dir = new();
    private readonly FakeTimeProvider _time = new();
    private LocalFileStore? _store;
    private long _scan = 1000; // 走査番号を明示しない観測に、呼ぶたびに別の番号を振る

    public void Dispose()
    {
        _store?.Dispose();
        _dir.Dispose();
    }

    private FileStateTracker Create(Func<WatchOptions, WatchOptions>? configure = null)
    {
        var options = new WatchOptions
        {
            Connection = new ConnectionSettings { Host = "h", UserName = "u", Password = "p" },
            RemoteDirectory = "/data",
            LocalDirectory = _dir.Path,
            ScanInterval = TimeSpan.FromSeconds(10), // 既定の値には頼らない
            StabilityInterval = TimeSpan.FromSeconds(2),
        };
        options = configure?.Invoke(options) ?? options;
        _store = new LocalFileStore(_dir.Path, "id");
        _store.Initialize();
        return new FileStateTracker(options, _store, _time);
    }

    private static RemoteEntry File(string name, long size, int mtimeSeconds = 0) =>
        new(name, size, T0.AddSeconds(mtimeSeconds), RemoteEntryKind.File);

    [Theory]
    [InlineData("Password:", false, true)]
    [InlineData("seto@host's password: ", false, true)]
    [InlineData("パスワード:", false, true)]
    [InlineData("Password:", true, false)] // 入力が画面に見える質問には答えない
    [InlineData("One-time password:", false, false)]
    [InlineData("Verification code:", false, false)]
    [InlineData("OTP:", false, false)]
    [InlineData("Enter your token passcode", false, false)]
    [InlineData("ワンタイムパスワード:", false, false)]
    [InlineData("What is your name?", false, false)]
    public void 保存してあるパスワードを自動で答えるのは_通常のパスワードの質問だけ(string request, bool isEchoed, bool expected)
    {
        Assert.Equal(expected, SshNetSftpSession.IsPlainPasswordPrompt(request, isEchoed));
    }

    [Fact]
    public void 接続設定の文字列表現に秘密が出ない()
    {
        var settings = new ConnectionSettings { Host = "h", UserName = "u", Password = "hunter2-secret", PrivateKeyPassphrase = "phrase-secret" };
        var text = settings.ToString();
        Assert.DoesNotContain("hunter2-secret", text);
        Assert.DoesNotContain("phrase-secret", text);
        Assert.Contains("u@h:22", text);

        // 設定全体を文字列にしても同じ。
        var options = new WatchOptions { Connection = settings, RemoteDirectory = "/d", LocalDirectory = "C:\\x" };
        Assert.DoesNotContain("hunter2-secret", options.ToString());
    }

    [Fact]
    public void 同じ走査の中で同じ名前が二回出ても_二回の観測には数えない()
    {
        var tracker = Create(o => o with { StabilityInterval = TimeSpan.Zero });
        Assert.Equal(ObserveOutcome.Discovered, tracker.Observe(File("a.img", 100), scanId: 1));
        Assert.Equal(ObserveOutcome.None, tracker.Observe(File("a.img", 100), scanId: 1));
        Assert.False(tracker.TryDequeue(out _, out _, out _));

        Assert.Equal(ObserveOutcome.Queued, tracker.Observe(File("a.img", 100), scanId: 2));
    }

    [Fact]
    public void 期待サイズより大きいまま止まったファイルは_永久に待たず要確認にする()
    {
        var tracker = Create(o => o with { ExpectedFileSize = 1000 });
        tracker.Observe(File("big.img", 1500), ++_scan);
        _time.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(ObserveOutcome.NeedsAttention, tracker.Observe(File("big.img", 1500), ++_scan));
        Assert.Contains("期待サイズ", Assert.Single(tracker.GetAttentionList()).Problem);
    }

    [Fact]
    public void 期待サイズに届かないファイルは待ち続け_その件数が分かる()
    {
        var tracker = Create(o => o with { ExpectedFileSize = 1000 });
        tracker.Observe(File("small.img", 500), ++_scan);
        _time.Advance(TimeSpan.FromSeconds(2));
        tracker.Observe(File("small.img", 500), ++_scan);

        var counts = tracker.GetCounts();
        Assert.Equal(1, counts.Stabilizing);
        Assert.Equal(1, counts.WaitingForSize);
        Assert.False(tracker.HasBulkConfirmationsPending());
    }

    [Fact]
    public void 公平枠は_後から現れた古い日時のファイルより_先に待っていたものを救う()
    {
        // 公平枠があるのは「新しいものを優先」のときだけ (既定の「古いものから」には無い)。
        var tracker = Create(o => o with { TransferOrder = TransferOrder.NewestFirst });

        // "waiting" が最初に転送待ちになる (日時は中くらい)。
        tracker.Observe(File("waiting.img", 100, 500), ++_scan);
        _time.Advance(TimeSpan.FromSeconds(2));
        tracker.Observe(File("waiting.img", 100, 500), ++_scan);

        // その後、もっと新しいもの 3 件と、日時がもっと古いもの 1 件が現れる。
        var later = new[] { ("n1.img", 600), ("n2.img", 700), ("n3.img", 800), ("older.img", 100) };
        foreach (var (name, mtime) in later)
        {
            tracker.Observe(File(name, 100, mtime), ++_scan);
        }

        _time.Advance(TimeSpan.FromSeconds(2));
        foreach (var (name, mtime) in later)
        {
            tracker.Observe(File(name, 100, mtime), ++_scan);
        }

        var order = new List<string>();
        while (tracker.TryDequeue(out var file, out _, out _))
        {
            order.Add(file.Name);
        }

        // 4 回目 (公平枠) は、日時の最も古い older ではなく、最も長く待っている waiting。
        Assert.Equal(["n3.img", "n2.img", "n1.img", "waiting.img", "older.img"], order);
    }

    [Fact]
    public void 最新画像は_最後に転送が終わったものではなく_更新日時が最も新しいもの()
    {
        // 新しいものが先に転送を終える順にする (既定の「古いものから」では、最後に終わるものが最も新しく、確かめにならない)。
        var tracker = Create(o => o with { TransferOrder = TransferOrder.NewestFirst });
        foreach (var (name, mtime) in new[] { ("old.img", 10), ("new.img", 20) })
        {
            tracker.Observe(File(name, 100, mtime), ++_scan);
        }

        _time.Advance(TimeSpan.FromSeconds(2));
        foreach (var (name, mtime) in new[] { ("old.img", 10), ("new.img", 20) })
        {
            tracker.Observe(File(name, 100, mtime), ++_scan);
        }

        Assert.True(tracker.TryDequeue(out var first, out _, out _));
        Assert.Equal("new.img", first.Name);
        tracker.MarkCompleted(first, "C:\\x\\new.img");

        Assert.True(tracker.TryDequeue(out var second, out _, out _));
        tracker.MarkCompleted(second, "C:\\x\\old.img");

        Assert.Equal("new.img", tracker.Latest?.Name);
    }

    [Fact]
    public void 未取得の容量と_監視開始後に現れた件数を数える()
    {
        var tracker = Create();
        tracker.Observe(File("backlog.img", 1000), scanId: 1);
        tracker.CompleteScan(1);
        tracker.Observe(File("live.img", 300), scanId: 2);

        var counts = tracker.GetCounts();
        Assert.Equal(1300, counts.PendingBytes);
        Assert.Equal(1, counts.PendingLive);

        // 書き込みが進んでサイズが変われば、容量も追従する。
        tracker.Observe(File("live.img", 800, 1), scanId: 3);
        Assert.Equal(1800, tracker.GetCounts().PendingBytes);

        _time.Advance(TimeSpan.FromSeconds(2));
        tracker.Observe(File("live.img", 800, 1), scanId: 4);
        Assert.True(tracker.TryDequeue(out var file, out _, out _));
        tracker.MarkCompleted(file, "x");

        counts = tracker.GetCounts();
        Assert.Equal(1000, counts.PendingBytes);
        Assert.Equal(0, counts.PendingLive);
    }
}

/// <summary>監視全体での、レビュー指摘の回帰試験。</summary>
public sealed class ReviewRegressionControllerTests : IDisposable
{
    private readonly TempDirectory _dir = new();
    private readonly FakeRemote _remote = new();
    private readonly ListLog _log = new();

    public void Dispose() => _dir.Dispose();

    private WatchOptions Options(string remoteDirectory = "/data/run1") => new()
    {
        Connection = new ConnectionSettings { Host = "fake", UserName = "u", Password = "p" },
        RemoteDirectory = remoteDirectory,
        LocalDirectory = _dir.Path,
        ScanInterval = TimeSpan.FromMilliseconds(100),
        StabilityInterval = TimeSpan.FromMilliseconds(150),
        MinimumFreeSpace = 0,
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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task 記録の無い既存ファイルは_名前もサイズも時刻も合っていても_内容で判定する(bool identical)
    {
        // ほかの道具が置いたファイル (このアプリの取得の記録は無い)。
        var date = DateTime.UnixEpoch.AddDays(20000);
        byte[] original = [1, 2, 3];
        File.WriteAllBytes(_dir.File("same.img"), original);
        File.SetLastWriteTimeUtc(_dir.File("same.img"), date);

        _remote.Put("same.img", identical ? original : [3, 2, 1], date);
        await using (var second = new WatcherController(Options("/second"), _remote, _log))
        {
            second.Start();
            await Until(() => second.GetStatus().Counts.Completed + second.GetStatus().Counts.NeedsAttention == 1, "既存ファイルとの照合");
            Assert.Equal(1, _remote.Downloads);
            Assert.Equal(identical ? 1 : 0, second.GetStatus().Counts.Completed);
            Assert.Equal(identical ? 0 : 1, second.GetStatus().Counts.NeedsAttention);
            Assert.Equal(original, File.ReadAllBytes(_dir.File("same.img")));
        }

        var state = Path.Combine(_dir.Path, LocalFileStore.StateDirectoryName);
        Assert.Empty(Directory.GetFiles(Path.Combine(state, "tmp")));
        var rows = Directory.GetFiles(state, "history-*.tsv").SelectMany(File.ReadAllLines)
            .Where(line => line.StartsWith("F\t", StringComparison.Ordinal)).ToArray();
        Assert.Equal(identical ? 1 : 0, rows.Length);
        if (identical)
        {
            var sha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(original));
            Assert.Contains(rows, row => row.EndsWith("\tA\t" + sha, StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task 別のRunと同じ保存先を指定したら_開始を止める_前のRunのファイルには触れない()
    {
        // Run 1: image_0001.img を取得する。
        var run1 = FakeRemote.ContentFor("run1", 1000);
        _remote.Put("image_0001.img", run1, new DateTime(2026, 11, 25, 1, 0, 0, DateTimeKind.Utc));
        await using (var first = new WatcherController(Options("/data/run1"), _remote, _log))
        {
            first.Start();
            await Until(() => first.GetStatus().Counts.Completed == 1, "Run 1 の取得");
            await first.StopAsync();
        }

        // Run 2: 同じ名前・同じサイズだが中身の違う画像。保存先を変え忘れた。
        var run2 = FakeRemote.ContentFor("run2", 1000);
        _remote.Put("image_0001.img", run2, new DateTime(2026, 11, 25, 2, 0, 0, DateTimeKind.Utc));
        await using var second = new WatcherController(Options("/data/run2"), _remote, _log);
        second.Start();
        await Until(() => second.GetStatus().State == WatcherState.Error, "開始の中止");

        // この保存先は Run 1 のもの。Run 2 は始めない (画面の側が、新しいフォルダで始めることを勧める)。Run 1 のファイルはそのまま。
        var rejection = Assert.IsType<DestinationOwnedByOtherException>(second.DestinationRejection);
        Assert.Equal("u@fake:22:/data/run1", rejection.OtherSource);
        Assert.Equal(1, _remote.Downloads);
        Assert.Equal(run1, File.ReadAllBytes(_dir.File("image_0001.img")));
        Assert.Single(Directory.GetFiles(Path.Combine(_dir.Path, LocalFileStore.StateDirectoryName), "history-*.tsv"));
    }

    [Theory]
    [InlineData(true)] // ホスト鍵を登録してあった
    [InlineData(false)] // 最初の Run では未登録で、接続のときに承認した (接続で確かめた鍵が、持ち主の記録に残る)
    public async Task トンネルの転送ポートが変わっても_ホスト鍵が同じなら_同じ取得元として続きから取得する(bool registered)
    {
        WatchOptions Through(int port, string[] keys) => Options() with
        {
            Connection = Options().Connection with { Host = "localhost", Port = port, TrustedHostKeyFingerprints = keys },
        };

        _remote.Put("image_0001.img", FakeRemote.ContentFor("1", 1000), new DateTime(2026, 11, 25, 1, 0, 0, DateTimeKind.Utc));
        await using (var first = new WatcherController(Through(50001, registered ? ["SHA256:fakefingerprint"] : []), _remote, _log))
        {
            first.Start();
            await Until(() => first.GetStatus().Counts.Completed == 1, "1 回目の取得");
            await first.StopAsync();
        }

        // 次の日。トンネルの転送ポートが違う (同じサーバーの同じフォルダ)。Run の途中でも、続きから取得できる。
        _remote.Put("image_0002.img", FakeRemote.ContentFor("2", 1000), new DateTime(2026, 11, 25, 2, 0, 0, DateTimeKind.Utc));
        await using var second = new WatcherController(Through(50002, ["SHA256:fakefingerprint"]), _remote, _log);
        second.Start();
        await Until(() => second.GetStatus().Counts.Completed == 2 || second.GetStatus().State == WatcherState.Error, "続きの取得");
        Assert.Null(second.DestinationRejection);
        Assert.Equal(2, second.GetStatus().Counts.Completed);
        Assert.Equal(2, _remote.Downloads); // 取得済みの 1 枚目は、取り直していない
        Assert.Single(Directory.GetFiles(Path.Combine(_dir.Path, LocalFileStore.StateDirectoryName), "history-*.tsv"));
        Assert.True(_log.Contains("同じ取得元として続けます"));
    }

    [Fact]
    public async Task 別の書き方を同じ取得元と判定した実行では_取得済みの画像を自動では置き換えない_新しい名前は取得する()
    {
        WatchOptions Through(int port) => Options() with
        {
            Connection = Options().Connection with { Host = "localhost", Port = port, TrustedHostKeyFingerprints = ["SHA256:fakefingerprint"] },
            AutoRefetchStability = TimeSpan.FromMilliseconds(300),
        };

        var a = FakeRemote.ContentFor("server A", 1000);
        _remote.Put("image_0001.img", a, new DateTime(2026, 11, 25, 1, 0, 0, DateTimeKind.Utc));
        await using (var first = new WatcherController(Through(50001), _remote, _log))
        {
            first.Start();
            await Until(() => first.GetStatus().Counts.Completed == 1, "1 回目の取得");
            Assert.Null(first.GetStatus().SourceAliasNow);
            await first.StopAsync();
        }

        // 別の書き方の接続先。ホスト鍵は同じ (同じイメージから複製した別のサーバーかもしれない)。同じ名前の画像の中身が違う。
        var b = FakeRemote.ContentFor("server B", 1200);
        _remote.Put("image_0001.img", b, new DateTime(2026, 11, 25, 3, 0, 0, DateTimeKind.Utc));
        _remote.Put("image_0002.img", FakeRemote.ContentFor("2", 1000), new DateTime(2026, 11, 25, 2, 0, 0, DateTimeKind.Utc));
        await using var second = new WatcherController(Through(50002), _remote, _log);
        second.Start();
        await Until(() => second.GetStatus().Counts.Completed == 2 && second.GetStatus().RefetchAttention.Count == 1, "新しい名前の取得と、変化の要確認");

        // 取得済みの画像は、自動では置き換えない (要確認に残す)。新しい名前は、通常どおり取得した。
        await Task.Delay(1500); // 自動の取り直しの間隔 (最初は短い) を過ぎても、取り直さない
        Assert.Equal(a, File.ReadAllBytes(_dir.File("image_0001.img")));
        Assert.Equal(2, _remote.Downloads);
        var status = second.GetStatus();
        Assert.Equal("localhost:50001", status.SourceAliasBefore);
        Assert.Equal("localhost:50002", status.SourceAliasNow);
        var attention = Assert.Single(status.RefetchAttention);
        Assert.Contains("接続先の書き方が、この保存先を前に使ったときと違うので、自動では置き換えません (前: localhost:50001 / 今: localhost:50002)", attention);
        Assert.Contains("[取り直す]", attention);
        Assert.Equal(0, status.AutoRefetchInProgress);
        Assert.True(_log.Contains("自動では置き換えません"));

        // 利用者が確かめて [取り直す] を押せば、取り直す。
        Assert.Equal(1, second.RefetchChanged(["image_0001.img"]));
        await Until(() =>
        {
            try
            {
                return File.ReadAllBytes(_dir.File("image_0001.img")).AsSpan().SequenceEqual(b);
            }
            catch (IOException)
            {
                return false; // 置き換えの瞬間に読んだ
            }
        }, "手動の取り直し");
    }

    [Fact]
    public async Task 差し替えの要確認の知らせは_同じ名前でも文が違えば追跡の側と保存先の側の両方を出し_同じ文なら1回だけ出す()
    {
        // codex2 r10 B: 名前だけでまとめると、保存先の側の理由 (確認待ちの文と、新しい版の場所) が落ちる。
        var options = Options() with { AutoRefetchStability = TimeSpan.FromMilliseconds(300) };
        var t = new DateTime(2026, 11, 28, 1, 0, 0, DateTimeKind.Utc);
        var old = FakeRemote.ContentFor("old", 1000);
        _remote.Put("a.img", old, t);
        await using var controller = new WatcherController(options, _remote, _log);
        controller.Start();
        await Until(() => controller.GetStatus().Counts.Completed == 1, "a.img の取得");

        // 解析ソフトが a.img を共有なしで開いている間に、サーバー側が変わった。自動の取り直しは、入れ替えから手を引く。
        using (new FileStream(_dir.File("a.img"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            _remote.Put("a.img", FakeRemote.ContentFor("new", 1500), t.AddSeconds(5));
            await Until(() => controller.GetStatus().RefetchAttention.Count > 0, "手を引いた知らせ");
        }

        // 追跡の側と保存先の側は同じ文 (確認待ちの文)。1 回だけ出す。
        var status = controller.GetStatus();
        var held = Assert.Single(status.RefetchAttention);
        Assert.StartsWith("a.img: サーバー側で更新された新しい版を取得しましたが、ほかのソフトが a.img を開いていたので、入れ替えていません。", held);
        Assert.Equal(0, status.RefetchStoreOnlyAttention);
        Assert.Equal(old, File.ReadAllBytes(_dir.File("a.img")));

        // pending の新しい版を、ほかのプログラムが共有なしで開いている間に [取り直す]: 確認待ちを片付けられない。
        var candidate = Assert.Single(Directory.GetFiles(Path.Combine(_dir.Path, LocalFileStore.StateDirectoryName, "pending")));
        using (new FileStream(candidate, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.Equal(0, controller.RefetchChanged(["a.img"]));
        }

        // 同じ名前で文が違う: 追跡の側 (片付けられなかった) と、保存先の側 (確認待ちの文と場所) の両方を出す。
        // 保存先の側の行は、追跡の側に同じ文の無い行として数える。
        await Until(() => controller.GetStatus().RefetchAttention.Count == 2, "両方の知らせ");
        status = controller.GetStatus();
        Assert.Contains(status.RefetchAttention, line => line.StartsWith("a.img: 確認待ちを片付けられないので", StringComparison.Ordinal));
        Assert.Contains(held, status.RefetchAttention);
        Assert.Equal(1, status.RefetchStoreOnlyAttention);
    }

    [Fact]
    public async Task 取得しないファイルの名前に足すと_前の監視で残った要確認も_未反映の数も_出さない()
    {
        // 2026-12-04 作者の依頼 (「監視除外にしたら、要確認からも外れるようにして」)。取得した後でサーバー側が変わったファイルを、
        // 解析ソフトが開いていて、入れ替えから手を引いた (「自動では置き換えていません」で要確認 1 件)。止めて、その名前を除外に足して始め直すと、出なくなる。
        var options = Options() with { AutoRefetchStability = TimeSpan.FromMilliseconds(300) };
        var t = new DateTime(2026, 11, 28, 1, 0, 0, DateTimeKind.Utc);
        var old = FakeRemote.ContentFor("old", 1000);
        _remote.Put("run.log", old, t);
        _remote.Put("a.img", FakeRemote.ContentFor("a.img", 2000), t);
        await using (var first = new WatcherController(options, _remote, _log))
        {
            first.Start();
            await Until(() => first.GetStatus().Counts.Completed == 2, "2 件の取得");
            using (new FileStream(_dir.File("run.log"), FileMode.Open, FileAccess.Read, FileShare.None))
            {
                _remote.Put("run.log", FakeRemote.ContentFor("new", 1500), t.AddSeconds(5));
                await Until(() => first.GetStatus().RefetchAttention.Count > 0, "手を引いた知らせ");
            }

            await first.StopAsync();
        }

        // 除外しないまま始め直すと、保存先の記録から、確認待ちがまた出る。
        await using (var second = new WatcherController(options, _remote, _log))
        {
            second.Start();
            await Until(() => second.GetStatus().RefetchAttention.Count > 0 && second.GetStatus().UnresolvedChanges > 0, "保存先の記録からの確認待ち");
            Assert.Contains(second.GetStatus().RefetchAttention, line => line.StartsWith("run.log: ", StringComparison.Ordinal));
            Assert.True(second.GetStatus().RefetchStoreOnlyAttention + second.GetStatus().RefetchTrackedAttention > 0);
            await second.StopAsync();
        }

        // 除外に足して始め直すと、追跡せず、保存先の記録の確認待ちも、未反映の数も出さない。ほかのファイルは、これまでどおり。
        await using var third = new WatcherController(options with { ExcludePattern = "*.log" }, _remote, _log);
        third.Start();
        await Until(() => third.GetStatus().Counts.Completed == 1, "取得済みの a.img");
        var scans = third.Metrics.ScanCount;
        await Until(() => third.Metrics.ScanCount >= scans + 3, "その後の走査");
        var status = third.GetStatus();
        Assert.Empty(status.RefetchAttention);
        Assert.Equal(0, status.RefetchStoreOnlyAttention);
        Assert.Equal(0, status.RefetchTrackedAttention);
        Assert.Equal(0, status.UnresolvedChanges);
        Assert.Equal(0, status.Counts.NeedsAttention);
        Assert.Equal(0, status.Counts.ChangedAfterCompletion);
        Assert.Equal(1, status.Counts.Tracked);
        Assert.Empty(third.GetChangedAfterCompletion());
        Assert.Empty(third.GetAttentionList());
        Assert.Equal(old, File.ReadAllBytes(_dir.File("run.log"))); // 保存先のファイルは、そのまま (消さない・入れ替えない)
    }

    [Fact]
    public async Task 保存先の側だけの要確認の件数は_表示の上限20件で切る前の件数()
    {
        _remote.Put("image_0001.img", FakeRemote.ContentFor("1", 1000), new DateTime(2026, 11, 28, 1, 0, 0, DateTimeKind.Utc));
        await using (var first = new WatcherController(Options(), _remote, _log))
        {
            first.Start();
            await Until(() => first.GetStatus().Counts.Completed == 1, "1 回目の取得");
            await first.StopAsync();
        }

        // 読めない入れ替えの途中の記録が 21 件 (保存先の側だけの知らせ。追跡の側に理由は無い)。
        var state = Path.Combine(_dir.Path, LocalFileStore.StateDirectoryName);
        for (var i = 0; i < 21; i++)
        {
            File.WriteAllText(Path.Combine(state, $"replace-{i:x32}.journal"), "replace v9\tbroken");
        }

        await using var second = new WatcherController(Options(), _remote, _log);
        second.Start();
        await Until(() => second.GetStatus().RefetchAttention.Count > 0, "要確認の知らせ");

        // 一覧は表示の上限 (20 件) で切る。件数は、切る前の 21 件。
        var status = second.GetStatus();
        Assert.Equal(20, status.RefetchAttention.Count);
        Assert.All(status.RefetchAttention, line => Assert.Contains("を読めません", line));
        Assert.Equal(21, status.RefetchStoreOnlyAttention);
    }

    [Fact]
    public async Task 中継を挟んで接続するときは_本当の接続先を取得元として渡せる()
    {
        // 直接つないで取得した。
        _remote.Put("image_0001.img", FakeRemote.ContentFor("1", 1000), new DateTime(2026, 11, 25, 1, 0, 0, DateTimeKind.Utc));
        await using (var first = new WatcherController(Options(), _remote, _log))
        {
            first.Start();
            await Until(() => first.GetStatus().Counts.Completed == 1, "直接の取得");
            await first.StopAsync();
        }

        // 手元の中継 (待ち受けポートは、実行のたびに変わる) を通す。ホスト鍵は登録していない。取得元の内訳に、本当の接続先を渡す。
        var relayed = Options() with
        {
            Connection = Options().Connection with { Host = "127.0.0.1", Port = 50123 },
            Source = new DestinationSource("u", "fake", 22, "/data/run1"),
        };
        await using var second = new WatcherController(relayed, _remote, _log);
        second.Start();
        await Until(() => second.GetStatus().Counts.Completed == 1 || second.GetStatus().State == WatcherState.Error, "中継ごしの開始");
        Assert.Null(second.DestinationRejection);
        Assert.Equal(1, second.GetStatus().Counts.Completed);
        Assert.Equal(1, _remote.Downloads);
    }

    [Fact]
    public async Task 同じ末尾の名前の別のRunを挟んでも_保存先は元のRunのまま_戻れば続きから取得する()
    {
        // 受入 ④: Run A → Run B (末尾の名前が同じ、別のフォルダ) → Run A。
        var a1 = FakeRemote.ContentFor("a1", 1000);
        _remote.Put("image_0001.img", a1, new DateTime(2026, 11, 25, 1, 0, 0, DateTimeKind.Utc));
        await using (var first = new WatcherController(Options("/data/sampleA/run1"), _remote, _log))
        {
            first.Start();
            await Until(() => first.GetStatus().Counts.Completed == 1, "Run A の取得");
            await first.StopAsync();
        }

        var state = Path.Combine(_dir.Path, LocalFileStore.StateDirectoryName);
        string[] Snapshot() => [.. Directory.GetFiles(_dir.Path, "*", SearchOption.AllDirectories)
            .Where(path => Path.GetFileName(path) is not ("lock" or "running"))
            .Select(path => $"{Path.GetRelativePath(_dir.Path, path)}:{new FileInfo(path).Length}:{File.GetLastWriteTimeUtc(path).Ticks}")
            .Order(StringComparer.Ordinal)];
        var before = Snapshot();

        // Run B: 同じ名前・同じ大きさで、中身の違う画像。保存先を変え忘れた。何も書かずに、開始を止める。
        _remote.Put("image_0001.img", FakeRemote.ContentFor("b1", 1000), new DateTime(2026, 11, 25, 1, 0, 0, DateTimeKind.Utc));
        await using (var second = new WatcherController(Options("/data/sampleB/run1"), _remote, _log))
        {
            second.Start();
            await Until(() => second.GetStatus().State == WatcherState.Error, "Run B の開始の中止");
            var rejection = Assert.IsType<DestinationOwnedByOtherException>(second.DestinationRejection);
            Assert.Equal("u@fake:22:/data/sampleA/run1", rejection.OtherSource);
        }

        Assert.Equal(before, Snapshot()); // 異なる持ち主の保存先への書き込みは 0
        Assert.Equal(1, _remote.Downloads);

        // Run A に戻った。取得済みの 1 枚目は取り直さず、続きの 2 枚目を取得する。
        _remote.Put("image_0001.img", a1, new DateTime(2026, 11, 25, 1, 0, 0, DateTimeKind.Utc));
        _remote.Put("image_0002.img", FakeRemote.ContentFor("a2", 1000), new DateTime(2026, 11, 25, 1, 0, 3, DateTimeKind.Utc));
        await using var third = new WatcherController(Options("/data/sampleA/run1"), _remote, _log);
        third.Start();
        await Until(() => third.GetStatus().Counts.Completed == 2 || third.GetStatus().State == WatcherState.Error, "Run A の続き");
        Assert.Null(third.DestinationRejection);
        Assert.Equal(2, third.GetStatus().Counts.Completed);
        Assert.Equal(2, _remote.Downloads);
        Assert.Equal(a1, File.ReadAllBytes(_dir.File("image_0001.img")));
        Assert.Single(Directory.GetFiles(state, "history-*.tsv"));
    }

    [Fact]
    public async Task 履歴にはSHA256が残り_受け取った内容と一致する()
    {
        _remote.Put("a.img", 5000);
        await using var controller = new WatcherController(Options(), _remote, _log);
        controller.Start();
        await Until(() => controller.GetStatus().Counts.Completed == 1, "取得");
        await controller.StopAsync();

        var expected = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(FakeRemote.ContentFor("a.img", 5000))).ToLowerInvariant();
        var history = Directory.GetFiles(Path.Combine(_dir.Path, LocalFileStore.StateDirectoryName), "history-*.tsv").Single();
        var line = File.ReadAllLines(history).Single(l => l.StartsWith("F\ta.img\t", StringComparison.Ordinal));
        Assert.Contains("\tD\t" + expected + "\t-\t", line); // SHA-256 の後に、内容の見本が続く
    }

    [Fact]
    public async Task 最初の接続で承認したホスト鍵を_転送用の接続と再接続でも固定して使う()
    {
        _remote.Put("a.img", 100);
        var asked = 0;
        var options = Options() with
        {
            Connection = new ConnectionSettings
            {
                Host = "fake",
                UserName = "u",
                Password = "p",
                UnknownHostKeyHandler = _ =>
                {
                    Interlocked.Increment(ref asked);
                    return true;
                },
            },
        };

        await using var controller = new WatcherController(options, _remote, _log);
        controller.Start();
        await Until(() => controller.GetStatus().Counts.Completed == 1, "取得");

        // 監視用の接続のあとに作られた接続には、承認済みの鍵が登録され、確認の手段は渡されていない。
        Assert.True(_remote.SettingsSeen.Count >= 2);
        foreach (var later in _remote.SettingsSeen.Skip(1))
        {
            Assert.Equal(["SHA256:fakefingerprint"], later.TrustedHostKeyFingerprints);
            Assert.Null(later.UnknownHostKeyHandler);
        }
    }
}

public sealed class LocalNameClaimTests
{
    [Fact]
    public void 取得前に消えたファイルの名前は手放し_あとから現れた大文字小文字違いと衝突しない()
    {
        using var dir = new TempDirectory();
        using var store = new LocalFileStore(dir.Path, "id");
        store.Initialize();
        var options = new WatchOptions
        {
            Connection = new ConnectionSettings { Host = "h", UserName = "u", Password = "p" },
            RemoteDirectory = "/data",
            LocalDirectory = dir.Path,
            ScanInterval = TimeSpan.FromSeconds(10), // 既定の値には頼らない
        };
        var tracker = new FileStateTracker(options, store, new FakeTimeProvider());
        var when = new DateTime(2026, 11, 25, 0, 0, 0, DateTimeKind.Utc);

        Assert.Equal(ObserveOutcome.Discovered, tracker.Observe(new RemoteEntry("A.img", 10, when, RemoteEntryKind.File), scanId: 1));
        tracker.CompleteScan(1);

        // A.img は取得する前にリモートから消えた。
        Assert.Equal(1, tracker.CompleteScan(2));

        // そのあと a.img が現れても、もう A.img は無いので衝突ではない。
        Assert.Equal(ObserveOutcome.Discovered, tracker.Observe(new RemoteEntry("a.img", 10, when, RemoteEntryKind.File), scanId: 3));
    }
}

/// <summary>2 回目の設計レビューで見つかった穴の回帰試験。</summary>
public sealed class SecondReviewTests : IDisposable
{
    private static readonly DateTime T0 = new(2026, 11, 25, 0, 0, 0, DateTimeKind.Utc);

    private readonly TempDirectory _dir = new();
    private readonly FakeTimeProvider _time = new();
    private LocalFileStore? _store;
    private long _scan = 1000;

    public void Dispose()
    {
        _store?.Dispose();
        _dir.Dispose();
    }

    private FileStateTracker Create(Func<WatchOptions, WatchOptions>? configure = null)
    {
        var options = new WatchOptions
        {
            Connection = new ConnectionSettings { Host = "h", UserName = "u", Password = "p" },
            RemoteDirectory = "/data",
            LocalDirectory = _dir.Path,
            ScanInterval = TimeSpan.FromSeconds(10), // 既定の値には頼らない
            StabilityInterval = TimeSpan.FromSeconds(2),
        };
        options = configure?.Invoke(options) ?? options;
        _store = new LocalFileStore(_dir.Path, "id");
        _store.Initialize();
        return new FileStateTracker(options, _store, _time);
    }

    private static RemoteEntry File(string name, long size, int mtimeSeconds = 0) =>
        new(name, size, T0.AddSeconds(mtimeSeconds), RemoteEntryKind.File);

    private static string WriteTemp(LocalFileStore store, byte[] content)
    {
        using var stream = store.CreateTemp(content.Length, out var path);
        stream.Write(content);
        return path;
    }

    private static void AssertConsistent(TrackerCounts counts)
    {
        Assert.True(counts.Stabilizing >= 0 && counts.Queued >= 0 && counts.Downloading >= 0 && counts.RetryWait >= 0, counts.ToString());
        Assert.True(counts.PendingBytes >= 0 && counts.PendingLive >= 0, counts.ToString());
    }

    [Theory]
    [InlineData(false)] // 遅れて届いた応答が「存在しない」
    [InlineData(true)]  // 遅れて届いた応答が古い属性
    public void 遅れて届いた個別確認の応答は_進行中の転送を壊さない(bool staleHasEntry)
    {
        var tracker = Create();
        tracker.Observe(File("a.img", 100), ++_scan);
        _time.Advance(TimeSpan.FromSeconds(2));

        // 個別確認を出した (応答はまだ返っていない)。
        var ticket = Assert.Single(tracker.TakeDueConfirmations());

        // その間に走査が完成を確認し、転送が始まった。
        Assert.Equal(ObserveOutcome.Queued, tracker.Observe(File("a.img", 100), ++_scan));
        Assert.True(tracker.TryDequeue(out var file, out _, out _));

        // ここで古い応答が届く。転送中のものには何も起こさない。
        var stale = staleHasEntry ? File("a.img", 50, -9) : (RemoteEntry?)null;
        Assert.Equal(ObserveOutcome.None, tracker.ApplyConfirmation(ticket, stale));
        Assert.Equal(FileState.Downloading, file.State);
        Assert.Equal(1, tracker.GetCounts().Downloading);
        Assert.Equal(100, tracker.GetCounts().PendingBytes);

        tracker.MarkCompleted(file, "x");
        var counts = tracker.GetCounts();
        AssertConsistent(counts);
        Assert.Equal(1, counts.Completed);
        Assert.Equal(0, counts.Pending);
        Assert.Equal(0, counts.PendingBytes);
    }

    [Fact]
    public void 個別確認で消えていたと分かった安定待ちは追跡をやめ_応答が正常なら完成判定へ進む()
    {
        var tracker = Create();
        tracker.Observe(File("gone.img", 100), ++_scan);
        tracker.Observe(File("ok.img", 100), ++_scan);
        _time.Advance(TimeSpan.FromSeconds(2));

        var tickets = tracker.TakeDueConfirmations().ToDictionary(t => t.File.Name);
        tracker.ApplyConfirmation(tickets["gone.img"], null);
        Assert.Equal(ObserveOutcome.Queued, tracker.ApplyConfirmation(tickets["ok.img"], File("ok.img", 100)));

        var counts = tracker.GetCounts();
        AssertConsistent(counts);
        Assert.Equal(0, counts.Stabilizing);
        Assert.Equal(1, counts.Queued);
        Assert.Equal(100, counts.PendingBytes);
    }

    [Fact]
    public void 転送中でないファイルへの完了や失敗の通知は無視する()
    {
        var tracker = Create();
        tracker.Observe(File("a.img", 100), scanId: 1);
        _time.Advance(TimeSpan.FromSeconds(2));
        tracker.Observe(File("a.img", 100), scanId: 2);
        Assert.True(tracker.TryDequeue(out var file, out _, out _));

        // 転送を中断して行列へ戻した後、走査でリモートから消えたと分かり、追跡をやめた。
        tracker.ReturnToQueue(file);
        Assert.Equal(1, tracker.CompleteScan(3));

        // 古いワーカーからの遅い通知が来ても、件数を崩さない。
        tracker.MarkCompleted(file, "x");
        tracker.MarkFailed(file, "late");
        tracker.ReturnToQueue(file);
        tracker.MarkGone(file);

        var counts = tracker.GetCounts();
        AssertConsistent(counts);
        Assert.Equal(0, counts.Pending + counts.Completed + counts.NeedsAttention);
        Assert.False(tracker.TryDequeue(out _, out _, out _));
    }

    [Fact]
    public void 属性の分からない項目も_見えた以上は消えたと判定しない()
    {
        var tracker = Create();
        tracker.Observe(File("a.img", 100), scanId: 1);
        tracker.CompleteScan(1);

        // 次の走査では、名前は見えたが属性が返らなかった。
        tracker.MarkSeen("a.img", 2);
        Assert.Equal(0, tracker.CompleteScan(2));
        Assert.Equal(1, tracker.GetCounts().Stabilizing);
    }

    [Fact]
    public void 空の同名ファイルが保存先にあっても_取得済みとして採用しない()
    {
        System.IO.File.WriteAllBytes(_dir.File("empty.img"), []);
        System.IO.File.SetLastWriteTimeUtc(_dir.File("empty.img"), T0);
        var tracker = Create();

        tracker.Observe(File("empty.img", 0), ++_scan);
        _time.Advance(TimeSpan.FromSeconds(10));
        tracker.Observe(File("empty.img", 0), ++_scan);

        // 空のファイルは「書き込み前」とみなして待つ。採用して最新画像に出すことはしない。
        Assert.Equal(0, tracker.GetCounts().Completed);
        Assert.Null(tracker.Latest);
    }

    [Fact]
    public void 照合を待っている間にリモートの大きさが変わったら_取得せずに要確認にする()
    {
        System.IO.File.WriteAllBytes(_dir.File("a.img"), new byte[100]);
        System.IO.File.SetLastWriteTimeUtc(_dir.File("a.img"), T0);
        var tracker = Create();

        Assert.Equal(ObserveOutcome.Discovered, tracker.Observe(File("a.img", 100), ++_scan));
        _time.Advance(TimeSpan.FromSeconds(1));
        tracker.Observe(File("a.img", 150, 30), ++_scan); // リモートはまだ書き込み中だった
        _time.Advance(TimeSpan.FromSeconds(2));

        Assert.Equal(ObserveOutcome.NeedsAttention, tracker.Observe(File("a.img", 150, 30), ++_scan));
        Assert.Equal(100, new FileInfo(_dir.File("a.img")).Length);
    }

    [Fact]
    public void 大文字小文字だけが違う名前へ改名されたら_次の走査で取得できるようになる()
    {
        var tracker = Create();
        tracker.Observe(File("A.img", 100), scanId: 1);
        tracker.CompleteScan(1);

        // 同じ走査の中で、新しい名前が先に見えた (古い名前はもう無い)。
        Assert.Equal(ObserveOutcome.NeedsAttention, tracker.Observe(File("a.img", 100), scanId: 2));
        tracker.CompleteScan(2);

        // 古い名前が消えたと分かったので、新しい名前は改めて判定される。
        Assert.Equal(ObserveOutcome.Discovered, tracker.Observe(File("a.img", 100), scanId: 3));
        Assert.Equal(0, tracker.GetCounts().NeedsAttention);
    }

    [Fact]
    public void 取得後に変わったファイルは_名前と属性を一覧で参照できる()
    {
        var tracker = Create();
        tracker.Observe(File("a.img", 100), scanId: 1);
        _time.Advance(TimeSpan.FromSeconds(2));
        tracker.Observe(File("a.img", 100), scanId: 2);
        Assert.True(tracker.TryDequeue(out var file, out _, out _));
        tracker.MarkCompleted(file, "x");

        tracker.Observe(File("a.img", 130, 40), scanId: 3);
        tracker.Observe(File("a.img", 140, 50), scanId: 4);

        // 知らせるのは最初の 1 回だけだが、一覧の「現在」は、その後さらに変わった最新の属性を示す。
        var changed = Assert.Single(tracker.GetChangedAfterCompletion());
        Assert.Equal(("a.img", 100L, 140L), (changed.Name, changed.SizeAtDownload, changed.SizeNow));
        Assert.Equal(1, tracker.GetCounts().ChangedAfterCompletion);
    }

    [Fact]
    public void 新着の最長待ち時間には_溜まっていた過去の分を混ぜない()
    {
        var tracker = Create();
        tracker.Observe(File("backlog.img", 100, 1), scanId: 1);
        tracker.CompleteScan(1);
        _time.Advance(TimeSpan.FromSeconds(2));
        tracker.Observe(File("backlog.img", 100, 1), scanId: 2);

        _time.Advance(TimeSpan.FromSeconds(90));
        Assert.Equal(TimeSpan.FromSeconds(90), tracker.LongestQueueWait(liveOnly: false));
        Assert.Equal(TimeSpan.Zero, tracker.LongestQueueWait(liveOnly: true));

        tracker.Observe(File("live.img", 100, 500), scanId: 3);
        _time.Advance(TimeSpan.FromSeconds(2));
        tracker.Observe(File("live.img", 100, 500), scanId: 4);
        _time.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(TimeSpan.FromSeconds(5), tracker.LongestQueueWait(liveOnly: true));
    }

    [Fact]
    public void 起動時の掃除は_自分が作った形の一時ファイルだけを消す()
    {
        string ours;
        using (var store = new LocalFileStore(_dir.Path, "id"))
        {
            store.Initialize();
            ours = WriteTemp(store, [1, 2, 3]); // 強制終了で取り残された途中のファイル
        }

        var tmp = Path.GetDirectoryName(ours)!;
        var foreign1 = Path.Combine(tmp, "notes.txt");
        var foreign2 = Path.Combine(tmp, "backup.part");
        System.IO.File.WriteAllText(foreign1, "keep");
        System.IO.File.WriteAllText(foreign2, "keep");

        using (var store = new LocalFileStore(_dir.Path, "id"))
        {
            store.Initialize();
        }

        Assert.False(System.IO.File.Exists(ours));
        Assert.True(System.IO.File.Exists(foreign1));
        Assert.True(System.IO.File.Exists(foreign2));
    }

    [Fact]
    public void 履歴は_行の途中で切れていても_次の記録と混ざらない()
    {
        string history;
        using (var store = new LocalFileStore(_dir.Path, "id"))
        {
            store.Initialize();
            history = store.HistoryPath;
            store.Commit(WriteTemp(store, [1, 2, 3]), "a.img", 3, T0, null);
        }

        // 強制終了で、行の途中 (ハッシュの途中) まで書かれて終わっていた。
        System.IO.File.AppendAllText(history, "F\tb.img\t3\t" + T0.Ticks + "\t2026-11-25T00:00:00Z\tD\tabc123");
        System.IO.File.WriteAllBytes(_dir.File("b.img"), [1, 2, 3]);
        System.IO.File.SetLastWriteTimeUtc(_dir.File("b.img"), T0);

        using (var store = new LocalFileStore(_dir.Path, "id"))
        {
            store.Initialize();
            Assert.True(store.TryGetCompleted("a.img", out _));
            Assert.False(store.TryGetCompleted("b.img", out _)); // 途中で切れた行は信用しない

            // 続けて書いた記録は、切れた行につながらず、次の起動で正しく読める。
            store.Commit(WriteTemp(store, [4, 5, 6]), "c.img", 3, T0, new string('0', 64));
        }

        using (var store = new LocalFileStore(_dir.Path, "id"))
        {
            store.Initialize();
            Assert.True(store.TryGetCompleted("a.img", out _));
            Assert.True(store.TryGetCompleted("c.img", out _));
            Assert.False(store.TryGetCompleted("b.img", out _));
        }
    }

    [Fact]
    public void シャープで始まるファイル名も履歴に残る()
    {
        using (var store = new LocalFileStore(_dir.Path, "id"))
        {
            store.Initialize();
            store.Commit(WriteTemp(store, [1, 2, 3]), "# strange name.img", 3, T0, null);
        }

        using (var store = new LocalFileStore(_dir.Path, "id"))
        {
            store.Initialize();
            Assert.True(store.TryGetCompleted("# strange name.img", out _));
        }
    }

    [Fact]
    public void 取得後に同じ大きさの別の内容へ差し替えられたファイルは_取得済みとみなさない()
    {
        var original = new byte[] { 1, 2, 3, 4 };
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(original)).ToLowerInvariant();
        using (var store = new LocalFileStore(_dir.Path, "id"))
        {
            store.Initialize();
            store.Commit(WriteTemp(store, original), "same.img", 4, T0, hash);
            store.Commit(WriteTemp(store, original), "replaced.img", 4, T0, hash);
            store.Commit(WriteTemp(store, original), "touched.img", 4, T0, hash);
        }

        // replaced: 同じ大きさの別の内容に差し替え。touched: 内容はそのままで日時だけ変わった。
        System.IO.File.WriteAllBytes(_dir.File("replaced.img"), [9, 9, 9, 9]);
        System.IO.File.SetLastWriteTimeUtc(_dir.File("replaced.img"), T0.AddDays(1));
        System.IO.File.SetLastWriteTimeUtc(_dir.File("touched.img"), T0.AddDays(1));

        using (var store = new LocalFileStore(_dir.Path, "id"))
        {
            store.Initialize();
            Assert.True(store.TryGetCompleted("same.img", out _));
            Assert.True(store.TryGetCompleted("touched.img", out _));   // 内容を読んで確かめ、同じなので取得済み
            Assert.False(store.TryGetCompleted("replaced.img", out _)); // 内容が違うので取得済みとは扱わない
            Assert.Equal(1, store.LocallyModified);

            // 取得済みでない以上、リモートと見比べられる。日時が違うので「別のファイル」になり、上書きされない。
            Assert.Equal(ExistingLocalFile.Different, store.Classify("replaced.img", 4, T0));
        }
    }

    [Fact]
    public void 作業用フォルダがリンクになっていたら使わない()
    {
        var elsewhere = Path.Combine(_dir.Path, "..", Path.GetFileName(_dir.Path) + "-elsewhere");
        Directory.CreateDirectory(elsewhere);
        try
        {
            try
            {
                Directory.CreateSymbolicLink(Path.Combine(_dir.Path, LocalFileStore.StateDirectoryName), Path.GetFullPath(elsewhere));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return; // リンクを作る権限が無い環境では確かめられない
            }

            using var store = new LocalFileStore(_dir.Path, "id");
            Assert.Throws<IOException>(store.Initialize);

            // 拒否する前に、リンクの先へ何かを作っていないこと。
            Assert.Empty(Directory.GetFileSystemEntries(elsewhere));
        }
        finally
        {
            Directory.Delete(Path.Combine(_dir.Path, LocalFileStore.StateDirectoryName));
            Directory.Delete(elsewhere, recursive: true);
        }
    }
}

/// <summary>
/// 応答の遅れ・接続断・停止が重なっても、状態の集計が崩れないことを、乱数で揺さぶって確かめる。
/// </summary>
public sealed class StressTests : IDisposable
{
    private readonly TempDirectory _dir = new();

    public void Dispose() => _dir.Dispose();

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(3, true)]
    [InlineData(4, true)]
    public async Task 応答の遅れと接続断と停止が重なっても_件数が崩れず_完了通知は1枚につき1回(int seed, bool forceStop)
    {
        var random = new Random(seed);
        var remote = new FakeRemote
        {
            // 属性取得の応答が 0〜120 ms 遅れて届く (その間に走査や転送が先へ進む)。
            AttributeDelay = () =>
            {
                lock (random)
                {
                    return TimeSpan.FromMilliseconds(random.Next(0, 120));
                }
            },
        };

        var options = new WatchOptions
        {
            Connection = new ConnectionSettings { Host = "fake", UserName = "u", Password = "p" },
            RemoteDirectory = "/data/run1",
            LocalDirectory = _dir.Path,
            ScanInterval = TimeSpan.FromMilliseconds(60),
            StabilityInterval = TimeSpan.FromMilliseconds(80),
            TransferConcurrency = 3,
            MinimumFreeSpace = 0,
        };

        var notified = new System.Collections.Concurrent.ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        WatcherStatus final;
        await using (var controller = new WatcherController(options, remote, new ListLog()))
        {
            controller.FileCompleted += file => notified.AddOrUpdate(file.Name, 1, (_, n) => n + 1);
            controller.Start();

            // ファイルが次々に現れ、ときどき書き込み途中で伸び、ときどき消え、ときどき接続が切れる。
            for (var i = 0; i < 120; i++)
            {
                var name = $"f{i:000}.img";
                remote.Put(name, 400 + i);
                switch (i % 10)
                {
                    case 3:
                        await Task.Delay(30);
                        remote.Put(name, 900 + i); // 書き込みが続いた
                        break;
                    case 6:
                        await Task.Delay(20);
                        remote.Remove(name); // 取得する前に消えた
                        break;
                    case 8 when i % 40 == 8:
                        remote.DropOnceAfterBytes = 1; // 次の転送の途中で接続が切れる
                        break;
                }

                await Task.Delay(8);

                // 途中の状態も、いつ読んでも負にならない。
                var now = controller.GetStatus().Counts;
                Assert.True(now.Stabilizing >= 0 && now.Queued >= 0 && now.Downloading >= 0 && now.RetryWait >= 0 && now.PendingBytes >= 0 && now.PendingLive >= 0, now.ToString());
            }

            if (!forceStop)
            {
                // 最後まで取り終えるのを待つ (消した 12 件を除く 108 件)。
                var deadline = Environment.TickCount64 + 30000;
                while (controller.GetStatus().Counts.Completed < 108 && Environment.TickCount64 < deadline)
                {
                    await Task.Delay(20);
                }
            }

            await controller.StopAsync(forceStop);
            final = controller.GetStatus();
        }

        // 終わったとき、転送中のまま取り残されたものは無く、集計は負になっていない。
        Assert.Equal(WatcherState.Stopped, final.State);
        Assert.Equal(0, final.Counts.Downloading);
        Assert.True(final.Counts.PendingBytes >= 0 && final.Counts.PendingLive >= 0 && final.Counts.Stabilizing >= 0 && final.Counts.Queued >= 0, final.Counts.ToString());

        // 完了の通知は 1 枚につき 1 回。通知されたものは、最後に書いた内容どおりにローカルにある。
        Assert.All(notified, pair => Assert.Equal(1, pair.Value));
        Assert.Equal(final.Counts.Completed, notified.Count);
        foreach (var name in notified.Keys)
        {
            var index = int.Parse(name.AsSpan(1, 3));
            var size = index % 10 == 3 ? 900 + index : 400 + index;
            Assert.Equal(FakeRemote.ContentFor(name, size), File.ReadAllBytes(_dir.File(name)));
        }

        if (!forceStop)
        {
            Assert.Equal(108, final.Counts.Completed);
        }

        // 途中のファイルは残っておらず、同じ保存先を次の監視が開ける。
        Assert.Empty(Directory.GetFiles(Path.Combine(_dir.Path, LocalFileStore.StateDirectoryName, "tmp")));
        using var store = new LocalFileStore(_dir.Path, "u@fake:22:/data/run1");
        store.Initialize();
    }
}

/// <summary>大きさのそろったファイルの中の「違う大きさのもの」を、早まって完成とみなさないことの試験。</summary>
public sealed class UnusualSizeTests : IDisposable
{
    private static readonly DateTime T0 = new(2026, 11, 25, 0, 0, 0, DateTimeKind.Utc);

    private readonly TempDirectory _dir = new();
    private readonly FakeTimeProvider _time = new();
    private LocalFileStore? _store;
    private long _scan = 1000;

    public void Dispose()
    {
        _store?.Dispose();
        _dir.Dispose();
    }

    private FileStateTracker Create(Func<WatchOptions, WatchOptions>? configure = null)
    {
        var options = new WatchOptions
        {
            Connection = new ConnectionSettings { Host = "h", UserName = "u", Password = "p" },
            RemoteDirectory = "/data",
            LocalDirectory = _dir.Path,
            ScanInterval = TimeSpan.FromSeconds(10), // 既定の値には頼らない
            StabilityInterval = TimeSpan.FromSeconds(2),
        };
        options = configure?.Invoke(options) ?? options;
        _store = new LocalFileStore(_dir.Path, "id");
        _store.Initialize();
        return new FileStateTracker(options, _store, _time);
    }

    private static RemoteEntry File(string name, long size, int mtimeSeconds = 0) =>
        new(name, size, T0.AddSeconds(mtimeSeconds), RemoteEntryKind.File);

    /// <summary>同じ大きさのファイルを n 件、完成させる (拡張子は <paramref name="extension"/>)。</summary>
    private void Complete(FileStateTracker tracker, int count, long size, string extension = ".img")
    {
        for (var i = 0; i < count; i++)
        {
            var name = $"done{extension.TrimStart('.')}{i:00}{extension}";
            tracker.Observe(File(name, size, i), ++_scan);
            _time.Advance(TimeSpan.FromSeconds(2));
            tracker.Observe(File(name, size, i), ++_scan);
            Assert.True(tracker.TryDequeue(out var file, out _, out _));
            tracker.MarkCompleted(file, name);
        }
    }

    [Fact]
    public void いつもの大きさより小さいファイルは_長く待ってから完成とみなす()
    {
        var tracker = Create();
        Complete(tracker, 5, 1000);

        // 半分の大きさで止まっているファイル (書き込みの途中で数秒止まっている)。
        tracker.Observe(File("half.img", 500, 100), ++_scan);
        _time.Advance(TimeSpan.FromSeconds(4));
        Assert.Equal(ObserveOutcome.None, tracker.Observe(File("half.img", 500, 100), ++_scan)); // ふだんなら完成とみなす長さ
        Assert.False(tracker.TryDequeue(out _, out _, out _));

        // 書き込みが再開して、いつもの大きさになった。そこからは通常の安定待ちで完成とみなす。
        tracker.Observe(File("half.img", 1000, 104), ++_scan);
        _time.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(ObserveOutcome.Queued, tracker.Observe(File("half.img", 1000, 104), ++_scan));
    }

    [Fact]
    public void 小さいままでも_長い安定待ちを過ぎれば取得する()
    {
        var tracker = Create();
        Complete(tracker, 5, 1000);

        tracker.Observe(File("other.img", 700, 100), ++_scan);
        _time.Advance(TimeSpan.FromSeconds(9));
        Assert.Equal(ObserveOutcome.None, tracker.Observe(File("other.img", 700, 100), ++_scan));
        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(ObserveOutcome.Queued, tracker.Observe(File("other.img", 700, 100), ++_scan)); // 2 秒 × 5 = 10 秒
    }

    [Fact]
    public void 同じ大きさが4件そろうまでは_この規則は働かない()
    {
        var streak = 0;
        var tracker = Create(o => { streak = o.UsualSizeStreak; return o; });
        Assert.Equal(4, streak);
        Complete(tracker, 3, 1000);

        tracker.Observe(File("x.img", 500, 100), ++_scan);
        _time.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(ObserveOutcome.Queued, tracker.Observe(File("x.img", 500, 100), ++_scan));
    }

    [Fact]
    public void 拡張子の違う小さいファイルは_画像のいつもの大きさと比べない()
    {
        // 画像 (.img) と実験情報のテキスト (.txt) が組で来る。テキストは画像よりずっと小さいが、途中のファイルではない。
        var tracker = Create();
        Complete(tracker, 5, 1000);

        tracker.Observe(File("info.txt", 200, 100), ++_scan);
        _time.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(ObserveOutcome.Queued, tracker.Observe(File("info.txt", 200, 100), ++_scan));

        // 同じ拡張子の画像で小さいものは、これまでどおり長く待つ。
        tracker.Observe(File("half.img", 500, 101), ++_scan);
        _time.Advance(TimeSpan.FromSeconds(4));
        Assert.Equal(ObserveOutcome.None, tracker.Observe(File("half.img", 500, 101), ++_scan));
    }

    [Fact]
    public void 拡張子ごとにいつもの大きさを覚え_それぞれの途中のファイルを長く待つ()
    {
        // 取得するファイルを絞ったとき (画像と実験情報のテキスト)。すべてのファイルを取得するときは、画像の大きさだけを覚える (下の試験)。
        var tracker = Create(o => o with { FilePattern = "*.img;*.txt" });
        Complete(tracker, 5, 1000);
        Complete(tracker, 5, 300, ".txt");

        // テキストのいつもの大きさ (300) より小さいテキストは、途中かもしれないので長く待つ。
        tracker.Observe(File("part.txt", 100, 100), ++_scan);
        _time.Advance(TimeSpan.FromSeconds(4));
        Assert.Equal(ObserveOutcome.None, tracker.Observe(File("part.txt", 100, 100), ++_scan));

        // 画像の大きさ (1000) とは比べないので、テキストのいつもの大きさのものは 2 秒で取る。
        tracker.Observe(File("full.txt", 300, 101), ++_scan);
        _time.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(ObserveOutcome.Queued, tracker.Observe(File("full.txt", 300, 101), ++_scan));
    }

    [Fact]
    public void 小さい大きさに変わったら_直近32件のうち前の大きさが3件以下になった所で慣れる()
    {
        // 途中でビニングを変えたなどで、画像が小さくなった。前の大きさ (1000) が直近 32 件の中に 4 件以上ある間は基準のまま。
        var tracker = Create();
        Complete(tracker, 4, 1000);
        for (var i = 0; i < 29; i++)
        {
            var name = $"small{i:00}.img";
            tracker.Observe(File(name, 600, 200 + i), ++_scan);
            _time.Advance(TimeSpan.FromSeconds(10)); // 慣れるまでは 2 秒 × 5 待つ
            tracker.Observe(File(name, 600, 200 + i), ++_scan);
            Assert.True(tracker.TryDequeue(out var file, out _, out _));
            tracker.MarkCompleted(file, name);

            // 28 件目までは、直近 32 件に前の大きさが 4 件残る (4 + 28 = 32) ので、まだ 600 を長く待つ。
            if (i == 27)
            {
                tracker.Observe(File("probe28.img", 600, 300), ++_scan);
                _time.Advance(TimeSpan.FromSeconds(2));
                Assert.Equal(ObserveOutcome.None, tracker.Observe(File("probe28.img", 600, 300), ++_scan));
                _time.Advance(TimeSpan.FromSeconds(8));
                Assert.Equal(ObserveOutcome.Queued, tracker.Observe(File("probe28.img", 600, 300), ++_scan));
                Assert.True(tracker.TryDequeue(out var probe, out _, out _));
                tracker.MarkCompleted(probe, "probe28.img");
                i++; // 確かめに使った 1 件も、29 件目として数える
            }
        }

        // 29 件目で、前の大きさは直近 32 件の中に 3 件だけになった。600 がいつもの大きさになり、2 秒で取る。
        tracker.Observe(File("after.img", 600, 400), ++_scan);
        _time.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(ObserveOutcome.Queued, tracker.Observe(File("after.img", 600, 400), ++_scan));
    }

    [Fact]
    public void 大きさを変えた後に停止し_一覧が取得と逆の順で返っても_再開の後の判定は停止前と同じ()
    {
        // codex2 r6 B: 1000 を 4 件取得した後、画像が 600 に変わり、600 を 29 件取得した (直近 32 件では 1000 が 3 件だけ → 600 がいつもの大きさ)。
        var tracker = Create();
        var names = new List<string>();
        void Fetch(string name, long size, int mtime)
        {
            var content = FakeRemote.ContentFor(name, (int)size);
            string temp;
            using (var stream = _store!.CreateTemp(size, out temp))
            {
                stream.Write(content);
            }

            tracker.Observe(File(name, size, mtime), ++_scan);
            _time.Advance(TimeSpan.FromSeconds(10));
            tracker.Observe(File(name, size, mtime), ++_scan);
            Assert.True(tracker.TryDequeue(out var file, out _, out _));
            _store.Commit(temp, name, size, T0.AddSeconds(mtime), Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(content)));
            tracker.MarkCompleted(file, _store.GetFinalPath(name));
            names.Add(name);
        }

        for (var i = 0; i < 4; i++)
        {
            Fetch($"a{i:00}.img", 1000, i);
        }

        for (var i = 0; i < 29; i++)
        {
            Fetch($"b{i:00}.img", 600, 100 + i);
        }

        // 停止前: 600 の画像は 2 秒で取る。
        tracker.Observe(File("probe.img", 600, 500), ++_scan);
        _time.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(ObserveOutcome.Queued, tracker.Observe(File("probe.img", 600, 500), ++_scan));
        _store!.Dispose();

        // 再開。サーバーの一覧は、取得と逆の順で返る (新しいものから)。
        _store = new LocalFileStore(_dir.Path, "id");
        _store.Initialize();
        var restarted = new FileStateTracker(new WatchOptions
        {
            Connection = new ConnectionSettings { Host = "h", UserName = "u", Password = "p" },
            RemoteDirectory = "/data",
            LocalDirectory = _dir.Path,
            ScanInterval = TimeSpan.FromSeconds(10),
            StabilityInterval = TimeSpan.FromSeconds(2),
        }, _store, _time);
        var scan = ++_scan;
        for (var i = names.Count - 1; i >= 0; i--)
        {
            var name = names[i];
            var size = name.StartsWith('a') ? 1000 : 600;
            var mtime = name.StartsWith('a') ? int.Parse(name[1..3]) : 100 + int.Parse(name[1..3]);
            Assert.Equal(ObserveOutcome.AlreadyCompleted, restarted.Observe(File(name, size, mtime), scan));
        }

        // 停止前と同じく、600 の画像は 2 秒で取る (以前は、一覧の順に覚え直して 1000 がいつもの大きさに戻り、10 秒待っていた)。
        restarted.Observe(File("probe2.img", 600, 501), ++_scan);
        _time.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(ObserveOutcome.Queued, restarted.Observe(File("probe2.img", 600, 501), ++_scan));
    }

    [Fact]
    public void 拡張子の大文字小文字は区別しない()
    {
        var tracker = Create();
        Complete(tracker, 5, 1000, ".IMG");

        tracker.Observe(File("half.img", 500, 100), ++_scan);
        _time.Advance(TimeSpan.FromSeconds(4));
        Assert.Equal(ObserveOutcome.None, tracker.Observe(File("half.img", 500, 100), ++_scan));
    }

    [Fact]
    public void 覚える拡張子は3種類までで_4種類目が来たら_いちばん長く完成していないものを忘れる()
    {
        Assert.Equal(3, FileStateTracker.MaxSizeKinds);
        var tracker = Create(o => o with { FilePattern = "*.a;*.b;*.c;*.d" });
        Complete(tracker, 5, 1000, ".a");
        Complete(tracker, 5, 1000, ".b");
        Complete(tracker, 5, 1000, ".c");
        Complete(tracker, 1, 1000, ".d"); // 4 種類目。いちばん長く完成していない .a を忘れる。

        // .a はもう覚えていないので、小さくてもふつうに扱う。
        tracker.Observe(File("x.a", 500, 100), ++_scan);
        _time.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(ObserveOutcome.Queued, tracker.Observe(File("x.a", 500, 100), ++_scan));

        // .b は覚えているので、小さいものは長く待つ。
        tracker.Observe(File("x.b", 500, 101), ++_scan);
        _time.Advance(TimeSpan.FromSeconds(4));
        Assert.Equal(ObserveOutcome.None, tracker.Observe(File("x.b", 500, 101), ++_scan));
    }

    [Fact]
    public void いつもの大きさより大きいファイルは_ふつうに扱う()
    {
        var tracker = Create();
        Complete(tracker, 5, 1000);

        tracker.Observe(File("big.img", 5000, 100), ++_scan);
        _time.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(ObserveOutcome.Queued, tracker.Observe(File("big.img", 5000, 100), ++_scan));
    }

    [Fact]
    public void 途中で取り込んでしまった小さいファイルが混ざっても_基準はいつもの大きさのまま()
    {
        var tracker = Create();

        // 完成 (1000) と、途中で取り込んでしまった半分のもの (500) が交互に 5 件ずつ。
        for (var i = 0; i < 10; i++)
        {
            var size = i % 2 == 0 ? 1000 : 500;
            var name = $"mix{i:00}.img";
            tracker.Observe(File(name, size, i), ++_scan);
            _time.Advance(TimeSpan.FromSeconds(10));
            tracker.Observe(File(name, size, i), ++_scan);
            Assert.True(tracker.TryDequeue(out var file, out _, out _));
            tracker.MarkCompleted(file, name);
        }

        // 基準は 500 ではなく 1000。半分で止まっているものは長く待つ。
        tracker.Observe(File("half.img", 500, 100), ++_scan);
        _time.Advance(TimeSpan.FromSeconds(4));
        Assert.Equal(ObserveOutcome.None, tracker.Observe(File("half.img", 500, 100), ++_scan));
    }

    [Fact]
    public void 個別確認の時刻も_長い安定待ちに合わせる()
    {
        var tracker = Create();
        Complete(tracker, 5, 1000);

        tracker.Observe(File("half.img", 500, 100), ++_scan);
        _time.Advance(TimeSpan.FromSeconds(2));
        var ticket = Assert.Single(tracker.TakeDueConfirmations());
        Assert.Equal(ObserveOutcome.None, tracker.ApplyConfirmation(ticket, File("half.img", 500, 100)));

        // 次の個別確認は、長い安定待ち (10 秒) が過ぎるまで出さない (その間、サーバーに何度も問い合わせない)。
        _time.Advance(TimeSpan.FromSeconds(7));
        Assert.Empty(tracker.TakeDueConfirmations());
        _time.Advance(TimeSpan.FromSeconds(1));
        ticket = Assert.Single(tracker.TakeDueConfirmations());
        Assert.Equal(ObserveOutcome.Queued, tracker.ApplyConfirmation(ticket, File("half.img", 500, 100)));
    }
}

/// <summary>3 回目の設計レビューで見つかった穴と、手動の取り直しの回帰試験。</summary>
public sealed class ThirdReviewTests : IDisposable
{
    private static readonly DateTime T0 = new(2026, 11, 25, 0, 0, 0, DateTimeKind.Utc);

    private readonly TempDirectory _dir = new();
    private readonly FakeTimeProvider _time = new();
    private LocalFileStore? _store;
    private long _scan = 1000;

    public void Dispose()
    {
        _store?.Dispose();
        _dir.Dispose();
    }

    private FileStateTracker Create()
    {
        var options = new WatchOptions
        {
            Connection = new ConnectionSettings { Host = "h", UserName = "u", Password = "p" },
            RemoteDirectory = "/data",
            LocalDirectory = _dir.Path,
            ScanInterval = TimeSpan.FromSeconds(10), // 既定の値には頼らない
            StabilityInterval = TimeSpan.FromSeconds(2),
        };
        _store = new LocalFileStore(_dir.Path, "id");
        _store.Initialize();
        return new FileStateTracker(options, _store, _time);
    }

    private static RemoteEntry File(string name, long size, int mtimeSeconds = 0) =>
        new(name, size, T0.AddSeconds(mtimeSeconds), RemoteEntryKind.File);

    private static string WriteTemp(LocalFileStore store, byte[] content)
    {
        using var stream = store.CreateTemp(content.Length, out var path);
        stream.Write(content);
        return path;
    }

    private static string Sha256(byte[] content) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(content)).ToLowerInvariant();

    [Fact]
    public void 個別確認を出した後に一覧で見えたファイルは_遅れて届いた_存在しない_で消さない()
    {
        var tracker = Create();
        tracker.Observe(File("a.img", 100), scanId: 1);
        tracker.CompleteScan(1);
        _time.Advance(TimeSpan.FromSeconds(2));

        var ticket = Assert.Single(tracker.TakeDueConfirmations());

        // 応答を待つ間に、次の走査でその名前が見えた (属性は返らなかった)。
        tracker.MarkSeen("a.img", 2);

        // 古い「存在しない」が届いても、いま見えたものを消さない。
        tracker.ApplyConfirmation(ticket, null);
        Assert.Equal(1, tracker.GetCounts().Stabilizing);
        Assert.Equal(0, tracker.CompleteScan(2));
    }

    [Fact]
    public void 大文字小文字だけの改名は_古い名前が個別確認で消えたと分かった場合も_判定し直される()
    {
        var tracker = Create();
        tracker.Observe(File("A.img", 100), scanId: 1);
        tracker.CompleteScan(1);

        // 新しい名前が見えた時点では、古い名前がまだ追跡中なので要確認になる。
        Assert.Equal(ObserveOutcome.NeedsAttention, tracker.Observe(File("a.img", 100), scanId: 2));

        // 古い名前は、走査の完了より先に、個別確認で「存在しない」と分かった。
        _time.Advance(TimeSpan.FromSeconds(2));
        var ticket = Assert.Single(tracker.TakeDueConfirmations());
        Assert.Equal("A.img", ticket.File.Name);
        tracker.ApplyConfirmation(ticket, null);

        // 新しい名前の要確認は解かれ、次の走査で取得できる対象として判定し直される。
        Assert.Equal(0, tracker.GetCounts().NeedsAttention);
        tracker.CompleteScan(2);
        Assert.Equal(ObserveOutcome.Discovered, tracker.Observe(File("a.img", 100), scanId: 3));
    }

    [Fact]
    public void 採用を待つ間にローカルのファイルが無くなっていたら_ふつうに取得する()
    {
        System.IO.File.WriteAllBytes(_dir.File("a.img"), new byte[100]);
        System.IO.File.SetLastWriteTimeUtc(_dir.File("a.img"), T0);
        var tracker = Create();

        Assert.Equal(ObserveOutcome.Discovered, tracker.Observe(File("a.img", 100), ++_scan));

        // 安定を待っている間に、利用者がローカルのファイルを別の場所へ移した。
        System.IO.File.Delete(_dir.File("a.img"));
        _time.Advance(TimeSpan.FromSeconds(2));

        // 起動時に覚えた一覧を信じて「取得済み」にはしない。取得の対象になる。
        Assert.Equal(ObserveOutcome.Queued, tracker.Observe(File("a.img", 100), ++_scan));
        Assert.Equal(0, tracker.GetCounts().Completed);
        Assert.True(tracker.TryDequeue(out var file, out _, out _));
        Assert.Equal("a.img", file.Name);
    }

    [Fact]
    public void 照合を待つ間にローカルのファイルの大きさが変わっていたら_取得せずに要確認にする()
    {
        System.IO.File.WriteAllBytes(_dir.File("a.img"), new byte[100]);
        System.IO.File.SetLastWriteTimeUtc(_dir.File("a.img"), T0);
        var tracker = Create();
        tracker.Observe(File("a.img", 100), ++_scan);

        System.IO.File.WriteAllBytes(_dir.File("a.img"), new byte[77]);
        _time.Advance(TimeSpan.FromSeconds(2));

        Assert.Equal(ObserveOutcome.NeedsAttention, tracker.Observe(File("a.img", 100), ++_scan));
        Assert.Equal(77, new FileInfo(_dir.File("a.img")).Length);
    }

    [Theory]
    [InlineData(false)] // 日時だけが一括で変わった (内容は同じ)
    [InlineData(true)]  // その中に、内容が差し替えられたものがある
    public void 起動時の照合は_日時の合わないものが多くても_抜き取りで内容を確かめる(bool oneReplaced)
    {
        var content = new byte[] { 1, 2, 3, 4 };
        using (var store = new LocalFileStore(_dir.Path, "id"))
        {
            store.Initialize();
            for (var i = 0; i < 30; i++)
            {
                store.Commit(WriteTemp(store, content), $"f{i:00}.img", 4, T0, Sha256(content));
            }
        }

        // 30 件すべての更新日時が、取得時の記録と食い違っている。
        for (var i = 0; i < 30; i++)
        {
            System.IO.File.SetLastWriteTimeUtc(_dir.File($"f{i:00}.img"), T0.AddDays(1));
        }

        if (oneReplaced)
        {
            System.IO.File.WriteAllBytes(_dir.File("f05.img"), [9, 9, 9, 9]);
            System.IO.File.SetLastWriteTimeUtc(_dir.File("f05.img"), T0.AddDays(1));
        }

        using var reopened = new LocalFileStore(_dir.Path, "id");
        reopened.Initialize();

        if (!oneReplaced)
        {
            // 20 件を超える分も、時間の予算の中で手元の内容を読んで確かめる。どれも同じだったので、全部が取得済み。
            Assert.Equal(30, reopened.CompletedCount);
            Assert.False(reopened.SkippedContentCheck);
            Assert.Equal(0, reopened.LocallyModified);
        }
        else
        {
            // 内容の違うものが見つかった。それは取得済みと扱わない。ほかは、1 件ずつ確かめたとおりに扱う。
            Assert.False(reopened.TryGetCompleted("f05.img", out _));
            Assert.False(reopened.SkippedContentCheck);
            Assert.Equal(29, reopened.CompletedCount);
            Assert.Equal(1, reopened.LocallyModified);

            // 内容が変わっていたものは、あとでサイズと日時がリモートと合っても採用し直さない。
            Assert.Equal(ExistingLocalFile.Different, reopened.Classify("f05.img", 4, T0.AddDays(1)));
        }
    }

    [Theory]
    [InlineData(true)] // 起動のときに、手元の内容を確かめる時間がある
    [InlineData(false)] // 時間が無い (20 件を超えた分は、確かめないまま)
    public void 起動時の照合で_21件目だけ内容が違っていても_大きさだけで取得済みに戻さない(bool timeToCheck)
    {
        var content = new byte[] { 1, 2, 3, 4 };
        using (var store = new LocalFileStore(_dir.Path, "id"))
        {
            store.Initialize();
            for (var i = 0; i < 30; i++)
            {
                store.Commit(WriteTemp(store, content), $"f{i:00}.img", 4, T0, Sha256(content));
            }
        }

        // 30 件すべての更新日時が、取得時の記録と食い違っている。そのうち 1 件 (26 番目) だけ、人が同じ大きさの別の画像に替えていた。
        for (var i = 0; i < 30; i++)
        {
            if (i == 25)
            {
                System.IO.File.WriteAllBytes(_dir.File($"f{i:00}.img"), [9, 9, 9, 9]);
            }

            System.IO.File.SetLastWriteTimeUtc(_dir.File($"f{i:00}.img"), T0.AddDays(1));
        }

        using var reopened = new LocalFileStore(_dir.Path, "id");
        if (!timeToCheck)
        {
            reopened.StartupRehashBudget = TimeSpan.Zero;
        }

        reopened.Initialize();

        // 替えられた 1 件は、取得済みに戻さない (最初の 20 件が合っていても)。
        Assert.False(reopened.TryGetCompleted("f25.img", out _));
        Assert.False(reopened.SkippedContentCheck);
        if (timeToCheck)
        {
            // 残りも、手元の内容を読んで確かめた。違っていた 1 件だけを外す (サーバーから取り直す必要は無い)。
            Assert.Equal(29, reopened.CompletedCount);
            Assert.Equal(1, reopened.LocallyModified);
            Assert.Equal(ExistingLocalFile.Different, reopened.Classify("f25.img", 4, T0.AddDays(1)));
        }
        else
        {
            // 確かめきれなかった分は、取得済みにせず、照合待ちに回す (全量を取得して見比べる)。
            Assert.Equal(20, reopened.CompletedCount);
            Assert.Equal(ExistingLocalFile.VerifyContents, reopened.Classify("f25.img", 4, T0.AddDays(1)));
            Assert.Equal(ExistingLocalFile.VerifyContents, reopened.Classify("f29.img", 4, T0.AddDays(1)));
            Assert.Contains(reopened.RecoveryNotes, note => note.Contains("10 件") && note.Contains("照合待ち"));
        }
    }

    [Fact]
    public void 取り直しは_自分が取得したままのファイルなら_古い方を退避して置き換える()
    {
        var oldContent = new byte[] { 1, 2, 3 };
        var newContent = new byte[] { 1, 2, 3, 4, 5, 6 };
        using var store = new LocalFileStore(_dir.Path, "id");
        store.Initialize();
        store.Commit(WriteTemp(store, oldContent), "a.img", 3, T0, Sha256(oldContent));

        var result = store.CommitRefetched(WriteTemp(store, newContent), "a.img", 6, T0.AddSeconds(30), Sha256(newContent));
        var movedTo = result.OldMovedTo;

        Assert.Equal(RefetchPlacement.Replaced, result.Placement);
        Assert.Equal(_dir.File("a.img"), result.Path);
        Assert.Equal(newContent, System.IO.File.ReadAllBytes(_dir.File("a.img")));

        // 古い内容は消さずに、作業用フォルダの中へ退避してある。
        Assert.NotNull(movedTo);
        Assert.Equal(oldContent, System.IO.File.ReadAllBytes(movedTo!));
        Assert.StartsWith(Path.Combine(store.StateDirectory, "replaced"), movedTo);
        Assert.True(store.TryGetCompleted("a.img", out var record));
        Assert.Equal(6, record.Size);
    }

    [Fact]
    public void 取り直しは_取得したままと確かめられないファイルには触れず_新しい内容を保存先の外で預かる()
    {
        var newContent = new byte[] { 1, 2, 3, 4, 5, 6 };
        using var store = new LocalFileStore(_dir.Path, "id");
        store.Initialize();
        store.Commit(WriteTemp(store, [1, 2, 3]), "edited.img", 3, T0, Sha256([1, 2, 3]));

        // 利用者が、取得した後でローカルのファイルを書き換えていた。
        System.IO.File.WriteAllBytes(_dir.File("edited.img"), [7, 7, 7]);

        var result = store.CommitRefetched(WriteTemp(store, newContent), "edited.img", 6, T0.AddSeconds(30), Sha256(newContent));

        Assert.Equal(RefetchPlacement.Withdrawn, result.Placement);
        Assert.Null(result.OldMovedTo);
        Assert.Equal(new byte[] { 7, 7, 7 }, System.IO.File.ReadAllBytes(_dir.File("edited.img")));

        // 新しい内容は、保存先には置かない (同じ拡張子の別名のファイルを増やさない)。作業用フォルダの pending に預かる。
        Assert.StartsWith(store.PendingDirectory, result.Path);
        Assert.Equal("edited.img", Assert.Single(Directory.GetFiles(_dir.Path).Select(Path.GetFileName)));
        Assert.Equal(newContent, System.IO.File.ReadAllBytes(result.Path));
    }

    [Fact]
    public void 取得後に変わったファイルは最新画像から外れ_取り直しを指示すると完成判定からやり直す()
    {
        var tracker = Create();
        foreach (var (name, mtime) in new[] { ("old.img", 10), ("new.img", 20) })
        {
            tracker.Observe(File(name, 100, mtime), ++_scan);
        }

        _time.Advance(TimeSpan.FromSeconds(2));
        foreach (var (name, mtime) in new[] { ("old.img", 10), ("new.img", 20) })
        {
            tracker.Observe(File(name, 100, mtime), ++_scan);
        }

        while (tracker.TryDequeue(out var file, out _, out _))
        {
            tracker.MarkCompleted(file, file.Name);
        }

        Assert.Equal("new.img", tracker.Latest?.Name);

        // new.img は、取得した後でリモートが伸びていた (途中の状態を取ってしまっていた)。
        Assert.Equal(ObserveOutcome.ChangedAfterCompletion, tracker.Observe(File("new.img", 250, 25), ++_scan));
        Assert.Equal("old.img", tracker.Latest?.Name); // 途中の内容を「最新画像」として開かせない (開ける中で新しいものを選び直す)

        // 指示するまでは取り直さない。
        Assert.False(tracker.TryDequeue(out _, out _, out _));

        Assert.Equal(1, tracker.RequestRefetch(["new.img", "old.img", "nosuch.img"]));
        Assert.Equal(0, tracker.GetCounts().ChangedAfterCompletion);
        Assert.Equal(1, tracker.GetCounts().Stabilizing);
        Assert.Equal(250, tracker.GetCounts().PendingBytes);

        // 取り直しは、ふつうの安定待ち (2 秒) では進まない。30 秒以上の待ちと、内容の見本 2 回を通す。
        _time.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(ObserveOutcome.None, tracker.Observe(File("new.img", 250, 25), ++_scan));
        Assert.Equal(ObserveOutcome.Queued, RefetchChecks.Pass(tracker, _time, () => tracker.Observe(File("new.img", 250, 25), ++_scan)));
        Assert.True(tracker.TryDequeue(out var refetch, out _, out _));
        Assert.True(refetch.IsRefetch);
        Assert.Equal(250, refetch.Size);

        tracker.MarkCompleted(refetch, "new.img");
        Assert.False(refetch.IsRefetch);
        Assert.Equal("new.img", tracker.Latest?.Name);
        Assert.Equal(2, tracker.GetCounts().Completed);
    }

    [Fact]
    public void 最新画像の候補が失効したら_開ける取得済みの中で最も新しいものを選び直し_後から確定した古い画像を最新にしない()
    {
        // 点検で見つかった経路: 更新日時 20 と 30 が取得済みで、30 がサーバー側で変わった。その後に 10 の転送が終わると、
        // 比べる基準が消えていたので、10 が「最新」になっていた (20 はその間ずっと開ける)。
        var tracker = Create();
        void Fetch(params (string Name, int Mtime)[] files)
        {
            foreach (var (name, mtime) in files)
            {
                tracker.Observe(File(name, 100, mtime), ++_scan);
            }

            _time.Advance(TimeSpan.FromSeconds(2));
            foreach (var (name, mtime) in files)
            {
                tracker.Observe(File(name, 100, mtime), ++_scan);
            }
        }

        Fetch(("t20.img", 20), ("t30.img", 30));
        while (tracker.TryDequeue(out var file, out _, out _))
        {
            tracker.MarkCompleted(file, file.Name);
        }

        Assert.Equal("t30.img", tracker.Latest?.Name);

        // 30 がサーバー側で変わった → 開ける中で最も新しい 20。
        Assert.Equal(ObserveOutcome.ChangedAfterCompletion, tracker.Observe(File("t30.img", 250, 35), ++_scan));
        Assert.Equal("t20.img", tracker.Latest?.Name);
        Assert.Equal(_dir.File("t20.img"), tracker.Latest?.Path);

        // 10 の転送が後から終わった → なお 20 (後から確定しただけの古い画像を「最新」にしない)。
        Fetch(("t10.img", 10));
        Assert.True(tracker.TryDequeue(out var ten, out _, out _));
        Assert.Equal("t10.img", ten.Name);
        tracker.MarkCompleted(ten, ten.Name);
        Assert.Equal("t20.img", tracker.Latest?.Name);

        // 30 を取り直したが、完成名の古い版を開いているソフトがあり、入れ替えから手を引いた (新しい版は pending) → なお 20。
        void Refetch30()
        {
            Assert.Equal(1, tracker.RequestRefetch(["t30.img"]));
            _time.Advance(TimeSpan.FromSeconds(2));
            tracker.Observe(File("t30.img", 250, 35), ++_scan);
            Assert.Equal(ObserveOutcome.Queued, RefetchChecks.Pass(tracker, _time, () => tracker.Observe(File("t30.img", 250, 35), ++_scan)));
        }

        Refetch30();
        Assert.True(tracker.TryDequeue(out var thirty, out _, out _));
        tracker.MarkRefetchWithdrawn(thirty, "ほかのソフトが t30.img を開いていたので、入れ替えていません。");
        Assert.Equal("t20.img", tracker.Latest?.Name);
        Assert.Equal(1, tracker.GetCounts().Unpublished);

        // 利用者が [取り直す] を押し、新しい版が完成名に入れ替わった → 30。
        Refetch30();
        Assert.True(tracker.TryDequeue(out thirty, out _, out _));
        tracker.MarkCompleted(thirty, _dir.File("t30.img"));
        Assert.Equal("t30.img", tracker.Latest?.Name);
        Assert.Equal(_dir.File("t30.img"), tracker.Latest?.Path);
        Assert.Equal(0, tracker.GetCounts().Unpublished);
    }
}

/// <summary>監視全体での、手動の取り直しの試験。</summary>
public sealed class RefetchControllerTests : IDisposable
{
    private readonly TempDirectory _dir = new();
    private readonly FakeRemote _remote = new();
    private readonly ListLog _log = new();

    public void Dispose() => _dir.Dispose();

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
    public async Task 途中の状態で取得してしまったファイルを_指示により取り直して置き換える()
    {
        var options = new WatchOptions
        {
            Connection = new ConnectionSettings { Host = "fake", UserName = "u", Password = "p" },
            RemoteDirectory = "/data/run1",
            LocalDirectory = _dir.Path,
            ScanInterval = TimeSpan.FromMilliseconds(100),
            StabilityInterval = TimeSpan.FromMilliseconds(150),
            MinimumFreeSpace = 0,
            AutoRefetchChanged = false, // 利用者の指示による取り直しの経路を確かめる (自動の取り直しは AutoRefetchTests で)
            AutoRefetchStability = TimeSpan.FromMilliseconds(300), // 取り直しの完成の確認 (既定は 30 秒) を、試験の間だけ短くする
        };

        var full = FakeRemote.ContentFor("a.img", 4000);
        var partial = full[..1500];
        _remote.Put("a.img", partial, new DateTime(2026, 11, 25, 1, 0, 0, DateTimeKind.Utc));

        await using var controller = new WatcherController(options, _remote, _log);
        controller.Start();
        await Until(() => controller.GetStatus().Counts.Completed == 1, "途中の状態での取得");
        Assert.Equal(partial, File.ReadAllBytes(_dir.File("a.img")));

        // 書き込みが再開して、リモートのファイルが完成した。
        _remote.Put("a.img", full, new DateTime(2026, 11, 25, 1, 0, 9, DateTimeKind.Utc));
        await Until(() => controller.GetStatus().Counts.ChangedAfterCompletion == 1, "取得後の変化の検出");

        // 自動では取り直さない (ローカルは途中の内容のまま)。
        await Task.Delay(400);
        Assert.Equal(partial, File.ReadAllBytes(_dir.File("a.img")));
        var changed = Assert.Single(controller.GetChangedAfterCompletion());
        Assert.Equal((1500L, 4000L), (changed.SizeAtDownload, changed.SizeNow));

        // 利用者の指示で取り直す。
        Assert.Equal(1, controller.RefetchChanged([changed.Name]));
        await Until(() => File.Exists(_dir.File("a.img")) && new FileInfo(_dir.File("a.img")).Length == 4000, "取り直し");
        await Until(() => controller.GetStatus().Counts is { Completed: 1, ChangedAfterCompletion: 0 }, "取り直しの完了");

        Assert.Equal(full, File.ReadAllBytes(_dir.File("a.img")));

        // 古い (途中の) 内容は、消さずに退避してある。
        var parked = Directory.GetFiles(Path.Combine(_dir.Path, LocalFileStore.StateDirectoryName, "replaced"));
        Assert.Equal(partial, File.ReadAllBytes(Assert.Single(parked)));
        Assert.True(_log.Contains("取り直しました: a.img"));
        await controller.StopAsync();

        // 再起動後も、新しい内容で取得済みと分かる (取り直しを繰り返さない)。
        var downloads = _remote.Downloads;
        await using var second = new WatcherController(options, _remote, _log);
        second.Start();
        await Until(() => second.GetStatus().Counts.Completed == 1, "再起動後");
        await Task.Delay(300);
        Assert.Equal(downloads, _remote.Downloads);
    }
}

/// <summary>秘密鍵の読み込みの試験。</summary>
public sealed class PrivateKeyTests : IDisposable
{
    private readonly TempDirectory _dir = new();

    public void Dispose() => _dir.Dispose();

    [Fact]
    public void 標準形でない符号化のRSA鍵も読み込める()
    {
        // 実際に出会った形: PEM の中の ASN.1 が標準形 (DER) ではなく、長さを必要以上に長い形式で書いてある。
        // OpenSSH は読めるが、SSH.NET はそのままでは読めない。
        using var rsa = System.Security.Cryptography.RSA.Create(2048);
        var der = rsa.ExportRSAPrivateKey();

        // 先頭の「SEQUENCE、長さ 2 バイト」を「長さ 3 バイト (先頭に余分な 0)」に書き換える。意味は同じで、標準形ではない。
        Assert.Equal(0x30, der[0]);
        Assert.Equal(0x82, der[1]);
        byte[] nonCanonical = [0x30, 0x83, 0x00, der[2], der[3], .. der[4..]];
        var pem = "-----BEGIN RSA PRIVATE KEY-----\n" + Convert.ToBase64String(nonCanonical, Base64FormattingOptions.InsertLineBreaks).Replace("\r\n", "\n") + "\n-----END RSA PRIVATE KEY-----\n";
        var path = _dir.File("noncanonical.key");
        File.WriteAllText(path, pem);

        Assert.Equal(PrivateKeyCheck.Result.Ok, PrivateKeyCheck.Check(path, null, out var problem));
        Assert.Null(problem);
    }

    [Fact]
    public void 鍵でないファイルは_落ちずに_読めないと答える()
    {
        var path = _dir.File("not-a-key.txt");
        File.WriteAllText(path, "-----BEGIN RSA PRIVATE KEY-----\nAAAA\n-----END RSA PRIVATE KEY-----\n");
        Assert.Equal(PrivateKeyCheck.Result.Unreadable, PrivateKeyCheck.Check(path, null, out var problem));
        Assert.NotNull(problem);

        Assert.Equal(PrivateKeyCheck.Result.Unreadable, PrivateKeyCheck.Check(_dir.File("missing.key"), null, out _));
    }
}

/// <summary>監視するフォルダの中身がシンボリックリンクだった場合の試験。</summary>
public sealed class SymlinkTests : IDisposable
{
    private readonly TempDirectory _dir = new();
    private readonly FakeRemote _remote = new();
    private readonly ListLog _log = new();

    public void Dispose() => _dir.Dispose();

    private WatchOptions Options(bool follow) => new()
    {
        Connection = new ConnectionSettings { Host = "fake", UserName = "u", Password = "p" },
        RemoteDirectory = "/data/run1",
        LocalDirectory = _dir.Path,
        ScanInterval = TimeSpan.FromMilliseconds(100),
        StabilityInterval = TimeSpan.FromMilliseconds(150),
        MinimumFreeSpace = 0,
        FollowSymlinks = follow,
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
    public async Task 既定ではリンクを取得せず_取得していないことを件数つきで知らせる()
    {
        _remote.Put("file.img", 300);
        for (var i = 0; i < 5; i++)
        {
            _remote.PutLink($"link{i}.img", FakeRemote.ContentFor($"link{i}.img", 400));
        }

        await using var controller = new WatcherController(Options(follow: false), _remote, _log);
        controller.Start();
        await Until(() => controller.GetStatus().Counts.Completed == 1, "通常ファイルの取得");

        Assert.Equal(5, controller.GetStatus().SkippedSymlinks);
        Assert.True(_log.Contains("シンボリックリンクが 5 件"));
        Assert.Single(Directory.GetFiles(_dir.Path, "*.img"));
        Assert.Equal(0, _remote.TargetLookups); // リンクの先を問い合わせてもいない
    }

    [Fact]
    public async Task 設定すればリンクの先の内容を_リンクの名前で取得する()
    {
        var contents = Enumerable.Range(0, 5).ToDictionary(i => $"link{i}.img", i => FakeRemote.ContentFor($"link{i}.img", 400 + i));
        foreach (var (name, content) in contents)
        {
            _remote.PutLink(name, content);
        }

        _remote.Put("file.img", 300);

        // 取得済みのリンクの確かめ直し (別の試験で確かめる) を止めて、「まだ取得していない分だけを問い合わせる」ことを見る。
        var options = Options(follow: true) with { LinkRecheckRecent = 0, LinkRecheckPerScan = 0, LinkRecheckRotation = 0 };
        await using var controller = new WatcherController(options, _remote, _log);
        controller.Start();
        await Until(() => controller.GetStatus().Counts.Completed == 6, "リンク 5 件と通常ファイル 1 件の取得");

        foreach (var (name, content) in contents)
        {
            Assert.Equal(content, File.ReadAllBytes(_dir.File(name)));
        }

        Assert.Equal(0, controller.GetStatus().SkippedSymlinks);
        Assert.Equal(6, controller.GetStatus().Counts.RemoteCountAtLastScan);

        Assert.Equal(5, controller.GetStatus().Symlinks);

        // 確かめ直しを止めていれば、取得済みのリンクについては走査のたびに先を問い合わせ直さない。
        var lookups = _remote.TargetLookups;
        var scans = controller.Metrics.ScanCount;
        await Until(() => controller.Metrics.ScanCount >= scans + 5, "その後の走査");
        Assert.Equal(lookups, _remote.TargetLookups);

        // 後から増えたリンクは、ふつうのファイルと同じように見つけて取得する。
        _remote.PutLink("later.img", FakeRemote.ContentFor("later.img", 777));
        await Until(() => controller.GetStatus().Counts.Completed == 7, "後から増えたリンク");
        Assert.Equal(FakeRemote.ContentFor("later.img", 777), File.ReadAllBytes(_dir.File("later.img")));
    }

    [Fact]
    public async Task リンクの先がまだ書き込み中なら_書き終わってから取得する()
    {
        var full = FakeRemote.ContentFor("grow.img", 5000);
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        var options = Options(follow: true) with { StabilityInterval = TimeSpan.FromMilliseconds(400) };
        using var store = new LocalFileStore(_dir.Path, "id");
        store.Initialize();
        var tracker = new FileStateTracker(options, store, time);
        var metrics = new WatcherMetrics(time);
        var monitor = new RemoteMonitor(options, tracker, metrics, _log, time);
        await using var session = _remote.Create(options.Connection);
        await session.ConnectAsync(default);
        for (var written = 1000; written <= 5000; written += 1000)
        {
            _remote.PutLink("grow.img", full[..written], time.GetUtcNow().UtcDateTime);
            await monitor.ScanOnceAsync(session, default);
            Assert.Equal(0, tracker.GetCounts().Queued);
            time.Advance(TimeSpan.FromMilliseconds(100));
        }
        time.Advance(TimeSpan.FromMilliseconds(300));
        await monitor.ScanOnceAsync(session, default);
        Assert.Equal(1, tracker.GetCounts().Queued);
        using var stop = new CancellationTokenSource();
        var worker = new DownloadWorker(options, tracker, store, metrics, _log, time,
            monitor.PathOf, monitor.GetCurrentAttributesAsync, _ => stop.Cancel());
        await worker.RunAsync(session, stop.Token, default).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(full, File.ReadAllBytes(_dir.File("grow.img")));
    }
}
