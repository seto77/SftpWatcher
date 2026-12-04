using Microsoft.Extensions.Time.Testing;
using SftpWatcher.Core;
using SftpWatcher.Core.Sftp;

namespace SftpWatcher.Core.Tests;

/// <summary>
/// 取得した後の内容の読み直し: 最終サイズを先に確保してから中身を書く方式 (大きさも更新日時も変わらないまま、中身だけが後から埋まる) を、
/// 取得後に検出する。時間はすべて試験の時計で進める。
/// </summary>
public sealed class ContentRecheckTests : IDisposable
{
    private static readonly DateTime T0 = new(2026, 11, 25, 0, 0, 0, DateTimeKind.Utc);

    private readonly TempDirectory _dir = new();
    private readonly FakeRemote _remote = new();
    private readonly ListLog _log = new();
    private readonly FakeTimeProvider _time = new();
    private LocalFileStore? _store;
    private long _scan;

    public void Dispose()
    {
        _store?.Dispose();
        _dir.Dispose();
    }

    private WatchOptions Options() => new()
    {
        Connection = new ConnectionSettings { Host = "fake", UserName = "u", Password = "p" },
        RemoteDirectory = "/data/run1",
        LocalDirectory = _dir.Path,
        ScanInterval = TimeSpan.FromSeconds(10),
        StabilityInterval = TimeSpan.FromSeconds(2),
        MinimumFreeSpace = 0,
        AutoRefetchChanged = false, // ここでは検出と知らせだけを見る (自動の取り直しは AutoRefetchTests で確かめる)
    };

    private sealed record Rig(WatchOptions Options, FileStateTracker Tracker, RemoteMonitor Monitor, DownloadWorker Worker, ISftpSession Session, WatcherMetrics Metrics);

    private async Task<Rig> CreateAsync(WatchOptions options)
    {
        _store = new LocalFileStore(_dir.Path, "id");
        _store.Initialize();
        var tracker = new FileStateTracker(options, _store, _time);
        var metrics = new WatcherMetrics(_time);
        var monitor = new RemoteMonitor(options, tracker, metrics, _log, _time);
        var worker = new DownloadWorker(options, tracker, _store, metrics, _log, _time, monitor.PathOf, monitor.GetCurrentAttributesAsync, null);
        var session = _remote.Create(options.Connection);
        await session.ConnectAsync(default);
        return new Rig(options, tracker, monitor, worker, session, metrics);
    }

    private static Task Scan(Rig rig) => rig.Monitor.ScanOnceAsync(rig.Session, default);

    /// <summary>いま転送待ちにあるものを、すべて取得し終えるまで転送を動かす。</summary>
    private static async Task Download(Rig rig, int completed)
    {
        using var stop = new CancellationTokenSource();
        var run = rig.Worker.RunAsync(rig.Session, stop.Token, default);
        var deadline = Environment.TickCount64 + 10000;
        while (rig.Tracker.GetCounts().Completed < completed)
        {
            Assert.True(Environment.TickCount64 < deadline, "時間内に取得が終わりませんでした");
            await Task.Delay(10);
        }

        stop.Cancel();
        await run.WaitAsync(TimeSpan.FromSeconds(5));
    }

    /// <summary>走査 → 安定待ち → 走査 → 取得、までを進める (最初の走査は空のフォルダで済ませ、以後のファイルを「新着」にする)。</summary>
    private async Task Fetch(Rig rig, int completed)
    {
        await Scan(rig);
        _time.Advance(rig.Tracker.CurrentStabilityInterval + TimeSpan.FromSeconds(1));
        await Scan(rig);
        await Download(rig, completed);
    }

    /// <summary>最終サイズを先に確保し、前半だけ書いた状態 (後半は 0 のまま)。</summary>
    private static byte[] HalfWritten(byte[] full)
    {
        var partial = new byte[full.Length];
        full.AsSpan(0, full.Length / 2).CopyTo(partial);
        return partial;
    }

