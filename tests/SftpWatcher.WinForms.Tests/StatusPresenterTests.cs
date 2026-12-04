using SftpWatcher.Core;
using Xunit;

namespace SftpWatcher.WinForms.Tests;

/// <summary>監視の状況から小窓の文言を作る関数を、画面を出さずに確かめる (状態の種類ごと、知らせの優先順位)。</summary>
public sealed class StatusPresenterTests
{
    private static readonly DateTime Now = new(2026, 11, 26, 7, 0, 0, DateTimeKind.Utc);

    private static readonly WatchOptions Options = new()
    {
        Connection = new ConnectionSettings { Host = "xhpcfep.hpc.spring8.or.jp", UserName = "tanaka", Password = "SECRET" },
        RemoteDirectory = "/xustrg0/2026A8001/123456",
        LocalDirectory = @"D:\SACLA\Data\123456",
    };

    private static StatusContext Context(WatchOptions? options = null) => new()
    {
        Host = Options.Connection.Host,
        Identity = Options.Connection.Identity,
        RemoteDirectory = Options.RemoteDirectory,
        LocalDirectory = Options.LocalDirectory,
        Options = options ?? Options,
    };

    /// <summary>何も問題の無い「監視中」。</summary>
    private static WatcherStatus Healthy() => new()
    {
        State = WatcherState.Watching,
        DirectoryState = RemoteDirectoryState.Ok,
        Counts = default(TrackerCounts) with { Completed = 12485, Stabilizing = 1, Queued = 1, RemoteCountAtLastScan = 12487 },
        LastSuccessfulScan = Now.AddSeconds(-6).ToLocalTime(),
        LastSuccessfulScanUtc = Now.AddSeconds(-6),
        LastNewArrivalSavedUtc = Now.AddSeconds(-18),
        ScanSucceededThisConnection = true,
        LatestName = "det_018529.img",
        StabilityInterval = TimeSpan.FromSeconds(2),
    };

    private static StatusView Build(WatcherStatus? status, StatusContext? context = null) =>
        StatusPresenter.Build(status, context ?? Context(), Now);

    /// <summary>Core の見立て: 窓 2 つ続けて転送待ちが増えている (直近 1 分に 72 枚加わり、48 枚保存)。</summary>
    private static TransferBacklog Behind(TransferAdviceKind advice = TransferAdviceKind.None) => new()
    {
        State = TransferBacklogState.FallingBehind,
        Queued = 211,
        QueuedMinuteAgo = 187,
        LongestNewWait = TimeSpan.FromSeconds(200),
        Observed = TimeSpan.FromSeconds(60),
        ArrivedLastMinute = 72,
        SavedLastMinute = 48,
        Advice = advice,
        RisingInBothWindows = true,
    };

    /// <summary>Core の見立て: 溜まった分を取っていて、転送待ちは減っている (一晩の運転の 120 秒の時点に近い値)。</summary>
    private static TransferBacklog CatchingUp() => new()
    {
        State = TransferBacklogState.CatchingUp,
        Queued = 36_708,
        QueuedMinuteAgo = 43_552,
        LongestNewWait = TimeSpan.FromSeconds(110),
        Observed = TimeSpan.FromSeconds(60),
        ArrivedLastMinute = 20,
        SavedLastMinute = 6_864,
    };

    /// <summary>自動の文に出さないもの: 同時転送数の値の案内、断定 (追い付く・その後に届く)、N を取り違える言い方 (見つかった枚数)。</summary>
    private static void NoAdviceOrClaims(IEnumerable<string> texts)
    {
        foreach (var text in texts)
        {
            Assert.DoesNotContain("同時転送数」を", text);
            Assert.DoesNotContain("に上げると", text);
            Assert.DoesNotContain("追い付きます", text);
            Assert.DoesNotContain("その後に届きます", text);
            Assert.DoesNotContain("見つかった", text);
        }
    }

    // ---------------------------------------------------------------- 状態の種類

    [Fact]
    public void 監視中()
    {
        var view = Build(Healthy());
        Assert.Equal(StatusKind.Watching, view.Kind);
        Assert.Equal("●", view.Mark);
        Assert.Equal("監視中", view.Headline);
        Assert.Equal("123456", view.RunName);
        Assert.Equal("● 監視中 123456 — SftpWatcher", view.Title);
        Assert.Equal("サーバー確認 6秒前", view.ScanClock);
        Assert.Equal("新着保存 18秒前", view.SaveClock);
        Assert.Equal("det_018529.img", view.Latest);
        Assert.Equal("取得済 12,485・未取得 2", view.Counts);
        Assert.Equal("要確認 0", view.Attention);
        Assert.Equal(0, view.AttentionCount);
        Assert.Equal(string.Empty, view.NoticeLine);
        Assert.Empty(view.Notices);
        Assert.True(view.Running);
        Assert.False(view.Stopping);
        Assert.Equal("取得元", view.SourceCaption);
    }

    [Fact]
    public void 個別の画像に問題があるときは_監視が続いていることも伝える()
    {
        // 自動の取り直しを止めてある場合: 取得後に変わったものは、利用者の指示を待っているので「要確認」に数える。
        var view = Build(
            Healthy() with { Counts = Healthy().Counts with { NeedsAttention = 2, ChangedAfterCompletion = 1 } },
            Context(Options with { AutoRefetchChanged = false }));
        Assert.Equal(StatusKind.Attention, view.Kind);
        Assert.Equal("要確認　画像 3 件 (監視中)", view.Headline);
        Assert.Equal("要確認 3", view.Attention);
        Assert.Equal(3, view.AttentionCount);
        Assert.Equal("！ 要確認 123456 — SftpWatcher", view.Title);
    }

    [Fact]
    public void 初回と再接続の直後は_一覧を最後まで読めるまで監視中にしない()
    {
        var first = Build(Healthy() with { ScanSucceededThisConnection = false, LastSuccessfulScan = null, LastSuccessfulScanUtc = null, LastNewArrivalSavedUtc = null, ScanInProgress = true, ScanProgress = 3200 });
        Assert.Equal(StatusKind.Waiting, first.Kind);
        Assert.Equal("◷", first.Mark);
        Assert.Equal("初回の確認中 (3,200 件…)", first.Headline);
        Assert.Equal("初回の確認中 (3,200 件…)", first.ScanClock);
        Assert.Equal("新着保存 まだ", first.SaveClock);

        var resumed = Build(Healthy() with { ScanSucceededThisConnection = false });
        Assert.Equal(StatusKind.Waiting, resumed.Kind);
        Assert.Equal("再接続後の確認中", resumed.Headline);
    }

    [Fact]
    public void 接続中_再接続待ち_停止処理中は待機の印()
    {
        var connecting = Build(Healthy() with { State = WatcherState.Connecting });
        Assert.Equal((StatusKind.Waiting, "接続中"), (connecting.Kind, connecting.Headline));

        var reconnect = Build(Healthy() with { State = WatcherState.ReconnectWait, Detail = "16 秒後に再接続します (応答がありません)", LastSuccessfulScanUtc = Now.AddSeconds(-84) });
        Assert.Equal((StatusKind.Waiting, "再接続待ち"), (reconnect.Kind, reconnect.Headline));
        Assert.Equal("サーバー確認 1分24秒前", reconnect.ScanClock);
        Assert.StartsWith("接続が切れています (16 秒後に再接続します (応答がありません))。  " + StatusHelp.Reconnecting.What, reconnect.NoticeLine);
        Assert.True(reconnect.NoticeWarning);
        Assert.True(reconnect.Running);

        var stopping = Build(Healthy() with { State = WatcherState.Stopping, Counts = Healthy().Counts with { Downloading = 2 } });
        Assert.Equal((StatusKind.Waiting, "停止処理中　転送 2 件の完了待ち"), (stopping.Kind, stopping.Headline));
        Assert.True(stopping.Stopping);
        Assert.Equal("◷ 停止処理中 123456 — SftpWatcher", stopping.Title);

        var exiting = Build(Healthy() with { State = WatcherState.Stopping }, Context() with { ExitAfterStop = true });
        Assert.Equal("終了処理中", exiting.Headline);
    }

    [Fact]
    public void 走査が成功していても_画像が届かない状態は要対応にする()
    {
        var disk = Build(Healthy() with { DiskSpaceLow = true });
        Assert.Equal(StatusKind.Attention, disk.Kind);
        Assert.Equal("！", disk.Mark);
        Assert.Equal("要対応　保存先の空きが足りません", disk.Headline);
        Assert.Equal("保存先の空き不足で取得を待っていますので、[保存先を開く] で空きを作ってください (保存後も 512 MB の空きが必要です)。", disk.NoticeLine);

        // いまの空きと、残しておく空き (受入の試験で「足りません (空き 615.2 GB)」とだけ出て、何が足りないのか分からなかった)。
        var measured = Build(Healthy() with { DiskSpaceLow = true, DiskFreeBytes = 660_573_552_640L, MinimumFreeSpace = 700L << 30 });
        Assert.Equal("保存先の空き不足で取得を待っていますので、[保存先を開く] で空きを作ってください (保存後も 700.0 GB の空きが必要です)。  いまの空きは 615.2 GB です。", measured.NoticeLine);
        Assert.Equal("！ 要対応 123456 — SftpWatcher", disk.Title);

        var denied = Build(Healthy() with { DirectoryState = RemoteDirectoryState.AccessDenied });
        Assert.Equal((StatusKind.Attention, "要対応　読み取り権限がありません"), (denied.Kind, denied.Headline));
        Assert.Equal("サーバー側のフォルダを読む権限がありません: /xustrg0/2026A8001/123456  [停止…] で止めてから、[設定] の「取得元と保存先」で、フォルダを選び直してください。", denied.NoticeLine);

        var behind = Build(Healthy() with { LongestLiveQueueWait = TimeSpan.FromSeconds(200), Backlog = Behind(), Counts = Healthy().Counts with { Queued = 211 } });
        Assert.Equal((StatusKind.Attention, "要対応　転送待ちが増えています"), (behind.Kind, behind.Headline));
        Assert.Equal(
            "この 2 分間、保存した枚数より転送待ちに加わった枚数が多い状態です。  直近 1 分で 48 枚を保存しました (転送待ち 211 枚、新着の最長待ち 3 分)。  "
            + "[詳細・ログ] で回線と保存先を確認し、続く場合は説明書の「転送待ちが増え続けるとき」を見てください。",
            behind.NoticeLine);
        Assert.True(behind.NoticeWarning);

        // 増えている判定を直近の窓 1 つだけで保っている (前の窓は増加の条件から外れた): 「この 2 分間」と言わない (r4-out.md A3)。
        var held = Build(Healthy() with { LongestLiveQueueWait = TimeSpan.FromSeconds(200), Backlog = Behind() with { RisingInBothWindows = false }, Counts = Healthy().Counts with { Queued = 211 } });
        Assert.Equal((StatusKind.Attention, "要対応　転送待ちが増えています"), (held.Kind, held.Headline));
        Assert.StartsWith("直近 1 分間は、保存した枚数より転送待ちに加わった枚数が多い状態です。  直近 1 分で 48 枚を保存しました", held.NoticeLine);
        Assert.DoesNotContain("この 2 分", held.NoticeLine);

        // 同時転送数を上げる値は、自動の知らせでは案内しない (上げて効くかは、Q・N・P からは決められない)。
        NoAdviceOrClaims(behind.Notices);
        Assert.DoesNotContain("詳細設定", behind.NoticeLine);

        // 待ちが長いだけ (Core の見立てが無い) では、要対応にしない。
        Assert.Equal(StatusKind.Watching, Build(Healthy() with { LongestLiveQueueWait = TimeSpan.FromMinutes(5) }).Kind);
    }

    [Fact]
    public void 溜まった分を取っている間は_赤にせず_古い画像から取得中と出し_同時転送数を勧めない()
    {
        // 2026-11-26 の一晩の運転の 120 秒の時点: 未取得 36,712 枚、1 分に約 6,800 枚を保存、新しい画像は 110 秒待っている。
        var status = Healthy() with
        {
            LongestLiveQueueWait = TimeSpan.FromSeconds(110),
            LastNewArrivalSavedUtc = null,
            Backlog = CatchingUp(),
            Counts = Healthy().Counts with { Completed = 13_329, Queued = 36_708, Stabilizing = 4 },
        };
        var view = Build(status);
        Assert.Equal((StatusKind.Waiting, "◷", "古い画像から取得中"), (view.Kind, view.Mark, view.Headline));
        Assert.Equal("◷ 古い画像から取得中 123456 — SftpWatcher", view.Title);
        Assert.Equal("新着保存 まだ", view.SaveClock);
        Assert.Equal(
            "直近 1 分で 6,864 枚を保存し、転送待ちは 36,708 枚に減りました (新着の最長待ち 1 分)。  "
            + "更新日時の古い画像を優先して転送しているので、「取得済」の枚数が増えているか見てください。",
            view.NoticeLine);
        Assert.False(view.NoticeWarning);
        Assert.Empty(view.CalmLine);
        Assert.DoesNotContain(view.Notices, n => n.Contains("同時転送数", StringComparison.Ordinal));
        NoAdviceOrClaims(view.Notices);

        // 新しいものを優先する順序でも、同じ見立てを使う (古い画像を優先する、とは言わない)。
        var newest = Build(status, Context(Options with { TransferOrder = TransferOrder.NewestFirst }));
        Assert.Equal((StatusKind.Waiting, "溜まった画像を取得中"), (newest.Kind, newest.Headline));
        Assert.Equal("直近 1 分で 6,864 枚を保存し、転送待ちは 36,708 枚に減りました (新着の最長待ち 1 分)。", newest.NoticeLine);
        Assert.DoesNotContain("古い画像を優先", newest.NoticeLine);
        NoAdviceOrClaims(newest.Notices);

        // 根拠がまだ揃わない (接続して 1 分たっていない、横ばい、再試行の分が戻って減っていない) ときは、事実だけを言う (「減りました」と言わない)。
        var waiting = Build(status with { Backlog = CatchingUp() with { State = TransferBacklogState.Waiting } });
        Assert.Equal((StatusKind.Waiting, "画像の転送待ち"), (waiting.Kind, waiting.Headline));
        Assert.Equal(
            "直近 1 分で 6,864 枚を保存しました (転送待ち 36,708 枚、新着の最長待ち 1 分)。  更新日時の古い画像を優先して転送しているので、「取得済」の枚数が増えているか見てください。  "
            + "「取得済」が増えない場合は、[詳細・ログ] で回線と保存先を確認してください。",
            waiting.NoticeLine);
        Assert.False(waiting.NoticeWarning);
        Assert.DoesNotContain(waiting.Notices, n => n.Contains("減って", StringComparison.Ordinal));

        // 接続の直後 (1 分ぶんの観測が無い): 観測できた秒数で言う。5 秒に満たなければ、保存の枚数は言わない。
        var early = Build(status with { Backlog = CatchingUp() with { State = TransferBacklogState.Waiting, QueuedMinuteAgo = null, Observed = TimeSpan.FromSeconds(25), SavedLastMinute = 40 } });
        Assert.StartsWith("直近 25 秒で 40 枚を保存しました (転送待ち 36,708 枚、", early.NoticeLine);
        var first = Build(status with { Backlog = CatchingUp() with { State = TransferBacklogState.Waiting, QueuedMinuteAgo = null, Observed = TimeSpan.Zero, SavedLastMinute = 0 } });
        Assert.StartsWith("転送待ちは 36,708 枚です (新着の最長待ち 1 分)。", first.NoticeLine);
    }

