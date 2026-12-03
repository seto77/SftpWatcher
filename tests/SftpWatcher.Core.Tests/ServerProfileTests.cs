using Microsoft.Extensions.Time.Testing;
using SftpWatcher.Core;
using SftpWatcher.Core.Sftp;

namespace SftpWatcher.Core.Tests;

/// <summary>一覧取得の計測からのサーバーの判定 (純粋な計算) と、その知らせ方。</summary>
public sealed class ServerProfileTests : IDisposable
{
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

    /// <summary>応答 1 回あたり perResponse 件で entries 件を返した一覧 (最後の応答は端数)。</summary>
    internal static ListingMeasurement Listing(int entries, int perResponse, double totalSeconds, double? openMs = null, bool pipelined = true)
    {
        var responses = (int)Math.Ceiling(entries / (double)perResponse);
        var last = entries - ((responses - 1) * perResponse);
        return new ListingMeasurement
        {
            Responses = responses,
            Entries = entries,
            LastResponseEntries = last,
            OpenRoundTrip = openMs is { } ms ? TimeSpan.FromMilliseconds(ms) : null,
            FirstResponse = TimeSpan.FromMilliseconds(10),
            Total = TimeSpan.FromSeconds(totalSeconds),
            Pipelined = pipelined,
            Depth = pipelined ? 16 : 1,
        };
    }

    private static TimeSpan Ms(double value) => TimeSpan.FromMilliseconds(value);

    [Fact]
    public void 通常のサーバーは通常と判定し_1行の文にする()
    {
        var profile = ServerProfile.Classify(Listing(10000, 100, 0.4), Ms(5));
        Assert.Equal(ServerProfileKind.Normal, profile.Kind);
        Assert.False(profile.SlowListing || profile.SmallBatches || profile.LongRoundTrip);
        Assert.Equal("サーバーの判定: 通常 (1 万件の一覧 0.4 秒、1 応答 100 件、往復 5 ms、リンク 0 件)", profile.Describe());
    }

    [Fact]
    public void 一応答あたりの平均は_最後の端数を除いて数える()
    {
        // 100 件ずつ 3 回と、端数 1 件。端数を入れると 75.25 件になってしまう。
        Assert.Equal(100, Listing(301, 100, 1).AverageEntriesPerResponse);
        Assert.Equal(7, new ListingMeasurement { Responses = 1, Entries = 7, LastResponseEntries = 7 }.AverageEntriesPerResponse);
        Assert.Equal(0, new ListingMeasurement { Responses = 0, Entries = 500 }.AverageEntriesPerResponse);
    }

    [Theory]
    [InlineData(10, 3, true)] // 平均ちょうど 10 件、データ応答 3 回
    [InlineData(11, 3, false)] // 平均が 10 件を超える
    [InlineData(10, 2, false)] // 応答が 3 回に満たない (たまたま小さいフォルダ)
    [InlineData(1, 500, true)]
    public void 少しずつしか返さないサーバーの境目(int perResponse, int responses, bool expected)
    {
        var listing = Listing(perResponse * responses, perResponse, 0.01);
        Assert.Equal(responses, listing.Responses);
        var profile = ServerProfile.Classify(listing, Ms(1));
        Assert.Equal(expected, profile.SmallBatches);
        Assert.Equal(expected, profile.Kind == ServerProfileKind.SmallBatches);
    }

    [Theory]
    [InlineData(10000, 10.0, 30.0, true)] // 1 件 1 ms ちょうど、往復で説明できるのは 100 回 × 30 ms = 3 割ちょうど
    [InlineData(10000, 9.99, 30.0, false)] // 1 件あたり 1 ms に満たない
    [InlineData(10000, 10.0, 30.1, false)] // 往復で 3 割を超えて説明できる (回線が支配している)
    [InlineData(10000, 42.0, 5.0, true)]
    [InlineData(100, 0.1, 1.0, true)] // 項目数の下限ちょうど
    [InlineData(99, 0.1, 1.0, false)] // 項目が少なすぎて、1 件あたりの時間を論じられない
    public void 一覧を作るのが遅いサーバーの境目(int entries, double totalSeconds, double roundTripMs, bool expected)
    {
        var profile = ServerProfile.Classify(Listing(entries, 100, totalSeconds), Ms(roundTripMs));
        Assert.Equal(expected, profile.SlowListing);
        Assert.Equal(expected ? ServerProfileKind.SlowListing : entries >= 100 ? ServerProfileKind.Normal : ServerProfileKind.Undetermined, profile.Kind);
    }

