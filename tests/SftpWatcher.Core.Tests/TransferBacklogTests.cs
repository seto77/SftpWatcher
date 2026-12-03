using Microsoft.Extensions.Time.Testing;
using SftpWatcher.Core;
using SftpWatcher.Core.Sftp;

namespace SftpWatcher.Core.Tests;

/// <summary>
/// 転送待ちの見立て (減っているか、窓 2 つ続けて増えているか)。時計を 5 秒ずつ進め、窓の始まり・ちょうど・成立・解消・再発を確かめる。
/// 2026-11-26 の一晩の運転で、開始の直後に古い順で 5 万枚を取っている間に「生成に追いついていません。同時転送数を 2 から 4 に」
/// と出た (取得は 1 分に約 6,800 枚進み、7 分で追い付いた)。その誤った案内を出さないこと。
/// 同時転送数を上げる値は、どの見立てでも案内しない (Q・N・P からは、上げて効くかを決められない。codex2_261126b r3-out.md A3)。
/// </summary>
public sealed class TransferBacklogTests
{
    private static readonly TimeSpan Step = TimeSpan.FromSeconds(5);

    private static WatchOptions Options(TransferOrder order = TransferOrder.OldestFirst, int concurrency = 2) => new()
    {
        Connection = new ConnectionSettings { Host = "h", UserName = "u", Password = "p" },
        RemoteDirectory = "/data",
        LocalDirectory = @"C:\x",
        TransferOrder = order,
        TransferConcurrency = concurrency,
    };

    /// <summary>
    /// 作り物の転送待ち: 5 秒ごとに、新しく入る数・保存できる数・再試行から戻る数を決めて進める
    /// (Q は N − P だけでは動かない: 再試行から戻った分は Q を増やすが N には入らない)。
    /// </summary>
    private sealed class Flow(TransferBacklogJudge judge)
    {
        public TimeSpan At;
        public int Queued;
        public long Arrived;
        public long Saved;
        public TimeSpan Wait;
        public bool Shared;
        public bool Throttled;
        public readonly List<TransferBacklog> Seen = [];

        public TransferBacklog Last => Seen[^1];

        /// <summary>1 周期 (5 秒) 進める。保存は転送待ちの数を超えない。</summary>
        /// <param name="retry">再試行の時刻が来て、転送待ちへ戻った数 (N には数えない)。</param>
        public TransferBacklog Tick(int arrive, int save, TimeSpan? wait = null, int retry = 0)
        {
            At += Step;
            Queued += arrive + retry;
            Arrived += arrive;
            save = Math.Min(save, Queued);
            Queued -= save;
            Saved += save;
            Wait = wait ?? (Queued > 0 ? Wait + Step : TimeSpan.Zero);
            var result = judge.Observe(new TransferSample(At, Queued, Arrived, Saved, Wait), Shared, Throttled);
            Seen.Add(result);
            return result;
        }

        public void Run(int ticks, int arrive, int save, TimeSpan? wait = null)
        {
            for (var i = 0; i < ticks; i++)
            {
                Tick(arrive, save, wait);
            }
        }
    }

    private static int Warnings(ListLog log) => log.Entries.Count(e => e.Level == LogLevel.Warning);