    [Fact]
    public void 転送待ちが増えていても_保存先と古い版と要確認と通信の停滞を先に見せ_同時転送数の値は勧めない()
    {
        var behind = Healthy() with { Backlog = Behind() };
        Assert.Equal("要対応　履歴に記録できません", Build(behind with { ChangeRecordFailures = 1 }).Headline);
        Assert.Equal("要確認　古い版のまま 1 枚 (監視中)", Build(behind with { Counts = behind.Counts with { Unpublished = 1 }, RefetchHeldForUser = 1 }).Headline);
        Assert.Equal("要確認　画像 2 件 (監視中)", Build(behind with { Counts = behind.Counts with { NeedsAttention = 2 } }).Headline);
        Assert.Equal("要対応　保存先に書き込めません", Build(behind, Context() with { DestinationUnwritable = "x" }).Headline);
        Assert.Equal("要対応　保存先の処理が進んでいません", Build(behind with { LocalStallNote = "x" }).Headline);
        Assert.Equal("要対応　保存先の空きが足りません", Build(behind with { DiskSpaceLow = true }).Headline);

        // 転送 (通信) が進んでいない・サーバーの確認が遅れている: 具体的な障害の方を先に (止まっていれば、転送待ちは増えて当然)。
        var stalled = Build(behind, Context() with { TransferStalled = ("画像の受信", TimeSpan.FromMinutes(3)) });
        Assert.Equal("待機　通信が進んでいません", stalled.Headline);
        Assert.StartsWith("画像の受信が 3 分進んでいません。", stalled.NoticeLine);
        Assert.Equal("待機　最後のサーバー確認から 3 分", Build(behind with { LastSuccessfulScanUtc = Now.AddMinutes(-3) }).Headline);

        // 監視と転送を 1 本にまとめていて、既に 2 件: 同時転送数を上げても増えない。
        var shared = Build(behind with { Backlog = Behind(TransferAdviceKind.SharedConnection), SharedConnection = true });
        Assert.Equal("要対応　転送待ちが増えています", shared.Headline);
        Assert.Contains("監視と転送で 1 本の接続を使っているため、同時に転送できるのは 2 件までです。", shared.NoticeLine);
        NoAdviceOrClaims(shared.Notices);

        // 直近 2 分に 1 枚も保存できていない: そう言い、回線と保存先を見るよう言う。
        var nothing = Build(behind with { Backlog = Behind(TransferAdviceKind.NothingSaved) });
        Assert.Contains("直近 2 分間、新しい画像を 1 枚も保存できていません。  [詳細・ログ] で回線と保存先を確認し", nothing.NoticeLine);
        NoAdviceOrClaims(nothing.Notices);
    }

    [Fact]
    public void フォルダの作成待ちと一覧取得の失敗は待機()
    {
        var missing = Build(Healthy() with { DirectoryState = RemoteDirectoryState.Missing, ScanSucceededThisConnection = false });
        Assert.Equal((StatusKind.Waiting, "待機　取得元フォルダが見つかりません"), (missing.Kind, missing.Headline));
        Assert.StartsWith("サーバー側のフォルダがまだありません: /xustrg0/2026A8001/123456  取得元フォルダが見つかれば自動で取得を始めます", missing.NoticeLine);

        var failed = Build(Healthy() with { DirectoryState = RemoteDirectoryState.Failed });
        Assert.Equal((StatusKind.Waiting, "待機　サーバーのフォルダを読めません (再試行中)"), (failed.Kind, failed.Headline));
        Assert.Equal("サーバー側のフォルダの中身を読めなかったので、自動で再試行しています。  しばらく続くときは、[詳細・ログ] で理由を確認してください。", failed.NoticeLine);
    }

    [Fact]
    public void エラーで止まったときは要対応にして理由を出す()
    {
        var view = Build(Healthy() with { State = WatcherState.Error, Detail = @"保存先 D:\SACLA\Data\123456 を使えません: アクセスが拒否されました。" });
        Assert.Equal(StatusKind.Attention, view.Kind);
        Assert.Equal("要対応　監視は止まっています", view.Headline);
        Assert.Equal(@"監視は止まっています (保存先 D:\SACLA\Data\123456 を使えません: アクセスが拒否されました)。  原因を確認してから [監視を再開] を押してください。", view.NoticeLine);
        Assert.False(view.Running);

        // 止まった後は、経過ではなく時刻で見せる。
        Assert.StartsWith("最後のサーバー確認 ", view.ScanClock);
        Assert.StartsWith("最後の新着保存 ", view.SaveClock);
        Assert.DoesNotContain("前", view.ScanClock);
    }

    [Fact]
    public void 停止中()
    {
        var stopped = Build(Healthy() with { State = WatcherState.Stopped }, Context() with { StoppedReason = "利用者が停止" });
        Assert.Equal(StatusKind.Stopped, stopped.Kind);
        Assert.Equal("■", stopped.Mark);
        Assert.Equal("停止中　利用者が停止", stopped.Headline);
        Assert.Equal("■ 停止中 123456 — SftpWatcher", stopped.Title);
        Assert.False(stopped.Running);

        // まだ 1 度も監視していない (起動した直後)。
        var idle = Build(null, new StatusContext { Host = "h", RemoteDirectory = "/data/run1", LocalDirectory = @"D:\Data\run1" });
        Assert.Equal((StatusKind.Stopped, "停止中"), (idle.Kind, idle.Headline));
        Assert.Equal("サーバー確認 -", idle.ScanClock);
        Assert.Equal("新着保存 -", idle.SaveClock);
        Assert.Equal("-", idle.Latest);
        Assert.Equal("取得済 -・未取得 -", idle.Counts);

        // 設定がまだ無い。
        var empty = Build(null, new StatusContext());
        Assert.Equal(string.Empty, empty.RunName);
        Assert.Equal("■ 停止中 — SftpWatcher", empty.Title);
    }

    [Fact]
    public void 前回の_Run_の記録は_前回と明記して時刻を出す()
    {
        var context = new StatusContext
        {
            Host = "h", RemoteDirectory = "/data/run1", LocalDirectory = @"D:\Data\run1", IsPrevious = true,
            StoppedReason = "前回は中断", PreviousScanUtc = Now.AddDays(-1), PreviousSaveUtc = null,
            AppNotices = [new AppNotice("前回の監視は、利用者の停止ではなく中断されています。", Warning: true)],
        };
        var view = Build(null, context);
        Assert.Equal("前回の取得元", view.SourceCaption);
        Assert.Equal("前回の保存先", view.DestCaption);
        Assert.Equal("停止中　前回は中断", view.Headline);
        Assert.StartsWith("前回のサーバー確認 ", view.ScanClock);
        Assert.EndsWith("(記録時点)", view.ScanClock);
        Assert.Equal("前回の新着保存 なし", view.SaveClock);
        Assert.Equal("前回の監視は、利用者の停止ではなく中断されています。", view.NoticeLine);
        Assert.Contains("前回の取得元: /data/run1", view.Details);
    }

    // ---------------------------------------------------------------- 知らせ (いまの版の全分岐と、優先順位)

    [Fact]
    public void 知らせは_1_つも落とさず_重要なものを先に出す()
    {
        var counts = Healthy().Counts with { WaitingForSize = 4, NeedsAttention = 2, ChangedAfterCompletion = 3, Queued = 300 };
        var status = Healthy() with
        {
            DiskSpaceLow = true,
            DirectoryState = RemoteDirectoryState.Failed,
            LongestLiveQueueWait = TimeSpan.FromMinutes(5),
            Backlog = Behind() with { LongestNewWait = TimeSpan.FromMinutes(5) },
            Counts = counts,
            UnknownEntries = 5,
            SkippedSymlinks = 6,
            UnresolvedSymlinks = 7,
            Adjustments = ["調整 A", "調整 B"],
            StabilityNote = "安定待ちを 4.0 秒に延ばしています",
        };
        var context = Context(Options with { AutoRefetchChanged = false }) with { AppNotices = [new AppNotice("前回の記録を保存できません。", Warning: true)] };
        var view = Build(status, context);

        Assert.Collection(
            view.Notices,
            n => Assert.StartsWith("保存先の空き不足で取得を待っていますので、", n),
            n => Assert.StartsWith("サーバー側のフォルダの中身を読めなかったので、", n),
            n => Assert.StartsWith(TransferAdvice.RisingText, n),
            n => Assert.Equal("4 件が空 (0 バイト) のままです。", n),
            n => Assert.Equal("前回の記録を保存できません。", n),
            n => Assert.Equal("対象のうち 5 件は種別または属性を確認できず、取得を保留しています。", n),
            n => Assert.StartsWith("対象の名前に合うシンボリックリンクが 6 件ありますが、取得していません。", n),
            n => Assert.Equal("自動で取得できなかった画像が 2 件ありますので、「要確認」を押して理由を見てください。", n),
            n => Assert.Equal("取得した後に、サーバー側で変わった画像が 3 件あります。  自動の取り直しは設定で止めてあるので、再取得はしていません。  「要確認」を押すと一覧が出て、手動で取り直せます。", n),
            n => Assert.Equal("対象の名前に合うシンボリックリンクのうち 7 件は、リンクの先を読めないため取得していません (リンク切れなど)。", n),
            n => Assert.Equal("自動の調整: 調整 A / 調整 B。", n),
            n => Assert.Equal("安定待ちを 4.0 秒に延ばしています。", n));

        // 1 行にまとめるときは、最も重要な 1 件に、安定待ちの自動延長を必ず添える。残りは件数で知らせる。
        Assert.Equal($"{StatusHelp.Line(StatusHelp.DiskFull)}{StatusHelp.Gap}安定待ちを 4.0 秒に延ばしています。", view.NoticeLine);
        Assert.True(view.NoticeWarning);
        Assert.Equal(10, view.MoreNotices);

        // 詳細には全部を出す。
        foreach (var notice in view.Notices)
        {
            Assert.Contains(notice, view.Details);
        }
    }

    [Fact]
    public void 知らせの文は条件で言い分ける()
    {
        // 期待サイズを設定しているときの「サイズ待ち」。
        var expected = Build(Healthy() with { Counts = Healthy().Counts with { WaitingForSize = 3 } }, Context(Options with { ExpectedFileSize = 29495296 }));
        Assert.Equal("3 件が期待サイズに達していません (書き込み中か、期待サイズの設定が違います)。", expected.NoticeLine);

        // 内容だけが変わったファイルを含むとき。
        var content = Build(
            Healthy() with { Counts = Healthy().Counts with { ChangedAfterCompletion = 2, ContentChangedAfterCompletion = 1 } },
            Context(Options with { AutoRefetchChanged = false }));
        Assert.Contains("大きさと更新日時は同じまま内容だけが変わったものを含みます", content.NoticeLine);

        // 取得していないリンクの案内は、新しい設定画面の場所を指す。
        var links = Build(Healthy() with { SkippedSymlinks = 12 });
        Assert.Contains("[設定] の「取得元と保存先」で「シンボリックリンクも取得する」を有効にしてください。", links.NoticeLine);

        // 同時転送数が上限のときも、ほかのときと同じ (値は案内しない)。
        var max = Build(Healthy() with { Backlog = Behind() }, Context(Options with { TransferConcurrency = 64 }));
        Assert.StartsWith(TransferAdvice.RisingText, max.NoticeLine);
        NoAdviceOrClaims(max.Notices);
    }

    [Fact]
    public void 安定待ちの自動延長と自動の調整だけなら_注意の色にしない()
    {
        var stability = Build(Healthy() with { StabilityNote = "安定待ちを 4.0 秒に延ばしています" });
        Assert.Equal("安定待ちを 4.0 秒に延ばしています。", stability.NoticeLine);
        Assert.False(stability.NoticeWarning);
        Assert.Equal(0, stability.MoreNotices);

        var adjusted = Build(Healthy() with { Adjustments = ["先行発行を 32 に上げました"] });
        Assert.Equal("自動の調整: 先行発行を 32 に上げました。", adjusted.NoticeLine);
        Assert.False(adjusted.NoticeWarning);
    }

    [Fact]
    public void フォルダの状態の知らせは_監視中と再接続待ちのときだけ出す()
    {
        var stopped = Build(Healthy() with { State = WatcherState.Stopped, DirectoryState = RemoteDirectoryState.Missing, LongestLiveQueueWait = TimeSpan.FromMinutes(5) });
        Assert.Empty(stopped.Notices);

        // 止まった後も、取りこぼしに関わる知らせ (要確認など) は残す。
        var attention = Build(Healthy() with { State = WatcherState.Stopped, Counts = Healthy().Counts with { NeedsAttention = 1 } });
        Assert.Single(attention.Notices);
    }

    // ---------------------------------------------------------------- 取得後に変わった画像の、自動の取り直し

    [Fact]
    public void 自動の取り直しがうまくいっている間は_控えめに知らせる()
    {
        // 取り直しの最中: 放っておけば済むので、「要確認」には数えず、注意の色にもしない。
        var working = Build(Healthy() with { Counts = Healthy().Counts with { ChangedAfterCompletion = 2 }, AutoRefetchInProgress = 2 });
        Assert.Equal(StatusKind.Watching, working.Kind);
        Assert.Equal("監視中", working.Headline);
        Assert.Equal("要確認 0", working.Attention);
        Assert.Equal(0, working.AttentionCount);
        Assert.Equal("サーバー側で更新された画像 2 件を自動で取り直していますので、操作は不要です。", working.NoticeLine);
        Assert.False(working.NoticeWarning);
        Assert.DoesNotContain("再取得はしていません", string.Join("\n", working.Notices));

        // 取り直し終えた後: 置き換えたことは伝える (同じ名前の画像を既に読んでいたら、読み直してもらうため)。色は付けない。
        var done = Build(Healthy() with { AutoRefetched = 3, RefetchReplaced = 3, ReplacedFiles = 3, ReplacedBytes = 3L * 29_495_296 });
        Assert.Equal("監視中", done.Headline);
        Assert.Equal(0, done.AttentionCount);
        Assert.Equal("取得後にサーバー側で変わった画像を、自動で取り直しました: 3 件 (古い方は消さずに退避してあります)。", done.NoticeLine);
        Assert.False(done.NoticeWarning);
        Assert.Equal(0, done.MoreNotices);
    }

    [Fact]
    public void 古い版のままの画像は_理由を見て取り直すよう伝え_最新画像を開けない理由も伝える()
    {
        // 最新の画像を取り直したが、入れ替えから手を引いた (解析ソフトが開いていた)。Core は、古い版を開かせないよう最新画像を返さない。
        var view = Build(Healthy() with { LatestName = null, LatestPath = null, AutoRefetched = 1, RefetchHeldForUser = 1, Counts = Healthy().Counts with { Unpublished = 1 } });

        // 保存先にあるのが古い版のままの画像が 1 枚でもあれば、1 行目で言う (その画像を、いま解析に使われるおそれがある)。
        Assert.Equal((StatusKind.Attention, "要確認　古い版のまま 1 枚 (監視中)"), (view.Kind, view.Headline));
        Assert.Equal("古い版 1", view.Attention);
        Assert.Equal(1, view.AttentionCount);
        Assert.Equal("取得済 12,485・未取得 2・差し替え待ち 1", view.Counts);
        Assert.Equal("新しい版は取得済みですが、保存先の 1 枚はまだ古い版です。  「要確認」で理由を見てから、[取り直す] を押してください。", view.NoticeLine);
        Assert.True(view.NoticeWarning);
        Assert.Equal("(取り直しの途中のため、いまは開けません)", view.Latest);
        Assert.Contains("終わるまで [最新画像を開く] は使えません", view.LatestNote);

        // 取り直しと関係なく、まだ 1 枚も取得していないだけなら、理由は出さない。
        var empty = Build(Healthy() with { LatestName = null, LatestPath = null, Counts = default });
        Assert.Equal("-", empty.Latest);
        Assert.Null(empty.LatestNote);
        Assert.Null(Build(Healthy()).LatestNote);
    }

