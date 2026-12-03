using Microsoft.Extensions.Time.Testing;
using SftpWatcher.Core;
using SftpWatcher.Core.Sftp;

namespace SftpWatcher.Core.Tests;

/// <summary>
/// 遅い回線で、受信が進んでいるのに転送が時間切れを繰り返すときに、自動で控える (同時 1 件、次に応答待ちの延長) ことを確かめる。
/// </summary>
public sealed class SlowLinkTests : IDisposable
{
    private readonly TempDirectory _dir = new();
    private readonly FakeRemote _remote = new();
    private readonly ListLog _log = new();

    public void Dispose() => _dir.Dispose();

    // ---------------------------------------------------------------- 判定そのもの

    [Fact]
    public void 受信が進んでいたのに時間切れで_公開0件の接続が2回続いたら_同時1件に抑える()
    {
        var throttle = new TransferThrottle(configuredTransfers: 4, TimeSpan.FromSeconds(60));
        Assert.False(throttle.SingleTransfer);
        Assert.Null(throttle.Note);

        // 1 回だけ (回線が一時的に切れた、など) では変えない。
        Assert.Null(throttle.NoteGeneration(timeoutWithProgress: true, published: 0, "受信の途中", canExtendTimeout: true));
        Assert.False(throttle.SingleTransfer);

        // 別の理由の失敗 (回線断、認証、一覧の遅さ) は、数えもしないし、数え直しもしない。
        Assert.Null(throttle.NoteGeneration(timeoutWithProgress: false, published: 0, null, canExtendTimeout: true));

        var message = throttle.NoteGeneration(true, 0, "受信の途中", true);
        Assert.NotNull(message);
        Assert.Contains("4 件から 1 件に抑えます", message);
        Assert.True(throttle.SingleTransfer);
        Assert.Equal(TimeSpan.FromSeconds(60), throttle.TransferOperationTimeout); // 期限は、まだ変えない
        Assert.Contains("4 件から 1 件に抑えています", throttle.Note);
        Assert.Contains("受信の途中", throttle.Note);
    }

    [Fact]
    public void 一件でも公開できた接続があれば_数え直す()
    {
        var throttle = new TransferThrottle(4, TimeSpan.FromSeconds(60));
        Assert.Null(throttle.NoteGeneration(true, 0, null, true));
        Assert.Null(throttle.NoteGeneration(true, published: 1, null, true)); // 時間切れもあったが、取得は進んでいる
        Assert.Null(throttle.NoteGeneration(true, 0, null, true));
        Assert.False(throttle.SingleTransfer);
    }

    [Fact]
    public void 同時1件でも続くときだけ_転送の応答待ちを段階的に延ばす()
    {
        var throttle = new TransferThrottle(4, TimeSpan.FromSeconds(60));
        throttle.NoteGeneration(true, 0, null, true);
        throttle.NoteGeneration(true, 0, null, true);
        Assert.True(throttle.SingleTransfer);

        Assert.Null(throttle.NoteGeneration(true, 0, null, true));
        Assert.Contains("120 秒に延ばします", throttle.NoteGeneration(true, 0, null, true));
        Assert.Equal(TimeSpan.FromSeconds(120), throttle.TransferOperationTimeout);

        // 監視と転送が同じ接続のときは、一覧の期限まで変わるので延ばさない。
        Assert.Null(throttle.NoteGeneration(true, 0, null, canExtendTimeout: false));
        Assert.Null(throttle.NoteGeneration(true, 0, null, canExtendTimeout: false));
        Assert.Equal(TimeSpan.FromSeconds(120), throttle.TransferOperationTimeout);

        throttle.NoteGeneration(true, 0, null, true);
        Assert.Contains("180 秒に延ばします", throttle.NoteGeneration(true, 0, null, true));

        // 上限 (3 倍) まで。それ以上は延ばさない。
        throttle.NoteGeneration(true, 0, null, true);
        Assert.Null(throttle.NoteGeneration(true, 0, null, true));
        Assert.Equal(TimeSpan.FromSeconds(180), throttle.TransferOperationTimeout);
        Assert.Contains("60 秒から 180 秒に延ばしています", throttle.Note);
    }

