using Microsoft.Extensions.Time.Testing;
using SftpWatcher.Core;
using SftpWatcher.Core.Sftp;

namespace SftpWatcher.Core.Tests;

/// <summary>
/// 保存先 (外付けのドライブなど) が監視の途中で外れたときの振る舞い: 画像ごとの失敗には数えず、保存先の単位で待ち、
/// 同じ保存先が戻ったときだけ、保存先の準備からやり直して続ける。
/// </summary>
public sealed class DestinationOutageTests : IDisposable
{
    private const int ErrorNotReady = unchecked((int)0x80070015);
    private const int ErrorSharingViolation = unchecked((int)0x80070020);

    private readonly TempDirectory _dir = new();
    private readonly FakeRemote _remote = new();
    private readonly ListLog _log = new();

    public void Dispose() => _dir.Dispose();

    /// <summary>保存先の確かめの代わり。届くか・同じか・書けるかを、試験の側から切り替える。</summary>
    private sealed class FakeProbe : IDestinationProbe
    {
        private int _checks;

        public volatile bool Reachable = true;

        /// <summary>届くときに返す結果 (同じ保存先か)。</summary>
        public volatile bool Different;

        /// <summary>確かめる処理を、これが合図されるまで戻さない (固まった NAS の模擬)。</summary>
        public ManualResetEventSlim? Block { get; set; }

        /// <summary>確かめを始めた回数。</summary>
        public int Checks => Volatile.Read(ref _checks);

        /// <summary>確かめに渡された、監視を始めたときの保存先 ID。</summary>
        public string? LastExpected { get; private set; }

        private int _unreachable;

        /// <summary>届かないと答えた回数。</summary>
        public int Unreachable => Volatile.Read(ref _unreachable);

        /// <summary>立っていれば、次の 1 回だけ、<see cref="BeforeUnreachableOnce"/> の合図 (最大 5 秒) を待ってから「届かない」と答える。</summary>
        public volatile bool UnreachableOnce;

        public ManualResetEventSlim? BeforeUnreachableOnce { get; set; }

        public bool IsReachable(string directory, string stateDirectory)
        {
            if (UnreachableOnce)
            {
                UnreachableOnce = false;
                BeforeUnreachableOnce?.Wait(TimeSpan.FromSeconds(5));
                Interlocked.Increment(ref _unreachable);
                return false;
            }

            var reachable = Reachable;
            if (!reachable)
            {
                Interlocked.Increment(ref _unreachable);
            }

            return reachable;
        }

        public DestinationCheck Check(LocalFileStore store, string? expectedId)
        {
            Interlocked.Increment(ref _checks);
            Block?.Wait();
            LastExpected = expectedId;
            return !Reachable ? DestinationCheck.NotReachable
                : Different ? new DestinationCheck(false, "保存先の ID が、開始時と違います")
                : new DestinationCheck(true, null);
        }
    }

    /// <summary>手元の書き込みの失敗を差し込むセッション (実際には、転送の途中で例外を出す)。</summary>
    private sealed class FailingSession(ISftpSession inner, Func<string, Exception?> failure) : DelegatingSession(inner)
    {
        public override async Task DownloadAsync(string path, Stream output, CancellationToken cancellationToken)
        {
            if (failure(path) is { } ex)
            {
                await Task.Yield();
                throw ex;
            }

            await base.DownloadAsync(path, output, cancellationToken);
        }
    }

    private WatchOptions Options() => new()
    {
        Connection = new ConnectionSettings { Host = "fake", UserName = "u", Password = "p" },
        RemoteDirectory = "/data/run1",
        LocalDirectory = _dir.Path,
        ScanInterval = TimeSpan.FromMilliseconds(100),
        StabilityInterval = TimeSpan.FromMilliseconds(150),
        MinimumFreeSpace = 0,
    };

    private static async Task Advance(FakeTimeProvider time, Func<bool> until, string what, double stepSeconds = 0.25, int rounds = 4000)
    {
        for (var i = 0; i < rounds && !until(); i++)
        {
            time.Advance(TimeSpan.FromSeconds(stepSeconds));
            await Task.Delay(5);
        }

        Assert.True(until(), "時間内に条件が成り立ちませんでした: " + what);
    }

    private bool Downloaded(string name) => File.Exists(_dir.File(name));

    /// <summary>保存先のフォルダ (保存先が持つ形の絶対パス)。</summary>
    private string Destination => Path.TrimEndingDirectorySeparator(Path.GetFullPath(_dir.Path));