    [Fact]
    public void 人の確認が要る取り直しは_要確認の件数と知らせに入れる()
    {
        // 自動ではやめたもの 1 件 (変わったままの一覧に残る) と、保存先の画像と入れ替えていないもの 1 件。もう 1 件は取り直しの最中。
        var status = Healthy() with
        {
            Counts = Healthy().Counts with { ChangedAfterCompletion = 1, AutoRefetchGivenUp = 1, Unpublished = 1 },
            AutoRefetched = 5,
            AutoRefetchGivenUp = 1,
            RefetchHeldForUser = 1,
            AutoRefetchInProgress = 1,
            RefetchAttention = ["a.img: 自動で 3 回取り直した後も、サーバー側で変わり続けています。", "b.img: 置き換えていません。"],
        };
        var view = Build(status);
        Assert.Equal(StatusKind.Attention, view.Kind);
        Assert.Equal("要確認　古い版のまま 1 枚 (監視中)", view.Headline);

        // 右の「要確認」は、見出しと同じ数を、同じ言葉で (古い版 1 枚 + 自動ではやめた 1 件)。
        Assert.Equal("古い版 1・要確認 1", view.Attention);
        Assert.Equal(2, view.AttentionCount);
        Assert.StartsWith("新しい版は取得済みですが、保存先の 1 枚はまだ古い版です。", view.NoticeLine);
        Assert.Contains(view.Notices, n => n == "取得後にサーバー側で変わった画像のうち 1 件は、自動では置き換えていません (確認が要ります)。  理由は「要確認」を押して見てください。");
        Assert.True(view.NoticeWarning);

        // 一覧が長くて理由を全部は持っていないとき (先頭の 20 件まで) も、件数は落とさない。同じ画像を 2 回は数えない。
        var many = Build(status with { AutoRefetchGivenUp = 30, RefetchHeldForUser = 5, Counts = status.Counts with { Unpublished = 5 } });
        Assert.Equal(35, many.AttentionCount);
        Assert.Equal("古い版 5・要確認 30", many.Attention);
    }

    [Fact]
    public void 多すぎて止めた_空きで保留している_は注意の色で知らせる()
    {
        var suspended = Build(Healthy() with
        {
            AutoRefetchSuspended = true,
            AutoRefetchSuspendReason = "一度に 240 件が変わったと判定されました。",
            Counts = Healthy().Counts with { ChangedAfterCompletion = 240, AutoRefetchSuspended = true },
        });
        Assert.Equal("要確認　画像 240 件 (監視中)", suspended.Headline);
        Assert.Equal("要確認 240", suspended.Attention);
        Assert.Equal("取得後に変わった画像が多すぎるので、自動の取り直しを止めています (一度に 240 件が変わったと判定されました)。  変わったままの 240 件は、「要確認」を押すと一覧が出て、手動で取り直せます。", suspended.NoticeLine);
        Assert.True(suspended.NoticeWarning);
        Assert.Contains("自動の取り直し: 止めています (一度に 240 件が変わったと判定されました。手動の取り直しはできます)", suspended.Details);

        var space = Build(Healthy() with { AutoRefetchHeldForSpace = 4, Counts = Healthy().Counts with { ChangedAfterCompletion = 4 } });
        Assert.Equal("保存先の空きが少ないので、取り直し 4 件を保留しています (自動のものと、指示したもの)。  空きを作ると再開します (新しい画像の取得は続けています)。", space.NoticeLine);
        Assert.True(space.NoticeWarning);

        // 自動の取り直しを設定で止めてあるときに、入れ替えていない版が残っている (前の監視から引き継いだ) 場合。
        var off = Build(Healthy() with { RefetchHeldForUser = 2, Counts = Healthy().Counts with { Unpublished = 2 } }, Context(Options with { AutoRefetchChanged = false }));
        Assert.Equal(2, off.AttentionCount);
        Assert.StartsWith("新しい版は取得済みですが、保存先の 2 枚はまだ古い版です。", off.NoticeLine);
    }

    [Fact]
    public void 取り直しの知らせの優先順位()
    {
        var status = Healthy() with
        {
            Counts = Healthy().Counts with { NeedsAttention = 1, ChangedAfterCompletion = 3, AutoRefetchGivenUp = 1, Unpublished = 2 },
            AutoRefetchGivenUp = 1,
            AutoRefetchHeldForSpace = 1,
            AutoRefetchInProgress = 1,
            RefetchHeldForUser = 2,
            AutoRefetched = 7,
            UnresolvedSymlinks = 1,
            Adjustments = ["調整"],
            RefetchAttention = ["a.img: 変わり続けています。"],
        };
        Assert.Collection(
            Build(status).Notices,
            n => Assert.StartsWith("新しい版は取得済みですが、保存先の 2 枚はまだ古い版です。", n),
            n => Assert.StartsWith("自動で取得できなかった画像が 1 件あります", n),
            n => Assert.StartsWith("取得後にサーバー側で変わった画像のうち 1 件は、自動では置き換えていません", n),
            n => Assert.StartsWith("保存先の空きが少ないので、取り直し 1 件を保留しています (自動のものと、指示したもの)。", n),
            n => Assert.StartsWith("対象の名前に合うシンボリックリンクのうち 1 件は", n),
            n => Assert.StartsWith("サーバー側で更新された画像 1 件を自動で取り直しています", n),
            n => Assert.StartsWith("取得後にサーバー側で変わった画像を、自動で取り直しました: 7 件", n),
            n => Assert.Equal("自動の調整: 調整。", n));
    }

    [Fact]
    public void 詳細には_取り直しの件数と_退避した古い版の片付け方を出す()
    {
        var details = Build(Healthy() with
        {
            AutoRefetched = 5, RefetchReplaced = 4, AutoRefetchInProgress = 1, RefetchHeldForUser = 1,
            AutoRefetchGivenUp = 1, AutoRefetchHeldForSpace = 3, ReplacedFiles = 4, ReplacedBytes = 4L * 29_495_296,
            RefetchNote = "取得した後でサーバー側が変わったファイルを、自動で取り直しました: 5 件。",
            RefetchAttention = ["a.img: 変わり続けています。"],
        }).Details;

        Assert.Contains("自動の取り直し: 有効", details);
        Assert.Contains("取り直し: 自動で取り直した 5 件 / 古い方を退避して置き換えた 4 件 / 進行中・順番待ち 1 件 / 入れ替えから手を引いた (確認待ち) 1 件 / 自動ではやめた 1 件 / 空きが少なく保留 3 件", details);
        Assert.Contains(@"退避した古い版: 4 件・113 MB (自動では消しません。不要なら D:\SACLA\Data\123456\.sftpwatcher\replaced を片付けてください)", details);
        Assert.Contains("取り直しの状況: 取得した後でサーバー側が変わったファイルを、自動で取り直しました: 5 件。", details);
        Assert.Contains("  ・a.img: 変わり続けています。", details);

        // 何も起きていなければ、取り直しの行は増やさない (設定で止めてあることだけは出す)。
        var quiet = Build(Healthy(), Context(Options with { AutoRefetchChanged = false })).Details;
        Assert.Contains("自動の取り直し: 設定で止めてあります (変わったら知らせるだけ)", quiet);
        Assert.DoesNotContain("退避した古い版", quiet);
        Assert.DoesNotContain("自動で取り直した", quiet);
    }

    // ---------------------------------------------------------------- 停止の確認

    [Fact]
    public void 停止の確認は_最初の_3_行で_止めるとどうなるか_何が残るか_どう再開するかが分かる()
    {
        var status = Healthy() with
        {
            Counts = Healthy().Counts with { Stabilizing = 3, Queued = 40, Downloading = 2, RetryWait = 1, ChangedAfterCompletion = 5, NeedsAttention = 6 },
            RefetchHeldForUser = 3,
        };
        var confirm = StatusPresenter.BuildStopConfirmation(status, Context(), exit: false);
        Assert.Equal("123456 の監視を止めますか?", confirm.Heading);
        var lines = confirm.Text.Split("\r\n");
        Assert.Equal(3, lines.Length);
        Assert.Equal("止めると、新しい画像を取得しなくなります。", lines[0]);

        // 待つのは、転送中の画像だけ。残るものは、種類ごとに件数で。
        Assert.Equal("転送中の 2 枚を保存してから止まります。未取得 44 枚、取り直し待ち 2 枚、差し替え待ち 3 枚、取得できなかったもの 6 枚が、取得しないまま残ります。", lines[1]);
        Assert.Equal("[監視を再開] で、続きから取得できます。それまでにサーバーから消えた画像は、取れません。", lines[2]);

        // 止めるボタンには、何を待ってから止まるのかを書く。
        Assert.Equal("転送中の 2 枚を保存して停止", confirm.StopButton);

        // 細かい説明は、下に小さく。
        Assert.StartsWith("待つのは、いま転送している画像だけです (サーバーにある画像を、全部取り切ってから止まるのではありません)。", confirm.Footnote);
        Assert.Contains("未取得の内訳: 書き込みの完了待ち 3・転送待ち 40・再試行待ち 1。", confirm.Footnote);
        Assert.Contains("差し替え待ちの画像は、保存先にあるのが古い版のままです。", confirm.Footnote);
        Assert.Contains("確かめ直し (10 秒後・60 秒後) も、止めた時点で打ち切ります。", confirm.Footnote);
    }

    [Fact]
    public void 停止の確認は_残りが無いこと_まだ分からないことを言い分ける()
    {
        // 転送中だけで、ほかに残りが無い: 「転送している」と「すべて取得済み」を、同時に言わない。
        var transferring = StatusPresenter.BuildStopConfirmation(Healthy() with { Counts = Healthy().Counts with { Stabilizing = 0, Queued = 0, Downloading = 1 } }, Context(), exit: false);
        Assert.Contains("転送中の 1 枚を保存してから止まります。取得しないまま残る画像は、ありません。", transferring.Text);
        Assert.DoesNotContain("すべて取得済み", transferring.Text);
        Assert.Equal("転送中の 1 枚を保存して停止", transferring.StopButton);

        // 何も残らず、転送もしていない。
        var clean = StatusPresenter.BuildStopConfirmation(Healthy() with { Counts = Healthy().Counts with { Stabilizing = 0, Queued = 0 } }, Context(), exit: false);
        Assert.Contains("転送中の画像はありません (すぐに止まります)。取得しないまま残る画像は、ありません。", clean.Text);
        Assert.Equal("監視を停止", clean.StopButton);
        Assert.DoesNotContain("未取得の内訳", clean.Footnote);

        // 最初の一覧を読み終えていない: サーバー側に何枚あるかを、まだ知らない。
        var first = StatusPresenter.BuildStopConfirmation(
            Healthy() with { Counts = default, LastSuccessfulScanUtc = null, LastSuccessfulScan = null, ScanSucceededThisConnection = false, ScanInProgress = true },
            Context(),
            exit: false);
        Assert.Contains("サーバー側の一覧をまだ読み終えていないので、残る画像の数は分かりません。", first.Text);

        // 終了 (×) の確認: 最小化で続けられることを添える。
        var exit = StatusPresenter.BuildStopConfirmation(Healthy() with { Counts = Healthy().Counts with { Downloading = 1 } }, Context(), exit: true);
        Assert.Equal("123456 の監視中です。終了しますか?", exit.Heading);
        Assert.StartsWith("終了すると、新しい画像を取得しなくなります。", exit.Text);
        Assert.Contains("小窓を片付けたいだけなら、終了せずに [最小化] してください", exit.Text);
        Assert.Equal("転送中の 1 枚を保存して終了", exit.StopButton);
        Assert.Equal("監視を止めて終了", StatusPresenter.BuildStopConfirmation(Healthy(), Context(), exit: true).StopButton);

        // 状況が分からなくても、落ちない。
        Assert.Equal("監視を停止", StatusPresenter.BuildStopConfirmation(null, new StatusContext(), exit: false).StopButton);
    }

    [Theory]
    [InlineData(4, 1, "取り直し待ち 3 枚、差し替え待ち 1 枚")]
    [InlineData(7, 7, "差し替え待ち 7 枚")] // 変わったままのものが、全部手を引いたもの
    public void 停止の確認は_手を引いたものを取り直し待ちと差し替え待ちに二重に数えない(int changed, int held, string left)
    {
        // Core では、手を引いたもの (差し替え待ち) は「変わったまま」にも入っている。
        var status = Healthy() with
        {
            Counts = Healthy().Counts with { Stabilizing = 0, Queued = 0, ChangedAfterCompletion = changed, Unpublished = held },
            RefetchHeldForUser = held,
        };
        var lines = StatusPresenter.BuildStopConfirmation(status, Context(), exit: false).Text.Split("\r\n");
        Assert.Equal($"転送中の画像はありません (すぐに止まります)。{left}が、取得しないまま残ります。", lines[1]);
    }

    // ---------------------------------------------------------------- 「要確認」の一覧

    private static readonly DateTime At = new(2026, 11, 26, 6, 0, 0, DateTimeKind.Utc);

    private static ChangedAfterCompletion Changed(string name) => new(name, 1000, At, 2000, At.AddSeconds(30));

    [Fact]
    public void 要確認の一覧は_出すものが無ければ作らない()
    {
        Assert.Null(StatusPresenter.BuildAttentionList([], [], Healthy(), Options, watching: true));
        Assert.Null(StatusPresenter.BuildAttentionList([], [], null, null, watching: false));
    }

