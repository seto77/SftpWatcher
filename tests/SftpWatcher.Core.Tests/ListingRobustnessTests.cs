using System.Runtime.CompilerServices;
using Microsoft.Extensions.Time.Testing;
using SftpWatcher.Core;
using SftpWatcher.Core.Sftp;

namespace SftpWatcher.Core.Tests;

/// <summary>
/// 列挙まわりの備え: 終わりの合図が届かない列挙の打ち切り、最初の一覧の途中で接続を切るサーバーでの逐次への切り替え、
/// 取得済みリンクの確かめ直しの公平さ。
/// </summary>
public sealed class ListingRobustnessTests : IDisposable
{
    private static readonly DateTime T0 = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private readonly TempDirectory _dir = new();
    private readonly FakeRemote _remote = new();
    private readonly ListLog _log = new();

    public void Dispose() => _dir.Dispose();

    // ---------------------------------------------------------------- 終わらない列挙

    private static long? StoppedAt(IEnumerable<string> names)
    {
        var guard = new ListingCycleGuard();
        foreach (var name in names)
        {
            if (guard.Note(name))
            {
                return guard.Count;
            }
        }

        return null;
    }

    private static IEnumerable<string> Names(int count, string prefix = "f") => Enumerable.Range(0, count).Select(i => $"{prefix}{i:D6}.img");

    private static IEnumerable<string> Forever(IEnumerable<string> cycle)
    {
        while (true)
        {
            foreach (var name in cycle)
            {
                yield return name;
            }
        }
    }

    [Fact]
    public void 正常な一覧は_10万件でも打ち切らない()
    {
        Assert.Null(StoppedAt(Names(100_000)));

        // 同じ名前を 2 回返す機器 (全部の名前が 2 回ずつ / 一覧の最後にもう一度 "." と "..") でも、打ち切らない。
        Assert.Null(StoppedAt(Names(5000).SelectMany(name => new[] { name, name })));
        Assert.Null(StoppedAt(new[] { ".", ".." }.Concat(Names(5000)).Concat([".", ".."])));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(100)]
    [InlineData(10_000)]
    public void 最後の応答を繰り返すサーバーは_周期の数倍で打ち切る(int page)
    {
        // 3 万件を正しく返した後、最後の応答 (page 件) を、終わりの合図なしに繰り返す。
        var stopped = StoppedAt(Names(30_000).Concat(Forever(Names(page, "last"))));
        Assert.NotNull(stopped);
        Assert.True(stopped <= 30_000 * 4 + (page * 16), $"{stopped:N0} 件で打ち切った");
    }

    [Fact]
    public void 一覧の全体を最初から繰り返すサーバーも_打ち切る()
    {
        var stopped = StoppedAt(Forever(new[] { ".", ".." }.Concat(Names(10_000))));
        Assert.NotNull(stopped);
        Assert.True(stopped <= 10_002 * 16, $"{stopped:N0} 件で打ち切った");
    }

    [Fact]
    public void 空の応答が続いたら打ち切り_項目が届けば数え直す()
    {
        var guard = new ListingCycleGuard();
        for (var i = 0; i < ListingCycleGuard.MaxEmptyResponses - 1; i++)
        {
            Assert.False(guard.NoteEmptyResponse());
        }

        Assert.False(guard.Note("a.img")); // 項目が届いた
        for (var i = 0; i < ListingCycleGuard.MaxEmptyResponses - 1; i++)
        {
            Assert.False(guard.NoteEmptyResponse());
        }

        Assert.True(guard.NoteEmptyResponse());
    }

    // ---------------------------------------------------------------- 最初の一覧の途中で接続を切るサーバー

    private sealed class DepthSensitive(ISftpSession inner, Func<int, bool> drop, List<int> depths) : DelegatingSession(inner)
    {
        public override IAsyncEnumerable<RemoteEntry> ListDirectoryAsync(string path, int pipelineDepth, CancellationToken cancellationToken)
        {
            lock (depths)
            {
                depths.Add(pipelineDepth);
            }

            return drop(pipelineDepth) ? Dropped(cancellationToken) : base.ListDirectoryAsync(path, pipelineDepth, cancellationToken);
        }

