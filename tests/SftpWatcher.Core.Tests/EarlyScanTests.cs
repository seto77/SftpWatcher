using Microsoft.Extensions.Time.Testing;
using SftpWatcher.Core;
using SftpWatcher.Core.Sftp;

namespace SftpWatcher.Core.Tests;

/// <summary>
/// 変化の兆しで、次の走査を早める (RemoteMonitor.EarlyScan.cs。2026-12-04 作者の決定「両方」の 2 つ目)。
/// 監視の繰り返し (RunAsync) を、試験の時計で少しずつ進めて確かめる。サーバー側のフォルダの更新日時は、本物と同じく、
/// 中に名前を作る・消すと、その秒に変わる (FakeRemote.FolderClock)。間隔は 5 秒。
/// </summary>
public sealed class EarlyScanTests : IDisposable
{
    private const string RootPath = "/xustrg0/2026A8001";

    private readonly TempDirectory _dir = new();
    private readonly FakeRemote _remote = new() { Root = RootPath };
    private readonly ListLog _log = new();
    private static readonly DateTimeOffset Start = new(2026, 12, 4, 0, 0, 0, TimeSpan.Zero);
    private readonly FakeTimeProvider _time = new(Start);
    private LocalFileStore? _store;
    private CancellationTokenSource? _stop;
    private Task? _run;

    public EarlyScanTests() => _remote.FolderClock = () => _time.GetUtcNow().UtcDateTime;

    public void Dispose()
    {
        _stop?.Cancel();
        try
        {
            _run?.Wait(TimeSpan.FromSeconds(5));
        }
        catch (AggregateException)
        {
            // 止めたときの例外 (キャンセル) は捨てる。
        }

        _stop?.Dispose();
        _store?.Dispose();
        _dir.Dispose();
    }

    private WatchOptions Options(bool early = true) => new()
    {
        Connection = new ConnectionSettings { Host = "fake", UserName = "u", Password = "p" },
        RemoteDirectory = RootPath,
        LocalDirectory = _dir.Path,
        ScanInterval = TimeSpan.FromSeconds(5),
        StabilityInterval = TimeSpan.FromSeconds(2),
        MinimumFreeSpace = 0,
        AutoRefetchChanged = false,
        ContentRecheckDelays = [],
        EarlyScanOnChange = early,
    };

    private sealed record Rig(FileStateTracker Tracker, RemoteMonitor Monitor, ISftpSession Session);

    private async Task<Rig> CreateAsync(WatchOptions? options = null)
    {
        options ??= Options();
        _store = new LocalFileStore(_dir.Path, "id");
        _store.Initialize();
        var tracker = new FileStateTracker(options, _store, _time);
        var monitor = new RemoteMonitor(options, tracker, new WatcherMetrics(_time), _log, _time, _store)
        {
            FolderSkip = new RemoteMonitor.FolderSkipTuning { Newest = 0, Settle = TimeSpan.FromSeconds(5) },
        };
        var session = _remote.Create(options.Connection);
        await session.ConnectAsync(default);
        return new Rig(tracker, monitor, session);
    }

    /// <summary>監視の繰り返しを始める (最初の走査は、すぐに行われる)。</summary>
    private async Task RunAsync(Rig rig)
    {
        _stop = new CancellationTokenSource();
        _run = rig.Monitor.RunAsync(rig.Session, _stop.Token);
        await Task.Delay(50);
    }

    /// <summary>試験の時計を、始めからの時刻 <paramref name="seconds"/> 秒まで、0.1 秒ずつ進める (進めるたびに、監視に動く時間を与える)。</summary>
    private async Task Until(double seconds)
    {
        var until = Start + TimeSpan.FromSeconds(seconds);
        while (_time.GetUtcNow() < until)
        {
            _time.Advance(TimeSpan.FromMilliseconds(100));
            await Task.Delay(10);
        }

        Assert.False(_run?.IsCompleted ?? false, "監視が止まりました: " + _run?.Exception?.GetBaseException().Message);
    }

    /// <summary>取得元の一覧の回数 (= 走査の回数)。</summary>
    private int Scans() => _remote.ListedPaths.Count(path => path == RootPath);

