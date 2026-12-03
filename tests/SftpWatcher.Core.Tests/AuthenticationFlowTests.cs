using Microsoft.Extensions.Time.Testing;
using SftpWatcher.Core;
using SftpWatcher.Core.Sftp;

namespace SftpWatcher.Core.Tests;

/// <summary>
/// 認証に人の入力が要るサーバーでの、監視全体の振る舞い (入力待ちの状態、再開、接続を 1 本にまとめる、失敗が続いたら止める)。
/// </summary>
public sealed class AuthenticationFlowTests : IDisposable
{
    private readonly TempDirectory _dir = new();
    private readonly FakeRemote _remote = new();
    private readonly ListLog _log = new();

    public void Dispose() => _dir.Dispose();

    /// <summary>偽リモートの接続に、認証の振る舞い (人の入力が要る、失敗する) を被せる。</summary>
    private sealed class Gate(FakeRemote inner) : ISftpSessionFactory
    {
        private readonly object _gate = new();
        private readonly List<ConnectionSettings> _seen = [];

        /// <summary>接続のたびに呼ばれる (設定, 何回目の接続か)。例外を返すと、その接続は失敗する。</summary>
        public Func<ConnectionSettings, int, Exception?>? OnConnect { get; set; }

        /// <summary>接続が「利用者の入力を使った」と報告するか。</summary>
        public Func<ConnectionSettings, bool> Interactive { get; set; } = _ => false;

        /// <summary>接続が「サーバーの案内の後で、承認を待ったらしい」と報告するか。</summary>
        public bool HumanAction { get; set; }

        public IReadOnlyList<ConnectionSettings> Seen
        {
            get
            {
                lock (_gate)
                {
                    return [.. _seen];
                }
            }
        }

        public int Connects => Seen.Count;

        public ISftpSession Create(ConnectionSettings settings) => new Session(inner.Create(settings), settings, this);

        private sealed class Session(ISftpSession real, ConnectionSettings settings, Gate gate) : ISftpSession
        {
            public bool IsConnected => real.IsConnected;

            public HostKeyInfo? HostKey => real.HostKey;

            public string? InitialDirectory => real.InitialDirectory;

            public bool LastListingWasPipelined => real.LastListingWasPipelined;

            public ListingMeasurement? LastListing => real.LastListing;

            public bool UsedInteractiveInput { get; private set; }

            public bool HumanActionLikely => gate.HumanAction;

            public async Task ConnectAsync(CancellationToken cancellationToken)
            {
                int number;
                lock (gate._gate)
                {
                    gate._seen.Add(settings);
                    number = gate._seen.Count;
                }

                if (gate.OnConnect?.Invoke(settings, number) is { } failure)
                {
                    throw failure;
                }

                await real.ConnectAsync(cancellationToken);
                UsedInteractiveInput = gate.Interactive(settings);
            }

            public IAsyncEnumerable<RemoteEntry> ListDirectoryAsync(string path, int pipelineDepth, CancellationToken cancellationToken) =>
                real.ListDirectoryAsync(path, pipelineDepth, cancellationToken);

            public Task<RemoteEntry?> GetAttributesAsync(string path, CancellationToken cancellationToken) => real.GetAttributesAsync(path, cancellationToken);

            public Task<RemoteEntry?> GetTargetAttributesAsync(string path, CancellationToken cancellationToken) => real.GetTargetAttributesAsync(path, cancellationToken);

            public Task DownloadAsync(string path, Stream output, CancellationToken cancellationToken) => real.DownloadAsync(path, output, cancellationToken);

            public Task<byte[][]?> ReadRangesAsync(string path, IReadOnlyList<(long Offset, int Length)> ranges, CancellationToken cancellationToken) =>
                real.ReadRangesAsync(path, ranges, cancellationToken);

            public ValueTask DisposeAsync() => real.DisposeAsync();
        }
    }

