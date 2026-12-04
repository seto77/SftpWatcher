using System.Text;
using Microsoft.Extensions.Time.Testing;
using SftpWatcher.Core;
using SftpWatcher.Core.Sftp;

namespace SftpWatcher.Core.Tests;

/// <summary>名前の規則の学習 (道 1 の材料)。</summary>
public sealed class NameRulesTests
{
    private static readonly DateTime T0 = new(2026, 11, 26, 0, 0, 0, DateTimeKind.Utc);

    private static NameRules Learn(params string[] names) =>
        NameRules.Learn(names.Select((n, i) => (n, T0.AddSeconds(i))));

    private static List<string> Next(NameRule rule, int ahead = 3) =>
        [.. rule.Candidates(ahead, 0, 8, TimeSpan.FromSeconds(60), 0, 1)];

    [Fact]
    public void 桁をそろえた番号の規則を学び_次の名前を予測する()
    {
        var rules = Learn([.. Enumerable.Range(18520, 10).Select(i => $"det_{i:D6}.img")]);
        var rule = Assert.Single(rules.Rules);
        Assert.Equal("det_", rule.Prefix);
        Assert.Equal(".img", rule.Suffix);
        Assert.Equal(6, rule.Width);
        Assert.Equal(18529, rule.Max);
        Assert.Equal(["det_018530.img", "det_018531.img", "det_018532.img"], Next(rule));
        Assert.Equal("det_######.img", rules.Describe());
    }

    [Fact]
    public void 桁数が増える番号も続けて予測する()
    {
        var rule = Assert.Single(Learn("img_9997.img", "img_9998.img", "img_9999.img").Rules);
        Assert.Equal(["img_10000.img", "img_10001.img"], Next(rule, 2));

        // 0 を詰めた 4 桁と、詰めていない 5 桁は同じ規則 (幅を超えた番号は、そのままの桁で書く)。
        var mixed = Assert.Single(Learn("img_0998.img", "img_0999.img", "img_9999.img", "img_10000.img").Rules);
        Assert.Equal(4, mixed.Width);
        Assert.Equal(["img_10001.img"], Next(mixed, 1));
        Assert.True(mixed.TryMatch("img_10000.img", out var n) && n == 10000);
        Assert.False(mixed.TryMatch("img_998.img", out _)); // 桁のそろえ方が違う名前は、合わない
    }

    [Fact]
    public void 頭が2種類なら_2つの規則になる()
    {
        var names = Enumerable.Range(1, 5).SelectMany(i => new[] { $"detA_{i:D5}.img", $"detB_{i + 100:D5}.img" }).ToArray();
        var rules = Learn(names);
        Assert.Equal(2, rules.Rules.Count);
        var a = rules.Rules.Single(r => r.Prefix == "detA_");
        var b = rules.Rules.Single(r => r.Prefix == "detB_");
        Assert.Equal("detA_00006.img", Next(a, 1)[0]);
        Assert.Equal("detB_00106.img", Next(b, 1)[0]);
    }

    [Fact]
    public void 規則に合わない名前は無視し_規則が無ければ何も予測しない()
    {
        var rules = Learn("dark.img", "flat.img", "det_000001.img", "det_000002.img", "det_000003.img", "calib-x.img");
        var rule = Assert.Single(rules.Rules);
        Assert.Equal("det_", rule.Prefix);

        Assert.Empty(Learn("dark.img", "flat.img", "a1.img", "b2.img").Rules); // 同じ頭と尾の名前が 3 件に満たない
        Assert.Empty(NameRules.Learn([]).Rules);

        // 0 の詰め方が矛盾する集まりは、規則にしない。
        Assert.DoesNotContain(Learn("x_7.img", "x_0008.img", "x_0009.img", "x_10.img").Rules, r => r.Prefix == "x_");
    }

    [Fact]
    public void 順不同に届いても同じ規則になる()
    {
        var names = Enumerable.Range(1, 20).Select(i => $"scan_{i:D4}.img").ToArray();
        var shuffled = names.OrderBy(n => n.GetHashCode(StringComparison.Ordinal)).ToArray();
        var a = Assert.Single(Learn(names).Rules);
        var b = Assert.Single(Learn(shuffled).Rules);
        Assert.Equal(a.Max, b.Max);
        Assert.Equal(Next(a), Next(b));
    }

    [Fact]
    public void 番号の抜けは_しばらく問い合わせ_番号の飛びは安全網に任せる()
    {
        // 1〜10 のうち 7 が抜けている (後から届くかもしれない)。
        var rule = Assert.Single(Learn([.. Enumerable.Range(1, 10).Where(i => i != 7).Select(i => $"f_{i:D3}.img")]).Rules);
        var now = 0L;
        List<string> Candidates() => [.. rule.Candidates(3, 2, 8, TimeSpan.FromSeconds(60), now, 1)];
        Assert.Equal(["f_011.img", "f_012.img", "f_013.img", "f_007.img"], Candidates());

        // 60 秒たっても届かなければ、抜けは問い合わせない (飛ばされた番号を問い合わせ続けない)。
        now = 61;
        Assert.Equal(["f_011.img", "f_012.img", "f_013.img"], Candidates());

        // 番号が大きく飛んだ (10 → 500) ものは、予測には入らない (全体の一覧で見つかれば、そこから続ける)。
        Assert.DoesNotContain("f_500.img", Candidates());
        rule.Add(500, T0);
        Assert.Equal("f_501.img", Candidates()[0]);
    }