    [Fact]
    public void 往復時間や応答の回数が分からなければ_原因は決めないが_時間がかかっていることは伝える()
    {
        // 往復時間が分からない。
        var noRoundTrip = ServerProfile.Classify(Listing(10000, 100, 42), roundTrip: null);
        Assert.False(noRoundTrip.SlowListing);
        Assert.True(noRoundTrip.UnexplainedSlowListing);

        // 逐次の列挙 (応答の回数を数えられない)。1 万件に 42 秒かかっているのに「通常」とは言わない。
        var sequential = new ListingMeasurement { Entries = 10000, Total = TimeSpan.FromSeconds(42), Depth = 1 };
        var profile = ServerProfile.Classify(sequential, Ms(5));
        Assert.False(profile.SlowListing); // 原因 (サーバーか、往復の回数か) は決められないので、自動の調整の根拠にはしない
        Assert.True(profile.UnexplainedSlowListing);
        Assert.Equal(ServerProfileKind.Undetermined, profile.Kind);
        var text = profile.Describe(discoveryDelay: TimeSpan.FromSeconds(50));
        Assert.Contains("原因は判定できませんが、一覧の取得に時間がかかっています", text);
        Assert.Contains("1 万件の一覧 42 秒", text);
        Assert.Contains("新しい画像の発見まで最大約 50 秒", text);
        Assert.DoesNotContain("通常", text);

        // 確かめ直した値に差し替えても、この扱いは変わらない。
        Assert.Equal(ServerProfileKind.Undetermined, profile.WithConfirmed(slowListing: false, smallBatches: false).Kind);

        // 速ければ、計測が足りなくても「通常」。
        var fast = ServerProfile.Classify(new ListingMeasurement { Entries = 10000, Total = TimeSpan.FromSeconds(2), Depth = 1 }, Ms(5));
        Assert.False(fast.UnexplainedSlowListing);
        Assert.Equal(ServerProfileKind.Normal, fast.Kind);
    }

    [Theory]
    [InlineData(100.0, true)]
    [InlineData(99.9, false)]
    public void 回線の往復が長いサーバーの境目(double roundTripMs, bool expected)
    {
        // 項目が少なくても、往復時間だけで判定できる。
        var profile = ServerProfile.Classify(Listing(12, 100, 0.2), Ms(roundTripMs));
        Assert.Equal(expected, profile.LongRoundTrip);
        Assert.Equal(expected ? ServerProfileKind.LongRoundTrip : ServerProfileKind.Undetermined, profile.Kind);
    }

    [Fact]
    public void 計測が無い_項目が少なすぎるときは_判定できないとする()
    {
        Assert.Equal(ServerProfileKind.Undetermined, ServerProfile.Classify(null, null).Kind);
        var few = ServerProfile.Classify(Listing(5, 100, 0.01), Ms(3));
        Assert.Equal(ServerProfileKind.Undetermined, few.Kind);
        Assert.StartsWith("サーバーの判定: 判定できません", few.Describe());
    }

    [Fact]
    public void 性質が重なるときは_それぞれを持ち_文には代表と残りを書く()
    {
        // 往復 150 ms の回線の先で、5 件ずつしか返さず、しかも 1 件 0.4 秒かかる。
        var all = ServerProfile.Classify(Listing(1000, 5, 400), Ms(150));
        Assert.True(all.SmallBatches && all.SlowListing && all.LongRoundTrip);
        Assert.Equal(ServerProfileKind.SmallBatches, all.Kind);
        var text = all.Describe(links: 3, discoveryDelay: TimeSpan.FromSeconds(1000));
        Assert.Contains("少しずつしか返さない・一覧の取得にも時間がかかる・回線の往復も長い", text);
        Assert.Contains("リンク 3 件", text);
        Assert.Contains("新しい画像の発見まで最大約 1000 秒", text);
    }