    [Fact]
    public void 要確認の一覧は_自動の取り直しの状態に合わせて言い分ける()
    {
        const string heldNote = "サーバー側で更新された新しい版を取得しましたが、ほかのソフトが held.img を開いていたので、入れ替えていません。閉じてから [取り直す] を押してください。";
        ChangedAfterCompletion[] changed =
        [
            Changed("plain.img"),
            Changed("waiting.img") with { AutoRefetchWaiting = true },
            Changed("givenup.img") with { AutoRefetchGivenUp = true, Note = "自動で 3 回取り直した後も、サーバー側で変わり続けています。" },
            Changed("content.img") with { Reason = ChangeReason.Content, Note = "サーバー側の版の方が小さいので、置き換えていません。" },
            Changed("held.img") with { Withdrawn = true, Note = heldNote },
        ];

        // Core の区分に合わせた状況: 取得できなかったもの 1、差し替え待ち 1 (入れ替えから手を引いた held)、変わったまま 5 (held を含む。うち自動ではやめた 1)。
        // 入れ替えについて確かめてほしいもの 1 (saved。「変わったまま」の一覧には無い)。
        var status = Healthy() with
        {
            Counts = Healthy().Counts with { NeedsAttention = 1, Unpublished = 1, ChangedAfterCompletion = 5 },
            AutoRefetchGivenUp = 1,
            RefetchHeldForUser = 1,
            RefetchAttention =
            [
                "content.img: サーバー側の版の方が小さいので、置き換えていません。",
                "givenup.img: 自動で 3 回取り直した後も、サーバー側で変わり続けています。",
                "held.img: " + heldNote,
                "saved.img: saved.img を新しい版に入れ替えましたが、入れ替えの直前に保存された版を退避しました。",
            ],
        };

        // 自動の取り直しが働いているとき: 見出しは、小窓の右の「要確認」と同じ数。
        var auto = StatusPresenter.BuildAttentionList([("bad.img", "転送に 5 回失敗しました。")], changed, status, Options, watching: true)!;
        Assert.Equal("古い版 1・要確認 4", Build(status).Attention);
        Assert.Equal("古い版 1 枚・要確認 4 件", auto.Heading);
        Assert.Contains("―― 要確認 4 件 (取得できなかったもの 1 件・取得した後でサーバー側が変わり、自動では置き換えていないもの 2 件・入れ替えについて確かめてほしいもの 1 件) ――", auto.List);
        Assert.Contains("bad.img\r\n    転送に 5 回失敗しました。", auto.List);
        Assert.Contains("(2 件。理由があって、自動では置き換えていません)", auto.List);
        Assert.Contains("入れ替えについて確かめてほしいもの:\r\nsaved.img: saved.img を新しい版に入れ替えましたが", auto.List);
        Assert.Contains("―― サーバー側で更新 2 件: ", auto.List);
        Assert.Contains("「要確認」の数には入れていません", auto.List);
        Assert.Contains("plain.img\r\n    取得時 1,000 バイト", auto.List);
        Assert.Contains("→ 現在 2,000 バイト", auto.List);
        Assert.Contains("\r\n    → 自動で取り直します。", auto.List);
        Assert.Contains("\r\n    → 自動の取り直しの順番を待っています", auto.List);
        Assert.Contains("\r\n    → 自動で 3 回取り直した後も、サーバー側で変わり続けています。", auto.List);
        Assert.Contains("content.img\r\n    サーバー側で内容が変わりました", auto.List);
        Assert.DoesNotContain("恐れ", auto.List);
        Assert.Contains("\r\n    → サーバー側の版の方が小さいので、置き換えていません。", auto.List);
        Assert.DoesNotContain("再取得はしていません", auto.List);
        Assert.DoesNotContain("再取得はしていません", auto.Text);
        Assert.Contains("自動で取り直して置き換えます", auto.Text);

        // 入れ替えから手を引いたものは、古い版の見出しの下に、理由つきで 1 回だけ出す。自動では試し直さないことと、「取り直す」で 1 回試せることを言う。
        Assert.Contains("―― 古い版 1 枚: 新しい版は取得済みですが、保存先にあるのは古い版です ――", auto.List);
        Assert.Single(auto.List.Split("held.img\r\n").Skip(1));
        Assert.Contains("\r\n    → " + heldNote, auto.List);
        Assert.Single(auto.List.Split("givenup.img\r\n").Skip(1));
        Assert.Contains("古い版のものは、入れ替えを 1 回試して手を引いたものです。自動では試し直しません。", auto.Text);
        Assert.Contains("入れ替えについて確かめてほしいものは、書かれている場所のファイルを見てください", auto.Text);

        // 手動の「取り直す」は残す。手を引いたものも、対象に入る。
        Assert.Equal("変わった 5 件を取り直す", auto.RefetchButton);
        Assert.Contains("held.img", auto.RefetchNames);

        // 設定で止めてあるとき: 変わったままのもの全部が、指示を待っている (小窓と同じ数。手を引いたものは古い版の方で数える)。
        var offOptions = Options with { AutoRefetchChanged = false };
        var off = StatusPresenter.BuildAttentionList([], changed, status, offOptions, watching: true)!;
        Assert.Equal("古い版 1・要確認 5", Build(status, Context(offOptions)).Attention);
        Assert.Equal("古い版 1 枚・要確認 5 件", off.Heading);
        Assert.Contains("(4 件。自動の取り直しは設定で止めてあるので、再取得はしていません)", off.List);
        Assert.DoesNotContain("自動で取り直します。", off.List);
        Assert.Contains("「取り直す」を押すと、書き込みが落ち着いたことを確かめてから (1 枚 30 秒ほど)、新しい内容を取得して置き換えます。", off.Text);
        Assert.Equal("変わった 5 件を取り直す", off.RefetchButton);

        // 多すぎて止めたとき。
        var suspended = StatusPresenter.BuildAttentionList([], changed, status with { AutoRefetchSuspended = true }, Options, watching: true)!;
        Assert.Contains("(4 件。変わったものが多すぎるので、自動の取り直しを止めています。再取得はしていません)", suspended.List);
        Assert.Equal(Build(status with { AutoRefetchSuspended = true }).Attention, suspended.Heading.Replace(" 枚", string.Empty).Replace(" 件", string.Empty));

        // 監視が止まっているとき: 取り直しの指示は出せない。
        var stopped = StatusPresenter.BuildAttentionList([], changed, status with { State = WatcherState.Stopped }, Options, watching: false)!;
        Assert.Null(stopped.RefetchButton);
        Assert.Contains("監視が止まっているので、再取得はしていません", stopped.List);

        // 差し替え待ちだけ・入れ替えについての知らせだけ、でも一覧を出す。
        var heldOnly = StatusPresenter.BuildAttentionList([], [], status, Options, watching: true)!;
        Assert.Equal("古い版 1 枚・要確認 4 件", heldOnly.Heading);
        Assert.Null(heldOnly.RefetchButton);
        var noticeOnly = StatusPresenter.BuildAttentionList([], [], Healthy() with { RefetchAttention = ["saved.img: 入れ替えの直前に保存された版を退避しました。"] }, Options, watching: true)!;
        Assert.Equal("要確認 1 件", noticeOnly.Heading);
        Assert.Contains("入れ替えについて確かめてほしいもの:\r\nsaved.img: 入れ替えの直前に保存された版を退避しました。", noticeOnly.List);
    }

    [Theory]
    [InlineData(false)] // 自動の取り直しを設定で止めてある
    [InlineData(true)] // 変わったものが多すぎて、自動の取り直しを止めた
    public void 自動の取り直しが止まっていても_保存先の側だけにある入れ替えの知らせは要確認に数える(bool suspended)
    {
        // 読めない途中の跡の知らせは、保存先の側だけにある (「取得後に変わった」にも、差し替え待ちにも入らない)。
        var status = Healthy() with
        {
            Counts = Healthy().Counts with { ChangedAfterCompletion = 0, AutoRefetchSuspended = suspended },
            AutoRefetchSuspended = suspended,
            RefetchHeldForUser = 0,
            RefetchAttention = ["replace-x.journal: 画像の入れ替えの途中の記録 … を読めません。…"],
            RefetchStoreOnlyAttention = 1,
        };
        var context = suspended ? Context() : Context(Options with { AutoRefetchChanged = false });

        Assert.Equal(1, StatusPresenter.CountsOf(status, context).NeedsReview);
        var view = Build(status, context);
        Assert.Equal(1, view.AttentionCount);
        Assert.Equal("要確認 1", view.Attention);

        // 「取得後に変わった」もあるとき: 変わったまま 2 件 + 保存先の側だけの知らせ 1 件 = 3 件 (大きい方だけを数えて、少なく出さない)。
        var both = status with
        {
            Counts = status.Counts with { ChangedAfterCompletion = 2 },
            RefetchAttention = ["a.img: サーバー側の版の方が小さいので、置き換えていません。", "b.img: サーバー側の版の方が小さいので、置き換えていません。", .. status.RefetchAttention],
        };
        Assert.Equal(3, StatusPresenter.CountsOf(both, context).NeedsReview);

        // 保存先の側だけの知らせが 21 件。一覧は表示の上限 (20 行) で切られているが、数は切る前の 21 件 (codex2 r11 B)。
        var many = status with
        {
            RefetchAttention = [.. Enumerable.Range(0, 20).Select(i => $"replace-{i}.journal: 画像の入れ替えの途中の記録 … を読めません。…")],
            RefetchStoreOnlyAttention = 21,
        };
        Assert.Equal(21, StatusPresenter.CountsOf(many, context).NeedsReview);

        // 保存先の側だけの知らせ 21 件と、追跡の側の理由 1 件。一覧は上限で切られて 20 + 1 行でも、数は 22 件 (codex2 r12 B)。
        var mixed = many with
        {
            Counts = many.Counts with { ChangedAfterCompletion = 1 },
            RefetchAttention = [.. many.RefetchAttention, "a.img: サーバー側の版の方が小さいので、置き換えていません。"],
            RefetchTrackedAttention = 1,
        };
        Assert.Equal(22, StatusPresenter.CountsOf(mixed, context).NeedsReview);

        // 自動の取り直しが働いているときも、同じく 22 件 (追跡の側の件数も、上限で切る前の数で数える)。
        var active = mixed with { AutoRefetchSuspended = false, Counts = mixed.Counts with { AutoRefetchSuspended = false } };
        Assert.Equal(22, StatusPresenter.CountsOf(active, Context()).NeedsReview);
    }

    [Fact]
    public void 要確認の一覧は_取得後に変わった一覧にある名前でも_保存先の側の別の知らせを消さず_同じ文の行は二重に出さない()
    {
        // a.img: 「取得後に変わった」の一覧では理由が空 (追跡の側に理由が無い)。保存先の側には、入れ替えについての知らせがある。
        // g.img: 一覧の理由と、保存先の側の知らせが同じ文。
        const string saved = "a.img: a.img を新しい版に入れ替えましたが、入れ替えの直前に保存された版を退避しました。退避先を見てください。サーバー側でまた変わっても、自動では取り直しません。";
        const string givenUp = "自動で 3 回取り直した後も、サーバー側で変わり続けています。";
        ChangedAfterCompletion[] changed = [Changed("a.img"), Changed("g.img") with { AutoRefetchGivenUp = true, Note = givenUp }];
        var status = Healthy() with
        {
            Counts = Healthy().Counts with { ChangedAfterCompletion = 2 },
            AutoRefetchGivenUp = 1,
            RefetchAttention = ["g.img: " + givenUp, saved],
        };

        var list = StatusPresenter.BuildAttentionList([], changed, status, Options, watching: true)!;
        Assert.Contains("入れ替えについて確かめてほしいもの:\r\n" + saved, list.List);
        Assert.Contains("入れ替えについて確かめてほしいもの 1 件", list.List);
        Assert.Single(list.List.Split(givenUp).Skip(1));
        Assert.DoesNotContain("g.img: " + givenUp, list.List);
    }

    [Fact]
    public void 要確認の一覧の見出しは_自動で取り直すのを待っているだけのものを数えず_小窓と同じ数になる()
    {
        // 点検の指摘: 一覧の見出しが「変わったファイルが 5 件」、小窓は「要確認 1」だった。
        var changed = Enumerable.Range(0, 4).Select(i => Changed($"auto_{i}.img")).Append(Changed("g.img") with { AutoRefetchGivenUp = true, Note = "自動で 3 回取り直した後も、サーバー側で変わり続けています。" }).ToList();
        var status = Healthy() with
        {
            Counts = Healthy().Counts with { ChangedAfterCompletion = 5 },
            AutoRefetchGivenUp = 1,
            AutoRefetchInProgress = 4,
            RefetchAttention = ["g.img: 自動で 3 回取り直した後も、サーバー側で変わり続けています。"],
        };
        var window = Build(status);
        var list = StatusPresenter.BuildAttentionList([], changed, status, Options, watching: true)!;
        Assert.Equal("要確認 1", window.Attention);
        Assert.Equal("要確認 1 件", list.Heading);
        Assert.Contains("―― 要確認 1 件 (取得した後でサーバー側が変わり、自動では置き換えていないもの 1 件) ――", list.List);
        Assert.Contains("―― サーバー側で更新 4 件: ", list.List);

        // 自動で取り直すものだけなら、見出しに「要確認」の数を出さない (小窓も「要確認 0」)。
        var onlyAuto = Healthy() with { Counts = Healthy().Counts with { ChangedAfterCompletion = 4 }, AutoRefetchInProgress = 4 };
        Assert.Equal("要確認 0", Build(onlyAuto).Attention);
        Assert.Equal("サーバー側で更新された画像 4 件を、自動で取り直しています (操作は要りません)", StatusPresenter.BuildAttentionList([], changed.Take(4).ToList(), onlyAuto, Options, watching: true)!.Heading);

        // 小窓に「未確認 2」と出ているのに、一覧が「要確認のファイルはありません」にならない。
        var unverified = Healthy() with { UnverifiedCompletedLinks = 2 };
        Assert.Equal("未確認 2", Build(unverified).Attention);
        var unverifiedList = StatusPresenter.BuildAttentionList([], [], unverified, Options, watching: true)!;
        Assert.Equal("未確認 2 件", unverifiedList.Heading);
        Assert.Contains("―― 未確認 2 件: 取得した後で変わっていないかを、確かめられていない画像 (リンクの先を確かめ直せないもの 2 件) ――", unverifiedList.List);
    }

    [Fact]
    public void 要確認の一覧は_多いときに先頭だけを出して件数を添える()
    {
        var failed = Enumerable.Range(0, 45).Select(i => ($"bad_{i:000}.img", "失敗")).ToList();
        var changed = Enumerable.Range(0, 240).Select(i => Changed($"det_{i:000}.img")).ToList();
        var content = StatusPresenter.BuildAttentionList(failed, changed, Healthy(), Options, watching: true)!;
        Assert.Contains("bad_029.img", content.List);
        Assert.DoesNotContain("bad_030.img", content.List);
        Assert.Contains("… ほか 15 件", content.List);
        Assert.Contains("det_029.img", content.List);
        Assert.DoesNotContain("det_030.img", content.List);
        Assert.Contains("… ほか 210 件", content.List);

        // 「取り直す」の対象は、一覧に表示しているものだけ (表示していないものまで、まとめて取り直さない)。
        Assert.Equal("表示している 30 件を取り直す", content.RefetchButton);
        Assert.Equal(Enumerable.Range(0, 30).Select(i => $"det_{i:000}.img"), content.RefetchNames);
        Assert.All(content.RefetchNames, name => Assert.Contains(name, content.List));
        Assert.StartsWith("表示中の 30 枚を、書き込みが落ち着いたことを確かめてから取り直します (1 枚 30 秒ほど。すぐには置き換わりません)。残り 210 枚は今回の対象外です", content.RefetchConfirm);
        Assert.DoesNotContain("省く", content.RefetchConfirm);
        Assert.Contains(@"古い版は消さずに、保存先の .sftpwatcher\replaced フォルダへ退避します", content.RefetchConfirm);

        // 全部が表示に収まっているときは、全部が対象。
        var few = StatusPresenter.BuildAttentionList([], changed.Take(4).ToList(), Healthy(), Options, watching: true)!;
        Assert.Equal("変わった 4 件を取り直す", few.RefetchButton);
        Assert.Equal(4, few.RefetchNames.Count);
        Assert.DoesNotContain("残りの", few.RefetchConfirm);

        // 監視が止まっているときは、取り直す対象も無い。
        Assert.Null(StatusPresenter.BuildAttentionList([], changed, Healthy() with { State = WatcherState.Stopped }, Options, watching: false)!.RefetchButton);
    }

    // ---------------------------------------------------------------- 詳細

    [Fact]
    public void 詳細には_いまの版が出していた数字とサーバーの判定を出す()
    {
        var status = Healthy() with
        {
            LastScanDuration = TimeSpan.FromSeconds(0.42),
            ActualScanInterval = TimeSpan.FromSeconds(10),
            PipelinedListing = true,
            BytesPerSecond = 12.5 * 1024 * 1024,
            Errors = 3,
            FilesDownloaded = 200,
            NewArrivalsSaved = 150,
            Counts = Healthy().Counts with { RetryWait = 1, PendingLive = 2, PendingBytes = 3L << 20 },
            ServerProfile = "サーバーの判定: 通常 (1 万件の一覧 0.4 秒)",
        };
        var details = Build(status, Context() with { StartedUtc = Now.AddHours(-1) }).Details;

        Assert.Contains("取得元: /xustrg0/2026A8001/123456  (tanaka@xhpcfep.hpc.spring8.or.jp:22)", details);
        Assert.Contains(@"保存先: D:\SACLA\Data\123456", details);
        Assert.Contains("開始: ", details);
        Assert.Contains("サーバー側の件数: 12,487", details);
        Assert.Contains("一覧取得: 0.42 秒 (間隔 10 秒) / 方式: 高速", details);
        Assert.Contains("取得済み: 12,485 件", details);
        Assert.Contains("待機: 3 件 (3 MB) — 完成の確認待ち 1・転送待ち 1・転送中 0・再試行待ち 1 (うち監視開始後に現れたもの 2)", details);
        Assert.Contains("エラー: 3 回", details);
        Assert.Contains("転送速度: 12.5 MB/s / この監視で転送した数: 200 (うち新着 150)", details);
        Assert.Contains("安定待ち: 2.0 秒", details);
        Assert.Contains("サーバーの判定: 通常 (1 万件の一覧 0.4 秒)", details);

        // 秘密は、どこにも出さない。
        Assert.DoesNotContain("SECRET", details);

        // 走査の途中の件数は、確定値と区別して出す。
        var scanning = Build(Healthy() with { LastSuccessfulScan = null, LastSuccessfulScanUtc = null, ScanSucceededThisConnection = false, ScanInProgress = true, ScanProgress = 800 }).Details;
        Assert.Contains("サーバー側の件数: (走査中 800 …)", scanning);
    }

    // ---------------------------------------------------------------- ログイン (質問への入力、パスワードが通らないとき)