    [Fact]
    public void 設定が既に同時1件なら_控える余地は応答待ちの延長だけ()
    {
        var throttle = new TransferThrottle(1, TimeSpan.FromSeconds(60));
        Assert.True(throttle.SingleTransfer);
        Assert.False(throttle.ConcurrencyReduced);   // 最初から 1 件: 「遅いので控えている」とは言わない
        Assert.Null(throttle.Note);

        Assert.Null(throttle.NoteGeneration(true, 0, null, true));
        Assert.Contains("120 秒", throttle.NoteGeneration(true, 0, null, true));
        Assert.DoesNotContain("件から 1 件", throttle.Note);
        Assert.False(throttle.ConcurrencyReduced);

        // 設定が 2 件以上で、実際に 1 件へ減らしたときだけ、控えていると言える。
        var reduced = new TransferThrottle(4, TimeSpan.FromSeconds(60));
        Assert.False(reduced.ConcurrencyReduced);
        reduced.NoteGeneration(true, 0, null, true);
        reduced.NoteGeneration(true, 0, null, true);
        Assert.True(reduced.ConcurrencyReduced);
    }

    [Fact]
    public void 控えた後_時間切れなしで10分取得できたら_1段ずつ戻し_また控えたら戻すまでを倍にする()
    {
        var time = new FakeTimeProvider();
        var throttle = new TransferThrottle(4, TimeSpan.FromSeconds(60), time);
        throttle.NoteGeneration(true, 0, null, true);
        throttle.NoteGeneration(true, 0, null, true);
        Assert.True(throttle.SingleTransfer);
        Assert.Contains("時間切れなしで 10 分取得できたら、1 段ずつ戻します", throttle.Note);

        // 9 分では、まだ戻さない。取得できていない間も、戻さない。
        time.Advance(TimeSpan.FromMinutes(11));
        Assert.False(throttle.RelaxDue);
        throttle.NotePublished();
        Assert.True(throttle.RelaxDue);

        Assert.Contains("同時に転送する数を、設定の 4 件に戻します", throttle.Relax());
        Assert.False(throttle.SingleTransfer);
        Assert.Null(throttle.Note);
        Assert.False(throttle.RelaxDue);

        // 戻した後に、また時間切れが続いた。もう一度控え、次に戻すまでの時間は 20 分。
        throttle.NoteGeneration(true, 0, null, true);
        throttle.NoteGeneration(true, 0, null, true);
        Assert.True(throttle.SingleTransfer);
        Assert.Equal(TimeSpan.FromMinutes(20), throttle.RelaxAfter);
        throttle.NotePublished();
        time.Advance(TimeSpan.FromMinutes(15));
        Assert.False(throttle.RelaxDue);

        // 途中で、受信が進んでいるのに時間切れになった転送があった (取得もできていた)。時間切れの無い期間を数え直す。
        throttle.NoteGeneration(timeoutWithProgress: true, published: 3, null, true);
        throttle.NotePublished();
        time.Advance(TimeSpan.FromMinutes(15));
        Assert.False(throttle.RelaxDue);
        time.Advance(TimeSpan.FromMinutes(6));
        Assert.True(throttle.RelaxDue);
    }