    [Fact]
    public void 番号が2つおきなら_2つおきに予測する()
    {
        var rule = Assert.Single(Learn([.. Enumerable.Range(0, 10).Select(i => $"e_{(i * 2) + 1:D4}.img")]).Rules);
        Assert.Equal(2, rule.Step);
        Assert.Equal(["e_0021.img", "e_0023.img"], Next(rule, 2));
    }

    [Fact]
    public void 古い規則は使わず_新しい規則を先にする()
    {
        var old = Enumerable.Range(1, 5).Select(i => ($"old_{i:D3}.img", T0.AddHours(-5)));
        var current = Enumerable.Range(1, 5).Select(i => ($"run_{i:D3}.img", T0));
        var rules = NameRules.Learn(old.Concat(current));
        Assert.Equal("run_", Assert.Single(rules.Rules).Prefix);
    }
}

/// <summary>名前だけの一覧のコマンドと、その出力の読み方 (道 2)。</summary>
public sealed class NameListingScriptTests
{
    [Fact]
    public void コマンドは読み取り専用の決まった形で_パスは単一引用符で囲む()
    {
        Assert.Equal(
            "printf 'SFTPW-BEGIN-AB12\\0' && env LC_ALL=C find -H '/data/run1' -mindepth 1 -maxdepth 1 -printf '%f\\0' && printf 'SFTPW-END-AB12\\0'",
            NameListingScript.Build("/data/run1", NameListingCommand.Find, "AB12"));
        Assert.Equal(
            "printf 'SFTPW-BEGIN-AB12\\n' && env LC_ALL=C ls -f '/data/run1' && printf 'SFTPW-END-AB12\\n'",
            NameListingScript.Build("/data/run1", NameListingCommand.LsF, "AB12"));
        Assert.Equal("'/data/it'\\''s here; rm -rf /'", NameListingScript.Quote("/data/it's here; rm -rf /"));
        Assert.Throws<ArgumentException>(() => NameListingScript.Build("/d", NameListingCommand.Find, "x'y"));

        // サーバーに書く形 (リダイレクト・一時ファイル) を含まない。
        var text = NameListingScript.Build("/data/run1", NameListingCommand.Find, "AB12");
        Assert.DoesNotContain(">", text);
        Assert.DoesNotContain("mkdir", text);
        Assert.DoesNotContain("touch", text);
    }

    private static byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text);

    [Fact]
    public void 印の間だけを読み_改行や空白や日本語や引用符を含む名前も壊れない()
    {
        var names = new[] { "det_000001.img", "with space.img", "改行\nあり.img", "it's.img", "日本語の名前.img", "." };
        var output = Bytes("Welcome to the cluster\nmodule loaded\n" + "SFTPW-BEGIN-Z9\0" + string.Join("\0", names) + "\0SFTPW-END-Z9\0" + "bye\n");
        var (parsed, problem) = NameListingScript.Parse(output, NameListingCommand.Find, "Z9");
        Assert.Null(problem);
        Assert.Equal(names.Where(n => n != "."), parsed);
    }

    [Fact]
    public void 空のフォルダは0件で_印が無ければ使えない扱い()
    {
        Assert.Empty(NameListingScript.Parse(Bytes("SFTPW-BEGIN-Q\0SFTPW-END-Q\0"), NameListingCommand.Find, "Q").Names!);

        // 終わりの印が無い (find が途中で失敗した、出力が切れた)。
        Assert.Null(NameListingScript.Parse(Bytes("SFTPW-BEGIN-Q\0a.img\0"), NameListingCommand.Find, "Q").Names);

        // 始まりの印が無い (SFTP のサーバーが代わりに動いた、別のものが出力した)。
        Assert.Null(NameListingScript.Parse(Bytes("a.img\0SFTPW-END-Q\0"), NameListingCommand.Find, "Q").Names);
        Assert.Null(NameListingScript.Parse([0, 0, 0, 5, 2, 0, 0, 0, 3], NameListingCommand.Find, "Q").Names);

        // 印の英数字が違う (前の回の出力など)。
        Assert.Null(NameListingScript.Parse(Bytes("SFTPW-BEGIN-R\0a.img\0SFTPW-END-R\0"), NameListingCommand.Find, "Q").Names);

        // 名前に「/」(find の出力としてありえない)。
        Assert.Null(NameListingScript.Parse(Bytes("SFTPW-BEGIN-Q\0a/b.img\0SFTPW-END-Q\0"), NameListingCommand.Find, "Q").Names);

        // 区切られていない最後の名前。
        Assert.Null(NameListingScript.Parse(Bytes("SFTPW-BEGIN-Q\0a.img SFTPW-END-Q\0"), NameListingCommand.Find, "Q").Names);
    }

    [Fact]
    public void lsの出力は改行区切りで読み_点と点点を除く()
    {
        var (names, problem) = NameListingScript.Parse(Bytes("motd\nSFTPW-BEGIN-K\n.\n..\na.img\nb c.img\nSFTPW-END-K\n"), NameListingCommand.LsF, "K");
        Assert.Null(problem);
        Assert.Equal(["a.img", "b c.img"], names);
    }

    [Fact]
    public void 同じ名前のファイルが印と同じ形でも_毎回変わる英数字で取り違えない()
    {
        var output = Bytes("SFTPW-BEGIN-A1\0SFTPW-END-B2\0x.img\0SFTPW-END-A1\0");
        Assert.Equal(["SFTPW-END-B2", "x.img"], NameListingScript.Parse(output, NameListingCommand.Find, "A1").Names);
        Assert.Matches("^[0-9A-F]{8}$", NameListingScript.NewNonce());
    }

    [Fact]
    public void SSHのライブラリの内部の形が想定どおりで_同じ接続の上でコマンドを作れる()
    {
        // ライブラリを更新して形が変わったら、ここで気付く (そのときは名前だけの一覧が「使えない」になり、名前の予測だけになる)。
        Assert.True(SshNetSftpSession.CanCreateCommandOnSameConnection);
    }
}