    [Fact]
    public async Task 保存先が外れたら_画像の失敗に数えずに待ち_同じ保存先が戻ったときだけ続ける()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var probe = new FakeProbe();
        var factory = new WrappingFactory(_remote, (session, _) => new FailingSession(session,
            _ => probe.Reachable ? null : new IOException("The device is not ready.", ErrorNotReady)));
        for (var i = 0; i < 3; i++)
        {
            _remote.Put($"a{i}.img", FakeRemote.ContentFor($"a{i}.img", 3000));
        }

        await using var controller = new WatcherController(Options(), factory, _log, time) { DestinationProbe = probe };
        controller.Start();
        await Advance(time, () => controller.GetStatus().Counts.Completed == 3, "最初の 3 枚");

        // ドライブが外れた。その後に現れた画像は、書けない。
        probe.Reachable = false;
        for (var i = 0; i < 4; i++)
        {
            _remote.Put($"b{i}.img", FakeRemote.ContentFor($"b{i}.img", 3000));
        }

        await Advance(time, () => controller.State == WatcherState.DestinationUnavailable, "保存先の待機");
        Assert.StartsWith("保存先に書けません (待機中)", controller.GetStatus().Detail);

        // 5 分待っても、画像ごとの再試行 (2・4・8・16 秒で 5 回 → 要確認) にはならない。接続も張らない。
        var sessions = factory.Created;
        await Advance(time, () => probe.Checks >= 30, "確かめの繰り返し", stepSeconds: 2);
        var status = controller.GetStatus();
        Assert.Equal(WatcherState.DestinationUnavailable, status.State);
        Assert.Equal(0, status.Counts.NeedsAttention);
        Assert.Equal(sessions, factory.Created);
        Assert.False(_log.Contains("要確認"));
        Assert.False(_log.Contains("あとで再試行します"));

        // 同じドライブ文字に、別の媒体が挿された。届くが、監視を始めたときの保存先ではない。待機を続ける。
        probe.Different = true;
        probe.Reachable = true;
        var before = probe.Checks;
        await Advance(time, () => probe.Checks >= before + 3, "別の媒体の確かめ", stepSeconds: 2);
        status = controller.GetStatus();
        Assert.Equal(WatcherState.DestinationUnavailable, status.State);
        Assert.Contains("監視を始めたときの保存先ではありません", status.Detail);
        Assert.Equal(sessions, factory.Created);

        // 元の媒体が戻った。確かめの 2 周期以内に、保存先の準備からやり直して、残りを取得する。
        probe.Different = false;
        before = probe.Checks;
        await Advance(time, () => controller.State == WatcherState.Watching, "再開", stepSeconds: 1);
        Assert.InRange(probe.Checks - before, 1, 2);
        await Advance(time, () => controller.GetStatus().Counts.Completed == 7, "残りの取得");

        Assert.Equal(0, controller.GetStatus().Counts.NeedsAttention);
        Assert.True(_log.Contains("保存先が戻りました"));
        for (var i = 0; i < 4; i++)
        {
            Assert.Equal(FakeRemote.ContentFor($"b{i}.img", 3000), File.ReadAllBytes(_dir.File($"b{i}.img")));
        }

        // 外れる前に取得した分は、取り直していない (履歴から取得済みと分かる)。
        Assert.Equal(7, _remote.Downloads);