    [Fact]
    public void ログインできずに止まったときは_パスワードが違うと決め付けない()
    {
        // 設定のパスワードを送って、断られた。打ち間違いのほかに、ログインの方法が変わった場合がある。
        const string detail = "認証に失敗しました。保存してあるパスワードが通りませんでした (サーバーに拒否されました)。パスワードを確かめて入力し直してから、監視を始め直してください。";
        var rejected = Build(Healthy() with { State = WatcherState.Error, Detail = detail });
        Assert.Equal("要対応　監視は止まっています", rejected.Headline);
        Assert.StartsWith("ログインできなかったので、監視は止まっています。  パスワードが通りませんでした。考えられる理由は 2 つあります。", rejected.NoticeLine);
        Assert.Contains("(b) このサーバーのログインの方法が変わり", rejected.NoticeLine);
        Assert.EndsWith("直してから [監視を再開] を押してください。", rejected.NoticeLine);

        // Core の元の文は、詳細に残る。
        Assert.Contains("状態の補足: " + detail, rejected.Details);

        // サーバーが鍵だけを受け付ける: 打ち間違いではない、とはっきり言う。
        var keyOnly = Build(Healthy() with { State = WatcherState.Error, Detail = "認証に失敗しました。サーバーが求めている方式: publickey。公開鍵が必要です。秘密鍵のファイルを指定してください。" });
        Assert.Contains("このサーバーは、パスワードでは入れません", keyOnly.NoticeLine);
        Assert.Contains("パスワードの打ち間違いではありません。", keyOnly.NoticeLine);
    }

    [Fact]
    public void 保存先に書けずに待っている間は_緑の監視中にせず_要対応で理由を出す()
    {
        // Core は、保存先のドライブが外れると DestinationUnavailable で待つ (元の保存先が戻れば自動で続ける)。
        // 画面がこの状態を知らずに「監視中」(緑) と出すと、放置している人は取得が止まっていることに気付けない。
        var waiting = Healthy() with
        {
            State = WatcherState.DestinationUnavailable,
            Detail = "保存先に書けません (待機中): D:\\SACLA\\Data\\2026A8001\\123456 に届きません。",
        };
        var view = Build(waiting, Context() with { DestinationUnwritable = waiting.Detail });

        Assert.Equal(StatusKind.Attention, view.Kind);
        Assert.Equal("！", view.Mark);
        Assert.Equal(StatusHelp.DestinationUnwritable.Shown, view.Headline);
        Assert.True(view.Running);

        // 受け口の値が届かなくても (状態だけでも)、緑にはしない。
        var stateOnly = Build(waiting);
        Assert.Equal(StatusKind.Attention, stateOnly.Kind);
        Assert.NotEqual(StatusHelp.Watching.Shown, stateOnly.Headline);
    }
    [Fact]
    public void ログインの入力待ちは_自動で直る待ちとは違う印にして_いつからかを出す()
    {
        var since = Now.AddHours(-4).AddMinutes(-20);
        var waiting = Healthy() with
        {
            State = WatcherState.AuthenticationRequired,
            Detail = "認証の入力が必要です。前の接続では、サーバーの質問「Verification code:」に利用者が答えていました。同じ入力が要る見込みなので、接続は試みていません。",
            AuthenticationQuestion = "Verification code:\u001b",
            ScanSucceededThisConnection = false,
            LastSuccessfulScanUtc = since.AddSeconds(-30),
        };
        var view = Build(waiting, Context() with { LoginWaitSinceUtc = since });

        // 再接続待ち (◷ 待機の色) と同じにしない: 人が入力するまで、進まない。
        Assert.Equal(StatusKind.Attention, view.Kind);
        Assert.Equal("！", view.Mark);
        Assert.Equal("要対応　ログイン操作が必要です", view.Headline);
        Assert.Equal("！ 要対応 123456 — SftpWatcher", view.Title);
        Assert.True(view.NeedsLogin);
        Assert.True(view.Running);
        Assert.False(view.Stopping);

        var clock = StatusText.FormatClockTime(since.ToLocalTime(), Now.ToLocalTime());
        Assert.Equal(
            $"{clock} から入力待ちです (4 時間 20 分)。  新しい画像の取得は止まっていますので、[入力して再開] を押して画面の案内に従ってください。  サーバーの質問は「Verification code:」です。",
            view.NoticeLine);
        Assert.True(view.NoticeWarning);
        Assert.Equal("サーバー確認 4時間20分前", view.ScanClock);
        Assert.Contains($"ログインの入力待ち: {since.ToLocalTime():yyyy-MM-dd HH:mm:ss} から", view.Details);
        Assert.Contains("状態の補足: 認証の入力が必要です。", view.Details);

        // 時刻が分からなくても、入力待ちであることは出す。
        Assert.StartsWith("ログインの入力待ちです。  新しい画像の取得は止まっていますので、", Build(waiting).NoticeLine);

        // ほかの状態では、[入力して再開] を出さない。
        Assert.False(Build(Healthy()).NeedsLogin);
        var reconnect = Build(Healthy() with { State = WatcherState.ReconnectWait, Detail = "16 秒後に再接続します" });
        Assert.False(reconnect.NeedsLogin);
        Assert.Equal((StatusKind.Waiting, "◷"), (reconnect.Kind, reconnect.Mark));
    }

    [Fact]
    public void サーバーの案内は_接続の途中と_期限の知らせだけを_知らせの行に出す()
    {
        var approve = new ServerNotice("スマートフォンで承認してください\u0007", IsBanner: false, Now.AddSeconds(-5));
        var connecting = Build(Healthy() with { State = WatcherState.Connecting, ScanSucceededThisConnection = false }, Context() with { ServerNotice = approve });
        var time = StatusText.FormatClockTime(approve.ReceivedUtc.ToLocalTime(), Now.ToLocalTime());
        Assert.Equal($"サーバーからの案内 ({time}): スマートフォンで承認してください", connecting.NoticeLine);
        Assert.False(connecting.NoticeWarning);

        // ログインできた後は、知らせの行には出さない (詳細には残す)。
        var watching = Build(Healthy(), Context() with { ServerNotice = approve });
        Assert.Empty(watching.Notices);
        Assert.Contains("サーバーからの案内 [", watching.Details);

        // パスワードの期限の知らせは、ログインできた後も、注意の色で出しておく。
        var expiry = new ServerNotice("Warning: your password will expire in 3 days", IsBanner: false, Now.AddMinutes(-1));
        var warned = Build(Healthy(), Context() with { ServerNotice = expiry });
        Assert.Contains("your password will expire in 3 days", warned.NoticeLine);
        Assert.True(warned.NoticeWarning);

        // ログイン前の表示 (利用の注意など) は、詳細にだけ出す。
        var banner = new ServerNotice("Authorized use only.", IsBanner: true, Now);
        var withBanner = Build(Healthy() with { State = WatcherState.Connecting, ScanSucceededThisConnection = false }, Context() with { ServerNotice = banner });
        Assert.Empty(withBanner.Notices);
        Assert.Contains("サーバーの表示 (ログイン前の案内) [", withBanner.Details);
        Assert.Contains("Authorized use only.", withBanner.Details);
    }

    // ---------------------------------------------------------------- 手動の取り直し (押してから置き換わるまで 30 秒以上かかる)

    [Fact]
    public void 取り直しを指示した直後は_確認中であることを先頭に出す()
    {
        var pending = Build(Healthy(), Context() with { ManualRefetchPending = 3, ManualRefetchSinceUtc = Now.AddSeconds(-12) });
        Assert.Equal("取り直しを指示した 3 件は、サーバー側の書き込みが落ち着いてから取得します (指示してから 12 秒)。", pending.NoticeLine);
        Assert.False(pending.NoticeWarning);

        // 済んだら消える。止まっているときは出さない。
        Assert.Empty(Build(Healthy()).Notices);
        Assert.DoesNotContain(
            Build(Healthy() with { State = WatcherState.Stopped }, Context() with { ManualRefetchPending = 3 }).Notices,
            n => n.Contains("取り直しを指示した", StringComparison.Ordinal));

        // 「要確認」を開き直しても、確認中であることが分かる (一覧に何も無くても)。
        var list = StatusPresenter.BuildAttentionList([], [], Healthy(), Options, watching: true, refetchPending: 3)!;
        Assert.Equal("取り直しを指示した 3 件を、確認中です", list.Heading);
        Assert.Contains("サーバー側の書き込みが落ち着いたことを確かめてから (30 秒ほど)、取得して置き換えます。", list.Text);
        Assert.Null(list.RefetchButton);
    }

    [Fact]
    public void サーバー側の方が小さい版は_もう一度指示すると置き換わることを伝える()
    {
        // 1 回目: サーバー側の方が小さい。指示しても、いったん保留される。
        var smaller = new ChangedAfterCompletion("small.img", 29_495_296, At, 12_288_000, At.AddMinutes(1));
        var first = StatusPresenter.BuildAttentionList([], [smaller], Healthy(), Options, watching: true)!;
        Assert.Equal("変わった 1 件を取り直す", first.RefetchButton);
        Assert.Contains("サーバー側の方が小さい 1 枚は、書き込みの途中かもしれないので、今回は置き換えずに保留します", first.RefetchConfirm);
        Assert.Contains("もう一度「取り直す」を押してください。", first.RefetchConfirm);

        // 2 回目: 保留の理由が出ている (Core の文)。もう一度押すと、小さい版のまま置き換える。
        var held = smaller with { Note = "サーバー側のファイル (12,288,000 バイト) が、取得済みの版 (29,495,296 バイト) より小さくなっています。書き込みの途中かもしれないので、置き換えていません。それでも置き換えるときは、もう一度、取り直しを指示してください。" };
        var second = StatusPresenter.BuildAttentionList([], [held], Healthy(), Options, watching: true)!;
        Assert.Equal("保留した 1 件を、もう一度取り直す", second.RefetchButton);
        Assert.Contains("「もう一度、取り直しを指示してください」と出ている 1 件は、サーバー側の方が小さいので、置き換えずに保留しました", second.Text);
        Assert.Contains("もう一度「取り直す」を押すと、小さい版のまま置き換えます。", second.Text);
        Assert.Contains("前に「サーバー側の方が小さい」と保留した 1 枚は、今回の指示で、小さい版のまま置き換えます。", second.RefetchConfirm);
        Assert.DoesNotContain("今回は置き換えずに保留します", second.RefetchConfirm);
    }

    [Fact]
    public void 大きさと日時が元に戻ったものは_内容を確かめるまで残すと伝える()
    {
        var reverted = new ChangedAfterCompletion("back.img", 29_495_296, At, 29_495_296, At);
        var list = StatusPresenter.BuildAttentionList([], [reverted], Healthy(), Options, watching: true)!;
        Assert.Contains("back.img\r\n    大きさと更新日時は、取得時 (29,495,296 バイト・", list.List);
        Assert.Contains("と同じに戻っています。内容が同じかを確かめるまで、ここに残します", list.List);

        // 理由は「サーバー側で内容が変わった」を基本にする (書き込みの途中、と決め付けない。画像を作り直した場合もある)。
        Assert.StartsWith("取得した後で、サーバー側で内容が変わったファイルです (書き込みの途中を取得した、サーバー側で画像を作り直した、など)。", list.Text);
    }

    [Fact]
    public void 内容の確かめ直しの遅れを_詳細と知らせに出す()
    {
        var onTime = Build(Healthy());
        Assert.Contains("内容の確かめ直しの遅れ: なし", onTime.Details);

        // 少しの遅れは、詳細にだけ出す。
        var slight = Build(Healthy() with { ContentRecheckBacklog = 4, ContentRecheckOldestDelay = TimeSpan.FromSeconds(50), AuxiliaryChecksDeferred = 6 });
        Assert.Empty(slight.Notices);
        Assert.Contains("内容の確かめ直しの遅れ: 予定を過ぎて未確認 4 件 (最も遅れているもの 50 秒) / 直近の走査で後回しにした確認 6 件", slight.Details);

        // 2 分以上の遅れは知らせる。10 分以上は、注意の色で。
        var late = Build(Healthy() with { ContentRecheckBacklog = 40, ContentRecheckOldestDelay = TimeSpan.FromMinutes(3) });
        Assert.Equal("取得後の再確認が遅れている画像が 40 件あります (最長 3 分)。", late.NoticeLine);
        Assert.False(late.NoticeWarning);
        Assert.True(Build(Healthy() with { ContentRecheckBacklog = 400, ContentRecheckOldestDelay = TimeSpan.FromMinutes(12) }).NoticeWarning);

        // 一覧の取得が遅い原因を、判定できていない。
        var slow = Build(Healthy() with { ServerProfile = "サーバーの判定: 原因は判定できませんが、一覧の取得に時間がかかっています (往復時間か応答の回数を計測できない一覧の方式のため。…)" });
        Assert.Contains(slow.Notices, n => n.StartsWith("サーバー側のフォルダの一覧の取得に、時間がかかっています (原因は判定できていません)。", StringComparison.Ordinal));
    }

    [Fact]
    public void 確かめられていない画像があるときは_監視中だけで済ませず_件数を出す()
    {
        var view = Build(Healthy() with { UnverifiedCompletedLinks = 3, ContentRechecksAbandoned = 2 });
        Assert.Equal("要確認　画像 5 件 (監視中)", view.Headline);
        // 件数は右の「未確認」に出し、知らせの行は、どこを見て何をすればよいかと、内訳を出す。
        Assert.Equal("未確認 5", view.Attention);
        Assert.Equal(
            "取得後に変わったかどうかを確認できていない画像の数は、「未確認」を見てください (リンクの先を確かめ直せないもの 3 件、サーバー側の内容を読み直せなかったもの 2 件)。  "
            + StatusHelp.Unverified.Action,
            view.NoticeLine);
        Assert.True(view.NoticeWarning);

        // 要確認と両方あるとき。
        Assert.Equal(
            "要確認　画像 5 件 (監視中)",
            Build(Healthy() with { UnverifiedCompletedLinks = 3, Counts = Healthy().Counts with { NeedsAttention = 2 } }).Headline);
    }

    // ---------------------------------------------------------------- 説明書を読まない人が、1 人で使えるか

    [Fact]
    public void 対応が要る状態には_必ず_何が起きたかと_どうすればよいかを対で出す()
    {
        // 説明書の「困ったとき」と同じ文を使う一覧。どの状態にも、起きたことがある (起きたこととすることを一文にまとめたものは、
        // 「どうすればよいか」が空で、「何が起きたか」の文にすることも入っている。作者の方針 2026-11-27)。
        Assert.All(StatusHelp.All, entry =>
        {
            Assert.False(string.IsNullOrWhiteSpace(entry.Shown));
            Assert.False(string.IsNullOrWhiteSpace(entry.What));
        });

        // 対応が要る状態 (！) には、することが書いてあり、押すボタンか、開く場所が入っている。
        Assert.All(StatusHelp.All.Where(e => e.Shown.StartsWith("要対応", StringComparison.Ordinal)), entry =>
        {
            Assert.Contains("[", StatusHelp.Line(entry));
        });

        // 小窓の見出しと知らせ・説明書に、専門の言葉を出さない。
        string[] jargon = ["走査", "一覧取得", "SFTP", "pending", "journal", "キュー"];
        Assert.All(StatusHelp.All, entry => Assert.All(jargon, word =>
        {
            Assert.DoesNotContain(word, entry.Shown);
            Assert.DoesNotContain(word, entry.What);
            Assert.DoesNotContain(word, entry.Action);
        }));

        // 実際の状態の表示が、この一覧の文を使っている。
        var states = new (WatcherStatus Status, StatusContext Context, StatusHelpEntry Entry)[]
        {
            (Healthy() with { DiskSpaceLow = true }, Context(), StatusHelp.DiskFull),
            (Healthy() with { DirectoryState = RemoteDirectoryState.AccessDenied }, Context(), StatusHelp.AccessDenied),
            (Healthy() with { DirectoryState = RemoteDirectoryState.Failed }, Context(), StatusHelp.ListFailed),
            (Healthy() with { DirectoryState = RemoteDirectoryState.Missing, ScanSucceededThisConnection = false }, Context(), StatusHelp.FolderMissing),
            (Healthy() with { State = WatcherState.AuthenticationRequired }, Context(), StatusHelp.LoginRequired),
            (Healthy() with { State = WatcherState.Error, Detail = "保存先を使えません" }, Context(), StatusHelp.Stopped),
            (Healthy() with { State = WatcherState.ReconnectWait, Detail = "16 秒後に再接続します" }, Context(), StatusHelp.Reconnecting),
        };
        Assert.All(states, state =>
        {
            var view = Build(state.Status, state.Context);
            Assert.Equal(state.Entry.Shown, view.Headline);
            Assert.Contains(state.Entry.Action.Length > 0 ? state.Entry.Action : state.Entry.What, view.NoticeLine);
            Assert.All(jargon, word => Assert.DoesNotContain(word, view.Headline + view.NoticeLine + view.ScanClock + view.SaveClock));
        });
    }