/// <summary>一覧の取得に時間がかかるサーバーで、新しい画像を早く見つける仕組み (道 1・道 2) と、その切り替え。</summary>
public sealed class FastDiscoveryTests : IDisposable
{
    private readonly TempDirectory _dir = new();
    private readonly FakeRemote _remote = new();
    private readonly ListLog _log = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 26, 3, 0, 0, TimeSpan.Zero));
    private LocalFileStore? _store;
    private double _listingSeconds = 0.2;

    public FastDiscoveryTests()
    {
        _remote.ListingMeasurement = n => ServerProfileTests.Listing(Math.Max(1, n), 100, _listingSeconds, openMs: 5);
    }

    public void Dispose()
    {
        _store?.Dispose();
        _dir.Dispose();
    }

    private WatchOptions Options(bool predict = true, bool names = true) => new()
    {
        Connection = new ConnectionSettings { Host = "fake", UserName = "u", Password = "p" },
        RemoteDirectory = "/data/run1",
        LocalDirectory = _dir.Path,
        ScanInterval = TimeSpan.FromSeconds(10),
        StabilityInterval = TimeSpan.FromSeconds(2),
        MinimumFreeSpace = 0,
        PredictNamesWhenListingSlow = predict,
        NameOnlyListingWhenSlow = names,
    };

    private async Task<(FileStateTracker Tracker, RemoteMonitor Monitor, ISftpSession Session)> Start(WatchOptions options, int files = 10)
    {
        _store = new LocalFileStore(_dir.Path, "id");
        _store.Initialize();
        var tracker = new FileStateTracker(options, _store, _time);
        var monitor = new RemoteMonitor(options, tracker, new WatcherMetrics(_time), _log, _time);
        for (var i = 1; i <= files; i++)
        {
            _remote.Put($"det_{i:D6}.img", 100, _time.GetUtcNow().UtcDateTime.AddMinutes(-10 + i));
        }

        var session = _remote.Create(options.Connection);
        await session.ConnectAsync(default);
        return (tracker, monitor, session);
    }

    private Task<NameListingResult> AllNames(double seconds) => Task.FromResult(new NameListingResult
    {
        Status = NameListingStatus.Ok,
        Names = _remote.Names(),
        Elapsed = TimeSpan.FromSeconds(seconds),
        Command = "fake",
    });

    private async Task Scans(RemoteMonitor monitor, ISftpSession session, int count)
    {
        for (var i = 0; i < count; i++)
        {
            await monitor.ScanOnceAsync(session, default);
            _time.Advance(TimeSpan.FromSeconds(1));
        }
    }

    private async Task Steps(RemoteMonitor monitor, ISftpSession session, int count = 1)
    {
        for (var i = 0; i < count; i++)
        {
            await monitor.Fast.StepAsync(session, default);
            _time.Advance(TimeSpan.FromSeconds(1));
        }
    }

    /// <summary>次の番号の画像を置き、名前の予測で見つけさせる (予測が効くと分かって、全体の一覧の間隔を空け始める)。</summary>
    private async Task Prove(RemoteMonitor monitor, ISftpSession session, string name = "det_000011.img")
    {
        _remote.Put(name, 100);
        await Steps(monitor, session);
        Assert.Equal(FastDiscoveryMode.Prediction, monitor.FastDiscoveryStatus.Mode);
    }

    [Fact]
    public async Task 一覧が速いサーバーでは動かず_名前だけの一覧は初めに1回だけ試す()
    {
        var options = Options();
        var (tracker, monitor, session) = await Start(options);
        _remote.NameListing = (_, _, _) => AllNames(0.1);
        await Scans(monitor, session, 3);
        await Steps(monitor, session, 3);
        _remote.Put("det_000011.img", 100);
        await Steps(monitor, session, 3);

        Assert.Equal(FastDiscoveryMode.Off, monitor.FastDiscoveryStatus.Mode);
        Assert.False(tracker.IsTracked("det_000011.img"));
        Assert.DoesNotContain("det_000011.img", _remote.SelfLookupNames);
        Assert.Empty(monitor.Adjustments);
        Assert.Equal(TimeSpan.FromSeconds(5), monitor.Fast.StretchWait(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(0.2)));

        // 試した結果は覚えておき、ログに 1 行 (コマンドの文字列つき) と状態に出す。
        Assert.Equal(1, _remote.NameListings);
        Assert.Contains("使えます", monitor.FastDiscoveryStatus.NameListingProbe);
        Assert.Single(_log.Entries, e => e.Message.StartsWith("サーバーで名前だけの一覧", StringComparison.Ordinal) && e.Message.Contains("コマンド: fake", StringComparison.Ordinal));

        // 再接続しても、試し直さない。
        await session.DisposeAsync();
        var again = _remote.Create(options.Connection);
        await again.ConnectAsync(default);
        await Scans(monitor, again, 1);
        await Steps(monitor, again, 3);
        Assert.Equal(1, _remote.NameListings);

        // 一覧が速いので、早く見つける仕組みでは見つけない。全体の一覧でふつうに見つかる。
        Assert.True(tracker.IsTracked("det_000011.img"));
    }

    [Fact]
    public async Task サブフォルダがあるときは_全体の一覧の間隔を空けない()
    {
        // 早く見つける仕組みが探せるのは、取得元の直下の名前だけ。Run のフォルダの中の新しい画像は、全体の一覧でしか見つからないので、
        // その間隔を空けると、気付くのが 60 秒以上遅れる (2026-12-03、codex2 s1 B4)。
        var options = Options(names: false);
        var (_, monitor, session) = await Start(options);
        _listingSeconds = 30;
        await Scans(monitor, session, 2);
        _remote.Put("det_000011.img", 100);
        await Steps(monitor, session);
        Assert.Equal(FastDiscoveryMode.Prediction, monitor.FastDiscoveryStatus.Mode);

        monitor.Fast.ListingCompleted(null, TimeSpan.FromSeconds(30), subfolders: true);
        Assert.Equal(FastDiscoveryMode.SlowWithoutShortcut, monitor.FastDiscoveryStatus.Mode);
        Assert.Contains("サブフォルダの中の新しい画像は、全体の一覧でしか見つけられない", monitor.FastDiscoveryStatus.Text);
        Assert.Equal(TimeSpan.FromSeconds(15), monitor.Fast.StretchWait(TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(30)));
    }

    [Fact]
    public async Task 一覧が遅ければ_名前の予測で見つけ_一覧で見つけたのと同じ経路で追跡する()
    {
        var options = Options(names: false);
        var (tracker, monitor, session) = await Start(options);
        _listingSeconds = 30;
        await Scans(monitor, session, 1);
        Assert.False(monitor.Fast.Active); // 1 回だけの遅れでは入れない
        await Scans(monitor, session, 1);
        Assert.True(monitor.Fast.Active);

        // 予測で 1 枚も見つけていないうちは、全体の一覧の間隔を空けない (予測は始めている)。
        Assert.Equal(FastDiscoveryMode.SlowWithoutShortcut, monitor.FastDiscoveryStatus.Mode);
        Assert.Contains("まだ新しい画像を見つけていない", monitor.FastDiscoveryStatus.Text);
        Assert.Equal(TimeSpan.FromSeconds(15), monitor.Fast.StretchWait(TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(30)));

        // 次の番号が現れたら、全体の一覧を待たずに見つける。
        _remote.Put("det_000011.img", 100);
        await Steps(monitor, session);
        Assert.True(tracker.IsTracked("det_000011.img"));
        Assert.Equal(FastDiscoveryMode.Prediction, monitor.FastDiscoveryStatus.Mode);
        var note = Assert.Single(monitor.Adjustments, a => a.Contains("名前の予測", StringComparison.Ordinal));
        Assert.Contains("一覧に 30 秒かかる (直近 2 回の中央値", note);
        Assert.Contains("det_######.img", note);
        Assert.Contains("全体の一覧は 90 秒ごとに続け", note);
        Assert.Single(_log.Entries, e => e.Message.Contains("名前の予測 (det_######.img) で新しい画像を探しています", StringComparison.Ordinal));

        // 安全網: 一覧の始まりから次の始まりまで、60 秒と一覧の時間 × 3 の長い方。
        Assert.Equal(TimeSpan.FromSeconds(90), monitor.Fast.SafetyNetInterval);
        Assert.Equal(TimeSpan.FromSeconds(60), monitor.Fast.StretchWait(TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(30)));

        // 完成の確認は、個別確認の経路 (いつもの安定待ち) で進む。
        Assert.DoesNotContain(tracker.TakeDueConfirmations(), t => t.File.Name == "det_000011.img"); // まだ安定待ちの時間が来ていない
        _time.Advance(TimeSpan.FromSeconds(3));
        Assert.Contains(tracker.TakeDueConfirmations(), t => t.File.Name == "det_000011.img");

        // その次の番号へ進む。
        _remote.Put("det_000012.img", 100);
        await Steps(monitor, session);
        Assert.True(tracker.IsTracked("det_000012.img"));
    }

    [Fact]
    public async Task 予測で見つからない名前を無いとは扱わず_予測の外の名前は安全網の一覧で拾う()
    {
        var options = Options(names: false);
        var (tracker, monitor, session) = await Start(options);
        _listingSeconds = 30;
        await Scans(monitor, session, 2);
        var before = tracker.GetCounts();

        // 予測した名前はまだ無い。何も変わらない (追跡中のものを消したことにしない)。
        await Steps(monitor, session, 5);
        Assert.Equal(before.Tracked, tracker.GetCounts().Tracked);
        Assert.Contains("det_000011.img", _remote.SelfLookupNames);

        // 番号の飛びの先・別の規則の名前・規則に合わない名前は、予測では見つからないが、全体の一覧で見つかる。
        _remote.Put("det_000500.img", 100);
        _remote.Put("other_77.img", 100);
        _remote.Put("dark.img", 100);
        await Steps(monitor, session, 3);
        Assert.False(tracker.IsTracked("det_000500.img"));
        Assert.False(tracker.IsTracked("dark.img"));
        await Scans(monitor, session, 1);
        Assert.True(tracker.IsTracked("det_000500.img"));
        Assert.True(tracker.IsTracked("other_77.img"));
        Assert.True(tracker.IsTracked("dark.img"));

        // 飛んだ先から、予測を続ける。
        _remote.Put("det_000501.img", 100);
        await Steps(monitor, session);
        Assert.True(tracker.IsTracked("det_000501.img"));
    }

    [Fact]
    public async Task 全体の一覧の途中で見つけた画像を_その一覧の終わりに消えたことにしない()
    {
        var options = Options(names: false);
        var (tracker, monitor, session) = await Start(options);
        _listingSeconds = 30;
        await Scans(monitor, session, 2);

        // 一覧の途中 (この一覧には載らない時刻) に新しい画像が現れ、名前の予測が先に見つける。
        var injected = false;
        _remote.ListingEntries = snapshot => Inject(snapshot);
        IEnumerable<RemoteEntry> Inject(List<RemoteEntry> snapshot)
        {
            foreach (var entry in snapshot)
            {
                yield return entry;
                if (!injected)
                {
                    injected = true;
                    _remote.Put("det_000011.img", 100);
                    monitor.Fast.StepAsync(session, default).GetAwaiter().GetResult();
                    Assert.True(tracker.IsTracked("det_000011.img"));
                }
            }
        }

        await monitor.ScanOnceAsync(session, default);
        Assert.True(injected);
        Assert.True(tracker.IsTracked("det_000011.img"));
        Assert.DoesNotContain(_log.Entries, e => e.Message.Contains("消えた未取得ファイル", StringComparison.Ordinal));
        _remote.ListingEntries = null;
    }

    [Fact]
    public async Task サーバー側で一覧を作るのが遅いなら_間隔を空けている間の一覧は先に出す要求を抑える()
    {
        var options = Options(names: false);
        var (_, monitor, session) = await Start(options);

        // 1 万件の一覧に 30 秒。往復 5 ms × 100 応答では説明できない (サーバー側で作るのが遅い)。
        _remote.ListingMeasurement = _ => ServerProfileTests.Listing(10000, 100, 30, openMs: 5);
        await Scans(monitor, session, 2);
        Assert.Equal(ServerProfileKind.SlowListing, monitor.Profile.Kind);
        await Scans(monitor, session, 1);
        Assert.Equal(options.ListPipelineDepth, _remote.LastPipelineDepth); // 予測がまだ当たっていない (間隔を空けていない)

        await Prove(monitor, session);
        await Scans(monitor, session, 1);
        Assert.Equal(2, _remote.LastPipelineDepth);
        Assert.Contains(monitor.Adjustments, a => a.Contains("先に出しておく要求は 2 までに抑え", StringComparison.Ordinal));

        // 往復が長いのが原因 (サーバー側が遅いとは判定していない) なら、抑えない (抑えると一覧がさらに遅くなる)。
        Assert.Equal(16, monitor.Fast.ListingDepth(16, serverSlow: false));
        Assert.Equal(1, monitor.Fast.ListingDepth(1, serverSlow: true)); // 逐次はそのまま
    }

    [Fact]
    public async Task 規則が無ければ_全体の一覧の間隔は空けず_調整の知らせも出さない()
    {
        var options = Options(names: false);
        var (_, monitor, session) = await Start(options, files: 0);
        _remote.Put("dark.img", 100);
        _remote.Put("flat.img", 100);
        _listingSeconds = 30;
        await Scans(monitor, session, 2);
        Assert.True(monitor.Fast.Active);
        Assert.Equal(FastDiscoveryMode.SlowWithoutShortcut, monitor.FastDiscoveryStatus.Mode);
        Assert.Contains("規則が見つからない", monitor.FastDiscoveryStatus.Text);
        Assert.DoesNotContain(monitor.Adjustments, a => a.Contains("名前の予測", StringComparison.Ordinal));
        Assert.Equal(TimeSpan.FromSeconds(15), monitor.Fast.StretchWait(TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(30)));
    }

    [Fact]
    public async Task 予測が当たらなければ_間隔を空けるのをやめる()
    {
        var options = Options(names: false);
        var (_, monitor, session) = await Start(options);
        _listingSeconds = 30;
        await Scans(monitor, session, 2);
        await Prove(monitor, session);

        // その後の新しい画像は、規則と違う名前で届き続ける (予測では見つからない)。
        _remote.Put("x_a.img", 100);
        _remote.Put("x_b.img", 100);
        await Steps(monitor, session, 2);
        await Scans(monitor, session, 1);
        Assert.Equal(FastDiscoveryMode.SlowWithoutShortcut, monitor.FastDiscoveryStatus.Mode);
        Assert.Contains("予測が当たらない", monitor.FastDiscoveryStatus.Text);
        Assert.Equal(TimeSpan.FromSeconds(15), monitor.Fast.StretchWait(TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(30)));
    }

    [Fact]
    public async Task 一覧が速くなった状態が10回続いたら戻す()
    {
        var options = Options(names: false);
        var (_, monitor, session) = await Start(options);
        _listingSeconds = 30;
        await Scans(monitor, session, 3);
        await Prove(monitor, session);

        // 中央値が 1 秒を下回ってから、10 回続くまでは戻さない (行ったり来たりしない)。
        _listingSeconds = 0.5;
        await Scans(monitor, session, 10);
        Assert.True(monitor.Fast.Active);
        await Scans(monitor, session, 1);
        Assert.False(monitor.Fast.Active);
        Assert.Equal(FastDiscoveryMode.Off, monitor.FastDiscoveryStatus.Mode);
        Assert.DoesNotContain(monitor.Adjustments, a => a.Contains("名前の予測", StringComparison.Ordinal));
        Assert.Equal(TimeSpan.FromSeconds(5), monitor.Fast.StretchWait(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(0.5)));
        Assert.Single(_log.Entries, e => e.Message.Contains("全体の一覧を通常の間隔に戻しました", StringComparison.Ordinal));

        // 閾値の手前 (2.5 秒 < 5 秒) の遅さでは、また入りはしない。
        _listingSeconds = 2.5;
        await Scans(monitor, session, 3);
        Assert.False(monitor.Fast.Active);
    }

    [Fact]
    public async Task 名前だけの一覧が使えれば_規則に合わない新しい名前も見つける()
    {
        var options = Options();
        var (tracker, monitor, session) = await Start(options);
        _remote.NameListing = (_, _, _) => AllNames(0.3);
        _listingSeconds = 30;
        await Scans(monitor, session, 2);
        await Steps(monitor, session);
        Assert.Equal(FastDiscoveryMode.NameListing, monitor.FastDiscoveryStatus.Mode);
        var note = Assert.Single(monitor.Adjustments, a => a.Contains("名前だけの一覧", StringComparison.Ordinal));
        Assert.Contains("新しい名前だけを問い合わせています", note);

        // 規則に合わない名前 (日本語・空白・引用符) も、全体の一覧を待たずに見つける。
        foreach (var name in new[] { "暗い 画像's.img", "flat.img" })
        {
            _remote.Put(name, 100);
        }

        _time.Advance(TimeSpan.FromSeconds(3));
        await Steps(monitor, session);
        Assert.True(tracker.IsTracked("暗い 画像's.img"));
        Assert.True(tracker.IsTracked("flat.img"));

        // 追跡済みの名前は問い合わせない (新しい名前だけ)。
        Assert.Single(_remote.SelfLookupNames, n => n == "flat.img");
    }

    [Fact]
    public async Task 名前だけの一覧でも_取得しないファイルの名前は問い合わせず_追跡に足さない()
    {
        var options = Options() with { ExcludePattern = "*.tmp" };
        var (tracker, monitor, session) = await Start(options);
        _remote.NameListing = (_, _, _) => AllNames(0.3);
        _listingSeconds = 30;
        await Scans(monitor, session, 2);
        await Steps(monitor, session);
        Assert.Equal(FastDiscoveryMode.NameListing, monitor.FastDiscoveryStatus.Mode);

        _remote.Put("flat.img", 100);
        _remote.Put("flat.tmp", 100);
        _time.Advance(TimeSpan.FromSeconds(3));
        await Steps(monitor, session);
        Assert.True(tracker.IsTracked("flat.img"));
        Assert.False(tracker.IsTracked("flat.tmp"));
        Assert.DoesNotContain("flat.tmp", _remote.SelfLookupNames);
    }

    [Fact]
    public async Task 名前の予測でも_取得しないファイルの名前は問い合わせない()
    {
        // 規則 det_######.img の次の番号でも、取得しない名前に合えば問い合わせない (その次の番号は問い合わせる)。
        var options = Options(names: false) with { ExcludePattern = "det_000011.img" };
        var (tracker, monitor, session) = await Start(options);
        _listingSeconds = 30;
        await Scans(monitor, session, 2);
        Assert.True(monitor.Fast.Active);
        _remote.Put("det_000011.img", 100);
        _remote.Put("det_000012.img", 100);
        await Steps(monitor, session);
        Assert.True(tracker.IsTracked("det_000012.img"));
        Assert.False(tracker.IsTracked("det_000011.img"));
        Assert.DoesNotContain("det_000011.img", _remote.SelfLookupNames);
    }

    [Fact]
    public async Task 名前だけの一覧が全体の一覧の半分より遅ければ_名前の予測だけを使う()
    {
        var options = Options();
        var (_, monitor, session) = await Start(options);
        _remote.NameListing = (_, _, _) => AllNames(20); // ログイン用のシェルの準備に時間がかかる
        _listingSeconds = 30;
        await Scans(monitor, session, 2);
        await Steps(monitor, session);
        Assert.NotEqual(FastDiscoveryMode.NameListing, monitor.FastDiscoveryStatus.Mode);
        await Prove(monitor, session);
        Assert.Contains("使えます", monitor.FastDiscoveryStatus.NameListingProbe);
    }

    public static TheoryData<string> Failures => ["timeout", "refused", "malformed", "mismatch", "missing", "unsupported"];

    [Theory]
    [MemberData(nameof(Failures))]
    public async Task 名前だけの一覧が使えなければ_名前の予測に戻り_取得は続く(string failure)
    {
        var options = Options();
        var (tracker, monitor, session) = await Start(options);
        _remote.NameListing = failure switch
        {
            "timeout" => (_, _, _) => Task.FromResult(new NameListingResult { Status = NameListingStatus.TimedOut, Command = "fake", Detail = "10 秒以内に返りませんでした" }),
            "refused" => (_, _, _) => Task.FromResult(new NameListingResult { Status = NameListingStatus.Refused, Command = "fake", Detail = "拒まれた" }),
            "malformed" => (_, _, _) => Task.FromResult(new NameListingResult { Status = NameListingStatus.Malformed, Command = "fake", Detail = "印がありません" }),
            // 全体の一覧にある名前が、名前だけの一覧に出ない (隠しファイル・リンクの扱いの違いなど)。
            "mismatch" => (_, _, _) => Task.FromResult(new NameListingResult { Status = NameListingStatus.Ok, Command = "fake", Names = [.. _remote.Names().Skip(1)], Elapsed = TimeSpan.FromSeconds(0.1) }),
            // 名前だけの一覧にだけあり、問い合わせても無い名前 (文字コードの違いなど)。
            "missing" => (_, _, _) => Task.FromResult(new NameListingResult { Status = NameListingStatus.Ok, Command = "fake", Names = [.. _remote.Names(), "det_00000?.img"], Elapsed = TimeSpan.FromSeconds(0.1) }),
            _ => null,
        };

        await Scans(monitor, session, 1);
        await Steps(monitor, session);
        Assert.Contains("使えません", monitor.FastDiscoveryStatus.NameListingProbe);
        if (failure is "malformed")
        {
            Assert.Equal(2, _remote.NameListings); // find がだめなら ls -f も試す
        }
        else if (failure is "timeout" or "refused")
        {
            Assert.Equal(1, _remote.NameListings); // 返ってこない・断られたなら、もう一つも同じ
        }

        _listingSeconds = 30;
        await Scans(monitor, session, 2);
        var listings = _remote.NameListings;
        await Prove(monitor, session);
        await Steps(monitor, session, 2);
        Assert.True(tracker.IsTracked("det_000011.img"));
        Assert.Equal(listings, _remote.NameListings); // 使えないと分かった後は、もう送らない
    }

    [Fact]
    public async Task 使えていた名前だけの一覧が後で失敗したら_この監視の間は使わない()
    {
        var options = Options();
        var (tracker, monitor, session) = await Start(options);
        var fail = false;
        _remote.NameListing = (_, _, _) => fail
            ? Task.FromResult(new NameListingResult { Status = NameListingStatus.TimedOut, Command = "fake", Detail = "返りません" })
            : AllNames(0.2);
        _listingSeconds = 30;
        await Scans(monitor, session, 2);
        await Steps(monitor, session);
        Assert.Equal(FastDiscoveryMode.NameListing, monitor.FastDiscoveryStatus.Mode);

        fail = true;
        _time.Advance(TimeSpan.FromSeconds(5));
        await Steps(monitor, session);
        Assert.NotEqual(FastDiscoveryMode.NameListing, monitor.FastDiscoveryStatus.Mode);
        Assert.Single(_log.Entries, e => e.Message.Contains("使えていた名前だけの一覧が失敗しました", StringComparison.Ordinal));
        var listings = _remote.NameListings;
        fail = false;
        _time.Advance(TimeSpan.FromSeconds(10));
        await Steps(monitor, session, 3);
        Assert.Equal(listings, _remote.NameListings);

        // 予測は続く。
        await Prove(monitor, session);
        Assert.True(tracker.IsTracked("det_000011.img"));
    }

    [Fact]
    public async Task 安全網の一覧と並べて照合し続け_合わなくなったら使わない()
    {
        var options = Options();
        var (_, monitor, session) = await Start(options);
        var hide = false;
        _remote.NameListing = (_, _, _) => Task.FromResult(new NameListingResult
        {
            Status = NameListingStatus.Ok,
            Command = "fake",
            Names = [.. _remote.Names().Where(n => !hide || n != "det_000003.img")],
            Elapsed = TimeSpan.FromSeconds(0.2),
        });
        _listingSeconds = 30;
        await Scans(monitor, session, 2);
        await Steps(monitor, session);
        Assert.Equal(FastDiscoveryMode.NameListing, monitor.FastDiscoveryStatus.Mode);

        hide = true;
        await Scans(monitor, session, 1);
        _time.Advance(TimeSpan.FromSeconds(5));
        await Steps(monitor, session);
        Assert.NotEqual(FastDiscoveryMode.NameListing, monitor.FastDiscoveryStatus.Mode);
        Assert.Contains(_log.Entries, e => e.Message.Contains("全体の一覧と名前が合いません", StringComparison.Ordinal));
    }

    [Fact]
    public async Task シンボリックリンクも_リンクとして追跡に足す()
    {
        var options = Options(names: false);
        var (tracker, monitor, session) = await Start(options);
        _listingSeconds = 30;
        await Scans(monitor, session, 2);
        _remote.PutLink("det_000011.img", FakeRemote.ContentFor("t", 100));
        await Steps(monitor, session);
        Assert.True(tracker.IsTracked("det_000011.img"));
        Assert.True(tracker.IsLink("det_000011.img"));

        // リンクを取らない設定では、足さない (全体の一覧が、取らなかった件数として数える)。
        var off = new FastDiscoveryTests();
        try
        {
            var (otherTracker, otherMonitor, otherSession) = await off.Start(off.Options(names: false) with { FollowSymlinks = false });
            off._listingSeconds = 30;
            await off.Scans(otherMonitor, otherSession, 2);
            off._remote.PutLink("det_000011.img", FakeRemote.ContentFor("t", 100));
            await off.Steps(otherMonitor, otherSession);
            Assert.False(otherTracker.IsTracked("det_000011.img"));
        }
        finally
        {
            off.Dispose();
        }
    }

    [Fact]
    public async Task 間隔を空けている間は_直近に取得した画像を確かめ直し_書き足しに気付く()
    {
        var options = Options(names: false);
        var (tracker, monitor, session) = await Start(options);
        await Scans(monitor, session, 1);
        _time.Advance(TimeSpan.FromSeconds(3));
        await Scans(monitor, session, 1);
        Assert.True(tracker.TryDequeue(out var file, out _, out _));
        tracker.MarkCompleted(file, _dir.File(file.Name));
        _listingSeconds = 30;
        await Scans(monitor, session, 2);
        await Prove(monitor, session);

        // 取得した後で、サーバー側で書き足された。全体の一覧を待たずに気付く。
        _remote.Put(file.Name, 200);
        _time.Advance(TimeSpan.FromSeconds(10));
        await Steps(monitor, session);
        Assert.Equal(1, tracker.GetCounts().ChangedAfterCompletion);
    }

    [Fact]
    public async Task 停止すると_名前だけの一覧と問い合わせは残らない()
    {
        var options = Options();
        var (_, monitor, session) = await Start(options);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _remote.NameListing = async (_, _, token) =>
        {
            entered.TrySetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, token);
            }
            finally
            {
                released.TrySetResult();
            }

            return new NameListingResult { Status = NameListingStatus.Ok };
        };

        using var stop = new CancellationTokenSource();
        var run = monitor.RunAsync(session, stop.Token);
        for (var i = 0; i < 200 && !entered.Task.IsCompleted; i++)
        {
            _time.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(10);
        }

        Assert.True(entered.Task.IsCompleted, "名前だけの一覧が始まりませんでした");
        Assert.Contains("新しい画像の名前の問い合わせ", monitor.UnfinishedParts);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(10)));
        await released.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(monitor.UnfinishedParts);
    }

    [Fact]
    public async Task 両方の道を止める設定なら_何もしない()
    {
        var options = Options(predict: false, names: false);
        var (tracker, monitor, session) = await Start(options);
        _remote.NameListing = (_, _, _) => AllNames(0.1);
        _listingSeconds = 30;
        await Scans(monitor, session, 3);
        _remote.Put("det_000011.img", 100);
        await Steps(monitor, session, 3);
        Assert.Equal(0, _remote.NameListings);
        Assert.False(tracker.IsTracked("det_000011.img"));
        Assert.Equal(FastDiscoveryMode.Off, monitor.FastDiscoveryStatus.Mode);
    }

    [Fact]
    public void 中央値は_2件なら短い方()
    {
        Assert.Equal(TimeSpan.FromSeconds(1), FastDiscovery.Median([TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(9)]));
        Assert.Equal(TimeSpan.FromSeconds(3), FastDiscovery.Median([TimeSpan.FromSeconds(9), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3)]));
        Assert.Equal(TimeSpan.Zero, FastDiscovery.Median([]));
    }
}