    [Fact]
    public void 延ばした応答待ちは_先に1段ずつ縮めてから_同時の数を戻す()
    {
        var time = new FakeTimeProvider();
        var throttle = new TransferThrottle(4, TimeSpan.FromSeconds(60), time);
        for (var i = 0; i < 6; i++)
        {
            throttle.NoteGeneration(true, 0, null, true);
        }

        Assert.Equal(TimeSpan.FromSeconds(180), throttle.TransferOperationTimeout);

        string? Step()
        {
            throttle.NotePublished();
            time.Advance(throttle.RelaxAfter);
            Assert.True(throttle.RelaxDue);
            return throttle.Relax();
        }

        Assert.Contains("応答待ちを 120 秒に戻します", Step());
        Assert.True(throttle.SingleTransfer);
        Assert.Contains("応答待ちを 60 秒に戻します", Step());
        Assert.Equal(TimeSpan.FromSeconds(60), throttle.TransferOperationTimeout);
        Assert.Contains("4 件に戻します", Step());
        Assert.False(throttle.SingleTransfer);
        Assert.Null(throttle.Relax()); // もう戻すものは無い
    }

    // ---------------------------------------------------------------- 監視全体

    [Fact]
    public async Task 回線が戻れば_実行中でも_同時の数を設定へ戻す()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var link = new SlowLink(_remote) { Limit = 1 };
        for (var i = 0; i < 4; i++)
        {
            _remote.Put($"f{i}.img", FakeRemote.ContentFor($"f{i}.img", 4000));
        }

        await using var controller = new WatcherController(Options(), link, _log, time);
        controller.Start();
        await Advance(time, () => controller.GetStatus().Counts.Completed == 4, "控えた後の取得");
        Assert.Equal(1, controller.GetStatus().EffectiveTransferConcurrency);

        // 回線が戻った。画像は、ときどき届き続ける。
        link.Limit = 8;
        var created = link.Seen.Count;
        var next = 4;
        for (var round = 0; round < 3000 && controller.GetStatus().EffectiveTransferConcurrency != 4; round++)
        {
            if (round % 40 == 0)
            {
                _remote.Put($"f{next}.img", FakeRemote.ContentFor($"f{next}.img", 4000));
                next++;
            }

            time.Advance(TimeSpan.FromMilliseconds(500));
            await Task.Delay(3);
        }