    private WatchOptions Options(Func<WatchOptions, WatchOptions>? configure = null)
    {
        var options = new WatchOptions
        {
            Connection = new ConnectionSettings { Host = "fake", UserName = "u", Password = "p", InteractivePromptHandler = _ => "123456" },
            RemoteDirectory = "/data/run1",
            LocalDirectory = _dir.Path,
            ScanInterval = TimeSpan.FromMilliseconds(100),
            StabilityInterval = TimeSpan.FromMilliseconds(150),
            MinimumFreeSpace = 0,
        };
        return configure?.Invoke(options) ?? options;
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

    private static SftpInteractionRequiredException NeedsCode() =>
        new("認証の入力が必要です。サーバーの質問「Verification code:」には、自動では答えられません。", InteractionRequiredReason.Unattended, "Verification code:");

    private bool Downloaded(string name) => File.Exists(Path.Combine(_dir.Path, name));

    // ---------------------------------------------------------------- 設定の検査

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void パスワードも鍵も無い設定は_質問に答える手段があるときだけ通す(bool canAnswer)
    {
        var options = Options(o => o with
        {
            ScanInterval = TimeSpan.FromSeconds(1),
            Connection = new ConnectionSettings { Host = "h", UserName = "u", InteractivePromptHandler = canAnswer ? _ => "123456" : null },
        });

        Assert.Equal(canAnswer, WatcherController.Validate(options).Count == 0);
    }

    // ---------------------------------------------------------------- 入力待ちと再開

    [Fact]
    public async Task 無人の再接続で人の入力が要るときは_再試行を繰り返さずに待ち_再開でその場から続ける()
    {
        // これまで質問の無かったサーバーが、再接続のときにコードを求めてきた。1 回試して、入力待ちに入る。
        var gate = new Gate(_remote)
        {
            OnConnect = (settings, _) => settings.Attended ? null : NeedsCode(),
        };
        _remote.Put("a.img", [1, 2, 3]);
        await using var controller = new WatcherController(Options(), gate, _log);
        controller.Start();
        await Until(() => Downloaded("a.img"), "最初の取得");
        Assert.True(gate.Seen[0].Attended); // 開始の直後は、質問画面を開いてよい
        Assert.False(controller.ResumeAuthentication()); // 待っていないときは何もしない

        // 回線が切れ、戻る。無人の再接続では質問に答えられない。
        _remote.Offline = true;
        await Until(() => controller.State == WatcherState.ReconnectWait, "切断の検知");
        _remote.Put("b.img", [4, 5, 6]);
        _remote.Offline = false;
        await Until(() => controller.State == WatcherState.AuthenticationRequired, "入力待ち");

        var status = controller.GetStatus();
        Assert.StartsWith("認証の入力が必要です", status.Detail);
        Assert.Equal("Verification code:", status.AuthenticationQuestion);
        Assert.Equal(0, status.ConnectionCount);
        Assert.Equal(1, status.Counts.Completed); // 取得済みの記録はそのまま
        Assert.False(gate.Seen[^1].Attended);

        // 待っている間は、接続を試みない (再接続の待ち時間 2 秒を過ぎても増えない)。
        var connects = gate.Connects;
        await Task.Delay(2600);
        Assert.Equal(connects, gate.Connects);
        Assert.Equal(WatcherState.AuthenticationRequired, controller.State);
        Assert.False(Downloaded("b.img"));

        // 利用者が戻ってきて再開する。次の接続では質問画面を開いてよく、切れている間に増えた分も取得する。
        Assert.True(controller.ResumeAuthentication());
        await Until(() => Downloaded("b.img"), "再開後の取得");
        Assert.True(gate.Seen[^1].Attended);
        Assert.Equal(WatcherState.Watching, controller.State);
        Assert.Null(controller.GetStatus().AuthenticationQuestion);
        Assert.Equal(2, _remote.Downloads); // a.img を取り直していない (a と b で 2 回)
        Assert.True(_log.Contains("認証の入力が必要です"));
    }

    [Fact]
    public async Task 前の接続で人が質問に答えていたら_無人の再接続は試みずに入力待ちへ入る()
    {
        // コードが要るサーバー: 利用者が答えて入った。
        var gate = new Gate(_remote) { Interactive = _ => true };
        _remote.Put("a.img", [1, 2, 3]);
        await using var controller = new WatcherController(Options(), gate, _log);
        controller.Start();
        await Until(() => Downloaded("a.img"), "最初の取得");
        var connects = gate.Connects;
        Assert.Equal(1, connects); // 監視と転送で 1 本

        // 回線が切れた。同じ質問が来ると分かっているので、接続を試みない (パスワードだけ送って放棄する接続を作らない)。
        _remote.Offline = true;
        _remote.Put("b.img", [4, 5, 6]);
        await Until(() => controller.State == WatcherState.AuthenticationRequired, "入力待ち");
        _remote.Offline = false;
        await Task.Delay(300);
        Assert.Equal(connects, gate.Connects);
        Assert.Contains("接続は試みていません", controller.GetStatus().Detail);

        // 再開すれば、利用者がいる接続として張り直し、続きを取得する。
        Assert.True(controller.ResumeAuthentication());
        await Until(() => Downloaded("b.img"), "再開後の取得");
        Assert.True(gate.Seen[^1].Attended);
        Assert.Equal(connects + 1, gate.Connects);
    }

    [Fact]
    public async Task 最初の接続で質問を取り消したら_入力待ちになり_停止はすぐに効く()
    {
        var gate = new Gate(_remote)
        {
            OnConnect = (_, _) => new SftpInteractionRequiredException("認証の入力が必要です。質問「Verification code:」への入力が取り消されました。", InteractionRequiredReason.Cancelled, "Verification code:"),
        };
        await using var controller = new WatcherController(Options(), gate, _log);
        controller.Start();
        await Until(() => controller.State == WatcherState.AuthenticationRequired, "入力待ち");
        Assert.Equal(1, gate.Connects);

        await controller.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(WatcherState.Stopped, controller.State);
        Assert.Equal(1, gate.Connects);
    }

    [Fact]
    public async Task 入力した答えで続けて認証できなければ_入力を促すのをやめて止まる()
    {
        var gate = new Gate(_remote)
        {
            OnConnect = (_, _) => new SftpInteractionRequiredException("認証の入力が必要です。入力した内容では認証できませんでした。", InteractionRequiredReason.AnswerRejected),
        };
        await using var controller = new WatcherController(Options(), gate, _log);
        controller.Start();
        await Until(() => controller.State == WatcherState.AuthenticationRequired, "1 回目は入力待ち");

        Assert.True(controller.ResumeAuthentication());
        await controller.Completion.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(WatcherState.Error, controller.State);
        Assert.Equal(WatcherController.MaxRejectedAnswers, gate.Connects);
        Assert.Contains("続けて失敗", controller.GetStatus().Detail);
    }

    [Fact]
    public async Task 覚えておく入れ物は_監視の間のすべての接続で同じものを使う()
    {
        var gate = new Gate(_remote);
        _remote.Put("a.img", [1]);
        await using var controller = new WatcherController(Options(), gate, _log);
        controller.Start();
        await Until(() => Downloaded("a.img"), "取得");
        _remote.Offline = true;
        await Until(() => controller.State == WatcherState.ReconnectWait, "切断の検知");
        _remote.Offline = false;
        await Until(() => controller.State == WatcherState.Watching && gate.Connects >= 4, "再接続", 15000);

        var memory = gate.Seen[0].AuthenticationMemory;
        Assert.NotNull(memory);
        Assert.All(gate.Seen, s => Assert.Same(memory, s.AuthenticationMemory));

        // 再接続は無人として扱う (最初の接続が成功した後は、質問画面を開かない)。
        Assert.True(gate.Seen[0].Attended);
        Assert.False(gate.Seen[^1].Attended);
    }

    [Fact]
    public async Task 監視が終わったら_覚えた答えを残さない()
    {
        // 呼び出し側 (画面) が渡した入れ物: 打った値は消し、保存の対象になる質問文の一覧は残す。
        var memory = new AuthenticationMemory();
        memory.ImportPasswordPrompts(new SavedPasswordPrompts("u@fake:22", "SHA256:AAAA", ["Cluster secret phrase:"]));
        memory.RememberTyped("Second password:", "typed-secret");
        var gate = new Gate(_remote);
        await using (var controller = new WatcherController(Options(o => o with { Connection = o.Connection with { AuthenticationMemory = memory } }), gate, _log))
        {
            controller.Start();
            await Until(() => controller.State == WatcherState.Watching, "監視中");
            Assert.Same(memory, gate.Seen[0].AuthenticationMemory);
            Assert.Equal(2, memory.Count);
            await controller.StopAsync();
        }

        Assert.Equal(1, memory.Count);
        Assert.Equal(["Cluster secret phrase:"], memory.ExportPasswordPrompts()!.Prompts);

        // 監視が自分で作った入れ物は、すべて消す。
        AuthenticationMemory? own;
        await using (var controller = new WatcherController(Options(), gate, _log))
        {
            controller.Start();
            await Until(() => controller.State == WatcherState.Watching, "監視中");
            own = gate.Seen[^1].AuthenticationMemory;
            Assert.NotNull(own);
            own.RememberTyped("Password:", "typed-secret");
            await controller.StopAsync();
        }

        Assert.Equal(0, own.Count);
    }

    [Fact]
    public async Task 開始の直後の再試行ではまだ質問画面を開いてよく_時間が経ったら無人として扱う()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var gate = new Gate(_remote) { OnConnect = (_, _) => new SftpConnectionLostException("接続: 接続が切れました。") };
        await using var controller = new WatcherController(Options(), gate, _log, time);
        controller.Start();

        // 回線の不調で最初の接続に失敗しても、利用者はまだその場にいる。
        await Until(() => gate.Connects >= 1, "1 回目の接続");
        for (var i = 0; i < 400 && gate.Connects < 3; i++)
        {
            time.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(10);
        }

        Assert.True(gate.Connects >= 3);
        Assert.All(gate.Seen.Take(3), s => Assert.True(s.Attended));

        // 利用者の操作から 5 分を過ぎた後の接続は、無人として扱う。
        var before = gate.Connects;
        time.Advance(WatcherController.AttendedWindow);
        for (var i = 0; i < 400 && gate.Connects < before + 2; i++)
        {
            time.Advance(TimeSpan.FromSeconds(5));
            await Task.Delay(10);
        }

        Assert.False(gate.Seen[^1].Attended);
    }

