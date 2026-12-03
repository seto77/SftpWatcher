using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Time.Testing;
using SftpWatcher.Core;
using SftpWatcher.Core.Sftp;

namespace SftpWatcher.Core.Tests;

/// <summary>
/// 見張り (表示と記録だけ): 進んでいない処理を、段階・接続ごとに見分けて知らせること、正常な待ちでは知らせないこと、
/// 見張りが自分では打ち切りも再接続もしないこと、古い実行が終わるまで次の接続を始めないことを確かめる。
/// </summary>
public sealed class WatchdogTests : IAsyncLifetime
{
    private readonly TempDirectory _dir = new();
    private readonly FakeRemote _remote = new();
    private readonly ListLog _log = new();
    private readonly List<Action> _release = [];
    private readonly List<WatcherController> _controllers = [];

    public Task InitializeAsync() => Task.CompletedTask;

    /// <summary>
    /// 後始末: 止めてある応答を放してから、監視を終える (確かめが途中で失敗しても、試験が終わらなくならないように)。
    /// </summary>
    public async Task DisposeAsync()
    {
        foreach (var release in _release)
        {
            release();
        }

        foreach (var controller in _controllers)
        {
            await controller.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30));
        }

        _dir.Dispose();
    }

    private WatcherController Track(WatcherController controller)
    {
        _controllers.Add(controller);
        return controller;
    }

    private TaskCompletionSource Hang()
    {
        var hang = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _release.Add(() => hang.TrySetResult());
        return hang;
    }

    // ---------------------------------------------------------------- 判定そのもの

    [Fact]
    public void 進み具合は接続ごとに別々で_ほかの接続が進んでも時計は戻らない()
    {
        var time = new FakeTimeProvider();
        var watch = new ActivityWatch(time);
        using var listing = watch.Begin(ActivityStage.Listing, "監視用", "/data/run1");
        using var transfer = watch.Begin(ActivityStage.Receiving, "転送用 1", "a.img");
        transfer.Progress(1000);

        for (var i = 0; i < 13; i++)
        {
            time.Advance(TimeSpan.FromSeconds(10));
            listing.Progress(); // 監視用の接続は進み続ける
        }

        var stall = WatcherController.DescribeStall(watch.Snapshot());
        Assert.NotNull(stall.Note);
        Assert.Contains("通信が進んでいません", stall.Note);
        Assert.Contains("ファイルの受信", stall.Note);
        Assert.Contains("130 秒", stall.Note);
        Assert.Contains("転送用 1", stall.Note);
        Assert.Contains("a.img", stall.Note);
        Assert.Equal(ActivityStage.Receiving, stall.Stalled!.Stage);
        Assert.Equal(1000, stall.Stalled.Bytes);
        Assert.Null(stall.LocalNote);

        // 進めば、知らせは消える。
        transfer.Progress(1);
        Assert.Null(WatcherController.DescribeStall(watch.Snapshot()).Note);
    }

    [Fact]
    public void 保存先の側の遅さは_通信の知らせにしない()
    {
        var time = new FakeTimeProvider();
        var watch = new ActivityWatch(time);
        using var flush = watch.Begin(ActivityStage.Flush, "転送用 1", "a.img");

        // ディスクへの書き出しが 200 秒かかっても (遅い保存先)、知らせない。
        time.Advance(TimeSpan.FromSeconds(200));
        var stall = WatcherController.DescribeStall(watch.Snapshot());
        Assert.Null(stall.Note);
        Assert.Null(stall.LocalNote);
        Assert.Equal(ActivityStage.Flush, stall.Longest!.Stage); // 記録には出ている

        // 5 分を超えたら、保存先の側の知らせとして出す (通信の知らせではない)。
        time.Advance(TimeSpan.FromSeconds(110));
        stall = WatcherController.DescribeStall(watch.Snapshot());
        Assert.Null(stall.Note);
        Assert.Null(stall.Stalled);
        Assert.Contains("保存先の処理が進んでいません", stall.LocalNote);
        Assert.Contains("ディスクへの書き出し", stall.LocalNote);
    }

    [Fact]
    public void 保存先の準備は_件数が多いと長いので_10分までは知らせない()
    {
        var time = new FakeTimeProvider();
        var watch = new ActivityWatch(time);
        using var preparing = watch.Begin(ActivityStage.PreparingLocal, "保存先", @"D:\data");
        time.Advance(TimeSpan.FromMinutes(9));
        Assert.Null(WatcherController.DescribeStall(watch.Snapshot()).LocalNote);
        time.Advance(TimeSpan.FromMinutes(2));
        Assert.Contains("保存先の準備", WatcherController.DescribeStall(watch.Snapshot()).LocalNote);
        Assert.Null(WatcherController.DescribeStall(watch.Snapshot()).Note);
    }

    [Fact]
    public void 進行中の処理が無ければ_何も知らせない()
    {
        var time = new FakeTimeProvider();
        var watch = new ActivityWatch(time);
        watch.Begin(ActivityStage.Listing, "監視用").Dispose();
        time.Advance(TimeSpan.FromHours(3)); // 新しい画像が来ない時間そのものは、通信の停止の証拠にしない
        var stall = WatcherController.DescribeStall(watch.Snapshot());
        Assert.Null(stall.Longest);
        Assert.Null(stall.Note);
        Assert.Null(stall.LocalNote);
    }

    [Fact]
    public async Task 一覧で届いた項目を手元で処理している時間は_通信の待ちに数えない()
    {
        var time = new FakeTimeProvider();
        var watch = new ActivityWatch(time);
        _remote.Put("a.img", 100);
        var inner = _remote.Create(new ConnectionSettings { Host = "fake", UserName = "u", Password = "p" });
        await inner.ConnectAsync(CancellationToken.None);
        var session = new WatchedSession(inner, watch, "監視用");

        await foreach (var entry in session.ListDirectoryAsync("/data/run1", 1, CancellationToken.None))
        {
            // 受け取った側が、この項目の処理に長くかかっている (保存先との突き合わせ、など)。
            time.Advance(TimeSpan.FromSeconds(130));
            var stall = WatcherController.DescribeStall(watch.Snapshot());
            Assert.Equal(ActivityStage.ListingLocal, stall.Longest!.Stage);
            Assert.Null(stall.Note);
            break;
        }

        Assert.Empty(watch.Snapshot()); // 途中でやめても、印は残らない
    }

    // ---------------------------------------------------------------- 監視全体

    private sealed class Hooks
    {
        public Func<ISftpSession, ConnectionSettings, CancellationToken, Task>? Connect { get; set; }

        public Func<ISftpSession, string, int, CancellationToken, IAsyncEnumerable<RemoteEntry>>? List { get; set; }

        public Func<ISftpSession, string, Stream, CancellationToken, Task>? Download { get; set; }

        public Func<ISftpSession, Task>? Close { get; set; }

        private int _live;
        private int _maxLiveAtCreate;
        private int _created;

        /// <summary>作った接続の数。</summary>
        public int Created => Volatile.Read(ref _created);

        /// <summary>新しい接続を作った時点で、まだ閉じられていなかった接続の数の最大。</summary>
        public int MaxLiveAtCreate => Volatile.Read(ref _maxLiveAtCreate);

        public ISftpSession Wrap(ISftpSession inner, ConnectionSettings settings)
        {
            Interlocked.Increment(ref _created);
            var live = Interlocked.Increment(ref _live) - 1;
            int seen;
            while (live > (seen = Volatile.Read(ref _maxLiveAtCreate)))
            {
                Interlocked.CompareExchange(ref _maxLiveAtCreate, live, seen);
            }

            return new Hooked(inner, settings, this);
        }

        private sealed class Hooked(ISftpSession inner, ConnectionSettings settings, Hooks hooks) : DelegatingSession(inner)
        {
            private int _disposed;

            public override Task ConnectAsync(CancellationToken cancellationToken) =>
                hooks.Connect is null ? base.ConnectAsync(cancellationToken) : hooks.Connect(Inner, settings, cancellationToken);

            public override IAsyncEnumerable<RemoteEntry> ListDirectoryAsync(string path, int pipelineDepth, CancellationToken cancellationToken) =>
                hooks.List is null ? base.ListDirectoryAsync(path, pipelineDepth, cancellationToken) : hooks.List(Inner, path, pipelineDepth, cancellationToken);

            public override Task DownloadAsync(string path, Stream output, CancellationToken cancellationToken) =>
                hooks.Download is null ? base.DownloadAsync(path, output, cancellationToken) : hooks.Download(Inner, path, output, cancellationToken);

            public override async ValueTask DisposeAsync()
            {
                if (hooks.Close is { } close)
                {
                    await close(Inner);
                }

                if (Interlocked.Exchange(ref _disposed, 1) == 0)
                {
                    Interlocked.Decrement(ref hooks._live);
                }

                await base.DisposeAsync();
            }
        }
    }

    private WatchOptions Options(Func<WatchOptions, WatchOptions>? configure = null)
    {
        var options = new WatchOptions
        {
            Connection = new ConnectionSettings { Host = "fake", UserName = "u", Password = "p" },
            RemoteDirectory = "/data/run1",
            LocalDirectory = _dir.Path,
            FilePattern = "*.img",
            ScanInterval = TimeSpan.FromSeconds(1),
            StabilityInterval = TimeSpan.FromMilliseconds(500),
            MinimumFreeSpace = 0,
            TransferConcurrency = 1,
            TransferConnections = 1,
        };
        return configure?.Invoke(options) ?? options;
    }

    private static async Task Advance(FakeTimeProvider time, Func<bool> until, string what, int rounds = 4000)
    {
        for (var i = 0; i < rounds && !until(); i++)
        {
            time.Advance(TimeSpan.FromMilliseconds(250));
            await Task.Delay(5);
        }

        Assert.True(until(), "時間内に条件が成り立ちませんでした: " + what);
    }

    /// <summary>時計を進めながら、毎回、状態を確かめる。</summary>
    private static async Task Run(FakeTimeProvider time, TimeSpan total, TimeSpan step, Action<WatcherStatus> check, WatcherController controller)
    {
        for (var elapsed = TimeSpan.Zero; elapsed < total; elapsed += step)
        {
            time.Advance(step);
            await Task.Delay(3);
            check(controller.GetStatus());
        }
    }

    private bool WatchdogLogged => _log.Contains("見張り: ");

    [Fact]
    public async Task 一覧の応答が返らず取り消しも効かないとき_知らせるだけで_終わるまで次の接続を始めない()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var hang = Hang();
        var listings = 0;
        var hooks = new Hooks();
        hooks.List = (inner, path, depth, _) => HangingListing(inner, path, depth, () => Interlocked.Increment(ref listings) >= 2 ? hang.Task : Task.CompletedTask);
        _remote.Put("a.img", 4000);

        var controller = Track(new WatcherController(Options(), new WrappingFactory(_remote, hooks.Wrap), _log, time));
        controller.Start();
        await Advance(time, () => Volatile.Read(ref listings) >= 2, "2 回目の一覧 (応答が返らない)");
        Assert.Equal(2, hooks.Created); // 監視用 1 本 + 転送用 1 本
        Assert.Null(controller.GetStatus().StallNote);

        // 設計値 (120 秒) を過ぎたら、何が、どの接続で、いつから進んでいないかを知らせる。
        await Run(time, TimeSpan.FromSeconds(115), TimeSpan.FromSeconds(5), s => Assert.Null(s.StallNote), controller);
        await Run(time, TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(5), _ => { }, controller);
        var status = controller.GetStatus();
        Assert.Contains("通信が進んでいません", status.StallNote);
        Assert.Contains("一覧の取得", status.StallNote);
        Assert.Contains("監視用", status.StallNote);
        Assert.Equal(ActivityStage.Listing, status.Stalled!.Stage);
        Assert.Equal("監視用", status.Stalled.Connection);
        Assert.True(status.Stalled.SinceProgress >= TimeSpan.FromSeconds(120));
        Assert.True(_log.Contains("見張り: 通信が進んでいません"));

        // 見張りは、自分では打ち切りも再接続もしない。状態は「監視中」のままで、新しい接続も作られない。
        await Run(time, TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(20), s => Assert.NotNull(s.StallNote), controller);
        Assert.Equal(WatcherState.Watching, controller.State);
        Assert.Equal(2, hooks.Created);
        Assert.Equal(1, _log.Entries.Count(e => e.Message.Contains("見張り: 通信が進んでいません", StringComparison.Ordinal))); // 記録は 1 回

        // 強制中断を頼んでも、古い実行が終わるまでは「停止」にならない (終わっていないものを、止まったと表示しない)。
        var stop = controller.StopAsync(force: true);
        await Run(time, TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(5), _ => { }, controller);
        Assert.False(stop.IsCompleted);
        Assert.Equal(WatcherState.Stopping, controller.State);
        Assert.Equal(2, hooks.Created);

        // 何の終わりを待っているかが、状態に出る (転送は終わっていて、残っているのは走査)。
        var unfinished = controller.GetStatus().UnfinishedNote;
        Assert.Contains("打ち切った処理の終わりを待っています", unfinished);
        Assert.Contains("走査", unfinished);
        Assert.DoesNotContain("転送 1", unfinished);
        Assert.Contains("「停止」の表示にもなりません", unfinished);

        hang.SetResult();
        await stop.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(WatcherState.Stopped, controller.State);
        Assert.Null(controller.GetStatus().StallNote);
        Assert.Null(controller.GetStatus().UnfinishedNote);
        Assert.Equal(1, hooks.MaxLiveAtCreate); // 新しい接続を作ったときに残っていたのは、同じ回の監視用だけ
    }

    private static async IAsyncEnumerable<RemoteEntry> HangingListing(
        ISftpSession inner, string path, int depth, Func<Task> before, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        // 取り消しを見ない (応答の無い接続で、取り消しが効かない状況)。
        await before();
        await foreach (var entry in inner.ListDirectoryAsync(path, depth, CancellationToken.None).ConfigureAwait(false))
        {
            yield return entry;
        }
    }

    [Fact]
    public async Task 受信の止まった転送は_監視用の接続が進んでいても知らせ_終わるまで張り直さない()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var hang = Hang();
        var started = 0;
        var hooks = new Hooks();
        hooks.Download = async (inner, path, output, _) =>
        {
            using var buffer = new MemoryStream();
            await inner.DownloadAsync(path, buffer, CancellationToken.None);
            var bytes = buffer.ToArray();
            await output.WriteAsync(bytes.AsMemory(0, 1000), CancellationToken.None);
            if (Interlocked.Increment(ref started) == 1)
            {
                await hang.Task; // 途中まで受信したところで、応答が来なくなる。取り消しも効かない。
            }

            await output.WriteAsync(bytes.AsMemory(1000), CancellationToken.None);
        };
        _remote.Put("a.img", 4000);

        var controller = Track(new WatcherController(Options(), new WrappingFactory(_remote, hooks.Wrap), _log, time));
        controller.Start();
        await Advance(time, () => Volatile.Read(ref started) >= 1, "転送の開始");
        var listingsBefore = _remote.Listings;

        await Run(time, TimeSpan.FromSeconds(130), TimeSpan.FromSeconds(5), _ => { }, controller);
        var status = controller.GetStatus();
        Assert.True(_remote.Listings > listingsBefore + 10, $"監視用の接続の走査は進み続けている ({_remote.Listings - listingsBefore} 回)");
        Assert.Contains("通信が進んでいません", status.StallNote);
        Assert.Contains("ファイルの受信", status.StallNote);
        Assert.Contains("転送用 1", status.StallNote);
        Assert.Contains("a.img", status.StallNote);
        Assert.Equal(1000, status.Stalled!.Bytes);
        Assert.Equal(WatcherState.Watching, controller.State);
        Assert.Equal(2, hooks.Created);

        // 監視用の接続が切れて、打ち切りの合図が出ても、止まった転送が終わるまでは、次の接続を始めない
        // (古い実行と新しい実行が、同じ保存先を同時に使わないように)。
        _remote.Offline = true;
        await Run(time, TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(10), _ => { }, controller);
        Assert.Equal(2, hooks.Created);
        Assert.Equal(0, controller.GetStatus().Counts.Completed);

        // 「監視中」のままにはせず、何の終わりを待っているかを出す。
        var waiting = controller.GetStatus();
        Assert.Equal(WatcherState.ReconnectWait, waiting.State);
        Assert.Contains("前の接続の処理が終わるのを待っています", waiting.Detail);
        Assert.Contains("打ち切った処理の終わりを待っています", waiting.UnfinishedNote);
        Assert.Contains("転送 1 (転送用 1)", waiting.UnfinishedNote);
        Assert.DoesNotContain("走査", waiting.UnfinishedNote);

        // 止まっていた転送が終われば、張り直して、取得を続ける。
        _remote.Offline = false;
        hang.SetResult();
        await Advance(time, () => controller.GetStatus().Counts.Completed == 1, "張り直した後の取得");
        Assert.True(hooks.Created > 2);
        Assert.True(hooks.MaxLiveAtCreate <= 1); // 新しい監視用を作ったときには、古い接続はすべて閉じている
        Assert.Null(controller.GetStatus().StallNote);
        Assert.Equal(FakeRemote.ContentFor("a.img", 4000), File.ReadAllBytes(_dir.File("a.img")));
        await Run(time, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(5), _ => { }, controller); // 見張りの次の周期
        Assert.True(_log.Contains("見張り: 進んでいなかった通信が進みました"));
    }

    [Fact]
    public async Task 接続を閉じる処理が戻らない間は_停止と表示せず_どの接続かを出す()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var hang = Hang();
        var closing = 0;
        var hooks = new Hooks
        {
            // 最初に閉じる接続 (監視用) の後始末が、戻らない。
            Close = _ => Interlocked.Increment(ref closing) == 1 ? hang.Task : Task.CompletedTask,
        };
        _remote.Put("a.img", 4000);
        var controller = Track(new WatcherController(Options(), new WrappingFactory(_remote, hooks.Wrap), _log, time));
        var states = new List<WatcherState>();
        controller.StateChanged += (state, _) =>
        {
            lock (states)
            {
                states.Add(state);
            }
        };
        controller.Start();
        await Advance(time, () => controller.GetStatus().Counts.Completed == 1, "取得");

        var stop = controller.StopAsync();
        await Run(time, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(5), _ => { }, controller);
        Assert.False(stop.IsCompleted);
        var status = controller.GetStatus();
        Assert.Equal(WatcherState.Stopping, status.State);
        Assert.Contains("接続を閉じています: 監視用", status.UnfinishedNote);
        lock (states)
        {
            Assert.DoesNotContain(WatcherState.Stopped, states);
        }

        // 120 秒を過ぎたら、見張りにも出る (接続の後始末が進んでいない)。
        await Run(time, TimeSpan.FromSeconds(100), TimeSpan.FromSeconds(5), _ => { }, controller);
        Assert.Contains("接続の後始末", controller.GetStatus().StallNote);
        Assert.Equal(WatcherState.Stopping, controller.State);

        hang.SetResult();
        await stop.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(WatcherState.Stopped, controller.State);
        Assert.Null(controller.GetStatus().UnfinishedNote);
        Assert.True(_log.Contains("監視を停止しました"));
    }

    [Fact]
    public async Task 接続が切れた後の後始末が戻らない間は_監視中のままにせず_一覧を読めた印も落とす()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var hang = Hang();
        var hooks = new Hooks();
        _remote.Put("a.img", 4000);
        var controller = Track(new WatcherController(Options(), new WrappingFactory(_remote, hooks.Wrap), _log, time));
        controller.Start();
        await Advance(time, () => controller.GetStatus() is { Counts.Completed: 1, ScanSucceededThisConnection: true }, "取得");
        Assert.Equal(WatcherState.Watching, controller.State);

        // 接続が切れた。走査と転送はすぐに失敗で終わるが、接続を閉じる処理 (SSH.NET の Dispose) が戻らない。
        hooks.Close = _ => hang.Task;
        _remote.Offline = true;
        await Run(time, WatcherController.UnfinishedGrace + TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(1), _ => { }, controller);

        var status = controller.GetStatus();
        Assert.NotEqual(WatcherState.Watching, status.State);
        Assert.Equal(WatcherState.ReconnectWait, status.State);
        Assert.Contains("前の接続を閉じています", status.Detail);
        Assert.False(status.ScanSucceededThisConnection);
        Assert.Contains("接続を閉じています", status.UnfinishedNote);

        // 閉じ終われば、ふつうの再接続待ちへ進み、戻れば監視を続ける。
        hooks.Close = null;
        _remote.Offline = false;
        hang.SetResult();
        await Advance(time, () => controller.GetStatus() is { State: WatcherState.Watching, ScanSucceededThisConnection: true }, "再接続");
    }

    [Fact]
    public async Task 通常の停止で転送の完了を待つ間は_待っている転送を出す()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var hang = Hang();
        var started = 0;
        var hooks = new Hooks();
        hooks.Download = async (inner, path, output, token) =>
        {
            Interlocked.Increment(ref started);
            await hang.Task; // 転送の途中
            await inner.DownloadAsync(path, output, token);
        };
        _remote.Put("a.img", 4000);
        var controller = Track(new WatcherController(Options(), new WrappingFactory(_remote, hooks.Wrap), _log, time));
        controller.Start();
        await Advance(time, () => Volatile.Read(ref started) == 1, "転送の開始");
        Assert.Null(controller.GetStatus().UnfinishedNote); // 監視中は、待っているものは無い

        var stop = controller.StopAsync();
        await Run(time, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(5), _ => { }, controller);
        var status = controller.GetStatus();
        Assert.Equal(WatcherState.Stopping, status.State);
        Assert.Contains("進行中の転送の完了を待っています: 転送 1 (転送用 1)", status.UnfinishedNote);

        hang.SetResult();
        await stop.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(WatcherState.Stopped, controller.State);
        Assert.Equal(1, controller.GetStatus().Counts.Completed); // 進行中だった 1 枚は、最後まで取得している
    }

    [Fact]
    public async Task 画像の来ない正常な監視では_30分たっても知らせない()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var hooks = new Hooks();
        var controller = Track(new WatcherController(
            Options(o => o with { ScanInterval = TimeSpan.FromSeconds(5) }), new WrappingFactory(_remote, hooks.Wrap), _log, time));
        controller.Start();
        await Advance(time, () => controller.State == WatcherState.Watching, "監視中");

        await Run(time, TimeSpan.FromMinutes(30), TimeSpan.FromSeconds(5), s =>
        {
            Assert.Null(s.StallNote);
            Assert.Null(s.LocalStallNote);
        }, controller);

        Assert.True(_remote.Listings > 100, $"走査は続いている ({_remote.Listings} 回)");
        Assert.False(WatchdogLogged);
        Assert.Equal(WatcherState.Watching, controller.State);
        Assert.Equal(2, hooks.Created);
    }

    [Fact]
    public async Task 項目が届き続けている長い一覧では_知らせない()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var hooks = new Hooks();
        var longest = TimeSpan.Zero;
        hooks.List = (inner, path, depth, token) => SlowListing(time, token);
        var controller = Track(new WatcherController(Options(), new WrappingFactory(_remote, hooks.Wrap), _log, time));
        controller.Start();
        await Advance(time, () => controller.State == WatcherState.Watching, "監視中");

        await Run(time, TimeSpan.FromMinutes(12), TimeSpan.FromSeconds(5), s =>
        {
            Assert.Null(s.StallNote);
            if (s.LongestIdle is { Stage: ActivityStage.Listing } listing && listing.SinceStart > longest)
            {
                longest = listing.SinceStart;
            }
        }, controller);

        Assert.True(longest > TimeSpan.FromSeconds(150), $"一覧 1 回が設計値より長くかかっている ({longest.TotalSeconds:F0} 秒)");
        Assert.False(WatchdogLogged);
        Assert.Equal(2, hooks.Created);
    }

    private static async IAsyncEnumerable<RemoteEntry> SlowListing(FakeTimeProvider time, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        // 対象外の項目だけが、30 秒に 1 件ずつ届く (画像は 1 枚も無い)。1 回の一覧に 4 分かかる。
        yield return new RemoteEntry(".", 0, DateTime.UtcNow, RemoteEntryKind.Directory);
        for (var i = 0; i < 8; i++)
        {
            await Task.Delay(TimeSpan.FromSeconds(30), time, cancellationToken).ConfigureAwait(false);
            yield return new RemoteEntry($"note{i}.txt", 10, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc), RemoteEntryKind.File);
        }
    }

    [Fact]
    public async Task 遅くてもバイトが増えている転送は_150秒を超えても知らせない()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var hooks = new Hooks();
        DateTimeOffset? began = null;
        DateTimeOffset? ended = null;
        hooks.Download = async (inner, path, output, token) =>
        {
            using var buffer = new MemoryStream();
            await inner.DownloadAsync(path, buffer, token);
            var bytes = buffer.ToArray();
            began ??= time.GetUtcNow();
            for (var offset = 0; offset < bytes.Length; offset += 200)
            {
                // 10 秒ごとに 200 バイト。4000 バイトに 200 秒かかる。
                await Task.Delay(TimeSpan.FromSeconds(10), time, token);
                await output.WriteAsync(bytes.AsMemory(offset, Math.Min(200, bytes.Length - offset)), token);
            }

            ended = time.GetUtcNow();
        };
        _remote.Put("a.img", 4000);

        var controller = Track(new WatcherController(Options(), new WrappingFactory(_remote, hooks.Wrap), _log, time));
        controller.Start();
        for (var i = 0; i < 400 && controller.GetStatus().Counts.Completed == 0; i++)
        {
            time.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(3);
            Assert.Null(controller.GetStatus().StallNote);
        }

        Assert.Equal(1, controller.GetStatus().Counts.Completed);
        Assert.True(ended - began >= TimeSpan.FromSeconds(150), $"転送に {(ended - began)?.TotalSeconds:F0} 秒かかっている");
        Assert.False(WatchdogLogged);
        Assert.Equal(2, hooks.Created);
    }

    [Fact]
    public async Task 認証の入力待ちは_進まない時間に数えない()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        _remote.ConnectFailure = new SftpInteractionRequiredException("認証の入力が必要です。", InteractionRequiredReason.Unattended);
        var controller = Track(new WatcherController(Options(), _remote, _log, time));
        controller.Start();
        await Advance(time, () => controller.State == WatcherState.AuthenticationRequired, "入力待ち");

        await Run(time, TimeSpan.FromMinutes(30), TimeSpan.FromSeconds(30), s =>
        {
            Assert.Null(s.StallNote);
            Assert.Null(s.LongestIdle);
        }, controller);
        Assert.False(WatchdogLogged);
        Assert.Equal(WatcherState.AuthenticationRequired, controller.State);
    }

    [Fact]
    public async Task 接続の途中で質問に答えるのを待つ間は_進まない時間に数えない()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var asked = new ManualResetEventSlim();
        var answer = new ManualResetEventSlim();
        _release.Add(answer.Set);
        var hooks = new Hooks
        {
            Connect = async (inner, settings, token) =>
            {
                await Task.Yield();
                Assert.Equal("123456", settings.InteractivePromptHandler!(new InteractivePrompt(string.Empty, "Verification code: ", false)));
                await inner.ConnectAsync(token);
            },
        };
        var options = Options(o => o with
        {
            ConnectionSharing = ConnectionSharing.Single,
            Connection = o.Connection with
            {
                InteractivePromptHandler = _ =>
                {
                    asked.Set();
                    answer.Wait(TimeSpan.FromSeconds(60)); // 利用者が、コードを打つまで
                    return "123456";
                },
            },
        });
        var controller = Track(new WatcherController(options, new WrappingFactory(_remote, hooks.Wrap), _log, time));
        controller.Start();
        for (var i = 0; i < 2000 && !asked.IsSet; i++)
        {
            await Task.Delay(5);
        }

        Assert.True(asked.IsSet);

        // 質問画面を開いたまま 4 分 (実際には質問の側に期限があるが、ここでは見張りだけを見る)。
        await Run(time, TimeSpan.FromMinutes(4), TimeSpan.FromSeconds(10), s =>
        {
            Assert.Null(s.StallNote);
            Assert.Null(s.LongestIdle);
        }, controller);

        answer.Set();
        await Advance(time, () => controller.State == WatcherState.Watching, "答えた後の接続");
        Assert.False(WatchdogLogged);
    }

    [Fact]
    public async Task 接続そのものが進まないときは_保存先の準備と接続の前から見ているので_知らせる()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var hang = Hang();
        var hooks = new Hooks
        {
            Connect = async (inner, _, token) =>
            {
                await hang.Task; // 最初の接続から、応答が無い
                await inner.ConnectAsync(token);
            },
        };
        var controller = Track(new WatcherController(Options(), new WrappingFactory(_remote, hooks.Wrap), _log, time));
        controller.Start();
        await Advance(time, () => hooks.Created == 1, "最初の接続");

        await Run(time, TimeSpan.FromSeconds(130), TimeSpan.FromSeconds(5), _ => { }, controller);
        var status = controller.GetStatus();
        Assert.Contains("通信が進んでいません", status.StallNote);
        Assert.Contains("接続と認証", status.StallNote);
        Assert.Equal(WatcherState.Connecting, status.State);
        Assert.Equal(1, hooks.Created);

        hang.SetResult();
        await Advance(time, () => controller.State == WatcherState.Watching, "接続");
        Assert.Null(controller.GetStatus().StallNote);
    }

    [Fact]
    public async Task 集計を読む処理が戻らなくても_状態はすぐに返り_見張りの知らせも出る()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var free = new ManualResetEventSlim(true);
        _remote.Put("a.img", 4000);
        _release.Add(free.Set);
        var controller = Track(new WatcherController(Options(), _remote, _log, time)
        {
            // 保存先や取得の状態のロックが戻らない状況 (保存先が固まっている) の模擬。
            BeforeStatusRead = () => free.Wait(TimeSpan.FromSeconds(60)),
        });
        controller.Start();
        await Advance(time, () => controller.GetStatus().Counts.Completed == 1, "取得");
        Assert.False(controller.GetStatus().CountsAreStale);

        free.Reset();
        for (var i = 0; i < 3; i++)
        {
            var clock = Stopwatch.StartNew();
            var status = controller.GetStatus();
            clock.Stop();
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2), $"状態の取得に {clock.ElapsedMilliseconds} ms かかった");
            Assert.True(status.CountsAreStale);
            Assert.Equal(1, status.Counts.Completed); // 前回の写し
            Assert.Equal(WatcherState.Watching, status.State);
            Assert.Equal("a.img", status.LatestName);
        }

        free.Set();
        for (var i = 0; i < 400 && controller.GetStatus().CountsAreStale; i++)
        {
            await Task.Delay(10);
        }

        Assert.False(controller.GetStatus().CountsAreStale);
    }
}