    [Fact]
    public void 中を読めないフォルダがあれば_緑の監視中にせず_数と名前とすることを出し続ける()
    {
        // 一部の Run のフォルダが読めないと、その中のファイルは取得できない。ログの警告は 1 回だけなので、
        // 小窓が緑の「監視中」のままだと、誰も気付かない (codex2 m1)。
        var one = Build(Healthy() with { UnreadableFolders = 1, UnreadableFolderExample = "100006" });
        Assert.Equal(StatusKind.Waiting, one.Kind);
        Assert.Equal("待機　読めないフォルダ 1 個", one.Headline);
        Assert.Equal(string.Empty, one.CalmLine);
        Assert.Contains(one.Notices, n => n.StartsWith("サーバー側のフォルダ 1 個 (100006) の中を読めないため、その中のファイルを取得できていません。", StringComparison.Ordinal));
        Assert.Contains(StatusHelp.FoldersUnreadable.Action, one.NoticeLine);

        var many = Build(Healthy() with { UnreadableFolders = 1234, UnreadableFolderExample = "2026A/100006" });
        Assert.Equal("待機　読めないフォルダ 1,234 個", many.Headline);
        Assert.Contains(many.Notices, n => n.StartsWith("サーバー側のフォルダ 1,234 個 (2026A/100006 など) の中を", StringComparison.Ordinal));

        // 取得できるファイルが 1 件も無いときも、理由として先に言う。知らせの行も、「まだ 1 件もありません」ではなく、こちらを先頭に出す (codex2 m2 B)。
        var nothing = Build(Healthy() with { Counts = default(TrackerCounts), UnreadableFolders = 1, UnreadableFolderExample = "100001" });
        Assert.Equal((StatusKind.Waiting, "待機　読めないフォルダ 1 個"), (nothing.Kind, nothing.Headline));
        Assert.StartsWith("サーバー側のフォルダ 1 個 (100001) の中を読めないため", nothing.Notices[0], StringComparison.Ordinal);
        Assert.Contains("ほかに、", nothing.Notices[0], StringComparison.Ordinal);
        Assert.Single(nothing.Notices, n => n.StartsWith("サーバー側のフォルダ", StringComparison.Ordinal));
        Assert.DoesNotContain(nothing.Notices, n => n.Contains(StatusHelp.NothingYet.What, StringComparison.Ordinal));
        Assert.StartsWith("サーバー側のフォルダ 1 個 (100001)", nothing.NoticeLine, StringComparison.Ordinal);

        // 設定で対象外にしたリンクがあっても、読めないフォルダを先に言う。その中にファイルがあるかもしれないので、「ほかに、」とは言わない (codex2 m3 B)。
        var links = Build(Healthy() with { Counts = default(TrackerCounts), UnreadableFolders = 1, UnreadableFolderExample = "100001", SkippedSymlinks = 3 });
        Assert.Equal((StatusKind.Waiting, "待機　読めないフォルダ 1 個"), (links.Kind, links.Headline));
        Assert.StartsWith("サーバー側のフォルダ 1 個 (100001)", links.Notices[0], StringComparison.Ordinal);
        Assert.StartsWith("名前の合うシンボリックリンク 3 件は", links.Notices[1], StringComparison.Ordinal);
        Assert.DoesNotContain(links.Notices, n => n.Contains("ほかに、", StringComparison.Ordinal));

        // 人の操作が要るもの (転送待ちが増え続ける) は、見出しでも知らせの並びでも、こちらより先に出す。
        var behind = Build(Healthy() with { UnreadableFolders = 1, UnreadableFolderExample = "100006", Backlog = Behind() });
        Assert.Equal(StatusKind.Attention, behind.Kind);
        Assert.Equal(1, behind.Notices.ToList().FindIndex(n => n.StartsWith("サーバー側のフォルダ 1 個 (100006)", StringComparison.Ordinal)));

        // 溜まった分を取っている間 (自動で待つもの) より先に言う。知らせの並びも見出しと同じ。
        var catching = Build(Healthy() with { UnreadableFolders = 1, UnreadableFolderExample = "100006", Backlog = CatchingUp() });
        Assert.Equal((StatusKind.Waiting, "待機　読めないフォルダ 1 個"), (catching.Kind, catching.Headline));
        Assert.StartsWith("サーバー側のフォルダ 1 個 (100006)", catching.Notices[0], StringComparison.Ordinal);
        Assert.True(catching.Notices.Count >= 2, "溜まった分の知らせも続けて出す");

        // 読めるようになれば、元の緑に戻る。
        Assert.Equal(StatusKind.Watching, Build(Healthy() with { UnreadableFolders = 0 }).Kind);
        Assert.Contains(StatusHelp.FoldersUnreadable, StatusHelp.All);
    }

    [Fact]
    public void 中を読めないフォルダは_状態に合わせて_出すところと言い方を変える()
    {
        var unreadable = Healthy() with
        {
            UnreadableFolders = 2,
            UnreadableFolderExample = "100006",
            UnreadableFolderReasons = ["100006: 読む権限がありません (施設に確かめてください)", "100005: 中を読んでいる途中で、続けて接続が切れました (間を空けて読み直します)"],
        };

        // 再接続を待つ間も、最後に読み終えた走査の数で出す。接続が切れた知らせの、すぐ後に。
        var reconnect = Build(unreadable with { State = WatcherState.ReconnectWait, Detail = "応答がありません" });
        Assert.StartsWith("接続が切れています", reconnect.Notices[0], StringComparison.Ordinal);
        Assert.StartsWith("サーバー側のフォルダ 2 個 (100006 など) の中を読めないため", reconnect.Notices[1], StringComparison.Ordinal);

        // 接続中・止めている途中・パスワード待ちでは、出さない (前の監視の数を、いまのことのように見せない)。
        foreach (var state in new[] { WatcherState.Connecting, WatcherState.Stopping, WatcherState.AuthenticationRequired })
        {
            Assert.DoesNotContain(Build(unreadable with { State = state }).Notices, n => n.Contains("中を読め", StringComparison.Ordinal));
        }

        // 止めた後は、最後の確認の時点のこととして言う (止めている間は取得しないので、「自動で取得します」とは言わない)。
        foreach (var state in new[] { WatcherState.Stopped, WatcherState.Error })
        {
            var stopped = Build(unreadable with { State = state });
            Assert.Contains("最後の確認で、サーバー側のフォルダ 2 個 (100006 など) の中を読めませんでした。その中のファイルは、取得していません。", stopped.Notices);
            Assert.DoesNotContain(stopped.Notices, n => n.Contains("自動で取得します", StringComparison.Ordinal));
        }

        // [詳細・ログ] に、フォルダの名前と理由を出す (知らせの「[詳細・ログ] で…見てください」の行き先)。
        var details = Build(unreadable).Details;
        Assert.Contains("中を読めないサーバー側のフォルダ: 2 個\r\n  ・100006: 読む権限がありません (施設に確かめてください)\r\n  ・100005: 中を読んでいる途中で、続けて接続が切れました", details);

        // 理由を全部は出せないときは、どれの理由かを添える。
        Assert.Contains("中を読めないサーバー側のフォルダ: 9 個 (名前順で最後の 2 個の理由)", Build(unreadable with { UnreadableFolders = 9 }).Details);

        // 引き継ぎの文にも書く (その中の画像は、件数のどれにも入っていない)。
        Assert.Contains("中を読めないサーバー側のフォルダ: 2 個 (100006 など) (最後の確認の時点。その中の画像は、上の件数に入っていません。", StatusPresenter.Handover(unreadable, Context(), Now));
        Assert.DoesNotContain("中を読めない", StatusPresenter.Handover(Healthy(), Context(), Now));

        // 取得できるものが無く、リンクの先も読めないとき: 見出しも知らせの先頭も、読めないフォルダ。「ほかに、」とは言わない。
        var links = Build(unreadable with { Counts = default(TrackerCounts), UnresolvedSymlinks = 3 });
        Assert.Equal((StatusKind.Waiting, "待機　読めないフォルダ 2 個"), (links.Kind, links.Headline));
        Assert.StartsWith("サーバー側のフォルダ 2 個 (100006 など)", links.Notices[0], StringComparison.Ordinal);
        Assert.StartsWith("名前の合うシンボリックリンク 3 件は、リンクの先を読めない", links.Notices[1], StringComparison.Ordinal);
        Assert.DoesNotContain(links.Notices, n => n.Contains("ほかに、", StringComparison.Ordinal));
    }

    [Fact]
    public void 停止の確認は_中を読めないフォルダがあれば_残る画像が無いとは言わない()
    {
        // 中を読めないフォルダの中の画像は、一覧に載らないので、件数に入らない。小窓の黄色の見出しと食い違わないよう、フォルダを言う。
        var clean = Healthy() with { Counts = Healthy().Counts with { Stabilizing = 0, Queued = 0 }, UnreadableFolders = 1, UnreadableFolderExample = "100006" };
        var lines = StatusPresenter.BuildStopConfirmation(clean, Context(), exit: false).Text.Split("\r\n");
        Assert.Equal("転送中の画像はありません (すぐに止まります)。中を読めないフォルダ 1 個 (100006) の画像は、取得できていません (枚数は分かりません)。", lines[1]);

        var left = StatusPresenter.BuildStopConfirmation(clean with { Counts = clean.Counts with { Queued = 4 } }, Context(), exit: false).Text.Split("\r\n");
        Assert.Equal("転送中の画像はありません (すぐに止まります)。未取得 4 枚が、取得しないまま残ります。中を読めないフォルダ 1 個 (100006) の画像も、取得できていません (枚数は分かりません)。", left[1]);
    }

    [Fact]
    public void 順調なときは_置いておいて大丈夫と分かる一言と_2_つの時刻を出す()
    {
        var healthy = Build(Healthy());
        Assert.Equal("新着が無い間も「サーバー確認」の時刻が新しければ、正常に監視中です。", healthy.CalmLine);
        Assert.Equal("サーバー確認 6秒前", healthy.ScanClock);
        Assert.Equal("新着保存 18秒前", healthy.SaveClock);
        Assert.Empty(healthy.Notices);

        // 知らせがあるとき・要確認があるとき・止まっているときは、出さない (大丈夫とは言えない)。
        Assert.Equal(string.Empty, Build(Healthy() with { DiskSpaceLow = true }).CalmLine);
        Assert.Equal(string.Empty, Build(Healthy() with { Counts = Healthy().Counts with { NeedsAttention = 1 } }).CalmLine);
        Assert.Equal(string.Empty, Build(Healthy() with { UnverifiedCompletedLinks = 1 }).CalmLine);
        Assert.Equal(string.Empty, Build(Healthy() with { State = WatcherState.Stopped }).CalmLine);
        Assert.Equal(string.Empty, Build(Healthy() with { State = WatcherState.ReconnectWait, Detail = "x" }).CalmLine);
        Assert.Equal(string.Empty, Build(null).CalmLine);
    }

    // ---------------------------------------------------------------- 小窓の 3 行 (1 行目 = 行動、2 行目 = 画像の状態、3 行目 = 理由か次のボタン)

    [Fact]
    public void 画像の状態の行は_同じ画像を_2_回数えず_順調でないものがあれば件数で出す()
    {
        // 順調: 取得済と未取得だけ。
        Assert.Equal("取得済 12,485・未取得 2", Build(Healthy()).Counts);
        Assert.Equal("取得済 -・未取得 -", Build(null).Counts);

        // 照合待ち (保存先に前からあった画像) は、Core では未取得の側に入っている。未取得と照合待ちに、分けて出す。
        var verifying = Build(Healthy() with { Counts = Healthy().Counts with { Stabilizing = 0, Queued = 21, VerificationPending = 18 } });
        Assert.Equal("取得済 12,485・未取得 3・照合待ち 18", verifying.Counts);
        Assert.Equal(StatusKind.Watching, verifying.Kind);
        Assert.Equal(string.Empty, verifying.CalmLine);
        Assert.Contains(verifying.Notices, n => n.StartsWith("保存先にある画像は、サーバーと一致を確かめたものから「取得済」に数えます (照合待ち 18 件)。", StringComparison.Ordinal));

        // サーバー側で更新されて、まだ手元に反映していないもの。
        // 「サーバー側で更新」は 6 つ目の区分ではない (取得済み・未取得・差し替え待ちにまたがる印)。2 行目には足さない。
        var updated = Build(Healthy() with { UnresolvedChanges = 4, Counts = Healthy().Counts with { ChangedAfterCompletion = 3, Unpublished = 1 }, RefetchHeldForUser = 1 });
        Assert.Equal("取得済 12,485・未取得 2・差し替え待ち 1", updated.Counts);

        // 5 つの区分の合計が、追跡している画像の総数。
        var all = StatusPresenter.CountsOf(
            Healthy() with { Counts = default(TrackerCounts) with { Completed = 240, Queued = 21, VerificationPending = 18, NeedsAttention = 2, Unpublished = 1 } },
            Context());
        Assert.Equal((240, 1, 3, 18, 2), (all.Completed, all.Unpublished, all.NotFetched, all.Verifying, all.Failed));
        Assert.Equal(264, all.Total);
        Assert.Contains("照合待ち: 18 件", verifying.Details);
    }

    [Fact]
    public void 五つの区分は_Core_の値をそのまま使い_2_行目と見出しと右の件数と切り戻しの情報が同じ値になる()
    {
        // 転送待ち 20・転送中 1 のうち 18 が照合待ち。Core の区分: 取得済み 240 / 差し替え待ち 2 / 未取得 3 / 照合待ち 18 / 要確認 3。
        var counts = default(TrackerCounts) with
        {
            Completed = 240,
            Unpublished = 2,
            Queued = 20,
            Downloading = 1,
            VerificationPending = 18,
            NeedsAttention = 3,
            Tracked = 240 + 2 + 3 + 18 + 3,
        };
        Assert.Equal(3, counts.NotFetched);
        var status = Healthy() with { Counts = counts, RefetchHeldForUser = 2 };
        var view = Build(status);
        var n = StatusPresenter.CountsOf(status, Context());
        Assert.Equal((counts.Completed, counts.Unpublished, counts.NotFetched, counts.VerificationPending, counts.NeedsAttention),
            (n.Completed, n.Unpublished, n.NotFetched, n.Verifying, n.Failed));
        Assert.Equal(counts.Tracked, n.Total);

        Assert.Equal("取得済 240・未取得 3・照合待ち 18・差し替え待ち 2", view.Counts);
        Assert.Equal("古い版 2・要確認 3", view.Attention);
        Assert.Equal("要確認　古い版のまま 2 枚 (監視中)", view.Headline);
        var handover = StatusPresenter.Handover(status, Context(), Now);
        Assert.Contains("取得済 240 件 / まだ取得していない 3 件 / 照合待ち 18 件 / 差し替え待ち 2 件 / 要確認 3 件 (合計 266 件)", handover);
        Assert.DoesNotContain("合いません", view.Details);

        // 差し替え待ちが無いとき、見出しの数は右の「要確認」と同じ。
        var failedOnly = status with { Counts = counts with { Unpublished = 0, Tracked = counts.Tracked - 2 }, RefetchHeldForUser = 0 };
        var plain = Build(failedOnly);
        Assert.Equal("要確認　画像 3 件 (監視中)", plain.Headline);
        Assert.Equal("要確認 3", plain.Attention);
        Assert.Contains("(合計 264 件)", StatusPresenter.Handover(failedOnly, Context(), Now));

        // 内訳の合計が、Core の総数と合わない (数え方の誤り)。黙って出さずに、[詳細・ログ] に書く。
        var broken = Build(status with { Counts = counts with { Tracked = 300 } });
        Assert.Contains("内訳の合計 (266 件) が、追跡している総数 (300 件) と合いません", broken.Details);
    }