        private static async IAsyncEnumerable<RemoteEntry> Dropped([EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            throw new SftpConnectionLostException("一覧取得: サーバーが接続を閉じました。");
#pragma warning disable CS0162 // 到達できないコード (列挙子にするための yield)
            yield break;
#pragma warning restore CS0162
        }
    }

    private WatchOptions Options() => new()
    {
        Connection = new ConnectionSettings { Host = "fake", UserName = "u", Password = "p" },
        RemoteDirectory = "/data/run1",
        LocalDirectory = _dir.Path,
        ScanInterval = TimeSpan.FromSeconds(1),
        StabilityInterval = TimeSpan.FromMilliseconds(500),
        MinimumFreeSpace = 0,
        TransferConcurrency = 1,
        TransferConnections = 1,
        ListPipelineDepth = 16,
    };

    private static async Task Advance(FakeTimeProvider time, Func<bool> until, string what, int rounds = 4000)
    {
        for (var i = 0; i < rounds && !until(); i++)
        {
            time.Advance(TimeSpan.FromMilliseconds(250));
            await Task.Delay(5);
        }

        Assert.True(until(), "時間内に条件が成り立ちませんでした: " + what);
    }

    private static List<int> Snapshot(List<int> depths)
    {
        lock (depths)
        {
            return [.. depths];
        }
    }

    [Fact]
    public async Task 設定値の深さで接続を切るサーバーでは_2回続けて切れたら逐次で試し_取得できる()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var depths = new List<int>();
        _remote.Put("a.img", 4000);
        var factory = new WrappingFactory(_remote, (inner, _) => new DepthSensitive(inner, depth => depth > 1, depths));
        await using var controller = new WatcherController(Options(), factory, _log, time);
        controller.Start();

        await Advance(time, () => controller.GetStatus().Counts.Completed == 1, "逐次に切り替えた後の取得");

        var seen = Snapshot(depths);
        Assert.Equal([16, 16, 1], seen.Take(3));
        Assert.All(seen.Skip(2), depth => Assert.Equal(1, depth)); // 取得できた後も、逐次のまま
        Assert.True(_log.Contains("一覧取得を 1 件ずつの要求 (逐次) で試します"));
        Assert.True(_log.Contains("逐次のまま続けます"));
        Assert.Contains(controller.GetStatus().Adjustments, note => note.Contains("逐次", StringComparison.Ordinal));
        Assert.Equal(FakeRemote.ContentFor("a.img", 4000), File.ReadAllBytes(_dir.File("a.img")));
    }

    [Fact]
    public async Task 逐次でも切れるなら_深さのせいではないので_設定値へ戻す()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var depths = new List<int>();
        var attempts = 0;
        _remote.Put("a.img", 4000);

        // 回線の不調: 深さに関係なく、最初の 4 回は一覧の途中で切れる。
        var factory = new WrappingFactory(_remote, (inner, _) => new DepthSensitive(inner, _ => Interlocked.Increment(ref attempts) <= 4, depths));
        await using var controller = new WatcherController(Options(), factory, _log, time);
        controller.Start();

        await Advance(time, () => controller.GetStatus().Counts.Completed == 1, "回線が戻った後の取得");