    [Fact]
    public async Task 最終サイズを先に確保して後から埋まるファイルを_取得後の読み直しで検出し_安定待ちを延ばす()
    {
        var rig = await CreateAsync(Options());
        await Scan(rig); // 空のフォルダ。以後に現れるものは新着。

        // 書き込みの途中で、安定待ち (2 秒) より長く止まった。大きさと更新日時は、もう最終の値になっている。
        var full = FakeRemote.ContentFor("a.img", 20000);
        _remote.Put("a.img", HalfWritten(full), T0);
        await Fetch(rig, completed: 1);
        Assert.Equal(HalfWritten(full), File.ReadAllBytes(_dir.File("a.img")));
        Assert.Equal("a.img", rig.Tracker.Latest?.Name);

        // 残りが書かれた。大きさも更新日時も変わらないので、一覧の見比べでは気付けない。
        _remote.Put("a.img", full, T0);
        _time.Advance(TimeSpan.FromSeconds(5));
        await Scan(rig);
        Assert.Empty(_remote.RangeReadNames); // まだ 10 秒たっていない
        Assert.Equal(0, rig.Tracker.GetCounts().ChangedAfterCompletion);

        // 取得から 10 秒後の走査で、末尾を読み直して気付く。
        _time.Advance(TimeSpan.FromSeconds(6));
        await Scan(rig);
        Assert.Equal(["a.img"], _remote.RangeReadNames);
        var counts = rig.Tracker.GetCounts();
        Assert.Equal(1, counts.ChangedAfterCompletion);
        Assert.Equal(1, counts.ContentChangedAfterCompletion);
        var changed = Assert.Single(rig.Tracker.GetChangedAfterCompletion());
        Assert.Equal(ChangeReason.Content, changed.Reason);
        Assert.Equal(changed.SizeAtDownload, changed.SizeNow);
        Assert.Null(rig.Tracker.Latest); // 途中の状態のファイルを「最新画像」として開かせない
        Assert.True(_log.Contains("a.img の内容が"));

        // 手元のファイルは書き換えていない (自動では取り直さない)。変わったと分かった後は、もう読み直さない。
        Assert.Equal(HalfWritten(full), File.ReadAllBytes(_dir.File("a.img")));
        _time.Advance(TimeSpan.FromMinutes(5));
        await Scan(rig);
        Assert.Single(_remote.RangeReadNames);

        // このサーバーでは待ちが足りないと分かったので、安定待ちを 2 秒から 4 秒へ延ばし、1 回だけ知らせる。
        Assert.Equal(TimeSpan.FromSeconds(4), rig.Tracker.CurrentStabilityInterval);
        Assert.Equal(1, _log.Entries.Count(e => e.Message.Contains("安定待ちを 2 秒から 4 秒へ", StringComparison.Ordinal)));
        Assert.Contains("取得前の待ち時間を 4 秒に延ばしています", rig.Monitor.StabilityNote);

        // 延ばした待ちが効いている: 3 秒変わらないだけでは、もう完成とみなさない。
        _remote.Put("b.img", 500, T0.AddMinutes(1));
        await Scan(rig);
        _time.Advance(TimeSpan.FromSeconds(3));
        await Scan(rig);
        Assert.Equal(0, rig.Tracker.GetCounts().Queued);
        _time.Advance(TimeSpan.FromSeconds(2));
        await Scan(rig);
        Assert.Equal(1, rig.Tracker.GetCounts().Queued);

        // 利用者の指示で取り直せる。古い方は消さずに退避する。
        Assert.Equal(1, rig.Tracker.RequestRefetch(["a.img"]));
        await Scan(rig); // 待ちの始めの見本
        _time.Advance(TimeSpan.FromSeconds(31));
        await Scan(rig); // 終わりの見本も同じ → 転送待ちへ
        await Download(rig, completed: 2);
        Assert.Equal(full, File.ReadAllBytes(_dir.File("a.img")));
        Assert.Single(Directory.GetFiles(Path.Combine(_dir.Path, LocalFileStore.StateDirectoryName, "replaced")));
        Assert.Equal(0, rig.Tracker.GetCounts().ChangedAfterCompletion);

        // 取り直した後は「内容が変わったものがある」とは言わない。見つけた件数の累計は残る。
        Assert.Equal(0, rig.Tracker.GetCounts().ContentChangedAfterCompletion);
        Assert.Equal(1, rig.Tracker.GetCounts().ContentChangesDetected);
    }

    [Fact]
    public async Task 変わらないファイルは検出せず_読み直しは2回で終わる()
    {
        var rig = await CreateAsync(Options());
        await Scan(rig);
        _remote.Put("a.img", 20000, T0);
        _remote.Put("tiny.img", 100, T0); // 4 KiB より小さいものは全体を比べる
        await Fetch(rig, completed: 2);

        for (var i = 0; i < 30; i++)
        {
            _time.Advance(TimeSpan.FromSeconds(10));
            await Scan(rig);
        }

        Assert.Equal(["a.img", "a.img", "tiny.img", "tiny.img"], _remote.RangeReadNames.Order(StringComparer.Ordinal));
        Assert.Equal(0, rig.Tracker.GetCounts().ChangedAfterCompletion);
        Assert.Equal(TimeSpan.FromSeconds(2), rig.Tracker.CurrentStabilityInterval);
        Assert.Null(rig.Monitor.StabilityNote);
        Assert.NotNull(rig.Tracker.Latest);
    }