    [Fact]
    public void 停止処理中に終わりを待っている処理があれば_知らせの行の先頭と詳細に出す()
    {
        const string core = "打ち切った処理の終わりを待っています: 走査、転送 1 (転送用 1) (35 秒)。終わるまで、次の接続は始めず、「停止」の表示にもなりません。";
        var view = Build(Healthy() with { State = WatcherState.Stopping, UnfinishedNote = core, Counts = Healthy().Counts with { NeedsAttention = 1 } });
        Assert.Equal("前の処理が終わるまで、次の接続も「停止中」への切り替えもしません (35 秒待っています)。  長く続く場合は、保存先のドライブと回線を確認し、待っている処理を [詳細・ログ] で見てください。", view.NoticeLine);
        Assert.DoesNotContain("走査", view.NoticeLine);
        Assert.Contains("終わりを待っている処理: " + core, view.Details);
        Assert.StartsWith("停止処理中", view.Headline);
        Assert.Null(StatusPresenter.Build(Healthy() with { State = WatcherState.Stopped, UnfinishedNote = core }, Context(), Now).Notices.FirstOrDefault(n => n.Contains("前の処理", StringComparison.Ordinal)));
    }

    [Fact]
    public void 件数が少し前の値なら_件数の横にそう出す()
    {
        var view = Build(Healthy() with { CountsAreStale = true });
        Assert.Equal("取得済 12,485・未取得 2 (少し前の値)", view.Counts);
        Assert.Contains("件数: 少し前の値です", view.Details);
        Assert.Equal("取得済 12,485・未取得 2", Build(Healthy()).Counts);
    }

    [Fact]
    public void 転送の時間切れの繰り返しは_優先順位_1_の要対応にし_WinSCP_に戻す手順を案内する()
    {
        const string core = "転送が、サーバーの応答待ちの時間切れを 3 回続けて繰り返していて、その間 1 件も取得できていません (受信は進んでいます。回線が遅いと思われます)。";
        var status = Healthy() with { RepeatedTransferTimeouts = 3, RepeatedTransferTimeoutNote = core, Counts = Healthy().Counts with { NeedsAttention = 2 } };
        var view = Build(status);
        Assert.Equal((StatusKind.Attention, "要対応　転送の時間切れが続いています"), (view.Kind, view.Headline));
        Assert.Equal("サーバーの応答待ちで転送の時間切れが 3 回続き、1 枚も取得できていないので、回線が遅い可能性があります。  [詳細・ログ] を見て、続く場合は説明書の「WinSCP に戻す」の手順で切り替えてください。", view.NoticeLine);
        Assert.Contains("転送の時間切れ: " + core, view.Details);

        // 時間切れのたびに張り直すので、「再接続後の確認中」「接続中」「再接続待ち」に隠れない。
        Assert.Equal("要対応　転送の時間切れが続いています", Build(status with { ScanSucceededThisConnection = false }).Headline);
        Assert.Equal("要対応　転送の時間切れが続いています", Build(status with { State = WatcherState.Connecting }).Headline);
        Assert.Equal("要対応　転送の時間切れが続いています", Build(status with { State = WatcherState.ReconnectWait, Detail = "4 秒後に再接続します" }).Headline);
        Assert.Contains(StatusHelp.RepeatedTimeout, StatusHelp.All);
    }

    [Fact]
    public void 保存先への書き込みが進んでいないことは_知らせの行に専門の言葉を使わずに出す()
    {
        const string core = "保存先の処理が進んでいません: 「完成名への改名と記録」が 300 秒進んでいません (転送用 1、det_000001.img)。保存先のドライブや共有を確かめてください。";
        var view = Build(Healthy() with { LocalStallNote = core });
        Assert.Equal("保存先への書き込みが、しばらく進んでいません (5 分)。  " + StatusHelp.LocalStalled.Action, view.NoticeLine);
        Assert.Equal((StatusKind.Attention, "要対応　保存先の処理が進んでいません"), (view.Kind, view.Headline));
        Assert.True(view.NoticeWarning);
        Assert.Contains(core, view.Details);
    }

    [Fact]
    public void 接続のまとめ方と_実際に同時に転送する数と_転送の応答待ちを詳細に出す()
    {
        var options = Options with { TransferConcurrency = 4 };
        const string throttle = "回線が遅く、受信が進んでいるのに転送が時間切れを繰り返したので、同時に転送する数を 4 件から 1 件に抑えています (時間切れの段階: 受信の途中)。この監視の間は、このまま続けます。";
        var status = Healthy() with
        {
            ConnectionCount = 1,
            SharedConnection = true,
            EffectiveTransferConcurrency = 1,
            TransferOperationTimeout = TimeSpan.FromSeconds(120),
            TransferThrottleNote = throttle,
            Adjustments = [throttle],
        };
        var view = Build(status, Context(options) with { SingleTransferOnly = true });
        Assert.Contains("接続: 1 本 (設定: 自動) / 監視と転送を 1 本の接続で行っています", view.Details);
        Assert.Contains("同時に転送する数: 1 件 (設定では 4 件) / 転送の応答待ち: 120 秒 (設定では 60 秒)", view.Details);
        Assert.Contains("転送の控え: " + throttle, view.Details);

        // 小窓には「1 件に控えています」を 1 回だけ (自動の調整として、同じことを重ねない)。
        Assert.Single(view.Notices, n => n.Contains("1 件", StringComparison.Ordinal) && n.Contains("控え", StringComparison.Ordinal) || n.Contains("抑えています", StringComparison.Ordinal));
    }

    // ---- 一覧が遅いサーバーで、新しい画像を早く見つける仕組み

    private const string PredictionText = "一覧に 14 秒かかる (直近 3 回の中央値。閾値 2.5 秒) ので、名前の予測 (det_ + 6 桁の番号 + .img) で新しい画像を探しています。全体の一覧は 60 秒ごとに続け、直近に取得した画像は 5 秒ごとに確かめ直します";
    private const string ProbeText = "名前だけの一覧: このサーバーではコマンドを使えません (find: 拒否されました)。名前の予測だけを使います";

    private static WatcherStatus Fast(FastDiscoveryMode mode, string text) => Healthy() with
    {
        FastDiscovery = new FastDiscoveryStatus(mode, text, ProbeText),
        Adjustments = mode is FastDiscoveryMode.Prediction or FastDiscoveryMode.NameListing ? [text] : [],
        ServerProfile = "サーバーの判定: 原因は判定できませんが、一覧の取得に時間がかかっています (1 万件の一覧 14 秒)",
    };

    [Theory]
    [InlineData(FastDiscoveryMode.Prediction)]
    [InlineData(FastDiscoveryMode.NameListing)]
    public void 名前で先に探している間は_知らせの行に平易な1文を色を付けずに出し_数字と理由は詳細に出す(FastDiscoveryMode mode)
    {
        var view = Build(Fast(mode, PredictionText));
        Assert.Equal("フォルダの確認に時間がかかるため、ファイル名で新しい画像を自動で先に探しています。", view.NoticeLine);
        Assert.False(view.NoticeWarning);
        Assert.Equal((StatusKind.Watching, "監視中"), (view.Kind, view.Headline));

        // Core の文は、小窓の知らせには重ねない (「自動の調整」にも出さない)。サーバーの判定の「時間がかかっています」も重ねない。
        Assert.Single(view.Notices);
        Assert.DoesNotContain(view.Notices, n => n.Contains("名前の予測 (", StringComparison.Ordinal) || n.Contains("自動の調整", StringComparison.Ordinal));

        // [詳細・ログ] には、Core の文と、名前だけの一覧を試した結果をそのまま。
        Assert.Contains(PredictionText, view.Details);
        Assert.Contains("名前だけの一覧を試した結果: " + ProbeText, view.Details);
        Assert.Contains("早く見つける仕組み: " + (mode == FastDiscoveryMode.Prediction ? "名前の予測" : "名前だけの一覧 (サーバーのコマンド)") + " (設定: 名前の予測 使う・名前だけの一覧 使う) — ", view.Details);
    }

    [Fact]
    public void 一覧が遅いのに早く見つける手段が使えないときは_かかっている秒数を注意の色で出す()
    {
        const string text = "一覧に 14 秒かかっています (直近 3 回の中央値) が、名前の予測が当たらないので、全体の一覧をふつうの間隔で続けています";
        var view = Build(Fast(FastDiscoveryMode.SlowWithoutShortcut, text));
        Assert.Equal("サーバーのフォルダの確認に 14 秒かかっているため、新しい画像の発見が遅れることがあります。  " + StatusHelp.SlowListing.Action, view.NoticeLine);
        Assert.True(view.NoticeWarning);
        Assert.Single(view.Notices);
        Assert.Contains("早く見つける仕組み: 一覧が遅いが、早く見つける手段を使えていない", view.Details);
        Assert.Contains(text, view.Details);

        // 小数の秒・1 分を超えるとき・文から読めないとき (直近の一覧の時間)。
        Assert.Contains("確認に 3 秒かかって", Build(Fast(FastDiscoveryMode.SlowWithoutShortcut, "一覧に 2.5 秒かかっています (直近 3 回の中央値) が、…")).NoticeLine);
        Assert.Contains("確認に 2 分かかって", Build(Fast(FastDiscoveryMode.SlowWithoutShortcut, "一覧に 150 秒かかっています (直近 3 回の中央値) が、…")).NoticeLine);
        Assert.Contains("確認に 9 秒かかって", Build(Fast(FastDiscoveryMode.SlowWithoutShortcut, "形の違う文") with { LastScanDuration = TimeSpan.FromSeconds(9.2) }).NoticeLine);

        // 使っていない・監視中でない (再接続待ちなど) ときは出さない。
        Assert.DoesNotContain(Build(Healthy() with { FastDiscovery = new FastDiscoveryStatus(FastDiscoveryMode.Off, null, null) }).Notices, n => n.Contains("フォルダの確認に", StringComparison.Ordinal));
        Assert.DoesNotContain(Build(Fast(FastDiscoveryMode.SlowWithoutShortcut, text) with { State = WatcherState.ReconnectWait, Detail = "4 秒後に再接続します" }).Notices, n => n.Contains("フォルダの確認に", StringComparison.Ordinal));
        Assert.Contains(StatusHelp.SlowListing, StatusHelp.All);
        Assert.Contains(StatusHelp.FastDiscovery, StatusHelp.All);
    }

    [Fact]
    public void 早く見つける仕組みを設定で止めているときは_詳細にそのことを出す()
    {
        var options = Options with { PredictNamesWhenListingSlow = false, NameOnlyListingWhenSlow = false };
        var view = Build(Fast(FastDiscoveryMode.SlowWithoutShortcut, "一覧に 14 秒かかっています (直近 3 回の中央値) が、名前の予測を止める設定になっているので、…"), Context(options));
        Assert.Contains("(設定: 名前の予測 使わない・名前だけの一覧 使わない)", view.Details);
        Assert.True(view.NoticeWarning);
    }

    /// <summary>小窓・確認の画面・説明書の表に出さない、専門の言葉。</summary>
    private static readonly string[] Jargon =
    [
        "走査", "一覧取得", "SFTP", "pending", "journal", "ジャーナル", "キュー", "スキャン", "ハッシュ", "SHA", "排他", "完成名",
        "タイムアウト", "リトライ", "セッション", "プロトコル", "keyboard-interactive", "Exception", "例外", "スレッド", "ロック",
    ];

    /// <summary>
    /// 替えた前の言い方 (2026-12-05 ボタン [この Run を再開] → [監視を再開]。監視 1 回ぶんの意味の「Run」→「監視」(0.3.6))。
    /// 同じ文で、残っていないかも確かめる (実験の Run (フォルダ) の意味の「Run」は、残してよい)。
    /// </summary>
    private static readonly string[] RetiredButtonNames = ["この Run を再開", "前回の Run", "この Run", "新しい Run として", "止めた Run"];