        var seen = Snapshot(depths);
        Assert.Equal([16, 16, 1, 1, 16], seen.Take(5));
        Assert.All(seen.Skip(4), depth => Assert.Equal(16, depth));
        Assert.True(_log.Contains("設定値の方法へ戻します"));
        Assert.DoesNotContain(controller.GetStatus().Adjustments, note => note.Contains("逐次", StringComparison.Ordinal));
    }

    [Fact]
    public async Task 一度成功した後の切断では_逐次に切り替えない()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var depths = new List<int>();
        var failing = false;
        _remote.Put("a.img", 4000);
        var factory = new WrappingFactory(_remote, (inner, _) => new DepthSensitive(inner, _ => Volatile.Read(ref failing), depths));
        await using var controller = new WatcherController(Options(), factory, _log, time);
        controller.Start();
        await Advance(time, () => controller.GetStatus().Counts.Completed == 1, "最初の取得");

        // その後、回線の不調で、一覧の途中の切断が続く。
        Volatile.Write(ref failing, true);
        var before = Snapshot(depths).Count;
        await Advance(time, () => Snapshot(depths).Count >= before + 4, "切断の繰り返し");
        Volatile.Write(ref failing, false);
        _remote.Put("b.img", 4000);
        await Advance(time, () => controller.GetStatus().Counts.Completed == 2, "回線が戻った後の取得");

        Assert.All(Snapshot(depths), depth => Assert.Equal(16, depth));
        Assert.False(_log.Contains("(逐次) で試します"));
        Assert.DoesNotContain(controller.GetStatus().Adjustments, note => note.Contains("逐次", StringComparison.Ordinal));
    }

    // ---------------------------------------------------------------- 取得済みリンクの確かめ直しの公平さ

    private static string Name(int i) => $"f{i:D2}.img";

    private static RemoteEntry Entry(int i) => new(Name(i), 1000, T0.AddSeconds(i), RemoteEntryKind.File);

    [Fact]
    public void 読めないリンク群が予定の枠を埋め続けても_期限の来た正常なリンクに順番が回る()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(T0.AddDays(1)));
        var options = new WatchOptions
        {
            Connection = new ConnectionSettings { Host = "h", UserName = "u", Password = "p" },
            RemoteDirectory = "/data",
            LocalDirectory = _dir.Path,
            StabilityInterval = TimeSpan.FromSeconds(2),
            TransferOrder = TransferOrder.NewestFirst,
            LinkRecheckRecent = 0,
            LinkRecheckPerScan = 4, // 予定の枠 4 件 (うち公平の枠 1 件)
            LinkRecheckRotation = 0,
        };
        using var store = new LocalFileStore(_dir.Path, "id");
        store.Initialize();
        var tracker = new FileStateTracker(options, store, time);

        // 6 件のリンクを取得済みにする。新しい順に取得するので、5・6 番 (更新日時が新しい) が先に取得済みになる。
        long scan = 1;
        for (var i = 1; i <= 6; i++)
        {
            tracker.Observe(Entry(i), scan, viaLink: true);
        }

        time.Advance(TimeSpan.FromSeconds(3));
        scan++;
        for (var i = 1; i <= 6; i++)
        {
            tracker.Observe(Entry(i), scan, viaLink: true);
        }

        while (tracker.TryDequeue(out var file, out _, out _))
        {
            time.Advance(TimeSpan.FromSeconds(1));
            tracker.MarkCompleted(file, _dir.File(file.Name));
        }

        // 3〜6 番は、先が読めなくなった (確かめ直しが毎回失敗する)。更新日時が新しいので、新しい順の枠は、この 4 件で埋まる。
        // 1・2 番は正常。走査の間隔は、失敗の後の待ち (最大 60 秒) より長い。
        var checkedHealthy = new HashSet<string>(StringComparer.Ordinal);
        for (var round = 0; round < 6; round++)
        {
            time.Advance(TimeSpan.FromMinutes(5));
            scan++;
            for (var i = 1; i <= 6; i++)
            {
                tracker.NoteLinkSeen(Name(i), scan);
            }

            var tickets = tracker.TakeLinkRechecks(scan);
            Assert.True(tickets.Count <= 4);
            foreach (var ticket in tickets)
            {
                var number = int.Parse(ticket.File.Name.AsSpan(1, 2), System.Globalization.CultureInfo.InvariantCulture);
                if (number >= 3)
                {
                    tracker.ApplyLinkRecheck(ticket, null); // 先が読めない
                }
                else
                {
                    checkedHealthy.Add(ticket.File.Name);
                    tracker.ApplyLinkRecheck(ticket, Entry(number)); // 変わっていない
                }
            }

            tracker.CompleteScan(scan);
        }

        Assert.Equal([Name(1), Name(2)], checkedHealthy.Order(StringComparer.Ordinal));
    }
}
