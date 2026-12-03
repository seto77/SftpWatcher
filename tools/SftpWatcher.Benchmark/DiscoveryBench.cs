using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using SftpWatcher.Core;
using SftpWatcher.Core.Sftp;

namespace SftpWatcher.Benchmark;

/// <summary>
/// 一覧の取得に時間がかかるサーバーで、新しい画像が完成名に届くまでの時間を測る (道 1: 名前の予測、道 2: 名前だけの一覧)。
/// </summary>
/// <remarks>
/// サーバーは、この PC の中の試験用サーバー (password-sftp-server.py に --stat-delay-ms・--delay-control・--allow-exec) を想定する。
/// サーバーが公開しているフォルダ (--server-root) はこの PC のフォルダなので、そこへ書けば「サーバーに画像が増える」を模擬できる。
/// </remarks>
internal static class DiscoveryBench
{
    /// <summary>
    /// namelist: 名前だけの一覧を 1 回ずつ試し、全体の一覧と比べる。SFTP の接続がそのまま使えることも確かめる。
    /// </summary>
    public static async Task<int> NameListAsync(Args a)
    {
        var dir = a.Require("dir").TrimEnd('/');
        var limits = NameListingLimits.Default with { FirstResponse = TimeSpan.FromSeconds(a.Double("first-timeout", 10)) };
        await using var session = new SshNetSftpSession(a.Connection());
        await session.ConnectAsync(CancellationToken.None);
        Console.WriteLine($"接続: {session.NegotiatedSummary}  同じ接続の上でコマンドを作れる: {SshNetSftpSession.CanCreateCommandOnSameConnection}");

        var listing = new HashSet<string>(StringComparer.Ordinal);
        var watch = Stopwatch.StartNew();
        await foreach (var entry in session.ListDirectoryAsync(dir, 16, CancellationToken.None))
        {
            if (entry.Name is not ("." or ".."))
            {
                listing.Add(entry.Name);
            }
        }

        Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"全体の一覧 (READDIR): {listing.Count:N0} 件 {watch.Elapsed.TotalSeconds:F2} 秒"));
        var commands = a.Get("command") switch
        {
            "find" => new[] { NameListingCommand.Find },
            "ls" => [NameListingCommand.LsF],
            _ => [NameListingCommand.Find, NameListingCommand.LsF],
        };

        var exit = 0;
        foreach (var command in commands)
        {
            watch.Restart();
            var result = await session.ListNamesAsync(dir, command, limits, CancellationToken.None);
            var wall = watch.Elapsed;
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"名前だけの一覧 ({NameListingScript.Label(command)}): {result.Status} {result.Elapsed.TotalSeconds:F2} 秒 (戻るまで {wall.TotalSeconds:F2} 秒) {result.Names.Count:N0} 件"));
            Console.WriteLine($"  コマンド: {result.Command}");
            if (result.Detail is { } detail)
            {
                Console.WriteLine($"  理由: {detail}");
            }

            if (result.Status == NameListingStatus.Ok)
            {
                var names = new HashSet<string>(result.Names, StringComparer.Ordinal);
                var onlyNames = names.Count(n => !listing.Contains(n));
                var onlyListing = listing.Count(n => !names.Contains(n));
                Console.WriteLine($"  全体の一覧との照合: 名前だけの一覧にだけある {onlyNames} 件 / 全体の一覧にだけある {onlyListing} 件 / 重複 {result.Names.Count - names.Count} 件");
                foreach (var odd in names.Where(n => !listing.Contains(n)).Take(5))
                {
                    Console.WriteLine($"    名前だけの一覧にだけある: {odd}");
                }

                exit |= onlyNames + onlyListing > 0 ? 1 : 0;
            }

            // コマンドの後も、同じ SFTP の接続がそのまま使えるか (チャンネルを閉じても、接続は閉じていないこと)。
            watch.Restart();
            var again = 0;
            await foreach (var entry in session.ListDirectoryAsync(dir, 16, CancellationToken.None))
            {
                again++;
            }

            Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"  その後の全体の一覧: {again:N0} 項目 {watch.Elapsed.TotalSeconds:F2} 秒  接続中 {session.IsConnected}"));
            if (!session.IsConnected)
            {
                exit |= 2;
            }
        }

        return exit;
    }

    /// <summary>
    /// discovery: 一覧が遅いサーバーに既存の画像を置き、新しい画像を一定の間隔で足して、書き終えてから完成名に届くまでの時間を測る。
    /// </summary>
    public static async Task<int> DiscoveryAsync(Args a)
    {
        var dir = a.Require("dir").TrimEnd('/');
        var serverRoot = Path.GetFullPath(a.Require("server-root"));
        var serverDir = Path.Combine(serverRoot, dir.TrimStart('/').Replace('/', Path.DirectorySeparatorChar));
        var local = Path.GetFullPath(a.Require("local"));
        var template = Path.GetFullPath(a.Require("template"));
        var baseCount = a.Int("base", 10000);
        var control = a.Get("delay-control");
        var mode = a.Get("mode") ?? "iii";
        var predict = mode is "ii" or "iii";
        var names = mode is "iii";

        if (a.Has("prepare"))
        {
            // 既存の画像を置き、遅さを外したサーバーから全部取って、保存先の雛形 (取得の履歴つき) を作る。
            SetDelay(control, 0);
            Directory.CreateDirectory(serverDir);
            var size = a.Int("base-size", 4096);
            var random = new Random(1);
            var stamp = DateTime.UtcNow.AddHours(-2);
            for (var i = 1; i <= baseCount; i++)
            {
                var path = Path.Combine(serverDir, $"det_{i:D6}.img");
                if (!File.Exists(path))
                {
                    var data = new byte[size];
                    random.NextBytes(data);
                    File.WriteAllBytes(path, data);
                    File.SetLastWriteTimeUtc(path, stamp.AddSeconds(i * 0.5));
                }
            }

            RemoveGenerated(serverDir, baseCount);
            if (Directory.Exists(template))
            {
                Directory.Delete(template, recursive: true);
            }

            var options = Build(a, template, predict: false, names: false);
            await using var controller = new WatcherController(options, new SshNetSftpSessionFactory(), new ConsoleLog(a.Has("verbose")));
            var watch = Stopwatch.StartNew();
            controller.Start();
            while (true)
            {
                await Task.Delay(500);
                var s = controller.GetStatus();
                if (s.State is WatcherState.Error or WatcherState.Stopped)
                {
                    Console.WriteLine($"停止: {s.State} {s.Detail}");
                    return 1;
                }

                if (s.LastSuccessfulScan is not null && s.Counts.Pending == 0 && s.Counts.Completed >= baseCount)
                {
                    break;
                }
            }

            await controller.StopAsync();
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"雛形を作りました: {template} ({baseCount:N0} 件、{watch.Elapsed.TotalSeconds:F1} 秒)"));
            return 0;
        }

        // 測る: 前の回に足した画像を消し、雛形を写し、遅さを入れて監視を始める。
        RemoveGenerated(serverDir, baseCount);
        if (Directory.Exists(local))
        {
            Directory.Delete(local, recursive: true);
        }

        CopyDirectory(template, local);
        SetDelay(control, a.Double("delay-ms", 5));
        var measured = Build(a, local, predict, names);
        var log = BenchDiagnostics.With(new ConsoleLog(a.Has("verbose")));
        await using var watcher = new WatcherController(measured, new SshNetSftpSessionFactory(), log);
        var clock = Stopwatch.StartNew();
        watcher.Start();
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"discovery mode={mode} (名前の予測 {predict} / 名前だけの一覧 {names}) dir={dir} 既存 {baseCount:N0} 件 遅さ {a.Double("delay-ms", 5)} ms/件 間隔 {measured.ScanInterval.TotalSeconds} 秒"));

        // 落ち着くまで (全体の一覧を決まった回数終えるまで) 待つ。
        var warm = a.Int("warm-scans", 3);
        while (watcher.Metrics.ScanCount < warm)
        {
            await Task.Delay(500);
            var s = watcher.GetStatus();
            if (s.State is WatcherState.Error or WatcherState.Stopped)
            {
                Console.WriteLine($"停止: {s.State} {s.Detail}");
                return 1;
            }
        }

        var warmStatus = watcher.GetStatus();
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"  落ち着いた: t={clock.Elapsed.TotalSeconds:F0}s 走査 {watcher.Metrics.ScanCount} 回  使い方 {warmStatus.FastDiscovery?.Mode}  {warmStatus.FastDiscovery?.Text}"));
        if (warmStatus.FastDiscovery?.NameListingProbe is { } probe)
        {
            Console.WriteLine($"  名前だけの一覧: {probe}");
        }

        // 新しい画像を一定の間隔で書く (検出器のように、完成名のまま少しずつ書く)。
        var count = a.Int("new", 40);
        var every = TimeSpan.FromSeconds(a.Double("every", 3));
        var fileSize = a.Int("size", 1024 * 1024);
        var writeTime = TimeSpan.FromSeconds(a.Double("write-seconds", 0.5));
        var finished = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        var appeared = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        var hashes = new Dictionary<string, string>(StringComparer.Ordinal);
        var scansBefore = watcher.Metrics.ScanCount;
        using var stopObserve = new CancellationTokenSource();
        var observing = Task.Run(async () =>
        {
            while (!stopObserve.IsCancellationRequested)
            {
                string[] pending;
                lock (finished)
                {
                    pending = [.. finished.Keys.Where(n => !appeared.ContainsKey(n))];
                }

                foreach (var name in pending)
                {
                    if (File.Exists(Path.Combine(local, name)))
                    {
                        lock (finished)
                        {
                            appeared[name] = DateTime.UtcNow;
                        }
                    }
                }

                await Task.Delay(50);
            }
        });

        var start = Stopwatch.StartNew();
        var generator = new Random(7);
        for (var i = 0; i < count; i++)
        {
            var due = every * i;
            if (start.Elapsed < due)
            {
                await Task.Delay(due - start.Elapsed);
            }

            // --random-names: 規則に合わない名前 (名前の予測では見つからない。名前だけの一覧と全体の一覧だけが見つける)。
            var name = a.Has("random-names") ? $"shot_{generator.Next():x8}_{i}.img" : $"det_{baseCount + 1 + i:D6}.img";
            var data = new byte[fileSize];
            generator.NextBytes(data);
            var path = Path.Combine(serverDir, name);
            await using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite))
            {
                await stream.WriteAsync(data.AsMemory(0, fileSize / 2));
                await stream.FlushAsync();
                await Task.Delay(writeTime);
                await stream.WriteAsync(data.AsMemory(fileSize / 2));
            }

            lock (finished)
            {
                finished[name] = DateTime.UtcNow;
            }

            hashes[name] = Convert.ToHexString(SHA256.HashData(data));
        }

        var timeout = TimeSpan.FromSeconds(a.Double("timeout", 900));
        while (clock.Elapsed < timeout)
        {
            lock (finished)
            {
                if (appeared.Count >= finished.Count)
                {
                    break;
                }
            }

            await Task.Delay(200);
        }

        // 完成名に正しい内容が置かれたか (誤った画像を正常として渡していないか)。
        await Task.Delay(500);
        stopObserve.Cancel();
        await observing;
        var status = watcher.GetStatus();
        var scans = watcher.Metrics.ScanCount - scansBefore;
        await watcher.StopAsync();
        SetDelay(control, 0);

        var wrong = 0;
        foreach (var (name, hash) in hashes)
        {
            var path = Path.Combine(local, name);
            if (File.Exists(path) && !string.Equals(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))), hash, StringComparison.Ordinal))
            {
                wrong++;
            }
        }

        var latencies = finished.Where(f => appeared.ContainsKey(f.Key)).Select(f => Math.Max(0, (appeared[f.Key] - f.Value).TotalSeconds)).ToList();
        Console.WriteLine($"結果 mode={mode}: 書き終えてから完成名に届くまで: {Stats.Summarize(latencies)}");
        Console.WriteLine($"  届いた {appeared.Count}/{finished.Count} 件  内容が違う {wrong} 件  要確認 {status.Counts.NeedsAttention}  エラー {status.Errors}  測っている間の全体の一覧 {scans} 回");
        var scan = watcher.Metrics.ScanStats();
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"  走査: median={scan.Median:F1}s max={scan.Max:F1}s ({scan.Count} 回)  使い方 {status.FastDiscovery?.Mode}"));
        Console.WriteLine($"  {status.ServerProfile}");
        foreach (var note in status.Adjustments)
        {
            Console.WriteLine($"  自動の調整: {note}");
        }

        return appeared.Count == finished.Count && wrong == 0 ? 0 : 1;
    }

    private static WatchOptions Build(Args a, string local, bool predict, bool names) => new()
    {
        Connection = a.Connection(),
        RemoteDirectory = a.Require("dir"),
        Source = new DestinationSource(a.Require("user"), a.Require("host"), a.Int("port", 22), a.Require("dir").TrimEnd('/')),
        LocalDirectory = local,
        FilePattern = a.Get("pattern") ?? "*.img",
        ScanInterval = TimeSpan.FromSeconds(a.Double("interval", 5)),
        StabilityInterval = TimeSpan.FromSeconds(a.Double("stability", 2)),
        TransferConcurrency = a.Int("concurrency", 4),
        MinimumFreeSpace = 0,
        PredictNamesWhenListingSlow = predict,
        NameOnlyListingWhenSlow = names,

        // 共通の読み方 (Args.TransferOrder): --newest-first を、ほかのコマンドと同じように効かせる (前は読まずに、いつも古いものから)。
        TransferOrder = a.TransferOrder(),
    };

    private static void SetDelay(string? control, double ms)
    {
        if (control is not null)
        {
            File.WriteAllText(control, ms.ToString(CultureInfo.InvariantCulture));

            // サーバーは 1 秒ごとに読み直す。
            Thread.Sleep(1200);
        }
    }

    /// <summary>前の回に足した画像 (既存の番号より後) を、サーバーのフォルダから消す。</summary>
    private static void RemoveGenerated(string serverDir, int baseCount)
    {
        foreach (var path in Directory.EnumerateFiles(serverDir, "shot_*.img"))
        {
            File.Delete(path);
        }

        foreach (var path in Directory.EnumerateFiles(serverDir, "det_*.img"))
        {
            var stem = Path.GetFileNameWithoutExtension(path)[4..];
            if (int.TryParse(stem, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n > baseCount)
            {
                File.Delete(path);
            }
        }
    }

    private static void CopyDirectory(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(to, Path.GetRelativePath(from, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
            File.SetLastWriteTimeUtc(target, File.GetLastWriteTimeUtc(file));
        }
    }
}