    [Fact]
    public void 小窓と確認の画面と状態の一覧の文に_専門の言葉を出さない()
    {
        var texts = new List<(string Where, string Text)>();
        foreach (var entry in StatusHelp.All)
        {
            texts.Add(($"StatusHelp {entry.Shown}", entry.Shown + "\n" + entry.What + "\n" + entry.Action));
        }

        var counts = Healthy().Counts;
        var statuses = new (string Name, WatcherStatus? Status, StatusContext Context)[]
        {
            ("未開始", null, Context()),
            ("監視中", Healthy(), Context()),
            ("接続中", Healthy() with { State = WatcherState.Connecting, ScanSucceededThisConnection = false }, Context()),
            ("再接続待ち", Healthy() with { State = WatcherState.ReconnectWait, Detail = "16 秒後に再接続します" }, Context()),
            ("停止処理中", Healthy() with { State = WatcherState.Stopping, Counts = counts with { Downloading = 1 }, UnfinishedNote = "打ち切った処理の終わりを待っています: 走査 (35 秒)。" }, Context()),
            ("停止", Healthy() with { State = WatcherState.Stopped }, Context() with { StoppedReason = "利用者が停止" }),
            ("エラー", Healthy() with { State = WatcherState.Error, Detail = "x" }, Context()),
            ("入力待ち", Healthy() with { State = WatcherState.AuthenticationRequired }, Context() with { LoginWaitSinceUtc = Now.AddMinutes(-5) }),
            ("保存先の待機", Healthy() with { State = WatcherState.DestinationUnavailable }, Context() with { DestinationUnwritable = "保存先 E:\\data に書けません" }),
            ("容量", Healthy() with { DiskSpaceLow = true }, Context()),
            ("権限", Healthy() with { DirectoryState = RemoteDirectoryState.AccessDenied }, Context()),
            ("フォルダ無し", Healthy() with { DirectoryState = RemoteDirectoryState.Missing, ScanSucceededThisConnection = false }, Context()),
            ("読めない", Healthy() with { DirectoryState = RemoteDirectoryState.Failed }, Context()),
            ("対象なし", Healthy() with { Counts = default }, Context()),
            ("リンク", Healthy() with { Counts = default, SkippedSymlinks = 3 }, Context()),
            ("増え続けている", Healthy() with { Backlog = Behind() }, Context()),
            ("増え続けている (控え)", Healthy() with { Backlog = Behind(TransferAdviceKind.Throttled) }, Context() with { SingleTransferOnly = true }),
            ("増え続けている (1 本)", Healthy() with { Backlog = Behind(TransferAdviceKind.SharedConnection), SharedConnection = true }, Context()),
            ("増え続けている (保存なし)", Healthy() with { Backlog = Behind(TransferAdviceKind.NothingSaved) }, Context()),
            ("追い付き中", Healthy() with { Backlog = CatchingUp() }, Context()),
            ("追い付き中 (新しいもの優先)", Healthy() with { Backlog = CatchingUp() }, Context(Options with { TransferOrder = TransferOrder.NewestFirst })),
            ("転送待ちあり", Healthy() with { Backlog = CatchingUp() with { State = TransferBacklogState.Waiting } }, Context()),
            ("時間切れの繰り返し", Healthy() with { RepeatedTransferTimeouts = 2, RepeatedTransferTimeoutNote = "転送が時間切れ" }, Context()),
            ("保存先の停滞", Healthy() with { LocalStallNote = "保存先の処理が進んでいません: 「完成名への改名と記録」が 300 秒進んでいません" }, Context()),
            ("走査が古い", Healthy() with { LastSuccessfulScanUtc = Now.AddMinutes(-3) }, Context()),
            ("走査が止まった", Healthy() with { LastSuccessfulScanUtc = Now.AddMinutes(-30) }, Context()),
            ("通信が進まない", Healthy(), Context() with { TransferStalled = (StatusPresenter.PlainStage(ActivityStage.Listing), TimeSpan.FromMinutes(3)) }),
            ("少し前の値", Healthy() with { CountsAreStale = true }, Context()),
            ("要確認", Healthy() with { Counts = counts with { NeedsAttention = 2, Unpublished = 1, VerificationPending = 1, Queued = 2 }, RefetchHeldForUser = 1, UnverifiedCompletedLinks = 1, ContentRechecksAbandoned = 1 }, Context()),
            ("取り直し", Healthy() with { Counts = counts with { ChangedAfterCompletion = 2 }, AutoRefetchInProgress = 2, AutoRefetched = 3, AutoRefetchHeldForSpace = 1 }, Context()),
            ("取り直しを止めた", Healthy() with { Counts = counts with { ChangedAfterCompletion = 2 }, AutoRefetchSuspended = true, AutoRefetchSuspendReason = "一度に 50 件が変わりました" }, Context()),
            ("履歴に書けない", Healthy() with { ChangeRecordFailures = 1 }, Context()),
            ("確かめ直しの遅れ", Healthy() with { ContentRecheckBacklog = 3, ContentRecheckOldestDelay = TimeSpan.FromMinutes(12), ContentRechecksDropped = 2 }, Context()),
            ("控え", Healthy(), Context() with { SingleTransferOnly = true, Corrections = 2, ManualRefetchPending = 1 }),
            ("名前で先に探す", Fast(FastDiscoveryMode.Prediction, PredictionText), Context()),
            ("名前だけの一覧", Fast(FastDiscoveryMode.NameListing, "一覧に 14 秒かかる ので、サーバーで名前だけの一覧 (find、0.3 秒) を取り、新しい名前だけを問い合わせています。SFTP の READDIR は 60 秒ごと"), Context()),
            ("一覧が遅い", Fast(FastDiscoveryMode.SlowWithoutShortcut, "一覧に 14 秒かかっています (直近 3 回の中央値) が、SFTP の READDIR が遅い"), Context()),
        };
        foreach (var (name, status, context) in statuses)
        {
            var view = StatusPresenter.Build(status, context, Now);
            texts.Add(($"小窓 ({name})", string.Join("\n", new[] { view.Title, view.Headline, view.Counts, view.Attention, view.ScanClock, view.SaveClock, view.Latest, view.LatestNote ?? string.Empty, view.CalmLine }.Concat(view.Notices))));
            foreach (var exit in new[] { false, true })
            {
                var stop = StatusPresenter.BuildStopConfirmation(status, context, exit);
                texts.Add(($"停止の確認 ({name}, exit={exit})", string.Join("\n", stop.Heading, stop.Text, stop.Footnote, stop.StopButton)));
            }
        }

        ChangedAfterCompletion[] changed = [Changed("a.img"), Changed("b.img") with { AutoRefetchGivenUp = true }, Changed("c.img") with { Note = "サーバー側の版の方が小さいので、置き換えていません。" }, Changed("w.img") with { Withdrawn = true, Note = "ほかのソフトが w.img を開いていたので、入れ替えていません。閉じてから [取り直す] を押してください。" }];
        var attentionStatus = Healthy() with { RefetchHeldForUser = 1, RefetchAttention = ["h.img: h.img を新しい版に入れ替えましたが、入れ替えの直前に保存された版を退避しました。"], UnverifiedCompletedLinks = 1, Counts = counts with { Unpublished = 1, NeedsAttention = 1 } };
        foreach (var options in new[] { Options, Options with { AutoRefetchChanged = false } })
        {
            foreach (var watching in new[] { true, false })
            {
                var list = StatusPresenter.BuildAttentionList([("bad.img", "転送に 5 回失敗しました。")], changed, attentionStatus, options, watching, refetchPending: 1)!;
                texts.Add(($"要確認の一覧 (watching={watching})", string.Join("\n", list.Heading, list.Text, list.List, list.RefetchButton ?? string.Empty, list.RefetchConfirm)));
            }
        }

        var found = texts
            .SelectMany(t => Jargon.Concat(RetiredButtonNames).Where(word => t.Text.Contains(word, StringComparison.Ordinal)).Select(word => $"{t.Where}: 「{word}」"))
            .ToList();
        Assert.True(found.Count == 0, string.Join("\n", found));
    }

    [Fact]
    public void 状態の一覧を説明書の表にする()
    {
        var table = StatusHelp.MarkdownTable();
        Assert.Equal(StatusHelp.All.Count + 2, table.TrimEnd().Split('\n').Length);
        Assert.Contains("| 1. 人が来るまで、取得が進まない | 要対応 転送の時間切れが続いています |", table);
        Assert.Contains("| 1. 人が来るまで、取得が進まない | 要対応 保存先に書き込めません |", table);

        // 開発用: 環境変数で書き出す先を指定したときだけ、ファイルに書く (説明書へ写す)。
        if (Environment.GetEnvironmentVariable("SFTPWATCHER_STATUSHELP_OUT") is { Length: > 0 } path)
        {
            File.WriteAllText(path, table);
        }
    }

    [Fact]
    public void 最後の走査が古いときは_緑の監視中にしない()
    {
        // 点検で見つかった再現: 取得が止まっていても、緑の「監視中」と「このまま置いておいて大丈夫です」が出ていた。
        var s = Healthy() with
        {
            LastSuccessfulScanUtc = Now.AddMinutes(-30),
            LastNewArrivalSavedUtc = Now.AddMinutes(-30),
            CountsAreStale = true,
            LocalStallNote = "保存先の処理が進んでいません: 「保存先への書き込み」が 1800 秒進んでいません (転送用 1、det_000001.img)。保存先のドライブや共有を確かめてください。",
        };
        var v = StatusPresenter.Build(s, Context(), Now);
        Assert.NotEqual(StatusKind.Watching, v.Kind);
        Assert.Empty(v.CalmLine);
        Assert.Contains(v.Notices, n => n.StartsWith("保存先への書き込みが、しばらく進んでいません", StringComparison.Ordinal));
        Assert.Contains(v.Notices, n => n.StartsWith("サーバーのフォルダが 10 分以上確認できず (30 分。最後の確認は ", StringComparison.Ordinal));
        Assert.Contains("(少し前の値)", v.Counts);

        // 保存先の知らせが無くても、走査が 30 分前なら要対応。
        var stopped = StatusPresenter.Build(Healthy() with { LastSuccessfulScanUtc = Now.AddMinutes(-30) }, Context(), Now);
        Assert.Equal((StatusKind.Attention, "要対応　最後のサーバー確認から 30 分"), (stopped.Kind, stopped.Headline));
        Assert.Contains("「WinSCP に戻す」", stopped.NoticeLine);
        Assert.Empty(stopped.CalmLine);
    }

    [Theory]
    [InlineData(14, StatusKind.Watching, "監視中")]
    [InlineData(60, StatusKind.Waiting, "待機　最後のサーバー確認から 1 分")]
    [InlineData(11 * 60, StatusKind.Attention, "要対応　最後のサーバー確認から 11 分")]
    public void 監視の間隔が_5_秒のときの_最後の走査からの経過と表示(int seconds, StatusKind kind, string headline)
    {
        var view = Build(Healthy() with { LastSuccessfulScanUtc = Now.AddSeconds(-seconds), LastNewArrivalSavedUtc = Now.AddSeconds(-seconds) }, Context(Options with { ScanInterval = TimeSpan.FromSeconds(5) }));
        Assert.Equal((kind, headline), (view.Kind, view.Headline));
        Assert.Equal(kind == StatusKind.Watching, view.CalmLine.Length > 0);
    }

    [Fact]
    public void 走査が古い歯止めは_直前の走査時間と間隔を見込み_接続中と再接続待ちと最初の走査の前は対象外()
    {
        // 1 回の走査に 2 分かかるサーバー: 間隔 5 秒 × 3 + 120 秒 = 135 秒までは緑のまま。
        var slow = Healthy() with { LastScanDuration = TimeSpan.FromSeconds(120), LastSuccessfulScanUtc = Now.AddSeconds(-130) };
        Assert.Equal(StatusKind.Watching, Build(slow).Kind);
        Assert.Equal(StatusKind.Waiting, Build(slow with { LastSuccessfulScanUtc = Now.AddSeconds(-140) }).Kind);

        var old = Now.AddMinutes(-30);
        Assert.Equal("接続中", Build(Healthy() with { State = WatcherState.Connecting, LastSuccessfulScanUtc = old }).Headline);
        Assert.Equal("再接続待ち", Build(Healthy() with { State = WatcherState.ReconnectWait, Detail = "x", LastSuccessfulScanUtc = old }).Headline);
        Assert.StartsWith("初回の確認中", Build(Healthy() with { LastSuccessfulScanUtc = null, ScanSucceededThisConnection = false }).Headline);

        // フォルダが現れるのを待っている間は、何時間でも待ってよい (要対応にしない)。
        Assert.Equal(StatusHelp.FolderMissing.Shown, Build(Healthy() with { DirectoryState = RemoteDirectoryState.Missing, LastSuccessfulScanUtc = old }).Headline);

        // 読めない状態のやり直しが 10 分を超えたら、要対応にする。
        Assert.Equal(StatusKind.Attention, Build(Healthy() with { DirectoryState = RemoteDirectoryState.Failed, LastSuccessfulScanUtc = old }).Kind);
    }

    [Fact]
    public void 転送を控えている間は_同時転送数を上げる対処を出さない()
    {
        var behind = Healthy() with { LongestLiveQueueWait = TimeSpan.FromMinutes(5), Backlog = Behind(TransferAdviceKind.Throttled) };
        var slow = Build(behind, Context(Options with { TransferConcurrency = 4 }) with { SingleTransferOnly = true });
        Assert.Contains(slow.Notices, n => n.StartsWith(TransferAdvice.RisingText, StringComparison.Ordinal)
            && n.Contains("転送の時間切れが続いたため同時転送を 1 件に抑えており、設定を上げても増えません。", StringComparison.Ordinal)
            && n.EndsWith("続く場合は、施設の LAN から接続するか、説明書の「WinSCP に戻す」を見て切り替えてください。", StringComparison.Ordinal));
        Assert.DoesNotContain(slow.Notices, n => n.Contains("に上げると", StringComparison.Ordinal));
        Assert.Contains(slow.Notices, n => n == StatusHelp.SingleTransfer.What);
    }

    [Fact]
    public void 一行目は_優先順位の高いものを出す()
    {
        // 1. 人が来るまで進まない: 履歴に書けない (取り直しを保留している)。
        var unrecorded = Build(Healthy() with { ChangeRecordFailures = 2, Counts = Healthy().Counts with { NeedsAttention = 1 } });
        Assert.Equal((StatusKind.Attention, "要対応　履歴に記録できません"), (unrecorded.Kind, unrecorded.Headline));
        Assert.Contains(unrecorded.Notices, n => n.Contains("[保存先を開く] で保存先のドライブの空きと書き込めるかを確認してください", StringComparison.Ordinal));

        // 1. 保存先に書けない (Core の値が来たら、ここへつなぐ)。
        var unwritable = Build(Healthy(), Context() with { DestinationUnwritable = "ドライブが見つかりません" });
        Assert.Equal((StatusKind.Attention, "要対応　保存先に書き込めません"), (unwritable.Kind, unwritable.Headline));
        Assert.StartsWith("保存先に書き込めないので、取得を待っています。  元の保存先に書き込めるようになると、自動で取得を再開します。", unwritable.NoticeLine);
        Assert.EndsWith("理由: ドライブが見つかりません。", unwritable.NoticeLine);

        // 2. 画像に確認が要る: 取得は続いているが、緑の「監視中」にはしない。
        var attention = Build(Healthy() with { Counts = Healthy().Counts with { NeedsAttention = 3 } });
        Assert.Equal((StatusKind.Attention, "！"), (attention.Kind, attention.Mark));
        Assert.EndsWith("(監視中)", attention.Headline);

        // 3. 自動で待っている: 通信が進んでいない (Core の値が来たら、ここへつなぐ)。
        var stalled = Build(Healthy(), Context() with { TransferStalled = ("画像の転送", TimeSpan.FromSeconds(95)) });
        Assert.Equal((StatusKind.Waiting, "待機　通信が進んでいません"), (stalled.Kind, stalled.Headline));
        Assert.StartsWith("画像の転送が 1 分進んでいません。", stalled.NoticeLine);

        // 4. 順調。転送を 1 件に控えている・入れ替えた画像がある、は知らせるだけ (色は変えない)。
        var calm = Build(Healthy(), Context() with { SingleTransferOnly = true, Corrections = 2 });
        Assert.Equal((StatusKind.Watching, "監視中"), (calm.Kind, calm.Headline));
        Assert.Contains(calm.Notices, n => n.StartsWith("取得後にサーバー側で更新された画像 2 枚を新しい版に入れ替え、古い版は退避フォルダに保存しました。", StringComparison.Ordinal));
        Assert.Contains(calm.Notices, n => n.StartsWith("転送の時間切れが続いたため同時転送を 1 件に抑えています", StringComparison.Ordinal));
        Assert.False(calm.NoticeWarning);
    }

    [Fact]
    public void 状態と対処の一覧は_小窓に出る見出しを_すべて含む()
    {
        var shown = StatusHelp.All.Select(e => e.Shown).ToList();
        Assert.Equal(shown.Count, shown.Distinct().Count() + 1);   // 「監視は止まっています」だけは、理由 (ログイン / そのほか) で 2 行ある

        // 実際の状態の見出しが、一覧にある (件数の入る見出しは、n に置き換えて見比べる)。
        var states = new[]
        {
            Build(Healthy()),
            Build(Healthy() with { State = WatcherState.Connecting, ScanSucceededThisConnection = false }),
            Build(Healthy() with { State = WatcherState.Stopping, Counts = Healthy().Counts with { Downloading = 0 } }),
            Build(Healthy() with { State = WatcherState.ReconnectWait, Detail = "x" }),
            Build(Healthy() with { State = WatcherState.AuthenticationRequired }),
            Build(Healthy() with { State = WatcherState.Error, Detail = "x" }),
            Build(Healthy() with { DiskSpaceLow = true }),
            Build(Healthy() with { DirectoryState = RemoteDirectoryState.AccessDenied }),
            Build(Healthy() with { DirectoryState = RemoteDirectoryState.Missing, ScanSucceededThisConnection = false }),
            Build(Healthy() with { DirectoryState = RemoteDirectoryState.Failed }),
            Build(Healthy() with { Counts = default }),
            Build(Healthy() with { Counts = default, SkippedSymlinks = 9 }),
            Build(Healthy() with { Counts = default, UnresolvedSymlinks = 9 }),
            Build(Healthy() with { Counts = Healthy().Counts with { NeedsAttention = 9 } }),
            Build(Healthy() with { UnverifiedCompletedLinks = 9 }),
            Build(Healthy() with { ChangeRecordFailures = 9 }),
            Build(Healthy() with { Backlog = Behind() }),
            Build(Healthy() with { Backlog = CatchingUp() }),
            Build(Healthy() with { Backlog = CatchingUp() }, Context(Options with { TransferOrder = TransferOrder.NewestFirst })),
            Build(Healthy() with { Backlog = CatchingUp() with { State = TransferBacklogState.Waiting } }),
            Build(Healthy(), Context() with { DestinationUnwritable = "x" }),
            Build(Healthy(), Context() with { TransferStalled = ("x", TimeSpan.FromMinutes(2)) }),
            Build(Healthy() with { State = WatcherState.Error, Detail = "x" }, Context() with { DestinationOwnedBy = "u@h:22:/x" }),
            Build(Healthy() with { State = WatcherState.DestinationUnavailable }),
            Build(Healthy() with { RepeatedTransferTimeoutNote = "x" }),
            Build(Healthy() with { LocalStallNote = "x" }),
            Build(Healthy() with { LastSuccessfulScanUtc = Now.AddMinutes(-3) }),
            Build(Healthy() with { LastSuccessfulScanUtc = Now.AddMinutes(-30) }),
        };
        Assert.All(states, view => Assert.Contains(System.Text.RegularExpressions.Regex.Replace(view.Headline, @"[\d,]+ (件|分)", "n $1"), shown));
    }
}
