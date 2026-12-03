using System.Security.Cryptography;
using Microsoft.Extensions.Time.Testing;
using SftpWatcher.Core;
using SftpWatcher.Core.Sftp;

namespace SftpWatcher.Core.Tests;

/// <summary>
/// このアプリの取得の記録が無い既存ファイル (WinSCP など、ほかの道具が置いたもの) を、取得した内容と見比べてから採用する経路の試験
/// (既存ファイルが無い・使用中のとき、記録と統計、転送の順番)。
/// 以前は「別の取得元の履歴がある名前」だけを照合していた。いまは、1 つの保存先を複数の取得元では使えず、
/// 記録の無い既存ファイルは、どれも照合の対象になる。
/// </summary>
public sealed class ForeignVerificationTests : IDisposable
{
    private static readonly DateTime Date = DateTime.UnixEpoch.AddDays(20000);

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

    private WatchOptions Options(string remoteDirectory = "/data/run1") => new()
    {
        Connection = new ConnectionSettings { Host = "fake", UserName = "u", Password = "p" },
        RemoteDirectory = remoteDirectory,
        LocalDirectory = _dir.Path,
        ScanInterval = TimeSpan.FromMilliseconds(100),
        StabilityInterval = TimeSpan.FromMilliseconds(150),
        MinimumFreeSpace = 0,
    };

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

    private static string Sha(byte[] content) => Convert.ToHexStringLower(SHA256.HashData(content));

    private string StateDirectory => Path.Combine(_dir.Path, LocalFileStore.StateDirectoryName);

    private string[] HistoryRows() => [.. Directory.GetFiles(StateDirectory, "history-*.tsv").SelectMany(ReadShared)
        .Where(line => line.StartsWith("F\t", StringComparison.Ordinal))];