        // 確かめは、監視を始めたときの保存先 ID (owner.json のもの) で行っている。
        var owner = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(Path.Combine(_dir.Path, LocalFileStore.StateDirectoryName, LocalFileStore.OwnerFileName)));
        Assert.Equal(owner.RootElement.GetProperty("destinationId").GetString(), probe.LastExpected);
    }

    [Fact]
    public async Task 保存先が外れて戻るのを待つ間に取り直すを押しても_確認待ちを片付けず_ファイルを動かさず_戻った後なら取り直せる()
    {
        // codex2 r11 A2: 待つ間は、同じ保存先だと確かめていない (同じドライブ文字に別の媒体が挿されているかもしれない)。
        // 古い保存先の公開は、外れたと分かった時点で閉じる。
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var probe = new FakeProbe();
        var t = new DateTime(2026, 11, 28, 1, 0, 0, DateTimeKind.Utc);
        var old = FakeRemote.ContentFor("old", 3000);
        _remote.Put("a.img", old, t);
        await using var controller = new WatcherController(Options() with { AutoRefetchStability = TimeSpan.FromMilliseconds(300) }, _remote, _log, time) { DestinationProbe = probe };
        controller.Start();
        await Advance(time, () => controller.GetStatus().Counts.Completed == 1, "a.img の取得");

        // 解析ソフトが a.img を共有なしで開いている間に、サーバー側が変わった。入れ替えから手を引き、新しい版は pending に残る。
        using (new FileStream(_dir.File("a.img"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            _remote.Put("a.img", FakeRemote.ContentFor("new", 4000), t.AddSeconds(5));
            await Advance(time, () => controller.GetStatus().RefetchHeldForUser == 1, "手を引いた");
        }

        var state = Path.Combine(_dir.Path, LocalFileStore.StateDirectoryName);
        var candidate = Assert.Single(Directory.GetFiles(Path.Combine(state, "pending")));
        string[] Released() => Directory.Exists(Path.Combine(state, "replaced")) ? Directory.GetFiles(Path.Combine(state, "replaced"), "*.released") : [];

        // 保存先が外れた。戻るのを待つ間に、前に開いていた画面から [取り直す] が届いた。何も動かさない。
        probe.Reachable = false;
        await Advance(time, () => controller.State == WatcherState.DestinationUnavailable, "保存先の待機");
        Assert.Equal(0, controller.RefetchChanged(["a.img"]));
        Assert.True(File.Exists(candidate));
        Assert.Empty(Released());
        Assert.Equal(old, File.ReadAllBytes(_dir.File("a.img")));

        // 同じ保存先が戻った後なら、[取り直す] で確認待ちを片付けて、1 回試せる。
        probe.Reachable = true;
        await Advance(time, () => controller.State == WatcherState.Watching, "再開", stepSeconds: 1);
        await Advance(time, () => controller.GetStatus().RefetchHeldForUser == 1, "確認待ちの復元", stepSeconds: 1);
        Assert.Equal(1, controller.RefetchChanged(["a.img"]));
        Assert.False(File.Exists(candidate));
        Assert.Single(Released());
    }

    /// <summary>立っている間、属性の問い合わせ (個別確認) を、接続が切れたとして失敗させる。失敗させたら合図する。</summary>
    private sealed class StatDroppingSession(ISftpSession inner, Func<bool> drop, ManualResetEventSlim dropped) : DelegatingSession(inner)
    {
        public override async Task<RemoteEntry?> GetAttributesAsync(string path, CancellationToken cancellationToken)
        {
            if (drop())
            {
                // 通信断が上へ届いた後で、合図する (届くかの確かめが「届かない」と答えるのは、その後)。
                _ = Task.Run(async () =>
                {
                    await Task.Delay(300);
                    dropped.Set();
                });
                await Task.Yield();
                throw new SftpConnectionLostException("dropped (試験)");
            }

            return await base.GetAttributesAsync(path, cancellationToken);
        }

        public override async Task<RemoteEntry?> GetTargetAttributesAsync(string path, CancellationToken cancellationToken)
        {
            if (drop())
            {
                // 通信断が上へ届いた後で、合図する (届くかの確かめが「届かない」と答えるのは、その後)。
                _ = Task.Run(async () =>
                {
                    await Task.Delay(300);
                    dropped.Set();
                });
                await Task.Yield();
                throw new SftpConnectionLostException("dropped (試験)");
            }

            return await base.GetTargetAttributesAsync(path, cancellationToken);
        }
    }

    [Fact]
    public async Task 通信が切れたのが先に上がり_その後で保存先に届かないと分かっても_保存先の待機を通って同じ保存先で続け_新しい画像を取得する()
    {
        // codex2 r13 A: 届かないと分かった時点で公開を閉じる (r12) と、先に上がった通信断の再接続で、閉じた保存先のまま続けてしまい、
        // 新しい画像を完成名に置けなくなる。閉じた保存先は、次の接続の前に保存先の待機 (照合と準備のやり直し) へ回す。
        // 偽の時計では、走査の続きが時計を進める呼び出しの中で動き、届くかの確かめで待つと時計も止まる。この試験は本物の時計で動かす。
        static async Task Until(Func<bool> condition, string what, int seconds)
        {
            var deadline = Environment.TickCount64 + seconds * 1000L;
            while (!condition())
            {
                Assert.True(Environment.TickCount64 < deadline, "時間内に条件が成り立ちませんでした: " + what);
                await Task.Delay(20);
            }
        }

        var probe = new FakeProbe();
        var dropping = false;
        using var dropped = new ManualResetEventSlim();
        var factory = new WrappingFactory(_remote, (session, _) => new StatDroppingSession(session, () => Volatile.Read(ref dropping), dropped));
        _remote.Put("a.img", FakeRemote.ContentFor("a", 3000));
        await using var controller = new WatcherController(Options() with { StabilityInterval = TimeSpan.FromSeconds(1) }, factory, _log, TimeProvider.System) { DestinationProbe = probe };
        controller.Start();
        await Until(() => controller.GetStatus().Counts.Completed == 1, "a.img の取得", 20);

        // b.img が現れ、安定待ちに入った。次の走査の届くかの確かめは、b.img の個別確認が通信断で失敗するまで待ってから「届かない」と答える。
        var b = FakeRemote.ContentFor("b", 3000);
        _remote.Put("b.img", b);
        await Until(() => controller.GetStatus().Counts.Stabilizing == 1, "b.img の安定待ち", 10);
        probe.BeforeUnreachableOnce = dropped;
        probe.UnreachableOnce = true;
        var sessions = factory.Created;
        Volatile.Write(ref dropping, true);
        await Until(() => dropped.IsSet && probe.Unreachable == 1, "通信断と、届かないの判定", 10);
        Volatile.Write(ref dropping, false);

        // 「届かない」は、通信断と同じ接続の中で答えた (次の接続で初めて答えたのではない): 待機に入るまで、接続を作り直していない。
        await Until(() => _log.Contains("保存先が戻るのを待ちます"), "保存先の待機", 10);
        Assert.Equal(sessions, factory.Created);

        // 利用者の操作なしで、保存先の待機を通り (同じ保存先かを確かめる)、b.img を正しい内容で取得する。
        await Until(() => File.Exists(_dir.File("b.img")), "b.img の取得", 40);
        Assert.Equal(b, File.ReadAllBytes(_dir.File("b.img")));
        var log = string.Join(" | ", _log.Entries.Select(e => e.Message));
        var dropAt = log.IndexOf("dropped (試験)", StringComparison.Ordinal);
        var waitAt = log.IndexOf("保存先が戻るのを待ちます", StringComparison.Ordinal);
        Assert.True(dropAt >= 0 && waitAt > dropAt, log); // 通信断が先に上がり、その後で保存先の待機を通った
        Assert.True(_log.Contains("保存先が戻りました"), log);
        Assert.Equal(WatcherState.Watching, controller.State);
    }

    /// <summary>名前が <paramref name="blocked"/> の転送を、合図があるまで戻さない (遅い NAS への書き込みの模擬。止める合図も待たない)。</summary>
    private sealed class BlockingSession(ISftpSession inner, string blocked, TaskCompletionSource started, Task release) : DelegatingSession(inner)
    {
        public override async Task DownloadAsync(string path, Stream output, CancellationToken cancellationToken)
        {
            if (path.EndsWith("/" + blocked, StringComparison.Ordinal))
            {
                started.TrySetResult();
                await release;
            }

            await base.DownloadAsync(path, output, cancellationToken);
        }
    }

    [Fact]
    public async Task 保存先が外れたと分かってから待機に入るまでの間に取り直すを押しても_確認待ちを片付けず_ファイルを動かさない()
    {
        // codex2 r12 A2: 外れたと分かった後も、ほかの転送の後始末を待つ間は、待機に入っていない。その間の [取り直す] でも、何も動かさない。
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var probe = new FakeProbe();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = new WrappingFactory(_remote, (session, _) => new BlockingSession(session, "b.img", started, release.Task));
        var t = new DateTime(2026, 11, 28, 1, 0, 0, DateTimeKind.Utc);
        var old = FakeRemote.ContentFor("old", 3000);
        _remote.Put("a.img", old, t);
        await using var controller = new WatcherController(Options() with { AutoRefetchStability = TimeSpan.FromMilliseconds(300) }, factory, _log, time) { DestinationProbe = probe };
        controller.Start();
        await Advance(time, () => controller.GetStatus().Counts.Completed == 1, "a.img の取得");
        using (new FileStream(_dir.File("a.img"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            _remote.Put("a.img", FakeRemote.ContentFor("new", 4000), t.AddSeconds(5));
            await Advance(time, () => controller.GetStatus().RefetchHeldForUser == 1, "手を引いた");
        }

        var state = Path.Combine(_dir.Path, LocalFileStore.StateDirectoryName);
        var candidate = Assert.Single(Directory.GetFiles(Path.Combine(state, "pending")));

        // b.img の転送が、遅い書き込みで戻らない。その間に保存先が外れ、走査がそれを見つけた。
        _remote.Put("b.img", FakeRemote.ContentFor("b", 3000), t.AddSeconds(10));
        try
        {
            await Advance(time, () => started.Task.IsCompleted, "b.img の転送の始まり");
            probe.Reachable = false;
            // 走査が「届かない」で終わり、後始末 (止めた転送の終わり) を待ち始めた (公開は、その前に閉じている)。
            await Advance(time, () => _log.DetailEntries.Any(e => e.Message.Contains("最初に終わったもの 走査 (失敗", StringComparison.Ordinal)), "外れたことの検出");
            Assert.True(probe.Unreachable > 0);
            Assert.NotEqual(WatcherState.DestinationUnavailable, controller.State);

            // 待機に入る前の [取り直す]: 受け付けず、pending の候補も動かさない。
            Assert.Equal(0, controller.RefetchChanged(["a.img"]));
            Assert.True(File.Exists(candidate));
            Assert.False(Directory.Exists(Path.Combine(state, "replaced")) && Directory.GetFiles(Path.Combine(state, "replaced"), "*.released").Length > 0);
        }
        finally
        {
            release.TrySetResult();
        }

        await Advance(time, () => controller.State == WatcherState.DestinationUnavailable, "保存先の待機");
        Assert.True(File.Exists(candidate));
    }

    [Fact]
    public async Task 確かめた後で準備した保存先のIDが違えば_再開せずに待機を続ける()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var probe = new FakeProbe();
        _remote.Put("a.img", [1, 2, 3]);
        await using var controller = new WatcherController(Options(), _remote, _log, time) { DestinationProbe = probe };
        controller.Start();
        await Advance(time, () => Downloaded("a.img"), "最初の取得");
        probe.Reachable = false;
        await Advance(time, () => controller.State == WatcherState.DestinationUnavailable, "保存先の待機");

        // 確かめの直後に、同じ取得元の記録を持つ別の媒体へ差し替わった (保存先 ID だけが違う)。
        var stateDir = Path.Combine(_dir.Path, LocalFileStore.StateDirectoryName);
        var ownerPath = Path.Combine(stateDir, LocalFileStore.OwnerFileName);
        var original = File.ReadAllText(ownerPath);
        var id = System.Text.Json.JsonDocument.Parse(original).RootElement.GetProperty("destinationId").GetString()!;
        File.WriteAllText(ownerPath, original.Replace(id, new string('1', 32)));

        // 別の媒体の作業物 (このアプリの形の名前の一時ファイル)。保存先 ID の照合は、掃除より前なので、消さない。
        var foreignPart = Path.Combine(stateDir, "tmp", new string('a', 32) + ".part");
        File.WriteAllBytes(foreignPart, [9, 9, 9]);
        probe.Reachable = true;
        await Advance(time, () => _log.DetailEntries.Any(e => e.Message.Contains("保存先 ID の照合: 期待する ID " + id, StringComparison.Ordinal)), "準備のやり直しの失敗", stepSeconds: 1);
        await Advance(time, () => controller.GetStatus().Detail?.Contains("この監視の保存先ではありません") == true, "理由の表示", stepSeconds: 1);
        Assert.Equal(WatcherState.DestinationUnavailable, controller.State);
        Assert.Equal(id, probe.LastExpected); // 確かめは、最初の保存先 ID のまま
        Assert.Equal([9, 9, 9], File.ReadAllBytes(foreignPart));

        // 元の媒体に戻れば、続ける。
        File.WriteAllText(ownerPath, original);
        _remote.Put("b.img", [4, 5, 6]);
        await Advance(time, () => Downloaded("b.img"), "再開後の取得", stepSeconds: 1);
    }

    [Fact]
    public async Task 保存先が戻った後の作り直しは_前回は正常に終わっていない扱いにせず_最初の走査が済んだことも引き継ぐ()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var probe = new FakeProbe();
        _remote.Put("a.img", [1, 2, 3]);
        var completed = new List<CompletedFile>();
        await using var controller = new WatcherController(Options(), _remote, _log, time)
        {
            DestinationProbe = probe,

            // 外れていた媒体の上では、前の保存先は「正常に閉じた」を書けない (実行中の印が残る)。
            BeforeRestartDispose = store => store.SimulateCrashOnDispose = true,
        };
        controller.FileCompleted += file =>
        {
            lock (completed)
            {
                completed.Add(file);
            }
        };
        controller.Start();
        await Advance(time, () => Downloaded("a.img"), "最初の取得");
        probe.Reachable = false;
        await Advance(time, () => controller.State == WatcherState.DestinationUnavailable, "保存先の待機");

        // 外れている間に、新しい画像が現れた。
        _remote.Put("b.img", [4, 5, 6]);
        probe.Reachable = true;

        // 完了の通知は、保存先に置いた (改名した) 後で出る。置いたのを見た直後には、まだ届いていないことがあるので、通知を待つ。
        await Advance(time, () => { lock (completed) { return completed.Any(file => file.Name == "b.img"); } }, "再開後の取得", stepSeconds: 1);
        Assert.True(Downloaded("b.img"));
        Assert.True(_log.Contains("保存先が戻りました"));
        Assert.False(_log.Contains("前回の実行は、正常に終了していません"));
        lock (completed)
        {
            // 外れている間に現れた画像は、監視を始める前から溜まっていた分ではない。
            Assert.False(completed.Single(file => file.Name == "b.img").IsBacklog);
        }

        // 監視を終えて起動し直したときも、前回は正常に終わっている (作り直した保存先が、正常に閉じた)。
        await controller.StopAsync();
        using var reopened = new LocalFileStore(_dir.Path, "u@fake:22:/data/run1");
        reopened.Initialize();
        Assert.False(reopened.PreviousRunUnclean);
    }

    [Fact]
    public void 実行中の印は_自分の実行のものと信頼されたときだけ_正常に終わったものとみなす()
    {
        var first = new LocalFileStore(_dir.Path, "u@fake:22:/data/run1") { RunId = "run-1" };
        first.Initialize();
        first.SimulateCrashOnDispose = true;
        first.Dispose(); // 印が残る

        // 別の実行 (前の起動) の印。正常に終わっていない。
        using (var other = new LocalFileStore(_dir.Path, "u@fake:22:/data/run1") { RunId = "run-2", TrustedRunMarker = "run-2" })
        {
            other.Initialize();
            Assert.True(other.PreviousRunUnclean);
            Assert.False(other.RestartedWithinRun);
            other.SimulateCrashOnDispose = true;
        }

        // 同じ実行の作り直しで、信頼された印。
        using var same = new LocalFileStore(_dir.Path, "u@fake:22:/data/run1") { RunId = "run-2", TrustedRunMarker = "run-2" };
        same.Initialize();
        Assert.False(same.PreviousRunUnclean);
        Assert.True(same.RestartedWithinRun);
    }

    [Fact]
    public async Task 保存先を確かめる処理が固まっても_次の確かめを積み重ねない()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        using var block = new ManualResetEventSlim();
        var probe = new FakeProbe();
        _remote.Put("a.img", [1, 2, 3]);
        await using var controller = new WatcherController(Options(), _remote, _log, time) { DestinationProbe = probe };
        controller.Start();
        await Advance(time, () => Downloaded("a.img"), "最初の取得");

        probe.Block = block;
        probe.Reachable = false;
        await Advance(time, () => controller.State == WatcherState.DestinationUnavailable, "保存先の待機");
        await Advance(time, () => probe.Checks == 1, "最初の確かめ");

        // 確かめが戻らないまま、何周期ぶんも時間が過ぎる。新しい確かめは始めない。
        await Advance(time, () => controller.GetStatus().Detail?.Contains("確かめる処理が戻りません") == true, "戻らないことの表示", stepSeconds: 2, rounds: 3000);
        time.Advance(WatcherController.DestinationCheckInterval * 5);
        await Task.Delay(200);
        Assert.Equal(1, probe.Checks);

        // 戻ったら (ここでは、元の媒体として)、続ける。
        probe.Reachable = true;
        probe.Block = null;
        block.Set();
        _remote.Put("b.img", [4, 5, 6]);
        await Advance(time, () => Downloaded("b.img"), "再開後の取得", stepSeconds: 1);
    }

    [Fact]
    public async Task 一枚だけの共有違反では_保存先の全体を止めない()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var probe = new FakeProbe();
        var failed = 0;
        var factory = new WrappingFactory(_remote, (session, _) => new FailingSession(session,
            path => path.EndsWith("locked.img", StringComparison.Ordinal) && Interlocked.Increment(ref failed) <= 2
                ? new IOException("The process cannot access the file because it is being used by another process.", ErrorSharingViolation)
                : null));
        _remote.Put("locked.img", FakeRemote.ContentFor("locked.img", 2000));
        _remote.Put("free.img", FakeRemote.ContentFor("free.img", 2000));
        await using var controller = new WatcherController(Options(), factory, _log, time) { DestinationProbe = probe };
        controller.Start();

        // ほかの画像は取得でき、その 1 枚は、従来どおり時間を置いて再試行して取得できる。保存先の待機には入らない。
        await Advance(time, () => controller.GetStatus().Counts.Completed == 2, "両方の取得");
        Assert.Equal(0, probe.Checks);
        Assert.True(_log.Contains("locked.img の取得に失敗しました。あとで再試行します"));
        Assert.False(_log.Contains("保存先に書けません"));
    }

    [Fact]
    public async Task 保存先の待機中の停止は_すぐに効く()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var probe = new FakeProbe();
        _remote.Put("a.img", [1, 2, 3]);
        await using var controller = new WatcherController(Options(), _remote, _log, time) { DestinationProbe = probe };
        controller.Start();
        await Advance(time, () => Downloaded("a.img"), "最初の取得");
        probe.Reachable = false;
        await Advance(time, () => controller.State == WatcherState.DestinationUnavailable, "保存先の待機");

        await controller.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(WatcherState.Stopped, controller.State);
    }

    [Fact]
    public async Task 開始のときに保存先を準備できなければ_待機せずにエラーで止まる()
    {
        // 保存先に、フォルダではなくファイルがある (設定の誤りの代わり)。
        var path = _dir.File("not-a-folder");
        File.WriteAllText(path, "x");
        var options = Options() with { LocalDirectory = path };
        await using var controller = new WatcherController(options, _remote, _log);
        controller.Start();
        await controller.Completion.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(WatcherState.Error, controller.State);
        Assert.Contains("を使えません", controller.GetStatus().Detail);
        Assert.Equal(0, _remote.Connects);
    }

    [Fact]
    public async Task 実行中の印を書けなければ_監視を始めず_理由を利用者に分かる文で出す()
    {
        // codex2 r6 A6: 以前は、印を書けなくても取得を始めていた (その実行が電源断で止まっても、次の起動で気付けない)。
        using (var first = new LocalFileStore(_dir.Path, "u@fake:22:/data/run1"))
        {
            first.Initialize();
        }

        // 印だけが書けない (同じ名前のフォルダがあって、ファイルを作れない)。ほかは書ける。
        var marker = Path.Combine(_dir.Path, LocalFileStore.StateDirectoryName, "running");
        Directory.CreateDirectory(marker);
        _remote.Put("a.img", [1, 2, 3]);
        await using (var controller = new WatcherController(Options(), _remote, _log))
        {
            controller.Start();
            await controller.Completion.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(WatcherState.Error, controller.State);
            Assert.Contains("監視中であることを示す小さな印のファイルを書けません", controller.GetStatus().Detail);
            Assert.Contains("この印を書けるまでは監視を始めません", controller.GetStatus().Detail);
        }

        Assert.Equal(0, _remote.Connects);
        Assert.False(Downloaded("a.img"));

        // 書けるようになれば、始められる (排他も、持ったままにしていない)。
        Directory.Delete(marker);
        await using (var controller = new WatcherController(Options(), _remote, _log))
        {
            controller.Start();
            var time = DateTime.UtcNow.AddSeconds(20);
            while (!Downloaded("a.img") && DateTime.UtcNow < time)
            {
                await Task.Delay(20);
            }

            Assert.True(Downloaded("a.img"));
            Assert.True(File.Exists(marker));
            await controller.StopAsync();
        }

        Assert.False(File.Exists(marker)); // 正常に閉じたので、印は消える
    }

    [Fact]
    public async Task 戻らない保存先の確かめは_停止と再開を繰り返しても_次の監視へ引き継ぎ_積み重ねない()
    {
        // codex2 r6 B: 以前は、確かめを追うのが待機中の監視の中だけだったので、停止すると追跡が終わり、次の監視が別の確かめを始められた。
        using var block = new ManualResetEventSlim();
        var probe = new FakeProbe();
        _remote.Put("a.img", [1, 2, 3]);
        for (var run = 0; run < 3; run++)
        {
            var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
            await using var controller = new WatcherController(Options(), _remote, _log, time) { DestinationProbe = probe };
            controller.Start();
            if (run == 0)
            {
                await Advance(time, () => Downloaded("a.img"), "最初の取得");
                probe.Block = block;
                probe.Reachable = false;
            }

            await Advance(time, () => controller.State == WatcherState.DestinationUnavailable, "保存先の待機");
            await Advance(time, () => controller.GetStatus().Detail?.Contains("確かめる処理が戻りません") == true, "戻らないことの表示", stepSeconds: 2, rounds: 3000);
            time.Advance(WatcherController.DestinationCheckInterval * 5);
            await Task.Delay(100);

            // どの監視でも、確かめは最初の 1 本だけ (戻らないまま、追跡が次の監視へ引き継がれる)。
            Assert.Equal(1, probe.Checks);
            Assert.True(WatcherController.HasUnfinishedDestinationCheck(Destination));
            await controller.StopAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }

        // 戻った (元の媒体として)。次の監視は、新しい確かめを 1 本だけ始めて、続ける。
        probe.Reachable = true;
        probe.Block = null;
        block.Set();
        await Task.Delay(100);
        Assert.False(WatcherController.HasUnfinishedDestinationCheck(Destination));
        _remote.Put("b.img", [4, 5, 6]);
        var resumedTime = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using (var resumed = new WatcherController(Options(), _remote, _log, resumedTime) { DestinationProbe = probe })
        {
            resumed.Start();
            await Advance(resumedTime, () => Downloaded("b.img"), "再開後の取得", stepSeconds: 1);
            await resumed.StopAsync();
        }

        Assert.Equal(1, probe.Checks); // 戻った後は、保存先に届くので待機に入らず、確かめは要らなかった
    }

    [Fact]
    public void 手元の失敗のうち_保存先の全体に届かないことを表すものだけを見分ける()
    {
        Assert.True(DestinationProbe.IsDeviceLevelFailure(new IOException("not ready", ErrorNotReady)));
        Assert.True(DestinationProbe.IsDeviceLevelFailure(new IOException("net name deleted", unchecked((int)0x80070040))));
        Assert.False(DestinationProbe.IsDeviceLevelFailure(new IOException("sharing violation", ErrorSharingViolation)));
        Assert.False(DestinationProbe.IsDeviceLevelFailure(new IOException("disk full", unchecked((int)0x80070070))));
        Assert.False(DestinationProbe.IsDeviceLevelFailure(new UnauthorizedAccessException("denied")));
        Assert.False(DestinationProbe.IsDeviceLevelFailure(new IOException("something else")));
    }

    [Fact]
    public void 実物の確かめ_保存先IDで見分け_作成日時が変わっても同じ_IDが違えば別_無ければ届かない()
    {
        var path = Path.Combine(_dir.Path, "nas");
        var store = new LocalFileStore(path, "u@fake:22:/data/run1");
        store.Initialize();
        var id = store.DestinationId;
        Assert.NotNull(id);
        var probe = DestinationProbe.Instance;
        var stateDir = Path.Combine(path, LocalFileStore.StateDirectoryName);
        var ownerPath = Path.Combine(stateDir, LocalFileStore.OwnerFileName);
        var original = File.ReadAllText(ownerPath);

        Assert.Equal(new DestinationCheck(true, null), probe.Check(store, id));
        Assert.Empty(Directory.GetFiles(stateDir, "probe-*")); // 確かめに使ったファイルは残さない

        // NAS をつなぎ直したら、フォルダの作成日時が変わった。保存先 ID が同じなので、同じ保存先。
        Directory.SetCreationTimeUtc(path, DateTime.UtcNow.AddDays(-3));
        Directory.SetCreationTimeUtc(stateDir, DateTime.UtcNow.AddDays(-3));
        Assert.True(probe.Check(store, id).Same);

        // 開始時の目印が取れていなければ、同じとはみなさない。
        var unknown = probe.Check(store, null);
        Assert.False(unknown.Same);
        Assert.False(unknown.Unreachable);

        store.Dispose(); // 媒体が外れた (古い保存先は閉じた。確かめは、閉じた保存先でもできる)

        // 同じ場所に、空のフォルダ (作業用フォルダが無い)。届かない扱いで、何も作らない。
        Directory.Delete(path, recursive: true);
        Directory.CreateDirectory(path);
        Assert.True(probe.Check(store, id).Unreachable);
        Assert.Empty(Directory.GetFileSystemEntries(path));

        // 同じ名前のフォルダを持つ別の媒体 (保存先 ID が違う)。別の保存先で、何も書かない。
        Directory.CreateDirectory(stateDir);
        File.WriteAllText(ownerPath, original.Replace(id!, new string('0', 32)));
        var other = probe.Check(store, id);
        Assert.False(other.Same);
        Assert.False(other.Unreachable);
        Assert.False(other.NotWritable);
        Assert.Contains("ID", other.Problem);
        Assert.Single(Directory.GetFileSystemEntries(stateDir));

        // 持ち主の記録が無い作業用フォルダも、別の保存先。
        File.Delete(ownerPath);
        Assert.False(probe.Check(store, id).Same);

        // 元の媒体が戻った (作成日時は違うが、保存先 ID が同じ)。
        File.WriteAllText(ownerPath, original);
        Assert.True(probe.Check(store, id).Same);
    }
}