    // ---------------------------------------------------------------- 接続を 1 本にまとめる

    [Theory]
    [InlineData(ConnectionSharing.Auto, true, 1)]      // 利用者が答えて入った接続では、まとめる
    [InlineData(ConnectionSharing.Auto, false, 2)]     // パスワードだけ・鍵だけなら、いままでどおり分ける
    [InlineData(ConnectionSharing.Single, false, 1)]
    [InlineData(ConnectionSharing.Separate, true, 2)]
    public async Task 利用者が質問に答えて入った接続では_監視と転送を1本で行う(ConnectionSharing sharing, bool interactive, int expectedConnections)
    {
        var gate = new Gate(_remote) { Interactive = _ => interactive };
        for (var i = 0; i < 20; i++)
        {
            _remote.Put($"f{i:D2}.img", [(byte)i, 1, 2, 3]);
        }

        await using var controller = new WatcherController(Options(o => o with { ConnectionSharing = sharing, TransferConcurrency = 4 }), gate, _log);
        controller.Start();
        await Until(() => controller.GetStatus().Counts.Completed == 20, "全件の取得");

        Assert.Equal(expectedConnections, gate.Connects);
        Assert.Equal(expectedConnections, controller.GetStatus().ConnectionCount);
        Assert.Equal(expectedConnections == 1, _log.Contains("監視と転送を同じ接続で行います"));

        // 1 本でも、切れたら畳んで張り直し、続きを取得する。
        _remote.Offline = true;
        await Until(() => controller.State == WatcherState.ReconnectWait, "切断の検知");
        _remote.Put("late.img", [9, 9]);
        _remote.Offline = false;
        if (interactive)
        {
            // 人が答えて入った接続なので、無人では張り直さずに待つ。再開する。
            await Until(() => controller.State == WatcherState.AuthenticationRequired, "入力待ち");
            Assert.True(controller.ResumeAuthentication());
        }

        await Until(() => Downloaded("late.img"), "再接続後の取得", 15000);
        Assert.Equal(expectedConnections, controller.GetStatus().ConnectionCount);
    }