    /// <summary>自動の文に、同時転送数の値の案内 (「○ から ○ に」「上げると」) や、断定 (「追い付きます」「見つかった」) が無いこと。</summary>
    private static void NoAdviceOrClaims(ListLog log)
    {
        Assert.DoesNotContain(log.Entries, e => e.Message.Contains("同時転送数」を", StringComparison.Ordinal));
        Assert.DoesNotContain(log.Entries, e => e.Message.Contains("に上げると", StringComparison.Ordinal));
        Assert.DoesNotContain(log.Entries, e => e.Message.Contains("追い付きます", StringComparison.Ordinal) || e.Message.Contains("追いつきます", StringComparison.Ordinal));
        Assert.DoesNotContain(log.Entries, e => e.Message.Contains("見つかった", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(TransferOrder.OldestFirst)]
    [InlineData(TransferOrder.NewestFirst)]
    public void 開始の直後に溜まった分を取っている間は_減っていると言い_同時転送数を案内しない(TransferOrder order)
    {
        // 一晩の運転の 0〜480 秒を模す: 開始の直後に 5 万枚が転送待ちに入り、1 分に約 6,800 枚 (5 秒に 570 枚) を保存する。
        // 新しい画像は 3 秒に 1 枚 (5 秒に 2 枚弱)。新しい画像の転送待ちは、溜まった分を取り終えるまで伸び続ける。
        var log = new ListLog();
        var flow = new Flow(new TransferBacklogJudge(Options(order), log));
        flow.Tick(arrive: 50_000, save: 0);
        var states = new List<TransferBacklogState>();
        for (var i = 0; i < 100 && flow.Queued > 0; i++)
        {
            states.Add(flow.Tick(arrive: 2, save: 570).State);
        }

        Assert.DoesNotContain(TransferBacklogState.FallingBehind, states);
        Assert.Contains(TransferBacklogState.CatchingUp, states);

        // 待ちが 60 秒を超えるまでは、何も言わない (60 秒ちょうども)。
        Assert.All(flow.Seen.Where(b => b.LongestNewWait <= TimeSpan.FromSeconds(60)), b => Assert.Equal(TransferBacklogState.None, b.State));

        // 減っているときは、直近 1 分の保存数 (約 6,800 枚) と、1 分前の件数 (いまより多い) を添える。
        var catching = flow.Seen.First(b => b.State == TransferBacklogState.CatchingUp);
        Assert.InRange(catching.SavedLastMinute, 6_000, 7_000);
        Assert.Equal(TimeSpan.FromSeconds(60), catching.Observed);
        Assert.True(catching.QueuedMinuteAgo > catching.Queued);

        // ログは情報として 1 回だけ。警告も、同時転送数の案内も、「追い付きます」も出さない。
        Assert.Equal(0, Warnings(log));
        NoAdviceOrClaims(log);
        var line = log.Entries.Single(e => e.Message.Contains("転送待ちが減っています", StringComparison.Ordinal)).Message;
        Assert.Equal(order == TransferOrder.OldestFirst, line.Contains(TransferAdvice.OldestFirstNote, StringComparison.Ordinal));

        // 取り終えたら、待ちは消え、戻ったことを 1 回だけ書く。
        flow.Run(3, arrive: 2, save: 570);
        Assert.Equal(TransferBacklogState.None, flow.Last.State);
        Assert.Single(log.Entries, e => e.Message.Contains("1 分以内に戻りました", StringComparison.Ordinal));
    }

    [Fact]
    public void 再接続や再開の直後は_前の観測を継ぎ足さず_根拠が揃うまでは待ちがあるとだけ言う()
    {
        var log = new ListLog();
        var judge = new TransferBacklogJudge(Options(), log);
        var flow = new Flow(judge);

        // 切れる前: 新しい画像が増え続けていた (2 分ぶんの根拠がある)。
        flow.Run(30, arrive: 10, save: 5);
        Assert.Equal(TransferBacklogState.FallingBehind, flow.Last.State);
        Assert.Equal(1, Warnings(log));

        // 再接続 (呼び出し側が観測を捨てる)。切れている間に溜まった分を、復帰後に取り始める。待ちは長いまま続いている。
        judge.Reset();
        flow.Seen.Clear();
        flow.Queued += 5_000;
        flow.Arrived += 5_000;
        flow.Run(11, arrive: 2, save: 100);   // 55 秒: まだ 1 分の根拠が無い
        Assert.All(flow.Seen, b => Assert.Equal(TransferBacklogState.Waiting, b.State));
        Assert.All(flow.Seen, b => Assert.True(b.Observed < TimeSpan.FromSeconds(60)));   // 保存の数は、観測できた間のもの
        Assert.All(flow.Seen, b => Assert.Null(b.QueuedMinuteAgo));
        flow.Run(2, arrive: 2, save: 100);    // 1 分を超えた: 減っていると言える
        Assert.Equal(TransferBacklogState.CatchingUp, flow.Last.State);

        // 前の接続の警告は、繰り返さない。
        Assert.Equal(1, Warnings(log));
    }

    [Theory]
    [InlineData(TransferOrder.OldestFirst)]
    [InlineData(TransferOrder.NewestFirst)]
    public void 保存より速く新しい画像が増え続けるときだけ_増えていると判定し_事実だけを言い_解消と再発も追う(TransferOrder order)
    {
        var log = new ListLog();
        var flow = new Flow(new TransferBacklogJudge(Options(order), log));

        // 5 秒に 6 枚加わり、4 枚しか保存できない。待ちが 60 秒を超えても、窓 2 つ (120 秒) が揃うまでは言わない。
        flow.Run(23, arrive: 6, save: 4);  // 115 秒
        Assert.DoesNotContain(flow.Seen, b => b.State == TransferBacklogState.FallingBehind);
        Assert.Contains(flow.Seen, b => b.State == TransferBacklogState.Waiting);
        flow.Run(2, arrive: 6, save: 4);   // 125 秒: 窓 2 つの両方で増えた
        var behind = flow.Last;
        Assert.Equal(TransferBacklogState.FallingBehind, behind.State);
        Assert.Equal(TransferAdviceKind.None, behind.Advice);
        Assert.Equal((72, 48), (behind.ArrivedLastMinute, behind.SavedLastMinute));
        Assert.Equal(1, Warnings(log));
        var warning = log.Entries.Single(e => e.Level == LogLevel.Warning).Message;
        Assert.StartsWith(TransferAdvice.RisingText, warning);
        Assert.Contains("転送待ちが増え続けるとき", warning);
        NoAdviceOrClaims(log);

        // 続いている間は、警告を繰り返さない。
        flow.Run(20, arrive: 6, save: 4);
        Assert.Equal(TransferBacklogState.FallingBehind, flow.Last.State);
        Assert.Equal(1, Warnings(log));

        // 生成が落ち着き、保存の方が速くなった: 直近の窓で増えなくなったら解除し、減っていると言い直す。
        var i = 0;
        while (flow.Tick(arrive: 1, save: 6).State == TransferBacklogState.FallingBehind)
        {
            Assert.True(++i < 13, "直近の 1 分の窓で増えなくなったら、解除する");
        }

        // 解除の直後は、1 分前と比べてまだ件数が減っていないこともある (待ちがあるとだけ言う)。減ったら「減っています」。
        while (flow.Last.State == TransferBacklogState.Waiting)
        {
            Assert.True(++i < 26, "件数が減ったら、減っていると言う");
            flow.Tick(arrive: 1, save: 6);
        }

        Assert.Equal(TransferBacklogState.CatchingUp, flow.Last.State);

        // 取り終えて待ちが消えた後に、また増え始めた: もう 1 回だけ警告する。
        while (flow.Queued > 0)
        {
            flow.Tick(arrive: 1, save: 6);
        }

        flow.Tick(arrive: 0, save: 0);
        Assert.Equal(TransferBacklogState.None, flow.Last.State);
        flow.Run(26, arrive: 6, save: 4);
        Assert.Equal(TransferBacklogState.FallingBehind, flow.Last.State);
        Assert.Equal(2, Warnings(log));
    }

    [Fact]
    public void 増えている判定は_待ちが_30_秒未満の観測が_2_回続けば早めに解除する()
    {
        var flow = new Flow(new TransferBacklogJudge(Options()));
        flow.Run(30, arrive: 6, save: 4);
        Assert.Equal(TransferBacklogState.FallingBehind, flow.Last.State);

        // 件数は増えたままでも、新しい画像がすぐ転送されるようになった (古い溜まりだけが残っている)。
        flow.Tick(arrive: 6, save: 4, wait: TimeSpan.FromSeconds(20));
        Assert.Equal(TransferBacklogState.FallingBehind, flow.Last.State);   // 1 回だけでは解除しない
        flow.Tick(arrive: 6, save: 4, wait: TimeSpan.FromSeconds(20));
        Assert.Equal(TransferBacklogState.None, flow.Last.State);
    }

    [Fact]
    public void 増えている判定を直近の窓だけで保っている間に_前の窓が増えていなければ_この_2_分とは言わない()
    {
        // r4-out.md A3: 入るには窓 2 つが要るが、保つ条件は直近の窓 1 つだけ。入った直後の 1 分は、前の窓 (60〜120 秒前→60 秒前) が
        // 減少に転じていることがある。そのときは「この 2 分は」と言わない。
        var log = new ListLog();
        var flow = new Flow(new TransferBacklogJudge(Options(), log)) { Queued = 10 };
        var wait = TimeSpan.FromSeconds(90);
        flow.Run(12, arrive: 1, save: 1, wait);                // 5〜60 秒: 横ばい
        flow.Tick(arrive: 30, save: 1, wait);                  // 65 秒: 29 件増える
        flow.Tick(arrive: 1, save: 30, wait);                  // 70 秒: すぐに 29 件減る
        flow.Run(10, arrive: 1, save: 1, wait);                // 75〜120 秒: 横ばい
        flow.Tick(arrive: 60, save: 1, wait);                  // 125 秒: 59 件増える

        // 125 秒: 窓 2 つ (5→65 秒、65→125 秒) とも増えた。「この 2 分は」と言える。
        Assert.Equal(TransferBacklogState.FallingBehind, flow.Last.State);
        Assert.True(flow.Last.RisingInBothWindows);
        Assert.Equal(TransferAdvice.RisingText, TransferAdvice.RisingSentence(flow.Last));
        Assert.StartsWith(TransferAdvice.RisingText, log.Entries.Single(e => e.Level == LogLevel.Warning).Message);

        // 130 秒: 直近の窓 (70→130 秒) は増えているので保つが、前の窓 (10→70 秒) は増えていない。
        flow.Tick(arrive: 1, save: 1, wait);
        Assert.Equal(TransferBacklogState.FallingBehind, flow.Last.State);
        Assert.False(flow.Last.RisingInBothWindows);
        Assert.Equal(TransferAdvice.RisingHeldText, TransferAdvice.RisingSentence(flow.Last));
        Assert.DoesNotContain("2 分", TransferAdvice.RisingSentence(flow.Last));
        Assert.Equal(1, Warnings(log));
    }

    [Fact]
    public void 採取が長く飛んだら窓を取り直し_古い観測を_1_分前として比べない()
    {
        var log = new ListLog();
        var flow = new Flow(new TransferBacklogJudge(Options(), log));
        flow.Run(30, arrive: 6, save: 4);
        Assert.Equal(TransferBacklogState.FallingBehind, flow.Last.State);
        Assert.Equal(TimeSpan.FromSeconds(60), flow.Last.Observed);

        // 10 分、観測できなかった (処理の詰まり・スリープなど)。次の観測で、10 分前の観測を「1 分前」にしない。
        flow.At += TimeSpan.FromMinutes(10);
        flow.Tick(arrive: 6, save: 4);
        Assert.Null(flow.Last.QueuedMinuteAgo);
        Assert.Equal(TimeSpan.Zero, flow.Last.Observed);
        Assert.Equal((0, 0), (flow.Last.SavedLastMinute, flow.Last.ArrivedLastMinute));
        Assert.Equal(TransferBacklogState.Waiting, flow.Last.State);   // 窓 2 つが揃い直すまでは、増えているとは言わない

        // 1 分たてば、また 1 分前と比べる。窓 2 つが揃えば、また増えていると言える。
        flow.Run(12, arrive: 6, save: 4);
        Assert.Equal(TimeSpan.FromSeconds(60), flow.Last.Observed);
        Assert.NotNull(flow.Last.QueuedMinuteAgo);
        flow.Run(12, arrive: 6, save: 4);
        Assert.Equal(TransferBacklogState.FallingBehind, flow.Last.State);

        // 取り直すほどではない間隔 (25 秒) でも、60 秒前の近く (15 秒以内) に観測が無ければ、「1 分前」と比べない。
        var gappy = new Flow(new TransferBacklogJudge(Options()));
        gappy.Run(20, arrive: 6, save: 4);     // 5〜100 秒
        gappy.At += TimeSpan.FromSeconds(20);
        gappy.Tick(arrive: 6, save: 4);        // 125 秒 (100 秒の次)
        gappy.Run(11, arrive: 6, save: 4);     // 130〜180 秒
        Assert.Equal(TimeSpan.FromSeconds(180), gappy.At);
        Assert.Null(gappy.Last.QueuedMinuteAgo);                          // 120 秒の近くに観測が無い (100 秒は古すぎる)
        Assert.Equal(TimeSpan.FromSeconds(55), gappy.Last.Observed);      // 直近 1 分の中で最も古い観測 (125 秒) から数える
        gappy.Tick(arrive: 6, save: 4);        // 185 秒: 125 秒の観測が 1 分前に使える
        Assert.NotNull(gappy.Last.QueuedMinuteAgo);
        Assert.Equal(TimeSpan.FromSeconds(60), gappy.Last.Observed);
    }

    [Fact]
    public void 一度だけの大量の発見と_その後の横ばいは_増えているとも減っているとも言わない()
    {
        var log = new ListLog();
        var flow = new Flow(new TransferBacklogJudge(Options(), log));

        // 名前だけの一覧などで、一度に 500 枚を見つけた。その後は、大きな画像の転送中で、しばらく保存が進まない。
        flow.Tick(arrive: 500, save: 0);
        flow.Run(40, arrive: 0, save: 0);
        Assert.DoesNotContain(flow.Seen, b => b.State is TransferBacklogState.FallingBehind or TransferBacklogState.CatchingUp);
        Assert.Equal(TransferBacklogState.Waiting, flow.Last.State);

        // 消えた・要確認に回った (保存はしていない) だけで、転送待ちが減っても、減っているとは言わない。
        flow.Queued -= 300;
        flow.Run(13, arrive: 0, save: 0);
        Assert.Equal(TransferBacklogState.Waiting, flow.Last.State);
        Assert.Equal(0, Warnings(log));
    }

    [Fact]
    public void 再試行の分が戻って件数が減っていないときは_保存が進んでいても_減っているとは言わない()
    {
        // r3-out.md A3 の例: 直近 1 分に 2 枚保存、初回の投入 0、再試行から 5 枚戻り、転送待ち 10 → 13。新着は 1 分を超えて待っている。
        var log = new ListLog();
        var flow = new Flow(new TransferBacklogJudge(Options(), log)) { Queued = 10 };
        var wait = TimeSpan.FromSeconds(70);
        flow.Tick(arrive: 0, save: 0, wait);
        for (var i = 0; i < 12; i++)
        {
            flow.Tick(arrive: 0, save: i < 2 ? 1 : 0, wait: wait + Step * (i + 1), retry: i is >= 2 and < 7 ? 1 : 0);
        }

        var last = flow.Last;
        Assert.Equal((2, 0, 10, 13), (last.SavedLastMinute, last.ArrivedLastMinute, last.QueuedMinuteAgo, last.Queued));
        Assert.Equal(TransferBacklogState.Waiting, last.State);
        Assert.DoesNotContain(flow.Seen, b => b.State == TransferBacklogState.CatchingUp);
        Assert.DoesNotContain(log.Entries, e => e.Message.Contains("減っています", StringComparison.Ordinal));
        Assert.Equal(0, Warnings(log));

        // 比べるために: 再試行が戻らず、件数が 10 → 8 に減ったなら、減っていると言える。
        var shrinking = new Flow(new TransferBacklogJudge(Options())) { Queued = 10 };
        shrinking.Tick(arrive: 0, save: 0, wait);
        for (var i = 0; i < 12; i++)
        {
            shrinking.Tick(arrive: 0, save: i < 2 ? 1 : 0, wait: wait + Step * (i + 1));
        }

        Assert.Equal((10, 8), (shrinking.Last.QueuedMinuteAgo, shrinking.Last.Queued));
        Assert.Equal(TransferBacklogState.CatchingUp, shrinking.Last.State);
    }

    [Fact]
    public void 溜まっていた分を_2_つの窓に分けて見つけたときも_事実だけを言い_同時転送数を案内しない()
    {
        // r3-out.md A3 の例: 名前だけの一覧は 1 回に 256 件まで。監視を始める前からあった有限の集合でも、通常の転送待ちへの初回投入が
        // 60 秒の窓 2 つに分かれると、両方で「件数が増え、加わった数 > 保存した数」になる。生成が速すぎるとは限らないので、
        // 窓 2 つ続けて増えたという事実だけを言い、同時転送数の値は案内しない。見つけ終えたら、減っていると言い直す。
        var log = new ListLog();
        var flow = new Flow(new TransferBacklogJudge(Options(), log));
        var wait = TimeSpan.FromSeconds(90);
        flow.Tick(arrive: 1, save: 3, wait);                       // 5 秒
        flow.Tick(arrive: 257, save: 3, wait);                      // 10 秒: 1 回目の 256 件
        flow.Run(11, arrive: 1, save: 3, wait);                     // 〜65 秒
        flow.Tick(arrive: 257, save: 3, wait);                      // 70 秒: 2 回目の 256 件
        flow.Run(11, arrive: 1, save: 3, wait);                     // 〜125 秒

        Assert.Equal(TransferBacklogState.FallingBehind, flow.Last.State);
        Assert.Equal(TransferAdviceKind.None, flow.Last.Advice);
        Assert.Equal(1, Warnings(log));
        Assert.StartsWith(TransferAdvice.RisingText, log.Entries.Single(e => e.Level == LogLevel.Warning).Message);
        NoAdviceOrClaims(log);

        // 見つけ終えた: 保存の方が多く、件数が減っていく。
        for (var i = 0; i < 40 && flow.Last.State != TransferBacklogState.CatchingUp; i++)
        {
            flow.Tick(arrive: 1, save: 3, wait);
        }

        Assert.Equal(TransferBacklogState.CatchingUp, flow.Last.State);
        Assert.Equal(1, Warnings(log));
        NoAdviceOrClaims(log);
    }

    [Theory]
    [InlineData(false, true, 2, TransferAdviceKind.Throttled)]       // 回線が遅く、実際に 1 件へ控えている
    [InlineData(true, false, 2, TransferAdviceKind.SharedConnection)] // 1 本にまとめていて、既に 2 件
    [InlineData(true, false, 1, TransferAdviceKind.None)]             // 1 本にまとめていても、1 件なら上限ではない (上げる値は案内しない)
    [InlineData(false, false, 64, TransferAdviceKind.None)]
    [InlineData(false, false, 1, TransferAdviceKind.None)]            // 設定が最初から 1 件: 「遅いので控えている」とは言わない
    public void 増えているときは_分かっている事情だけを添え_同時転送数の値は案内しない(bool shared, bool throttled, int concurrency, TransferAdviceKind expected)
    {
        var log = new ListLog();
        var flow = new Flow(new TransferBacklogJudge(Options(concurrency: concurrency), log)) { Shared = shared, Throttled = throttled };
        flow.Run(26, arrive: 6, save: 4);
        Assert.Equal(TransferBacklogState.FallingBehind, flow.Last.State);
        Assert.Equal(expected, flow.Last.Advice);
        var warning = log.Entries.Single(e => e.Level == LogLevel.Warning).Message;
        Assert.Equal(expected == TransferAdviceKind.Throttled, warning.Contains("同時転送を 1 件に抑えており", StringComparison.Ordinal));
        NoAdviceOrClaims(log);
    }

    [Fact]
    public void 直近_2_分に_1_枚も保存できていないときは_そう言う()
    {
        var log = new ListLog();
        var flow = new Flow(new TransferBacklogJudge(Options(), log));
        flow.Run(30, arrive: 3, save: 0);
        Assert.Equal(TransferBacklogState.FallingBehind, flow.Last.State);
        Assert.Equal(TransferAdviceKind.NothingSaved, flow.Last.Advice);
        Assert.Contains("直近 2 分間、新しい画像を 1 枚も保存できていません", log.Entries.Single(e => e.Level == LogLevel.Warning).Message);
    }

    /// <summary>転送のたびに、作り物の時計で時間がかかるセッション。</summary>
    private sealed class SlowSession(ISftpSession inner, TimeProvider time, TimeSpan each) : DelegatingSession(inner)
    {
        public override async Task DownloadAsync(string path, Stream output, CancellationToken cancellationToken)
        {
            await Task.Delay(each, time, cancellationToken);
            await base.DownloadAsync(path, output, cancellationToken);
        }
    }

    [Fact]
    public async Task 監視の制御は_見張りの周期で見立てを進め_溜まった分を古い順に取る間は追い付き中と出す()
    {
        using var dir = new TempDirectory();
        var remote = new FakeRemote();
        var log = new ListLog();
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var t0 = DateTime.UtcNow.AddHours(-1);
        for (var i = 0; i < 150; i++)
        {
            remote.Put($"old{i:D3}.img", FakeRemote.ContentFor($"old{i:D3}.img", 100), t0.AddSeconds(i));
        }

        var options = new WatchOptions
        {
            Connection = new ConnectionSettings { Host = "fake", UserName = "u", Password = "p" },
            RemoteDirectory = "/data/run1",
            LocalDirectory = dir.Path,
            ScanInterval = TimeSpan.FromSeconds(1),
            StabilityInterval = TimeSpan.FromMilliseconds(500),
            MinimumFreeSpace = 0,
            TransferConcurrency = 1,
        };
        var factory = new WrappingFactory(remote, (session, _) => new SlowSession(session, time, TimeSpan.FromSeconds(1)));
        await using var controller = new WatcherController(options, factory, log, time);
        controller.Start();

        async Task Advance(Func<bool> until, string what)
        {
            for (var i = 0; i < 4000 && !until(); i++)
            {
                time.Advance(TimeSpan.FromSeconds(0.5));
                await Task.Delay(2);
            }

            Assert.True(until(), "時間内に条件が成り立ちませんでした: " + what);
        }

        await Advance(() => controller.GetStatus().ScanSucceededThisConnection, "最初の一覧");

        // 監視を始めた後に、新しい画像が 8 枚現れる (溜まった 150 枚を古い順に取り終えるまで、待つ)。
        // 試験の機械が混んでいて転送が作り物の時計に遅れても、増え続けているとは判定されない数にする。
        var n = 0;
        var seen = new HashSet<TransferBacklogState>();
        await Advance(() =>
        {
            if (n < 8 && time.GetUtcNow().Second % 4 == 0)
            {
                remote.Put($"new{++n:D3}.img", FakeRemote.ContentFor($"new{n:D3}.img", 100));
            }

            seen.Add(controller.GetStatus().Backlog.State);
            return seen.Contains(TransferBacklogState.CatchingUp);
        }, "追い付き中");

        Assert.DoesNotContain(TransferBacklogState.FallingBehind, seen);
        Assert.Equal(0, log.Entries.Count(e => e.Level == LogLevel.Warning && e.Message.Contains("転送待ち", StringComparison.Ordinal)));
        Assert.DoesNotContain(log.Entries, e => e.Message.Contains("同時転送数", StringComparison.Ordinal));
        Assert.Contains(log.Entries, e => e.Message.Contains("転送待ちが減っています", StringComparison.Ordinal) && e.Message.Contains(TransferAdvice.OldestFirstNote, StringComparison.Ordinal));
        await controller.StopAsync(force: true);
        Assert.Equal(TransferBacklogState.None, controller.GetStatus().Backlog.State);
    }

    [Fact]
    public void 追跡は_新しい画像の転送待ちに入った数を_再試行で二重に数えず_照合と取り直しは数えない()
    {
        using var dir = new TempDirectory();
        var time = new FakeTimeProvider();
        using var store = new LocalFileStore(dir.Path, "id");
        store.Initialize();
        var tracker = new FileStateTracker(Options() with { LocalDirectory = dir.Path, StabilityInterval = TimeSpan.FromSeconds(2) }, store, time);
        var t0 = new DateTime(2026, 11, 26, 0, 0, 0, DateTimeKind.Utc);
        tracker.Observe(new RemoteEntry("a.img", 100, t0, RemoteEntryKind.File), 1);
        tracker.Observe(new RemoteEntry("b.img", 100, t0, RemoteEntryKind.File), 1);
        tracker.CompleteScan(1);
        time.Advance(TimeSpan.FromSeconds(3));
        tracker.Observe(new RemoteEntry("a.img", 100, t0, RemoteEntryKind.File), 2);
        tracker.Observe(new RemoteEntry("b.img", 100, t0, RemoteEntryKind.File), 2);
        Assert.Equal((2, 2L), (tracker.GetTransferSample().Queued, tracker.GetTransferSample().Arrived));

        // 1 件が失敗して再試行に回り、時刻が来て転送待ちへ戻った。新しく入った数は増やさない。
        Assert.True(tracker.TryDequeue(out var file, out _, out _));
        tracker.MarkFailed(file, "一時的な失敗");
        Assert.Equal(1, tracker.GetTransferSample().Queued);
        time.Advance(TimeSpan.FromSeconds(10));
        Assert.True(tracker.TryDequeue(out _, out _, out _));   // 再試行の時刻が来たものも取り出せる
        Assert.Equal(2L, tracker.GetTransferSample().Arrived);
    }
}