        var status = controller.GetStatus();
        Assert.Equal(4, status.EffectiveTransferConcurrency); // 設定どおり (2 件 × 2 本) に戻った
        Assert.Null(status.TransferThrottleNote);
        Assert.True(_log.Contains("控えていた調整を 1 段戻します"));
        Assert.Equal(created + 3, link.Seen.Count); // 張り直したのは 1 回 (監視用 1 本 + 転送用 2 本)
        Assert.Equal(0, status.Errors);
        await Advance(time, () => controller.GetStatus().Counts.Completed == next, "戻した後の取得");
    }

    /// <summary>
    /// 遅い回線の模擬: 同時に <see cref="Limit"/> 件を超えて転送していると、途中まで受信したところで応答待ちの時間切れになる。
    /// </summary>
    private sealed class SlowLink(FakeRemote inner) : ISftpSessionFactory
    {
        private readonly object _gate = new();
        private readonly List<ConnectionSettings> _seen = [];
        private int _active;

        /// <summary>同時にこの件数までなら、時間切れにならずに取得できる (0 なら、1 件でも時間切れ)。</summary>
        public int Limit { get; set; } = 1;

        /// <summary>時間切れになる前に、内容の半分を受信させるか (false なら 1 バイトも受信しないうちに時間切れ)。</summary>
        public bool ProgressBeforeTimeout { get; set; } = true;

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

        public ISftpSession Create(ConnectionSettings settings)
        {
            lock (_gate)
            {
                _seen.Add(settings);
            }

            return new Session(inner.Create(settings), this);
        }

        private sealed class Session(ISftpSession real, SlowLink link) : ISftpSession
        {
            public bool IsConnected => real.IsConnected;

            public HostKeyInfo? HostKey => real.HostKey;

            public string? InitialDirectory => real.InitialDirectory;

            public bool LastListingWasPipelined => real.LastListingWasPipelined;

            public ListingMeasurement? LastListing => real.LastListing;

            public Task ConnectAsync(CancellationToken cancellationToken) => real.ConnectAsync(cancellationToken);

            public IAsyncEnumerable<RemoteEntry> ListDirectoryAsync(string path, int pipelineDepth, CancellationToken cancellationToken) =>
                real.ListDirectoryAsync(path, pipelineDepth, cancellationToken);

            public Task<RemoteEntry?> GetAttributesAsync(string path, CancellationToken cancellationToken) => real.GetAttributesAsync(path, cancellationToken);

            public Task<RemoteEntry?> GetTargetAttributesAsync(string path, CancellationToken cancellationToken) => real.GetTargetAttributesAsync(path, cancellationToken);

            public async Task DownloadAsync(string path, Stream output, CancellationToken cancellationToken)
            {
                var active = Interlocked.Increment(ref link._active);
                try
                {
                    using var content = new MemoryStream();
                    await real.DownloadAsync(path, content, cancellationToken);
                    var bytes = content.ToArray();
                    var half = link.ProgressBeforeTimeout ? bytes.Length / 2 : 0;
                    await output.WriteAsync(bytes.AsMemory(0, half), cancellationToken);

                    // ほかの転送が始まるのを少し待ってから、同時に何件動いているかを見る。
                    await Task.Delay(120, cancellationToken);
                    if (Math.Max(active, Volatile.Read(ref link._active)) > link.Limit)
                    {
                        throw new SftpConnectionLostException($"ダウンロード {path}: サーバーの応答が時間内にありませんでした。") { IsOperationTimeout = true };
                    }

                    await output.WriteAsync(bytes.AsMemory(half), cancellationToken);
                }
                finally
                {
                    Interlocked.Decrement(ref link._active);
                }
            }

            public Task<byte[][]?> ReadRangesAsync(string path, IReadOnlyList<(long Offset, int Length)> ranges, CancellationToken cancellationToken) =>
                real.ReadRangesAsync(path, ranges, cancellationToken);

            public ValueTask DisposeAsync() => real.DisposeAsync();
        }
    }

    private WatchOptions Options(Func<WatchOptions, WatchOptions>? configure = null)
    {
        var options = new WatchOptions
        {
            Connection = new ConnectionSettings { Host = "fake", UserName = "u", Password = "p" },
            RemoteDirectory = "/data/run1",
            LocalDirectory = _dir.Path,
            ScanInterval = TimeSpan.FromMilliseconds(100),
            StabilityInterval = TimeSpan.FromMilliseconds(150),
            MinimumFreeSpace = 0,
            TransferConcurrency = 2,
            TransferConnections = 2,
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

    [Fact]
    public async Task 同時4件で時間切れを繰り返す回線では_自動で1件に下がり_取得が進む()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var link = new SlowLink(_remote) { Limit = 1 };
        for (var i = 0; i < 6; i++)
        {
            _remote.Put($"f{i}.img", FakeRemote.ContentFor($"f{i}.img", 4000));
        }

        await using var controller = new WatcherController(Options(), link, _log, time);
        controller.Start();
        Assert.Equal(4, controller.GetStatus().EffectiveTransferConcurrency); // 設定どおり (2 件 × 2 本)
        Assert.Null(controller.GetStatus().TransferThrottleNote);

        await Advance(time, () => controller.GetStatus().Counts.Completed == 6, "全件の取得");

        var status = controller.GetStatus();
        Assert.Equal(1, status.EffectiveTransferConcurrency);
        Assert.Equal(TimeSpan.FromSeconds(60), status.TransferOperationTimeout); // 1 件で取れているので、期限は延ばさない
        Assert.Equal(0, status.RepeatedTransferTimeouts); // 取得できたので、数え直している
        Assert.Null(status.RepeatedTransferTimeoutNote);
        Assert.Contains("4 件から 1 件に抑えています", status.TransferThrottleNote);
        Assert.Contains(status.TransferThrottleNote, status.Adjustments);
        Assert.True(_log.Contains("同時に転送する数を 4 件から 1 件に抑えます"));
        Assert.True(_log.Contains("段階: 受信の途中"));

        // 控えた後は、転送用の接続も 1 本 (監視用 1 本 + 転送用 1 本)。その前は、監視用 1 本 + 転送用 2 本を 2 回。
        Assert.Equal(3 + 3 + 2, link.Seen.Count);

        // 取得した内容は正しい。
        for (var i = 0; i < 6; i++)
        {
            Assert.Equal(FakeRemote.ContentFor($"f{i}.img", 4000), File.ReadAllBytes(_dir.File($"f{i}.img")));
        }
    }

    [Fact]
    public async Task 一件にしても時間切れが続くときは_転送用の接続の応答待ちだけを延ばす()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var link = new SlowLink(_remote) { Limit = 0 }; // 1 件でも時間切れ
        _remote.Put("a.img", FakeRemote.ContentFor("a.img", 4000));
        await using var controller = new WatcherController(Options(), link, _log, time);
        controller.Start();

        await Advance(time, () => link.Seen.Any(s => s.OperationTimeout == TimeSpan.FromSeconds(180)), "応答待ちを延ばした接続");
        Assert.Equal(TimeSpan.FromSeconds(180), controller.GetStatus().TransferOperationTimeout);

        // 監視用の接続 (各回の最初に作る) の応答待ちは 60 秒のまま。転送用だけが 60 → 120 → 180 秒。
        var seen = link.Seen;
        var timeouts = seen.Select(s => s.OperationTimeout.TotalSeconds).ToList();
        Assert.Equal([60, 60, 60], timeouts.Take(3));            // 1 回目: 監視用 + 転送用 2 本
        Assert.Contains(120, timeouts);
        Assert.Contains(180, timeouts);
        var pairs = timeouts.Zip(timeouts.Skip(1)).ToList();
        Assert.Contains((60.0, 180.0), pairs);                    // 監視用 60 秒の直後に、転送用 180 秒
        Assert.DoesNotContain(pairs, p => p.First > 60 && p.Second > 60); // 延ばした接続が 2 本続くことは無い (監視用は延ばしていない)
        Assert.True(_log.Contains("120 秒に延ばします"));
        Assert.True(_log.Contains("180 秒に延ばします"));
        Assert.Contains("60 秒から 180 秒に延ばしています", controller.GetStatus().TransferThrottleNote);

        // 「転送の時間切れの繰り返しで、公開 0 件」が続いていることも、状態に出る (控える段を進めても、取得できるまで消えない)。
        Assert.True(controller.GetStatus().RepeatedTransferTimeouts >= 6);
        Assert.Contains("1 件も取得できていません", controller.GetStatus().RepeatedTransferTimeoutNote);
        Assert.NotEqual(WatcherState.Error, controller.State); // 止まらずに、再接続を続けている
    }

    [Fact]
    public async Task 一バイトも受信しないうちの時間切れは_遅い回線とはみなさない()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var link = new SlowLink(_remote) { Limit = 0, ProgressBeforeTimeout = false }; // 回線が切れている (何も届かない)
        _remote.Put("a.img", FakeRemote.ContentFor("a.img", 4000));
        await using var controller = new WatcherController(Options(), link, _log, time);
        controller.Start();

        // 5 回張り直しても、調整は変わらない。
        await Advance(time, () => link.Seen.Count >= 15, "再接続の繰り返し");

        var status = controller.GetStatus();
        Assert.Equal(4, status.EffectiveTransferConcurrency);
        Assert.Equal(TimeSpan.FromSeconds(60), status.TransferOperationTimeout);
        Assert.Null(status.TransferThrottleNote);
        Assert.True(_log.Contains("段階: 受信が始まる前"));
    }
}