    [Fact]
    public async Task 案内の後で承認を待ったらしい接続でも_自動で1本にまとめ_無人の再接続は試みる()
    {
        // 質問は無いが、サーバーが「スマートフォンで承認してください」と案内して、承認されるまで待たせるサーバー。
        var gate = new Gate(_remote) { HumanAction = true };
        _remote.Put("a.img", [1, 2, 3]);
        await using var controller = new WatcherController(Options(o => o with { TransferConcurrency = 4 }), gate, _log);
        controller.Start();
        await Until(() => Downloaded("a.img"), "最初の取得");

        // もう 1 本張ると、承認がもう 1 回届く。自動で 1 本にまとめる。
        Assert.Equal(1, gate.Connects);
        var status = controller.GetStatus();
        Assert.True(status.SharedConnection);
        Assert.Equal(1, status.ConnectionCount);
        Assert.Equal(WatcherController.MaxSingleConnectionTransfers, status.EffectiveTransferConcurrency);

        // 回線が切れたら、無人でも 1 回は試す (承認は、離れた場所のスマートフォンからでもできる)。
        _remote.Offline = true;
        await Until(() => controller.State == WatcherState.ReconnectWait, "切断の検知");
        _remote.Put("b.img", [4, 5]);
        _remote.Offline = false;
        await Until(() => Downloaded("b.img"), "無人の再接続", 15000);
        Assert.Equal(WatcherState.Watching, controller.State);
    }