    [Fact]
    public void 遅いサーバーの文には_一万件あたりの時間と_発見までの見積もりを書く()
    {
        var profile = ServerProfile.Classify(Listing(20000, 100, 84), Ms(5));
        Assert.Equal(
            "サーバーの判定: 一覧の取得に時間がかかっています (サーバー側か、回線の混雑。1 万件の一覧 42 秒、1 応答 100 件、往復 5 ms、リンク 0 件)。新しい画像の発見まで最大約 210 秒かかります",
            profile.Describe(0, TimeSpan.FromSeconds(210)));
    }

    private (FileStateTracker Tracker, RemoteMonitor Monitor) Create(WatchOptions options)
    {
        _store = new LocalFileStore(_dir.Path, "id");
        _store.Initialize();
        var tracker = new FileStateTracker(options, _store, _time);
        return (tracker, new RemoteMonitor(options, tracker, new WatcherMetrics(_time), _log, _time));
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

    private int Judgments() => _log.Entries.Count(e => e.Message.StartsWith("サーバーの判定:", StringComparison.Ordinal));

    [Fact]
    public async Task 判定は最初の走査の後と_変わったときだけログに出し_一度きりの揺れでは変えない()
    {
        var options = Options();
        var (_, monitor) = Create(options);
        await using var session = _remote.Create(options.Connection);
        await session.ConnectAsync(default);

        // 計測を持たない接続では、何も言わない。
        await monitor.ScanOnceAsync(session, default);
        Assert.Null(monitor.ServerProfileText);
        Assert.Equal(0, Judgments());

        var slow = false;
        _remote.ListingMeasurement = _ => slow ? Listing(10000, 100, 42, openMs: 5) : Listing(10000, 100, 0.4, openMs: 5);
        await monitor.ScanOnceAsync(session, default);
        Assert.Equal(1, Judgments());
        Assert.StartsWith("サーバーの判定: 通常", monitor.ServerProfileText);

        await monitor.ScanOnceAsync(session, default);
        Assert.Equal(1, Judgments());

        // 1 回だけ遅かった (サーバーがたまたま忙しかった)。判定は変えない。
        slow = true;
        await monitor.ScanOnceAsync(session, default);
        slow = false;
        await monitor.ScanOnceAsync(session, default);
        Assert.Equal(1, Judgments());
        Assert.Equal(ServerProfileKind.Normal, monitor.Profile.Kind);

        // 2 回続けて遅ければ、判定を変えて知らせる。
        slow = true;
        await monitor.ScanOnceAsync(session, default);
        await monitor.ScanOnceAsync(session, default);
        Assert.Equal(2, Judgments());
        Assert.Equal(ServerProfileKind.SlowListing, monitor.Profile.Kind);
        Assert.StartsWith("サーバーの判定: 一覧の取得に時間がかかっています (サーバー側か、回線の混雑。", monitor.ServerProfileText);
        Assert.Contains("新しい画像の発見まで最大約", monitor.ServerProfileText);
    }

    [Fact]
    public async Task 最初の走査だけ遅くても_調整には入らない()
    {
        var options = Options();
        var (_, monitor) = Create(options);
        await using var session = _remote.Create(options.Connection);
        await session.ConnectAsync(default);

        // 最初の走査は、サーバー側のキャッシュが冷えていて遅かった。少しずつしか返さなかったのも、その 1 回だけ。
        var first = true;
        _remote.ListingMeasurement = _ => first ? Listing(10000, 5, 42, openMs: 5) : Listing(10000, 100, 0.4, openMs: 5);
        await monitor.ScanOnceAsync(session, default);
        Assert.Equal(ServerProfileKind.Normal, monitor.Profile.Kind);
        Assert.Contains("今回の走査では一覧の取得に時間がかかりました。続けて同じなら、判定を変えます", monitor.ServerProfileText);
        Assert.Equal(options.ListPipelineDepth, monitor.PipelineDepth);
        Assert.Empty(monitor.Adjustments);

        first = false;
        for (var i = 0; i < 4; i++)
        {
            await monitor.ScanOnceAsync(session, default);
        }

        Assert.Equal(ServerProfileKind.Normal, monitor.Profile.Kind);
        Assert.DoesNotContain("今回の走査では", monitor.ServerProfileText);
        Assert.Empty(monitor.Adjustments);
        Assert.Equal([options.ListPipelineDepth], _remote.PipelineDepths.Distinct());
        Assert.DoesNotContain(_log.Entries, e => e.Message.Contains("調整", StringComparison.Ordinal));
        Assert.Equal(1, Judgments());
    }

    [Fact]
    public async Task 自分の転送で回線が埋まっているあいだの遅さは_判定の根拠に数えない()
    {
        var options = Options();
        var (tracker, monitor) = Create(options);
        await using var session = _remote.Create(options.Connection);
        await session.ConnectAsync(default);

        // ふだんの往復は 5 ms。1 件を転送中にしておく。
        var openMs = 5.0;
        var seconds = 0.4;
        _remote.ListingMeasurement = _ => Listing(10000, 100, seconds, openMs: openMs);
        _remote.Put("a.img", 100);
        await monitor.ScanOnceAsync(session, default);
        _time.Advance(TimeSpan.FromSeconds(3));
        await monitor.ScanOnceAsync(session, default);
        Assert.True(tracker.TryDequeue(out var file, out _, out _));
        Assert.Equal(1, tracker.GetCounts().Downloading);

        // 転送中で、往復も 80 ms に延びている (回線が埋まっている)。一覧が遅くても、何回続いても「時間がかかっている」にしない。
        openMs = 80;
        seconds = 42;
        for (var i = 0; i < 4; i++)
        {
            await monitor.ScanOnceAsync(session, default);
        }

        Assert.Equal(ServerProfileKind.Normal, monitor.Profile.Kind);
        Assert.Empty(monitor.Adjustments);

        // 往復がふだんどおりなのに一覧だけが遅いなら、転送中でも根拠に数える (2 回続いたら採用)。
        openMs = 5;
        await monitor.ScanOnceAsync(session, default);
        Assert.Equal(ServerProfileKind.Normal, monitor.Profile.Kind);
        await monitor.ScanOnceAsync(session, default);
        Assert.Equal(ServerProfileKind.SlowListing, monitor.Profile.Kind);

        // 転送していなければ、往復が延びていても数える (回線そのものが混んでいる。文言は断定していない)。
        tracker.MarkCompleted(file, _dir.File(file.Name));
        Assert.True(RemoteMonitor.IsCongested(TimeSpan.FromMilliseconds(80), TimeSpan.FromMilliseconds(5)));
        Assert.False(RemoteMonitor.IsCongested(TimeSpan.FromMilliseconds(14), TimeSpan.FromMilliseconds(5))); // 3 倍に満たない
        Assert.False(RemoteMonitor.IsCongested(TimeSpan.FromMilliseconds(6), TimeSpan.FromMilliseconds(1))); // 延びが 20 ms に満たない
    }

    [Fact]
    public async Task 往復時間の基準は_走査をまたいだ最小値を使う()
    {
        var options = Options();
        var (_, monitor) = Create(options);
        await using var session = _remote.Create(options.Connection);
        await session.ConnectAsync(default);
        double[] opens = [40, 5, 300];
        var index = 0;
        _remote.ListingMeasurement = _ => Listing(10000, 100, 0.4, openMs: opens[index]);
        for (index = 0; index < opens.Length; index++)
        {
            await monitor.ScanOnceAsync(session, default);
        }

        Assert.Equal(TimeSpan.FromMilliseconds(5), monitor.Profile.RoundTrip);
        Assert.Equal(ServerProfileKind.Normal, monitor.Profile.Kind);
        Assert.Contains("往復 5 ms", monitor.ServerProfileText);
    }

    [Theory]
    // 1 応答の件数, 設定値, 直前の深さ, 先行発行か, もう上げないか → 次の深さ
    [InlineData(10, 16, 16, true, false, 32)] // 1 段ずつ: 設定値 → 2 倍
    [InlineData(10, 16, 32, true, false, 64)] // 成功したら、もう 1 段
    [InlineData(10, 16, 64, true, false, 64)] // 上限は 64
    [InlineData(1, 20, 20, true, false, 40)]
    [InlineData(1, 20, 40, true, false, 64)]
    [InlineData(100, 16, 64, true, false, 16)] // 少しずつではなくなった: 設定値へ戻す
    [InlineData(10, 1, 1, true, false, 1)] // 逐次に設定されている: 変えない
    [InlineData(10, 16, 16, false, false, 16)] // 先行発行が使えていない: 変えない
    [InlineData(10, 200, 200, true, false, 200)] // 設定が上限より大きい: 下げない
    [InlineData(10, 16, 16, true, true, 16)] // 上げた深さで失敗したことがある: もう上げない
    public void 少しずつしか返さないサーバーでだけ_先行発行の深さを1段ずつ上げる(int perResponse, int configured, int current, bool pipelined, bool banned, int expected)
    {
        var profile = ServerProfile.Classify(Listing(perResponse * 50, perResponse, 1, pipelined: pipelined), Ms(1));
        Assert.Equal(expected, RemoteMonitor.PipelineDepthFor(profile, configured, current, banned));
    }

    [Theory]
    // 走査時間, 間隔, 安定待ち, 遅いサーバーか → ふつうの待ち, 早めるときの待ち (秒)
    [InlineData(1, 10, 2, false, 9, 5)] // ふつう: 間隔に合わせて待つ。早めても、間隔の半分よりは詰めない
    [InlineData(1, 10, 2, true, 9, 5)] // 走査が速いうちは、遅いサーバーと判定していても同じ
    [InlineData(100, 10, 2, false, 30, 30)] // 長い走査: 半分を休むが、30 秒で頭打ち
    [InlineData(100, 10, 2, true, 50, 50)] // 遅いサーバー: 頭打ちを外し、走査時間の半分を必ず休む。早めない
    [InlineData(8, 10, 2, true, 4, 4)] // 間隔より短くても、半分は休む
    [InlineData(4, 10, 20, false, 6, 6)] // 早めるときも、安定待ちより詰めない (ふつうの待ちより長くはしない)
    public void 次の走査までの待ち時間(double duration, double interval, double stability, bool slow, double normal, double early)
    {
        var waits = RemoteMonitor.ComputeWaits(TimeSpan.FromSeconds(duration), TimeSpan.FromSeconds(interval), TimeSpan.FromSeconds(stability), slow);
        Assert.Equal(TimeSpan.FromSeconds(normal), waits.Normal);
        Assert.Equal(TimeSpan.FromSeconds(early), waits.Early);
    }

    private async Task ScanUntil(RemoteMonitor monitor, ISftpSession session, Func<bool> done, string what)
    {
        for (var i = 0; i < 12 && !done(); i++)
        {
            await monitor.ScanOnceAsync(session, default);
        }

        Assert.True(done(), "走査を繰り返しても成り立ちませんでした: " + what);
    }

    [Fact]
    public async Task 少しずつしか返さないサーバーでは_成功を確かめながら1段ずつ深さを上げ_通常に戻れば設定へ戻す()
    {
        var options = Options();
        var (_, monitor) = Create(options);
        await using var session = _remote.Create(options.Connection);
        await session.ConnectAsync(default);
        var perResponse = 5;
        _remote.ListingMeasurement = _ => Listing(2000, perResponse, 0.5, openMs: 2);

        await ScanUntil(monitor, session, () => monitor.PipelineDepth == 64, "上限まで上がる");
        await monitor.ScanOnceAsync(session, default);
        await monitor.ScanOnceAsync(session, default);

        // 使った深さは 16 → 32 → 64 の順で、飛ばさず、上限を超えない。
        Assert.Equal([16, 32, 64], _remote.PipelineDepths.Distinct());
        Assert.Equal(_remote.PipelineDepths.Order(), _remote.PipelineDepths);
        Assert.Equal(1, _log.Entries.Count(e => e.Message.Contains("先に出しておく要求の数を 16 から 32 に上げました", StringComparison.Ordinal)));
        Assert.Equal(1, _log.Entries.Count(e => e.Message.Contains("先に出しておく要求の数を 32 から 64 に上げました", StringComparison.Ordinal)));
        Assert.DoesNotContain(_log.Entries, e => e.Message.Contains("要求の総数は変わりません", StringComparison.Ordinal));
        Assert.Contains(monitor.Adjustments, note => note.Contains("先行発行を 64", StringComparison.Ordinal));

        // 通常の返し方に戻ったら、設定値へ戻し、知らせも消す。
        perResponse = 100;
        await ScanUntil(monitor, session, () => monitor.PipelineDepth == options.ListPipelineDepth, "設定値へ戻る");
        Assert.Empty(monitor.Adjustments);
        await monitor.ScanOnceAsync(session, default);
        Assert.Equal(options.ListPipelineDepth, _remote.LastPipelineDepth);
    }

    [Theory]
    [InlineData(false)] // サーバーがエラーを返した
    [InlineData(true)] // 一覧の途中で接続が切れた
    public async Task 上げた深さで失敗したら_設定値へ戻って動き続け_張り直した後も上げない(bool connectionLost)
    {
        var options = Options();
        var (tracker, monitor) = Create(options);
        var session = _remote.Create(options.Connection);
        await session.ConnectAsync(default);
        _remote.ListingMeasurement = _ => Listing(2000, 5, 0.5, openMs: 2);
        _remote.Put("a.img", 100);

        await ScanUntil(monitor, session, () => monitor.PipelineDepth == 32, "1 段上がる");

        // 32 では受け付けきれないサーバーだった。
        if (connectionLost)
        {
            _remote.ListingEntries = _ => throw new SftpConnectionLostException("dropped");
            await Assert.ThrowsAsync<SftpConnectionLostException>(() => monitor.ScanOnceAsync(session, default));
            _remote.ListingEntries = null;
        }
        else
        {
            _remote.ListingFailsAboveDepth = 16;
            await monitor.ScanOnceAsync(session, default);
            Assert.Equal(RemoteDirectoryState.Failed, monitor.DirectoryState);
        }

        Assert.Equal(32, _remote.LastPipelineDepth);
        Assert.Equal(options.ListPipelineDepth, monitor.PipelineDepth);
        Assert.Equal(1, _log.Entries.Count(e => e.Message.Contains("設定値の 16 に戻し、この監視の間はもう上げません", StringComparison.Ordinal)));
        Assert.Empty(monitor.Adjustments);

        // 張り直した後 (新しい接続) も、設定値の深さで動き続け、もう上げない。追跡していたものも失っていない。
        await session.DisposeAsync();
        await using var reconnected = _remote.Create(options.Connection);
        await reconnected.ConnectAsync(default);
        for (var i = 0; i < 6; i++)
        {
            await monitor.ScanOnceAsync(reconnected, default);
            Assert.Equal(options.ListPipelineDepth, _remote.LastPipelineDepth);
            Assert.Equal(RemoteDirectoryState.Ok, monitor.DirectoryState);
        }

        Assert.Equal(options.ListPipelineDepth, monitor.PipelineDepth);
        Assert.Equal(1, tracker.GetCounts().Pending);
        Assert.Equal(1, _log.Entries.Count(e => e.Message.Contains("に上げました", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task 一覧を作るのが遅いサーバーでは_控える調整を入れ_何をなぜを知らせる()
    {
        var options = Options();
        var (_, monitor) = Create(options);
        await using var session = _remote.Create(options.Connection);
        await session.ConnectAsync(default);
        _remote.ListingMeasurement = _ => Listing(10000, 100, 42, openMs: 5);

        await monitor.ScanOnceAsync(session, default);
        await monitor.ScanOnceAsync(session, default);
        Assert.Equal(ServerProfileKind.SlowListing, monitor.Profile.Kind);
        Assert.Equal(options.ListPipelineDepth, monitor.PipelineDepth); // 深さは変えない
        Assert.Equal(1, _log.Entries.Count(e => e.Message.Contains("負荷を控える調整をしました", StringComparison.Ordinal)));
        var note = Assert.Single(monitor.Adjustments);
        Assert.Contains("リンクの確かめ直しを 1/4", note);

        // 通常のサーバーでは、何も調整しない。
        var plain = new ServerProfileTests();
        try
        {
            var (_, other) = plain.Create(plain.Options());
            await using var second = plain._remote.Create(options.Connection);
            await second.ConnectAsync(default);
            plain._remote.ListingMeasurement = _ => Listing(10000, 100, 0.4, openMs: 5);
            await other.ScanOnceAsync(second, default);
            await other.ScanOnceAsync(second, default);
            Assert.Empty(other.Adjustments);
            Assert.Equal(options.ListPipelineDepth, plain._remote.LastPipelineDepth);
            Assert.DoesNotContain(plain._log.Entries, e => e.Message.Contains("調整", StringComparison.Ordinal));
        }
        finally
        {
            plain.Dispose();
        }
    }
}