    [Fact]
    public async Task 間を空けているフォルダの下は_読み直しに選ばず_読めるようになってから読み直す()
    {
        // 中を読むと続けて接続が切れるフォルダ (走査の側が間を空けている) の下へ内容を読みに行くと、また接続が切れ、
        // 別の Run の転送まで巻き添えになる (codex2 m1)。期限は過ぎたまま残し、フォルダを読めるようになってから選ぶ。
        _remote.Root = "/data/run1"; // サブフォルダとして扱う
        var rig = await CreateAsync(Options());
        await Scan(rig);
        _remote.Put("100001/a.img", 20000, T0);
        _remote.Put("100002/b.img", 20000, T0);
        await Fetch(rig, completed: 2);

        rig.Tracker.SetHeldFolders(["100001"]);
        _time.Advance(TimeSpan.FromSeconds(11));
        Assert.Equal(["100002/b.img"], rig.Tracker.TakeContentRechecks().Select(t => t.File.Name));

        rig.Tracker.SetHeldFolders([]);
        Assert.Equal(["100001/a.img", "100002/b.img"], rig.Tracker.TakeContentRechecks().Select(t => t.File.Name).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task 設定で止めていれば_読み直しも問い合わせもしない()
    {
        var rig = await CreateAsync(Options() with { ContentRecheckPerScan = 0 });
        await Scan(rig);
        var full = FakeRemote.ContentFor("a.img", 20000);
        _remote.Put("a.img", HalfWritten(full), T0);
        await Fetch(rig, completed: 1);
        _remote.Put("a.img", full, T0);
        _time.Advance(TimeSpan.FromMinutes(2));
        await Scan(rig);
        Assert.Empty(_remote.RangeReadNames);
        Assert.Equal(0, rig.Tracker.GetCounts().ChangedAfterCompletion);
    }

    [Theory]
    [InlineData("rewritten")] // 解析ソフトが、手元のファイルを同じ大きさのまま書き換えた
    [InlineData("moved")] // 利用者が、手元のファイルを別の場所へ動かした
    [InlineData("locked")] // ほかのプログラムが、手元のファイルを排他で開いている
    public async Task 手元のファイルを書き換えても動かしても_リモートが変わったとは判定しない(string situation)
    {
        var rig = await CreateAsync(Options());
        await Scan(rig);
        var content = FakeRemote.ContentFor("a.img", 20000);
        _remote.Put("a.img", content, T0);
        await Fetch(rig, completed: 1);

        FileStream? held = null;
        switch (situation)
        {
            case "rewritten":
                var other = FakeRemote.ContentFor("something else", 20000);
                File.WriteAllBytes(_dir.File("a.img"), other);
                break;
            case "moved":
                File.Move(_dir.File("a.img"), _dir.File("elsewhere.bin"));
                break;
            case "locked":
                held = new FileStream(_dir.File("a.img"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                break;
        }

        using (held)
        {
            for (var i = 0; i < 8; i++)
            {
                _time.Advance(TimeSpan.FromSeconds(10));
                await Scan(rig);
            }
        }

        // 比べる相手は転送したときの内容。手元がどうなっていても、読み直しは 2 回とも行われ、変化は無い。
        Assert.Equal(["a.img", "a.img"], _remote.RangeReadNames);
        Assert.Equal(0, rig.Tracker.GetCounts().ChangedAfterCompletion);
        Assert.Equal(TimeSpan.FromSeconds(2), rig.Tracker.CurrentStabilityInterval);
        Assert.Null(rig.Monitor.StabilityNote);
    }

    [Fact]
    public async Task 手元のファイルが無くても_リモートの変化は検出する()
    {
        var rig = await CreateAsync(Options());
        await Scan(rig);
        var full = FakeRemote.ContentFor("a.img", 20000);
        _remote.Put("a.img", HalfWritten(full), T0);
        await Fetch(rig, completed: 1);
        File.Move(_dir.File("a.img"), _dir.File("elsewhere.bin"));
        _remote.Put("a.img", full, T0);

        _time.Advance(TimeSpan.FromSeconds(11));
        await Scan(rig);
        Assert.Equal(1, rig.Tracker.GetCounts().ContentChangedAfterCompletion);
    }

    [Theory]
    [InlineData("head", 0, 100)] // 見出しだけを最後に書く書き手
    [InlineData("middle", 9000, 2000)] // 途中にだけ穴が残っていた
    [InlineData("tail", 19000, 1000)] // 末尾がまだ書かれていなかった
    public async Task 先頭_中央_末尾のどこが後から埋まっても検出する(string where, int holeOffset, int holeLength)
    {
        var rig = await CreateAsync(Options());
        await Scan(rig);
        var full = FakeRemote.ContentFor("a.img", 20000);
        var partial = (byte[])full.Clone();
        partial.AsSpan(holeOffset, holeLength).Clear();
        _remote.Put("a.img", partial, T0);
        await Fetch(rig, completed: 1);

        _remote.Put("a.img", full, T0);
        _time.Advance(TimeSpan.FromSeconds(11));
        await Scan(rig);
        Assert.True(rig.Tracker.GetCounts().ContentChangedAfterCompletion == 1, $"{where} の変化を検出できませんでした");
        Assert.Equal(ChangeReason.Content, Assert.Single(rig.Tracker.GetChangedAfterCompletion()).Reason);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 1)]
    [InlineData(4096, 1)]
    [InlineData(4097, 1)] // 先頭と末尾が重なる
    [InlineData(12288, 1)] // 3 か所がちょうど隣り合う
    [InlineData(12289, 2)]
    [InlineData(20000, 3)]
    public void 見本の範囲は_先頭_中央_末尾の各4KiBで_重なりはまとめる(long size, int expectedRanges)
    {
        var ranges = ContentSampler.RangesFor(size);
        Assert.Equal(expectedRanges, ranges.Length);
        Assert.True(ranges.Sum(r => (long)r.Length) <= Math.Min(size, 3 * ContentSampler.BlockBytes));
        if (size > 0)
        {
            Assert.Equal(0, ranges[0].Offset);
            Assert.Equal(size, ranges[^1].Offset + ranges[^1].Length);
            Assert.Contains(ranges, r => r.Offset <= size / 2 && size / 2 <= r.Offset + r.Length); // 中央を含む
        }

        for (var i = 1; i < ranges.Length; i++)
        {
            Assert.True(ranges[i - 1].Offset + ranges[i - 1].Length < ranges[i].Offset, "範囲は重ならず、位置の順");
        }
    }

    [Fact]
    public void 見本は_流れてくる内容の区切り方によらず同じになる()
    {
        var content = FakeRemote.ContentFor("sample", 20000);
        ContentSample[] Take(int chunk)
        {
            using var sampler = new ContentSampler(content.Length);
            for (var offset = 0; offset < content.Length; offset += chunk)
            {
                sampler.Append(offset, content.AsSpan(offset, Math.Min(chunk, content.Length - offset)));
            }

            return sampler.Finish()!;
        }

        var whole = Take(content.Length);
        Assert.Equal(3, whole.Length);
        Assert.Equal(whole, Take(1));
        Assert.Equal(whole, Take(4095));
        Assert.Equal(whole, Take(8192));
        Assert.Equal(ContentSampler.HashOf(content.AsSpan(0, 4096)), whole[0].Hash);
        Assert.Equal(ContentSampler.HashOf(content.AsSpan(20000 - 4096, 4096)), whole[2].Hash);

        // 予定の大きさに届かなかった転送からは、見本を作らない。
        using var incomplete = new ContentSampler(content.Length);
        incomplete.Append(0, content.AsSpan(0, 15000));
        Assert.Null(incomplete.Finish());
    }

    [Theory]
    [InlineData("remote-error")]
    [InlineData("remote-gone")]
    public async Task リモートを読めないときは_変わったと誤って判定しない(string situation)
    {
        var rig = await CreateAsync(Options());
        await Scan(rig);
        var full = FakeRemote.ContentFor("a.img", 20000);
        _remote.Put("a.img", HalfWritten(full), T0);
        await Fetch(rig, completed: 1);
        _remote.Put("a.img", full, T0);
        _remote.RangeReadFails = situation == "remote-error";

        _time.Advance(TimeSpan.FromSeconds(11));
        if (situation == "remote-gone")
        {
            // 走査の一覧の後、読み直しの前に消えた。
            _remote.ListingEntries = list =>
            {
                var snapshot = list.ToArray();
                _remote.Remove("a.img");
                return snapshot;
            };
        }

        await Scan(rig);
        _time.Advance(TimeSpan.FromSeconds(60));
        await Scan(rig);

        Assert.NotEmpty(_remote.RangeReadNames);
        Assert.Equal(0, rig.Tracker.GetCounts().ContentChangedAfterCompletion);
        Assert.Equal(TimeSpan.FromSeconds(2), rig.Tracker.CurrentStabilityInterval);
    }

    [Theory]
    [InlineData("timeout")] // 応答が返らない
    [InlineData("exception")] // 想定していない失敗
    public async Task 読み直しが時間切れや例外で失敗しても_走査は成功のままで_変わったとも判定しない(string situation)
    {
        var rig = await CreateAsync(Options());
        await Scan(rig);
        var full = FakeRemote.ContentFor("a.img", 20000);
        _remote.Put("a.img", HalfWritten(full), T0);
        await Fetch(rig, completed: 1);
        _remote.Put("a.img", full, T0);
        var scans = rig.Metrics.ScanCount;

        _remote.RangeReadHook = async (_, token) =>
        {
            if (situation == "exception")
            {
                throw new InvalidOperationException("思いがけない失敗");
            }

            // 応答が来ないまま、1 件の期限 (10 秒) が過ぎる。
            _time.Advance(RemoteMonitor.ContentRecheckTimeout + TimeSpan.FromSeconds(1));
            await Task.Delay(Timeout.Infinite, token);
        };

        _time.Advance(TimeSpan.FromSeconds(11));
        await Scan(rig).WaitAsync(TimeSpan.FromSeconds(10));

        // 走査そのものは成功として記録され、フォルダの状態も正常のまま。
        Assert.Equal(scans + 1, rig.Metrics.ScanCount);
        Assert.True(rig.Monitor.HadSuccessfulScan);
        Assert.Equal(RemoteDirectoryState.Ok, rig.Monitor.DirectoryState);
        Assert.Equal(["a.img"], _remote.RangeReadNames);
        Assert.Equal(0, rig.Tracker.GetCounts().ChangedAfterCompletion);
        Assert.Equal(TimeSpan.FromSeconds(2), rig.Tracker.CurrentStabilityInterval);

        if (situation == "timeout")
        {
            // 読み直しにかかった時間は、走査時間には入れず、別に測る。
            Assert.Equal(TimeSpan.Zero, rig.Metrics.LastScanDuration);
            Assert.True(rig.Monitor.LastContentRecheckDuration >= RemoteMonitor.ContentRecheckTimeout);
            Assert.Equal(rig.Monitor.LastContentRecheckDuration, rig.Monitor.MaxContentRecheckDuration);
        }
    }

    [Fact]
    public async Task 読み直しの最中の本当の接続断は_接続断として伝える_走査の成功は記録済み()
    {
        var rig = await CreateAsync(Options());
        await Scan(rig);
        _remote.Put("a.img", 20000, T0);
        await Fetch(rig, completed: 1);
        var scans = rig.Metrics.ScanCount;
        _remote.RangeReadHook = (_, _) => throw new SftpConnectionLostException("切れた");

        _time.Advance(TimeSpan.FromSeconds(11));
        await Assert.ThrowsAsync<SftpConnectionLostException>(() => Scan(rig));
        Assert.Equal(scans + 1, rig.Metrics.ScanCount);
        Assert.Equal(0, rig.Tracker.GetCounts().ChangedAfterCompletion);
    }

    [Fact]
    public async Task 読み直しが失敗し続けても_接続は張り直されず_新しい画像の取得は続く()
    {
        _remote.RangeReadHook = (_, _) => throw new InvalidOperationException("思いがけない失敗");
        var options = Options() with
        {
            ScanInterval = TimeSpan.FromMilliseconds(100),
            StabilityInterval = TimeSpan.FromMilliseconds(150),
            ContentRecheckDelays = [TimeSpan.FromMilliseconds(200)],
        };
        _remote.Put("a.img", 5000);
        await using var controller = new WatcherController(options, _remote, _log);
        controller.Start();

        async Task Until(Func<bool> condition, string what)
        {
            var deadline = Environment.TickCount64 + 10000;
            while (!condition())
            {
                Assert.True(Environment.TickCount64 < deadline, "時間内に条件が成り立ちませんでした: " + what);
                await Task.Delay(20);
            }
        }

        await Until(() => controller.GetStatus().Counts.Completed == 1, "最初の取得");
        await Until(() => _remote.RangeReadNames.Count >= 1, "読み直しの試み");

        // 読み直しは失敗し続けているが、監視は同じ接続のまま動いていて、後から現れた画像も取得する。
        _remote.Put("b.img", 6000);
        await Until(() => controller.GetStatus().Counts.Completed == 2, "後から現れた画像の取得");
        var status = controller.GetStatus();
        Assert.Equal(WatcherState.Watching, status.State);
        Assert.Equal(RemoteDirectoryState.Ok, status.DirectoryState);
        Assert.Equal(2, _remote.Connects); // 監視用 1 本 + 転送用 1 本のまま
        Assert.Equal(0, status.Counts.ChangedAfterCompletion);
        Assert.Equal(FakeRemote.ContentFor("b.img", 6000), File.ReadAllBytes(_dir.File("b.img")));
    }

    [Fact]
    public async Task 比べられなかった回は済みにせず_次の機会にやり直して検出する()
    {
        var rig = await CreateAsync(Options());
        await Scan(rig);
        var full = FakeRemote.ContentFor("a.img", 20000);
        _remote.Put("a.img", HalfWritten(full), T0);
        await Fetch(rig, completed: 1);
        _remote.Put("a.img", full, T0);

        // 1 回目の読み直しは、サーバーのエラーで読めなかった。
        _remote.RangeReadFails = true;
        _time.Advance(TimeSpan.FromSeconds(11));
        await Scan(rig);
        Assert.Single(_remote.RangeReadNames);
        Assert.Equal(0, rig.Tracker.GetCounts().ChangedAfterCompletion);

        // すぐには繰り返さない (5 秒空ける) が、その回を済んだことにもしない。
        _remote.RangeReadFails = false;
        await Scan(rig);
        Assert.Single(_remote.RangeReadNames);
        _time.Advance(TimeSpan.FromSeconds(5));
        await Scan(rig);
        Assert.Equal(2, _remote.RangeReadNames.Count);
        Assert.Equal(1, rig.Tracker.GetCounts().ContentChangedAfterCompletion);
    }

    [Fact]
    public async Task 読めない回が続いたら_あきらめて記録する_変わったとは扱わない()
    {
        var rig = await CreateAsync(Options());
        await Scan(rig);
        _remote.Put("a.img", 20000, T0);
        await Fetch(rig, completed: 1);
        _remote.RangeReadFails = true;

        for (var i = 0; i < FileStateTracker.ContentRecheckAttempts + 3; i++)
        {
            _time.Advance(TimeSpan.FromSeconds(61));
            await Scan(rig);
        }

        Assert.Equal(FileStateTracker.ContentRecheckAttempts, _remote.RangeReadNames.Count);
        Assert.Equal(1, rig.Tracker.ContentRechecksAbandoned);
        Assert.Equal(1, _log.Entries.Count(e => e.Message.Contains("内容の読み直しをあきらめました", StringComparison.Ordinal)));
        Assert.Equal(0, rig.Tracker.GetCounts().ChangedAfterCompletion);
        Assert.Equal(TimeSpan.FromSeconds(2), rig.Tracker.CurrentStabilityInterval);
    }

    [Fact]
    public void 比べられなかった回の後も_予定の回数は減らない()
    {
        var tracker = CreateTracker(o => o);
        tracker.CompleteScan(++_scan);
        Complete(tracker, 1, 1);

        // 1 回目 (10 秒後) は比べられなかった。5 秒後にやり直して、同じだった。
        _time.Advance(TimeSpan.FromSeconds(11));
        var first = Assert.Single(tracker.TakeContentRechecks());
        Assert.Equal(ObserveOutcome.None, tracker.ApplyContentRecheck(first, ContentComparison.Unavailable, out var abandoned));
        Assert.False(abandoned);
        Assert.Empty(tracker.TakeContentRechecks());
        _time.Advance(TimeSpan.FromSeconds(5));
        var retry = Assert.Single(tracker.TakeContentRechecks());
        tracker.ApplyContentRecheck(retry, ContentComparison.Same);

        // 2 回目 (60 秒後) も、予定どおり行う。
        Assert.Empty(tracker.TakeContentRechecks());
        _time.Advance(TimeSpan.FromSeconds(50));
        var second = Assert.Single(tracker.TakeContentRechecks());
        tracker.ApplyContentRecheck(second, ContentComparison.Same);
        _time.Advance(TimeSpan.FromMinutes(10));
        Assert.Empty(tracker.TakeContentRechecks());
        Assert.Equal(0, tracker.ContentRechecksAbandoned);
    }

    private FileStateTracker CreateTracker(Func<WatchOptions, WatchOptions> configure)
    {
        _store = new LocalFileStore(_dir.Path, "id");
        _store.Initialize();
        return new FileStateTracker(configure(Options()), _store, _time);
    }

    private static string Name(int i) => $"f{i:D3}.img";

    /// <summary>i 番目のファイル (番号の大きいものほど、リモートの更新日時が新しい)。</summary>
    private static RemoteEntry Entry(int i) => new(Name(i), 1000, T0.AddSeconds(i), RemoteEntryKind.File);

    /// <summary>from 番から to 番までを、番号順に取得済みにする。</summary>
    private void Complete(FileStateTracker tracker, int from, int to)
    {
        var first = ++_scan;
        for (var i = from; i <= to; i++)
        {
            tracker.Observe(Entry(i), first);
        }

        _time.Advance(tracker.CurrentStabilityInterval + TimeSpan.FromSeconds(1));
        var second = ++_scan;
        for (var i = from; i <= to; i++)
        {
            Assert.Equal(ObserveOutcome.Queued, tracker.Observe(Entry(i), second));
        }

        while (tracker.TryDequeue(out var file, out _, out _))
        {
            tracker.MarkCompleted(file, _dir.File(file.Name), Samples(file));
        }
    }

    /// <summary>状態管理だけの試験で使う、形だけの見本 (大きさだけを本物にする)。</summary>
    private static ContentSample[] Samples(TrackedFile file) => [new ContentSample(0, (int)file.Size, "sample")];

    private static string[] Names(IEnumerable<ContentRecheckTicket> tickets) => [.. tickets.Select(t => t.File.Name).Order(StringComparer.Ordinal)];

    [Fact]
    public void 読み直しは1回の走査の上限を超えず_古い期限のものも飢えない()
    {
        var tracker = CreateTracker(o => o with { ContentRecheckPerScan = 8, ContentRecheckDelays = [TimeSpan.FromSeconds(10)] });
        tracker.CompleteScan(++_scan); // 以後に見つけるものは新着

        // 先に 1〜20 番、5 秒後に 21〜40 番を取得する (期限は 1〜20 番の方が早く来る)。
        Complete(tracker, 1, 20);
        _time.Advance(TimeSpan.FromSeconds(5));
        Complete(tracker, 21, 40);
        Assert.Empty(tracker.TakeContentRechecks());

        _time.Advance(TimeSpan.FromSeconds(20));
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var round = 0; round < 5; round++)
        {
            var tickets = tracker.TakeContentRechecks();
            Assert.Equal(8, tickets.Count);
            if (round == 0)
            {
                // 枠の 1/4 (2 件) は期限を最も長く過ぎているもの (1〜20 番)、残り 6 件はリモートの更新日時が新しい順 (40 番から)。
                Assert.Equal(2, tickets.Count(t => string.CompareOrdinal(t.File.Name, Name(20)) <= 0));
                Assert.Equal([Name(35), Name(36), Name(37), Name(38), Name(39), Name(40)], Names(tickets).TakeLast(6));
            }

            foreach (var ticket in tickets)
            {
                Assert.True(seen.Add(ticket.File.Name), "同じファイルを二度選ばない");
                Assert.Equal(ObserveOutcome.None, tracker.ApplyContentRecheck(ticket, ContentComparison.Same));
            }
        }

        // 全件が 1 回ずつ読み直され、済んだものはもう選ばれない。
        Assert.Equal(40, seen.Count);
        Assert.Empty(tracker.TakeContentRechecks());
    }

    [Fact]
    public void 監視を始めたときに溜まっていた分は_更新日時の新しい10件だけを読み直す()
    {
        var tracker = CreateTracker(o => o with { ContentRecheckPerScan = 100 });

        // 最初の走査が終わる前に見つけたもの = 溜まっていた分。新しい順に取得される。
        Complete(tracker, 1, 30);
        tracker.CompleteScan(_scan);
        Complete(tracker, 31, 33); // こちらは新着

        _time.Advance(TimeSpan.FromSeconds(15));
        var expected = Enumerable.Range(21, 13).Select(Name).ToArray(); // 溜まっていた分の新しい 10 件 (21〜30 番) と、新着 3 件
        Assert.Equal(expected, Names(tracker.TakeContentRechecks()));
    }

    [Fact]
    public void 取り直しの前に出した読み直しの結果は_反映しない()
    {
        var tracker = CreateTracker(o => o);
        tracker.CompleteScan(++_scan);
        Complete(tracker, 1, 1);
        _time.Advance(TimeSpan.FromSeconds(11));
        var stale = Assert.Single(tracker.TakeContentRechecks());

        // 読み直しの応答を待っている間に、大きさの変化が見つかり、利用者が取り直しを指示した。
        Assert.Equal(ObserveOutcome.ChangedAfterCompletion, tracker.Observe(Entry(1) with { Size = 2000 }, ++_scan));
        Assert.Equal(1, tracker.RequestRefetch([Name(1)]));
        Assert.Equal(ObserveOutcome.None, tracker.ApplyContentRecheck(stale, ContentComparison.Different));
        Assert.Equal(0, tracker.GetCounts().ContentChangedAfterCompletion);

        // 取り直しが終わった後に届いても同じ (取得の世代が違う)。新しい取得には、新しい予定が付く。
        Assert.Equal(ObserveOutcome.Queued, RefetchChecks.Pass(tracker, _time, () => tracker.Observe(Entry(1) with { Size = 2000 }, ++_scan)));
        Assert.True(tracker.TryDequeue(out var file, out _, out _));
        tracker.MarkCompleted(file, _dir.File(file.Name), Samples(file));
        Assert.Equal(ObserveOutcome.None, tracker.ApplyContentRecheck(stale, ContentComparison.Different));
        Assert.Equal(0, tracker.GetCounts().ChangedAfterCompletion);
        Assert.Equal(TimeSpan.FromSeconds(2), tracker.CurrentStabilityInterval);

        _time.Advance(TimeSpan.FromSeconds(11));
        var fresh = Assert.Single(tracker.TakeContentRechecks());
        Assert.Equal(2000, Assert.Single(fresh.Samples).Length);
        Assert.Equal(ObserveOutcome.ContentChangedAfterCompletion, tracker.ApplyContentRecheck(fresh, ContentComparison.Different));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void 安定待ちは検出のたびに2倍になり_30秒で頭打ち_短くはならない(bool enabled)
    {
        var tracker = CreateTracker(o => o with { AutoExtendStability = enabled, ContentRecheckPerScan = 100 });
        tracker.CompleteScan(++_scan);
        double[] expected = enabled ? [4, 8, 16, 30, 30, 30] : [2, 2, 2, 2, 2, 2];
        for (var i = 0; i < expected.Length; i++)
        {
            Complete(tracker, i + 1, i + 1);
            _time.Advance(TimeSpan.FromSeconds(11));
            var ticket = Assert.Single(tracker.TakeContentRechecks());
            Assert.Equal(ObserveOutcome.ContentChangedAfterCompletion, tracker.ApplyContentRecheck(ticket, ContentComparison.Different));
            Assert.Equal(TimeSpan.FromSeconds(expected[i]), tracker.CurrentStabilityInterval);

            // 同じファイルの結果がもう一度届いても、二重には数えない。
            Assert.Equal(ObserveOutcome.None, tracker.ApplyContentRecheck(ticket, ContentComparison.Different));
        }

        Assert.Equal(expected.Length, tracker.GetCounts().ContentChangedAfterCompletion);
        Assert.Equal(enabled ? 4 : 0, tracker.StabilityExtensions);
    }

    [Fact]
    public void 同じ時期に取得した数枚の検出では_安定待ちは1段しか上がらない()
    {
        var tracker = CreateTracker(o => o with { ContentRecheckPerScan = 100 });
        tracker.CompleteScan(++_scan);

        // 安定待ち 2 秒のうちに取得した 6 枚が、どれも途中の状態だった。
        Complete(tracker, 1, 6);
        _time.Advance(TimeSpan.FromSeconds(11));
        var tickets = tracker.TakeContentRechecks();
        Assert.Equal(6, tickets.Count);
        foreach (var ticket in tickets.Take(4))
        {
            Assert.Equal(ObserveOutcome.ContentChangedAfterCompletion, tracker.ApplyContentRecheck(ticket, ContentComparison.Different));
        }

        // 4 枚見つけても、延ばすのは 1 段 (2 → 4 秒)。
        Assert.Equal(TimeSpan.FromSeconds(4), tracker.CurrentStabilityInterval);

        // 次の走査で、同じ時期 (2 秒の待ち) の残りが見つかっても、もう延ばさない: 4 秒の待ちは、まだ試されていない。
        foreach (var ticket in tickets.Skip(4))
        {
            Assert.Equal(ObserveOutcome.None, tracker.ApplyContentRecheck(ticket, ContentComparison.Same));
        }

        _time.Advance(TimeSpan.FromSeconds(60));
        foreach (var ticket in tracker.TakeContentRechecks())
        {
            Assert.Equal(ObserveOutcome.ContentChangedAfterCompletion, tracker.ApplyContentRecheck(ticket, ContentComparison.Different));
        }

        Assert.Equal(6, tracker.GetCounts().ContentChangedAfterCompletion);
        Assert.Equal(TimeSpan.FromSeconds(4), tracker.CurrentStabilityInterval);
        Assert.Equal(1, tracker.StabilityExtensions);

        // 延ばした後の待ち (4 秒) で取得したものが、また途中だった。今度は、もう 1 段延ばす。
        Complete(tracker, 7, 8);
        _time.Advance(TimeSpan.FromSeconds(11));
        foreach (var ticket in tracker.TakeContentRechecks())
        {
            Assert.Equal(ObserveOutcome.ContentChangedAfterCompletion, tracker.ApplyContentRecheck(ticket, ContentComparison.Different));
        }

        Assert.Equal(TimeSpan.FromSeconds(8), tracker.CurrentStabilityInterval);
        Assert.Equal(2, tracker.StabilityExtensions);
    }

    [Fact]
    public void 設定した安定待ちが30秒より長ければ_自動では変えない()
    {
        var tracker = CreateTracker(o => o with { StabilityInterval = TimeSpan.FromSeconds(45) });
        tracker.CompleteScan(++_scan);
        Complete(tracker, 1, 1);
        _time.Advance(TimeSpan.FromSeconds(11));
        var ticket = Assert.Single(tracker.TakeContentRechecks());
        Assert.Equal(ObserveOutcome.ContentChangedAfterCompletion, tracker.ApplyContentRecheck(ticket, ContentComparison.Different));
        Assert.Equal(TimeSpan.FromSeconds(45), tracker.CurrentStabilityInterval);
    }
}