    [Fact]
    public async Task 接続の途中の案内は_状態の補足にも出し_もとの受け口にも渡す()
    {
        var received = new List<AuthenticationNotice>();
        ConnectionSettings? seen = null;
        using var release = new ManualResetEventSlim();
        var gate = new Gate(_remote)
        {
            OnConnect = (settings, _) =>
            {
                seen = settings;
                settings.AuthenticationNoticeHandler?.Invoke(new AuthenticationNotice("Authorized users only", IsBanner: true));
                settings.AuthenticationNoticeHandler?.Invoke(new AuthenticationNotice("スマートフォンに通知を送りました。\u001b[31m承認してください。", IsBanner: false));
                release.Wait(TimeSpan.FromSeconds(10));
                return null;
            },
        };
        var options = Options(o => o with { Connection = o.Connection with { AuthenticationNoticeHandler = received.Add } });
        await using var controller = new WatcherController(options, gate, _log);
        controller.Start();

        // 承認を待っている間、何を待っているのかが状態に出る (無表示のまま時間切れにならない)。
        await Until(() => controller.GetStatus().Detail?.Contains("サーバーからの案内") == true, "案内の表示");
        var status = controller.GetStatus();
        Assert.Equal(WatcherState.Connecting, status.State);
        Assert.Contains("スマートフォンに通知を送りました。[31m承認してください。", status.Detail); // 制御文字は除いてある
        Assert.DoesNotContain("Authorized users only", status.Detail); // バナーは、状態の補足には出さない
        Assert.Equal(2, received.Count); // もとの受け口には、どちらも渡す

        release.Set();
        await Until(() => controller.State == WatcherState.Watching, "接続");
        Assert.NotNull(seen);
    }

    [Theory]
    [InlineData(1, true, 1, 1)]
    [InlineData(2, true, 1, 2)]
    [InlineData(4, true, 1, 2)]   // 1 本にまとめたときは、同時に転送する数を 2 に抑える
    [InlineData(8, true, 1, 2)]
    [InlineData(4, false, 1, 4)]  // 分けているときは、設定どおり
    [InlineData(4, false, 2, 8)]
    public void 接続を1本にまとめたときは_同時に転送する数を抑える(int concurrency, bool single, int transferConnections, int expected)
    {
        var options = Options(o => o with { TransferConcurrency = concurrency });

        Assert.Equal(expected, WatcherController.TransferWorkers(options, single, transferConnections));
    }

    // ---------------------------------------------------------------- 失敗が続いたら止める

    [Fact]
    public async Task 認証の途中でサーバーに切られることが続いたら_3回で止める()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var gate = new Gate(_remote)
        {
            OnConnect = (_, _) => new SftpConnectionLostException("接続: 認証の途中で接続が切れました。") { DuringAuthentication = true },
        };
        await using var controller = new WatcherController(Options(), gate, _log, time);
        controller.Start();

        for (var i = 0; i < 1000 && !controller.Completion.IsCompleted; i++)
        {
            time.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(10);
        }