    /// <summary>詳しいログ (Debug) に、この文を含む行があるか。</summary>
    private bool Detail(string text) => _log.DetailEntries.Any(e => e.Message.Contains(text, StringComparison.Ordinal));

    private async Task StopAsync()
    {
        _stop!.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _run!.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task 新しいRunのフォルダができたら_間隔を待たずに走査する()
    {
        _remote.Put("100001/a.img", 100);
        _remote.Put("100001/b.img", 100);
        var rig = await CreateAsync();
        await RunAsync(rig);
        await Until(1.2);
        Assert.Equal(1, Scans());

        // 1 秒後に、新しい Run のフォルダができる (取得元の更新日時が変わる)。いつもの走査 (5 秒後) を待たずに見つける。
        _remote.Put("100002/a.img", 100);
        await Until(2.5);
        Assert.Equal(2, Scans());
        Assert.True(rig.Tracker.IsTracked("100002/a.img"), "新しい Run のファイルを見つける");
        Assert.True(Detail("取得元の更新日時が変わったので"), "早めた理由を記録する");

        // 早めた後は、変化が無ければ早めない。いつもの走査は、いつもの間隔どおり (最初の走査から 5 秒後)。
        await Until(4.8);
        Assert.Equal(2, Scans());
        await Until(5.5);
        Assert.Equal(3, Scans());
        await Until(9.8);
        Assert.Equal(3, Scans());
        await StopAsync();
    }

    [Fact]
    public async Task いま書いているRunに2件目ができたら_間隔を待たずに走査する()
    {
        _remote.Put("100001/a.img", 100);
        _time.Advance(TimeSpan.FromSeconds(10));
        _remote.Put("100002/a.img", 100);
        var rig = await CreateAsync();
        await RunAsync(rig);
        await Until(11.2);
        Assert.Equal(1, Scans());

        // いちばん新しい Run (100002) に 2 件目。取得元の更新日時は変わらない (フォルダの中の名前が増えただけ)。
        _remote.Put("100002/b.img", 100);
        await Until(12.5);
        Assert.Equal(2, Scans());
        Assert.True(rig.Tracker.IsTracked("100002/b.img"), "2 件目を見つける");
        Assert.True(Detail("サブフォルダ " + RootPath + "/100002 の更新日時が変わったので"), "早めた理由を記録する");
        await StopAsync();
    }

    [Fact]
    public async Task 変化が無ければ_いつもの間隔で走査する()
    {
        _remote.Put("100001/a.img", 100);
        _remote.Put("100001/b.img", 100);
        var rig = await CreateAsync();
        await RunAsync(rig);
        await Until(4.8);
        Assert.Equal(1, Scans());
        Assert.True(_remote.FolderSignLookups > 0, "走査と走査の間に、更新日時を確かめる");
        await Until(5.5);
        Assert.Equal(2, Scans());
        await Until(14.8);
        Assert.Equal(3, Scans());
        await StopAsync();

        // 確かめるのは、取得元と、いちばん新しいサブフォルダだけ。
        Assert.Equal(["", "100001"], _remote.FolderSignNames.Distinct().Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task 早めない設定なら_更新日時を確かめない()
    {
        _remote.Put("100001/a.img", 100);
        var rig = await CreateAsync(Options(early: false));
        await RunAsync(rig);
        await Until(1.2);
        _remote.Put("100002/a.img", 100);
        await Until(4.8);
        Assert.Equal(1, Scans());
        Assert.Equal(0, _remote.FolderSignLookups);
        await Until(5.5);
        Assert.Equal(2, Scans());
        await StopAsync();
    }

    [Fact]
    public async Task 問い合わせの答えが返らなくても_いつもの走査は遅れず_答えが来るまで次を出さない()
    {
        _remote.Put("100001/a.img", 100);
        var rig = await CreateAsync();
        var hold = _remote.HoldNextTarget("");
        await RunAsync(rig);
        await Until(4.8);
        Assert.True(hold.Started.IsCompleted, "取得元の更新日時を問い合わせた");
        Assert.Equal(1, Scans());

        // 期限 (2 秒) で待つのはやめるが、答えが来るまでは、次の問い合わせを出さない (サーバーの中で詰まった問い合わせを重ねない)。
        Assert.Equal(1, _remote.FolderSignLookups);
        await Until(5.5);
        Assert.Equal(2, Scans());
        await Until(9.8);
        Assert.Equal(2, Scans());
        Assert.Equal(1, _remote.FolderSignLookups);

        // 答えが来たら、また確かめる。
        hold.Release();
        await Until(10.5);
        Assert.Equal(3, Scans());
        await Until(12.0);
        Assert.True(_remote.FolderSignLookups > 1, "答えが来た後は、また確かめる");
        await StopAsync();
    }

    [Fact]
    public async Task 一覧に点が無いサーバーでも_問い合わせどうしを比べて早める()
    {
        _remote.ListsDots = false;
        _remote.Put("100001/a.img", 100);
        var rig = await CreateAsync();
        await RunAsync(rig);
        await Until(1.2);
        Assert.Equal(1, Scans());
        _remote.Put("100002/a.img", 100);
        await Until(2.5);
        Assert.Equal(2, Scans());
        await Until(4.8);
        Assert.Equal(2, Scans());
        await Until(5.5);
        Assert.Equal(3, Scans());
        await StopAsync();
    }

    [Fact]
    public async Task 一覧の点の日時が問い合わせと食い違うサーバーでも_早めるのは変化ごとに1回まで()
    {
        // 一覧の「.」に、本当の値と違う日時を返すサーバー。最初の 1 回は空振りで早めるが、続けては早めない。
        _remote.DotTime = _ => new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        _remote.Put("100001/a.img", 100);
        var rig = await CreateAsync();
        await RunAsync(rig);
        await Until(1.5);
        Assert.Equal(2, Scans());

        // 次は、いつもの間隔どおり (最初の走査から 5 秒後)。
        await Until(4.8);
        Assert.Equal(2, Scans());
        await Until(5.5);
        Assert.Equal(3, Scans());

        // 本当の変化では、早める。その後のいつもの走査は、いつもの間隔どおり (10 秒)。
        _remote.Put("100002/a.img", 100);
        await Until(6.8);
        Assert.Equal(4, Scans());
        await Until(9.8);
        Assert.Equal(4, Scans());
        await Until(10.5);
        Assert.Equal(5, Scans());
        await Until(14.8);
        Assert.Equal(5, Scans());
        await StopAsync();
    }

    [Fact]
    public async Task 取得元がフォルダとして答えないサーバーでは_早めるのをやめる()
    {
        _remote.Put("100001/a.img", 100);
        _remote.TargetAnswer = (name, answer) => name.Length == 0 ? null : answer;
        var rig = await CreateAsync();
        await RunAsync(rig);
        await Until(4.8);
        Assert.Equal(1, Scans());
        Assert.Equal(1, _remote.FolderSignLookups);
        Assert.True(Detail("変化の兆しで走査を早めることはせず"), "やめたことを記録する");
        await Until(5.5);
        Assert.Equal(2, Scans());
        await Until(9.8);
        Assert.Equal(1, _remote.FolderSignLookups);
        await StopAsync();
    }

    [Fact]
    public async Task 取得元が途中からフォルダとして答えなくなったら_1回だけ早めて_その後はやめる()
    {
        _remote.Put("100001/a.img", 100);
        var rig = await CreateAsync();
        await RunAsync(rig);
        await Until(1.2);
        Assert.Equal(1, Scans());

        // 取得元の問い合わせに、フォルダとして答えなくなる (消えた・置き場が外れた、など)。1 回早めて走査に知らせ、その後は早めない。
        _remote.TargetAnswer = (name, answer) => name.Length == 0 ? null : answer;
        await Until(2.0);
        Assert.Equal(2, Scans());
        Assert.True(Detail("フォルダとして答えなくなりました"), "やめたことを記録する");
        var asked = _remote.FolderSignLookups;
        await Until(4.8);
        Assert.Equal(2, Scans());
        await Until(9.8);
        Assert.Equal(3, Scans());
        Assert.Equal(asked, _remote.FolderSignLookups);
        await StopAsync();
    }

    [Fact]
    public async Task 間を空けているフォルダには_更新日時を問い合わせない()
    {
        _remote.Put("100001/a.img", 100);
        _time.Advance(TimeSpan.FromSeconds(1));
        _remote.Put("100003/first.img", 100);
        // 1 つずつ読む (同時に読んでいた一覧の接続断は、どのフォルダにも数えないので、2 回では間を空けない。ReadAheadTests)。
        var rig = await CreateAsync(Options() with { FolderReadAhead = 1 });

        // 100003 の中を読むと、接続が切れる。2 回続けて切れて、間を空ける。
        _remote.ListingEntries = entries => entries.Any(e => e.Name == "first.img") ? throw new SftpConnectionLostException("応答がありません") : entries;
        for (var i = 0; i < 2; i++)
        {
            await Assert.ThrowsAsync<SftpConnectionLostException>(() => rig.Monitor.ScanOnceAsync(rig.Session, default));
        }

        // 監視を続ける。いちばん新しいサブフォルダは 100003 だが、そこへは問い合わせない (取得元には問い合わせる)。
        await RunAsync(rig);
        await Until(5.8);
        await StopAsync();
        Assert.Contains("", _remote.FolderSignNames);
        Assert.DoesNotContain("100003", _remote.FolderSignNames);
    }

    [Fact]
    public async Task 早めた走査の直後に同じ秒のうちにできた2件目も_いつもの間隔で見つける()
    {
        _remote.Put("100001/a.img", 100);
        var rig = await CreateAsync();
        await RunAsync(rig);

        // 4.1 秒に新しい Run と 1 件目。4.5 秒の問い合わせで気付いて早める。4.7 秒の 2 件目は、Run の更新日時が同じ「4 秒」のままなので、
        // 問い合わせでは気付けない。それでも、いつもの間隔の走査 (5 秒) は遅らせないので、そこで見つける (0.3.0 より遅くしない。codex2 k7 A1)。
        await Until(4.1);
        _remote.Put("100002/a.img", 100);
        await Until(4.7);
        Assert.Equal(2, Scans());
        _remote.Put("100002/b.img", 100);
        await Until(5.4);
        Assert.Equal(3, Scans());
        Assert.True(rig.Tracker.IsTracked("100002/b.img"), "2 件目を、いつもの間隔の走査で見つける");
        await StopAsync();
    }

    [Fact]
    public async Task いちばん新しいRunがフォルダとして答えなくても_早めるのは1回まで()
    {
        _remote.Put("100001/a.img", 100);
        _remote.TargetAnswer = (name, answer) => name == "100001" && answer is { } entry ? entry with { Kind = RemoteEntryKind.Unknown } : answer;
        var rig = await CreateAsync();
        await RunAsync(rig);
        await Until(1.2);
        Assert.Equal(2, Scans());
        await Until(4.8);
        Assert.Equal(2, Scans());
        await Until(9.8);
        Assert.Equal(3, Scans());
        await StopAsync();
    }

    [Theory]
    [InlineData(10, 10, null, false)] // 一覧の値と同じ
    [InlineData(11, 10, null, true)] // 一覧の後に変わった (まだ問い合わせていない)
    [InlineData(11, 10, 10, true)] // 前の問い合わせからも変わった
    [InlineData(11, 10, 11, false)] // 前の問い合わせと同じ (一覧の値の付け方が違うサーバー。一覧の時点から変わっていない)
    [InlineData(11, 11, 10, false)] // 一覧より前に変わり、一覧で見た
    [InlineData(11, null, null, false)] // 比べる元が無い (いまの値を覚えるだけ)
    [InlineData(11, null, 10, true)] // 一覧に値が無いサーバーで、前の問い合わせから変わった
    [InlineData(11, null, 11, false)]
    public void 一覧の後に変わったかの判定(int current, int? listed, int? asked, bool changed)
    {
        static DateTime At(int second) => Start.UtcDateTime.AddSeconds(second);
        Assert.Equal(changed, RemoteMonitor.ChangedSinceListing(At(current), listed is { } l ? At(l) : null, asked is { } a ? At(a) : null));
    }
}