    /// <summary>履歴を、監視が書き込み用に開いたままでも読む。</summary>
    private static string[] ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries);
    }

    /// <summary>ほかの道具が、この保存先へ既にファイルを置いていたことにする (このアプリの取得の記録は無い)。</summary>
    private void SeedOtherSource(string name, byte[] content, DateTime modified)
    {
        File.WriteAllBytes(_dir.File(name), content);
        File.SetLastWriteTimeUtc(_dir.File(name), modified);
    }

    /// <summary>状態管理・走査・転送を、試験の時計で直接動かす一式。</summary>
    private (FileStateTracker Tracker, RemoteMonitor Monitor, WatcherMetrics Metrics) Create(WatchOptions options)
    {
        _store = new LocalFileStore(_dir.Path, "id");
        _store.Initialize();
        var tracker = new FileStateTracker(options, _store, _time);
        var metrics = new WatcherMetrics(_time);
        return (tracker, new RemoteMonitor(options, tracker, metrics, _log, _time), metrics);
    }

    private static async Task RunUntil(DownloadWorker worker, ISftpSession session, Func<bool> done, string what)
    {
        using var stop = new CancellationTokenSource();
        var run = worker.RunAsync(session, stop.Token, default);
        try
        {
            await Until(done, what);
        }
        finally
        {
            stop.Cancel();
            await run.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task 照合する既存ファイルが無くなっていたら_普通に確定する()
    {
        byte[] original = [1, 2, 3];
        byte[] current = [3, 2, 1];
        SeedOtherSource("same.img", original, Date);

        // サーバー側の同名ファイル (名前・サイズ・日時は同じ)。取得している最中に、利用者が保存先の古いファイルを片付けた。
        _remote.Put("same.img", current, Date);
        _remote.DuringDownload = name => File.Delete(_dir.File(name));
        await using (var second = new WatcherController(Options("/second"), _remote, _log))
        {
            second.Start();
            await Until(() => second.GetStatus().Counts.Completed + second.GetStatus().Counts.NeedsAttention == 1, "照合の結果");
            Assert.Equal(1, second.GetStatus().Counts.Completed);
            Assert.Equal(0, second.GetStatus().Counts.NeedsAttention);
            Assert.Equal(1, _remote.Downloads);
        }

        // 見比べる相手が無いので、取得した内容を新しいファイルとして置き、ダウンロードとして記録する。
        Assert.Equal(current, File.ReadAllBytes(_dir.File("same.img")));
        Assert.Empty(Directory.GetFiles(Path.Combine(StateDirectory, "tmp")));
        Assert.Contains(HistoryRows(), row => row.Contains("\tD\t" + Sha(current), StringComparison.Ordinal));
        Assert.False(_log.Contains("取得に失敗しました"));
    }

    [Fact]
    public async Task 照合する既存ファイルが使用中なら_失敗に数えずに待ち_空いたら照合する()
    {
        byte[] content = FakeRemote.ContentFor("same.img", 4000);
        SeedOtherSource("same.img", content, Date);
        _remote.Put("same.img", content, Date);

        var options = Options() with { ScanInterval = TimeSpan.FromSeconds(10), StabilityInterval = TimeSpan.FromSeconds(2) };
        var (tracker, monitor, metrics) = Create(options);
        Assert.Equal(ExistingLocalFile.VerifyContents, _store!.Classify("same.img", content.Length, Date));
        await using var session = _remote.Create(options.Connection);
        await session.ConnectAsync(default);
        await monitor.ScanOnceAsync(session, default);
        _time.Advance(TimeSpan.FromSeconds(3));
        await monitor.ScanOnceAsync(session, default);
        Assert.Equal(1, tracker.GetCounts().Queued);

        var worker = new DownloadWorker(options, tracker, _store, metrics, _log, _time, monitor.PathOf, monitor.GetCurrentAttributesAsync, null)
        {
            VerifyBusyRetries = 2,
            VerifyBusyWait = TimeSpan.Zero,
        };

        // 他のプログラムが、保存先の同名ファイルを排他で開いている。試行回数の上限 (既定 5 回) を超えて続いても、要確認にしない。
        using (new FileStream(_dir.File("same.img"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            for (var round = 0; round < options.MaxAttemptsPerFile + 2; round++)
            {
                var downloads = _remote.Downloads;
                await RunUntil(worker, session, () => _remote.Downloads > downloads && tracker.GetCounts().RetryWait == 1, "使用中の待ち");
                Assert.Equal(0, tracker.GetCounts().NeedsAttention);
                Assert.Equal(0, tracker.GetCounts().Completed);
                _time.Advance(TimeSpan.FromMinutes(11));
            }

            Assert.True(_log.Contains("使用中"));
            Assert.Empty(Directory.GetFiles(Path.Combine(StateDirectory, "tmp")));
        }

        // 空いたら、次のやり直しで照合して採用する。既存ファイルは書き換えない。
        await RunUntil(worker, session, () => tracker.GetCounts().Completed == 1, "空いた後の照合");
        Assert.Equal(content, File.ReadAllBytes(_dir.File("same.img")));
        Assert.Equal(Date, File.GetLastWriteTimeUtc(_dir.File("same.img")));
        Assert.Contains(HistoryRows(), row => row.EndsWith("\tA\t" + Sha(content), StringComparison.Ordinal));
        Assert.Empty(Directory.GetFiles(Path.Combine(StateDirectory, "tmp")));
    }

    [Fact]
    public async Task 照合して採用した知らせは_1件ずつではなく_まとめて出す_合わなかったものは1件ずつ()
    {
        // WinSCP から切り替えた保存先: 60 枚は内容が同じ、1 枚だけ、大きさと日時は同じで内容が違う。
        for (var i = 0; i < 60; i++)
        {
            byte[] content = FakeRemote.ContentFor($"f{i:D2}", 2000);
            SeedOtherSource($"f{i:D2}.img", content, Date);
            _remote.Put($"f{i:D2}.img", content, Date);
        }

        SeedOtherSource("odd.img", FakeRemote.ContentFor("local", 2000), Date);
        _remote.Put("odd.img", FakeRemote.ContentFor("remote", 2000), Date);

        await using var controller = new WatcherController(Options() with { TransferConcurrency = 4 }, _remote, _log);
        controller.Start();
        await Until(() => controller.GetStatus().Counts is { Completed: 60, NeedsAttention: 1 }, "照合");
        await Until(() => AdoptedLines().Sum(line => line.Count) == 60, "照合して採用した知らせ");
        await controller.StopAsync();

        // 採用の知らせは、数行にまとまっている (1 枚ごとの行は無い)。枚数の合計は、採用した枚数と同じ。最後の行の「残り」は 0。
        var lines = AdoptedLines();
        Assert.InRange(lines.Length, 1, 5);
        Assert.Equal(60, lines.Sum(line => line.Count));
        Assert.Equal(0, lines[^1].Remaining);
        Assert.False(_log.Contains("照合して採用しました: "));

        // 内容が合わなかったものは、従来どおり 1 件ずつ知らせる。
        Assert.Contains(_log.Entries, entry => entry.Level == LogLevel.Warning && entry.Message.StartsWith("要確認: odd.img", StringComparison.Ordinal));
        Assert.Equal(FakeRemote.ContentFor("local", 2000), File.ReadAllBytes(_dir.File("odd.img")));
    }

    private (int Count, int Remaining)[] AdoptedLines() =>
        [.. _log.Entries
            .Select(entry => System.Text.RegularExpressions.Regex.Match(entry.Message, @"^既存の画像 ([0-9,]+) 枚を照合して採用しました \(残り ([0-9,]+) 枚\)"))
            .Where(match => match.Success)
            .Select(match => (int.Parse(match.Groups[1].Value.Replace(",", "")), int.Parse(match.Groups[2].Value.Replace(",", ""))))];

    [Fact]
    public async Task 新着は_既存の画像の照合が終わるのを待たずに届く_内容の違う既存の画像は_識別して_上書きしない()
    {
        // 受入 ④: WinSCP から切り替えた保存先。既存 40 枚のうち 10 枚は、大きさと日時が同じで内容だけ違う。そこへ新着 20 枚。
        for (var i = 0; i < 40; i++)
        {
            var name = $"old{i:D2}.img";
            byte[] remote = FakeRemote.ContentFor(name, 2000);
            SeedOtherSource(name, i < 10 ? FakeRemote.ContentFor("local " + name, 2000) : remote, Date);
            _remote.Put(name, remote, Date);
        }

        for (var i = 0; i < 20; i++)
        {
            _remote.Put($"new{i:D2}.img", FakeRemote.ContentFor($"new{i:D2}.img", 3000), Date.AddSeconds(10 + i));
        }

        // 照合のための取得は、合図があるまで終わらない (既存の画像が多く、照合が長く続いている状況)。
        using var release = new ManualResetEventSlim();
        _remote.DuringDownload = name =>
        {
            if (name.StartsWith("old", StringComparison.Ordinal))
            {
                release.Wait(TimeSpan.FromSeconds(30));
            }
        };

        await using var controller = new WatcherController(Options() with { TransferConcurrency = 4 }, _remote, _log);
        controller.Start();
        try
        {
            // 新着 20 枚は、照合が 1 枚も終わっていなくても、全部届く (転送の 1 本は、新しい画像のために空けてある)。
            await Until(() => controller.GetStatus().Counts.Completed == 20, "新着の取得");
            var during = controller.GetStatus().Counts;
            Assert.Equal((20, 40, 0), (during.Completed, during.VerificationPending, during.NotFetched));
            for (var i = 0; i < 20; i++)
            {
                Assert.Equal(FakeRemote.ContentFor($"new{i:D2}.img", 3000), File.ReadAllBytes(_dir.File($"new{i:D2}.img")));
            }
        }
        finally
        {
            release.Set();
        }

        // 照合が進む。内容が同じ 30 枚は採用、違う 10 枚は要確認 (どれがそうかを、名前で識別できる)。未照合のまま「取得済み」にしたものは無い。
        await Until(() => controller.GetStatus().Counts is { Completed: 50, NeedsAttention: 10 }, "照合");
        var attention = controller.GetAttentionList().Select(item => item.Name).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(Enumerable.Range(0, 10).Select(i => $"old{i:D2}.img"), attention);
        await controller.StopAsync();

        // 無断の上書きは 0: 内容の違う既存の画像は、そのまま。履歴の採用の行は 30。
        for (var i = 0; i < 10; i++)
        {
            Assert.Equal(FakeRemote.ContentFor($"local old{i:D2}.img", 2000), File.ReadAllBytes(_dir.File($"old{i:D2}.img")));
        }

        var rows = HistoryRows();
        Assert.Equal(30, rows.Count(row => row.Split('\t')[5] == "A"));
        Assert.Equal(20, rows.Count(row => row.Split('\t')[5] == "D"));
    }

    [Fact]
    public async Task 照合して採用したファイルは_Downloadedと記録せず_取得の統計にも数えない()
    {
        byte[] content = FakeRemote.ContentFor("same.img", 4000);
        SeedOtherSource("same.img", content, Date);
        _remote.Put("same.img", content, Date);
        _remote.Put("new.img", FakeRemote.ContentFor("new.img", 3000), Date);

        var notified = new List<string>();
        await using var controller = new WatcherController(Options(), _remote, _log);
        controller.FileCompleted += file =>
        {
            lock (notified)
            {
                notified.Add(file.Name);
            }
        };
        controller.Start();
        await Until(() => controller.GetStatus().Counts.Completed == 2, "取得と照合");
        await controller.StopAsync();

        // 照合のために 2 件とも転送はしたが、保存先に新しく置いたのは 1 件だけ。
        Assert.Equal(2, _remote.Downloads);
        Assert.Equal(1, controller.GetStatus().FilesDownloaded);
        Assert.Equal(1, controller.Metrics.ExistingFilesVerified);
        Assert.True(_log.Contains("Downloaded: new.img"));
        Assert.False(_log.Contains("Downloaded: same.img"));
        Assert.True(_log.Contains("既存の画像 1 枚を照合して採用しました (残り 0 枚)"));
        lock (notified)
        {
            Assert.Equal(["new.img"], notified);
        }
    }

    [Theory]
    [InlineData(TransferOrder.NewestFirst)]
    [InlineData(TransferOrder.OldestFirst)]
    public void 照合のための取得は_ふつうの転送待ちが無くなってから取り出す(TransferOrder order)
    {
        // 照合の対象は、更新日時が最も新しいものと最も古いもので、しかも最も長く待っている
        // (新しい順・古い順・公平枠のどの規則でも、本来なら先に選ばれる)。
        byte[] newest = FakeRemote.ContentFor("v_newest.img", 100);
        byte[] oldest = FakeRemote.ContentFor("v_oldest.img", 100);
        SeedOtherSource("v_newest.img", newest, Date.AddDays(1));
        SeedOtherSource("v_oldest.img", oldest, Date.AddDays(-1));
        // 取り出す順番だけを見る試験。急がない転送の同時実行の上限 (転送の本数 - 1) に掛からないよう、本数を多くしておく。
        var options = Options() with { StabilityInterval = TimeSpan.FromSeconds(2), TransferOrder = order, TransferConcurrency = 16 };
        var (tracker, _, _) = Create(options);

        RemoteEntry[] verify =
        [
            new("v_newest.img", 100, Date.AddDays(1), RemoteEntryKind.File),
            new("v_oldest.img", 100, Date.AddDays(-1), RemoteEntryKind.File),
        ];
        var fresh = Enumerable.Range(0, 9).Select(i => new RemoteEntry($"n{i}.img", 100, Date.AddMinutes(i), RemoteEntryKind.File)).ToArray();

        Assert.All(verify, e => tracker.Observe(e, 1));
        _time.Advance(TimeSpan.FromSeconds(3));
        Assert.All(verify, e => Assert.Equal(ObserveOutcome.Queued, tracker.Observe(e, 2)));
        Assert.All(fresh, e => tracker.Observe(e, 2));
        _time.Advance(TimeSpan.FromSeconds(3));
        Assert.All(fresh, e => Assert.Equal(ObserveOutcome.Queued, tracker.Observe(e, 3)));
        Assert.Equal(verify.Length + fresh.Length, tracker.GetCounts().Queued);

        var taken = new List<string>();
        while (tracker.TryDequeue(out var file, out _, out _))
        {
            taken.Add(file.Name);
        }

        Assert.Equal(verify.Length + fresh.Length, taken.Count);
        Assert.All(taken.Take(fresh.Length), name => Assert.StartsWith("n", name));
        Assert.All(taken.Skip(fresh.Length), name => Assert.StartsWith("v_", name));
    }

    [Fact]
    public async Task 照合する既存ファイルが使用中でも_内容の違うものを上書きしない()
    {
        byte[] mine = FakeRemote.ContentFor("theirs", 4000);
        byte[] remote = FakeRemote.ContentFor("remote", 4000);
        SeedOtherSource("same.img", mine, Date);
        _remote.Put("same.img", remote, Date);

        var options = Options() with { ScanInterval = TimeSpan.FromSeconds(10), StabilityInterval = TimeSpan.FromSeconds(2) };
        var (tracker, monitor, metrics) = Create(options);
        await using var session = _remote.Create(options.Connection);
        await session.ConnectAsync(default);
        await monitor.ScanOnceAsync(session, default);
        _time.Advance(TimeSpan.FromSeconds(3));
        await monitor.ScanOnceAsync(session, default);
        var worker = new DownloadWorker(options, tracker, _store!, metrics, _log, _time, monitor.PathOf, monitor.GetCurrentAttributesAsync, null)
        {
            VerifyBusyRetries = 0,
        };

        using (new FileStream(_dir.File("same.img"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            await RunUntil(worker, session, () => tracker.GetCounts().RetryWait == 1, "使用中の待ち");
        }

        _time.Advance(TimeSpan.FromMinutes(2));
        await RunUntil(worker, session, () => tracker.GetCounts().NeedsAttention == 1, "不一致の検出");
        Assert.Equal(mine, File.ReadAllBytes(_dir.File("same.img")));
        Assert.Equal(0, tracker.GetCounts().Completed);
        Assert.Empty(Directory.GetFiles(Path.Combine(StateDirectory, "tmp")));
    }
}