        await controller.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(WatcherState.Error, controller.State);
        Assert.Equal(WatcherController.MaxAuthenticationDrops, gate.Connects);
        Assert.Contains("アカウントのロックを避けるため", controller.GetStatus().Detail);
    }

    [Fact]
    public async Task 一度認証が通った監視では_認証の途中の切断が続いても止めず_間隔を空けて続ける()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var dropping = false;
        var gate = new Gate(_remote)
        {
            OnConnect = (_, _) => dropping ? new SftpConnectionLostException("接続: 認証の途中で接続が切れました。") { DuringAuthentication = true } : null,
        };
        _remote.Put("a.img", [1, 2, 3]);
        await using var controller = new WatcherController(Options(), gate, _log, time);
        controller.Start();

        async Task Advance(Func<bool> until, TimeSpan step, int rounds = 3000)
        {
            for (var i = 0; i < rounds && !until(); i++)
            {
                time.Advance(step);
                await Task.Delay(5);
            }

            Assert.True(until());
        }

        await Advance(() => Downloaded("a.img"), TimeSpan.FromMilliseconds(50));

        // サーバーが、認証の途中で切るようになった (鍵交換は通る)。
        dropping = true;
        _remote.Offline = true;
        var before = gate.Connects;
        await Advance(() => gate.Connects >= before + WatcherController.MaxAuthenticationDrops, TimeSpan.FromMilliseconds(500));

        // 3 回続いても止まらない。「何分後に試す」と分かる文で、再接続待ちを続ける。
        await Advance(() => controller.GetStatus().Detail?.Contains("分後にもう一度試します") == true, TimeSpan.FromMilliseconds(100));
        Assert.Equal(WatcherState.ReconnectWait, controller.State);
        Assert.StartsWith("認証の途中で接続が途絶えています", controller.GetStatus().Detail);
        Assert.Contains("1 分後", controller.GetStatus().Detail);

        // 待ちは、分の単位で延びていく (1 分 → 5 分 → 15 分で頭打ち)。短い間隔では試さない。
        var third = gate.Connects;
        time.Advance(TimeSpan.FromSeconds(50));
        await Task.Delay(100);
        Assert.Equal(third, gate.Connects);
        await Advance(() => gate.Connects == third + 1, TimeSpan.FromSeconds(5));
        await Advance(() => controller.GetStatus().Detail?.Contains("5 分後") == true, TimeSpan.FromMilliseconds(100));
        time.Advance(TimeSpan.FromMinutes(4));
        await Task.Delay(100);
        Assert.Equal(third + 1, gate.Connects);

        // サーバーが直ったら、次の試行で元に戻り、切れている間に増えた分を取得する。
        dropping = false;
        _remote.Offline = false;
        _remote.Put("b.img", [4, 5]);
        await Advance(() => Downloaded("b.img"), TimeSpan.FromSeconds(5));
        Assert.Equal(WatcherState.Watching, controller.State);
        Assert.True(_log.Contains("止めずに、間隔を空けて続けます"));
    }

    [Fact]
    public async Task 認証の前の切断は_何回続いても再接続を続ける()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var gate = new Gate(_remote) { OnConnect = (_, _) => new SftpConnectionLostException("接続: 接続が切れました。") };
        await using var controller = new WatcherController(Options(), gate, _log, time);
        controller.Start();

        for (var i = 0; i < 600 && gate.Connects < 6; i++)
        {
            time.Advance(TimeSpan.FromSeconds(5));
            await Task.Delay(10);
        }

        Assert.True(gate.Connects >= 6);
        Assert.NotEqual(WatcherState.Error, controller.State);
    }

    // ---------------------------------------------------------------- 接続テスト

    [Fact]
    public async Task 接続テストでは_入力が得られなかったことを認証の項目として知らせる()
    {
        var gate = new Gate(_remote) { OnConnect = (_, _) => NeedsCode() };

        var result = await ConnectionTester.RunAsync(Options(), gate, CancellationToken.None);

        Assert.False(result.Ok);
        var step = Assert.Single(result.Steps, s => s.Name == "認証");
        Assert.False(step.Ok);
        Assert.Contains("認証の入力が必要です", step.Message);
    }
}
