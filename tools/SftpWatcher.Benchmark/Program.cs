using System.Diagnostics;
using System.Globalization;
using SftpWatcher.Benchmark;
using SftpWatcher.Core;
using SftpWatcher.Core.Sftp;

// 開発用のベンチマーク・試験ツール。学生向けの配布物には含めない。
var a = new Args(args);
BenchDiagnostics.Start(a);
try
{
    return a.Command switch
    {
        "list" => await ListAsync(a),
        "diagnose" => await Diagnose.RunAsync(a),
        "sync" => await SyncAsync(a),
        "connect-cancel" => await ConnectCancelAsync(a),
        "download" => await DownloadAsync(a),
        "slow-download" => await SlowLink.RunAsync(a),
        "live" => await LiveAsync(a),
        "proxy" => await ProxyAsync(a),
        "watch-local" => await WatchLocalAsync(a),
        "namelist" => await DiscoveryBench.NameListAsync(a),
        "discovery" => await DiscoveryBench.DiscoveryAsync(a),
        _ => Help(),
    };
}
catch (ArgumentException ex)
{
    Console.Error.WriteLine(ex.Message);
    return 2;
}
finally
{
    BenchDiagnostics.Stop();
}

static int Help()
{
    Console.WriteLine("""
        SftpWatcher.Benchmark — 開発用のベンチマーク・試験ツール

        共通の引数:
          --host <名前> --port <番号> --user <名前> --hostkey SHA256:xxxx
          --key <秘密鍵ファイル> | 環境変数 SFTPW_PASSWORD
          --rtt <ミリ秒>     往復遅延を模擬する中継を挟む (localhost のテストサーバー向け)
          --mbps <数値>      中継で帯域を制限する
          --proxy-port <番号>  中継の待ち受けポート (既定は OS が選ぶ空きポート。proxy コマンドは --listen)
          --operation-timeout <秒>  要求の応答待ちの期限 (既定 60)。延ばすと、止まった通信を本体より先に見張り (120 秒) が知らせる
          --detail-log <フォルダ>  アプリと同じ詳しいログ (detail-*.log) を、このフォルダに書く (sync は監視の開始の見出しと
                             1 分ごとの様子も。間隔は --heartbeat <秒>)

        コマンド:
          diagnose --dir <リモートディレクトリ> [--local <保存先>] [--pattern *.img] [--show-names] [--two-connections]
              最大 35 秒の読み取り専用診断。既定では名前を伏せて集計だけを出す。
              先頭の「総合」が結論。終了コード: 0 = 完了、3 = 部分結果 (備考に理由)、1 = 接続失敗。
              ホスト鍵が未登録のときは、提示された指紋を備考に出して止まる (確かめてから --hostkey に渡す)。
          list --dir <リモートディレクトリ> [--repeat 5] [--depth 1,8,32]
              ディレクトリの一覧取得にかかる時間を測る。
          sync --dir <リモートディレクトリ> --local <保存先> [--concurrency 1] [--connections 1] [--depth 64]
               [--pattern *.img] [--interval 5] [--stability 2] [--scans 5] [--verbose] [--newest-first]
               [--sharing auto|separate|single] [--resume-after <秒>] [--answer-timeout <秒>] [--connect-timeout <秒>]
               [--prompts-file <覚えた質問文の一覧を保存するファイル>] [--min-free <バイト>] [--read-ahead 32] [--exclude *.tmp]
              --read-ahead: サブフォルダの中を同時に読む数 (既定 32。1 で 1 つずつ読む)。live でも使える。
              --exclude: 取得しないファイルの名前 (--pattern と同じ書き方。既定は外さない)。live でも使える。
              --min-free: 保存先に残す空き (既定 0 = 歯止めなし。アプリ本体の既定は 512 MiB)。live でも使える。
              認証の質問 (ワンタイムコードなど) には、環境変数 SFTPW_ANSWERS の答えで応じる
              (「質問文の一部=>答え」を ;; 区切りで。=1> は 1 回だけ、=wait>秒 は答えずに待つ)。
              「認証の入力が必要」で待ちに入ったら、--resume-after の秒数の後に再開する。指定が無ければ終了コード 3 で終わる。
              転送の順序はアプリの既定と同じ「古いものから」。--newest-first で「新しいものを優先」にする (--oldest-first は既定と同じ)。
          connect-cancel [--cancel-after 3]
              接続を始め、指定の秒数の後に取り消して、取り消しが効くまでの時間を出す (認証の待ちの途中で止められるかの確認)。
              アプリ本体と同じ仕組みで全件を取得し終えるまでの時間を測り、その後の定常状態の走査時間を測る。
          download --dir <リモートディレクトリ> [--repeat 3] [--local <保存先>] [--flush] [--pattern *.img]
              検証や状態管理を通さず、ファイルを 1 つずつ順に読むだけの時間を測る (既定は読み捨て)。
              通信の速さと、ディスクへの書き込みの寄与を切り分けるために使う。
          live --dir <リモートディレクトリ> --local <保存先> --manifest <生成器の一覧ファイル> --expect <件数>
               [--timeout 900] [--expected-size <バイト>] [--settle <秒>] [--strict-publish] [sync と同じ転送の引数]
              生成器 (test-env/wsl/gen-live.py) が書いていくファイルを監視する。合否は、保存先の完成フォルダ直下
              (解析ソフトが読む場所) のファイルの内容を、生成器の記録の SHA-256 と独立に照合して決める。
              正しい版が .sftpwatcher\pending にだけあるものは「未公開」で、合格にしない。時刻は「最初に何かが完成名に
              現れた時刻」と「正しい内容が初めて完成名に現れた時刻」を分けて出す (差は、誤った版を公開していた時間)。
              --names <ファイル または カンマ区切り>: これから生成される予定の名前。生成器の記録に載る前から完成名を見張る
              (生成器は書き終えてから記録に行を足すので、渡さないと「途中の版が出て、正しい版に変わってから記録に載る」順序を見逃す)。
              --product-files <名前,…>: 取得したアプリが完成フォルダ直下に作ってよいファイル (余分とは数えない)。
              対象のパターン (--pattern) に合う、記録に無いファイルは「余分な画像」として不合格。
              --judge-pattern <パターン>: 「余分な画像」と数える名前を、このパターンに合うものに絞る (既存の画像が多いフォルダに足す回)。
              生成器の記録に同じ名前の行が複数あれば、その名前の版 (サーバー側での作り直し) として扱う。
              --strict-publish: 完成名に誤った版が一度でも見えたら (後で正しい版に差し替わっても) 不合格にする
              (終了コード 2)。付けないときは「合格 (誤った版を一時公開 N 枚)」と出す。watch-local でも使える。
              --settle: 全件が確定した後も、この秒数だけ監視を続けてから結果を出す (取得した後の内容の読み直し
              (10 秒後と 60 秒後) と、それに続く自動の取り直しの結果を見るため)。検出だけを見るなら 75 程度、
              自動の取り直しまで見るなら 150 程度 (走査間隔 10 秒以下のとき。取り直しは、検出の後に安定待ちと転送が要る)。
              --stop-on <部分文字列> [--stop-mode normal|kill]: その文字列を含むログの行が出た直後に、監視を通常どおり停止して
              結果を出す (normal)、またはこのプロセスを強制終了する (kill)。停止・強制終了をまたぐ試験 (表 ⑤) のため。
              続きは、同じ --local でもう一度 live を動かして確かめる。
          namelist --dir <リモートディレクトリ> [--command find|ls] [--first-timeout 10]
              名前だけの一覧 (サーバーでの読み取り専用のコマンド) を、SFTP と同じ接続の上で試し、全体の一覧と照合する。
          discovery --dir <リモートディレクトリ> --server-root <サーバーが公開しているこの PC のフォルダ> --local <保存先> --template <雛形>
               [--prepare] [--mode i|ii|iii] [--base 10000] [--new 40] [--every 3] [--size 1048576] [--delay-control <ファイル>] [--delay-ms 5] [--newest-first]
              一覧が遅いサーバーで、新しい画像が書き終えてから完成名に届くまでの時間を測る (i: いまの版 / ii: 名前の予測 / iii: 名前だけの一覧も)。
              --prepare で、遅さを外したサーバーから既存の画像を全部取り、雛形 (取得の履歴つき) を作る。
          proxy --host <名前> --port <番号> --listen <待ち受けポート> --rtt <ミリ秒> [--mbps <数値>]
              遅延を模擬する中継だけを動かす (WinSCP など他のクライアントを同じ条件で測るため)。終了は Ctrl+C。
          --scenario "<きっかけ>:<動作>;..." (--rtt・--mbps を受け付けるコマンドで共通。相手がこの PC のときだけ)
              中継に、時刻または転送バイト数で発火する筋書きを与える。きっかけは t=秒 / down=バイト数 / up=バイト数 (K・M 可)。
              動作は hold-down=秒・hold-up=秒 (転送を保留して再開)、stopread-down=秒・stopread-up=秒 (ソケットから読むのを止めて再開)、
              close (接続を閉じる。close=秒 なら、その後しばらく次の接続も受けない)、rate=Mbit/s (合計の帯域を変える。0 で制限なし)。
              動作の後に @番号 で、その番号の接続だけ。発火と解除は「[中継 t=...]」の行で記録する。
              例: --scenario "down=8M:hold-down=150;t=400:rate=0"
          watch-local --local <保存先> --manifest <生成器の一覧ファイル> --expect <件数> [--timeout 600]
              ほかのツール (WinSCP など) が保存先へファイルを置いていくのを見張る。live と同じ考え方で、完成名の
              ファイルの内容を生成器の記録と照合し、「最初に現れた時刻」と「正しい内容が現れた時刻」を分けて出す。
              SFTP には接続しない (生成器の記録を sftp: で読むときを除く)。[--settle <秒>] で、全件が現れた後も見張りを続ける。
        """);
    return 0;
}

static async Task<int> SyncAsync(Args a)
{
    var rtt = a.Double("rtt", 0);
    await using var proxy = LatencyProxy.FromArgs(a);
    var connection = proxy is null ? a.Connection() : a.Connection(proxy.Port, "127.0.0.1");

    var options = BuildOptions(a, connection);


    var log = BenchDiagnostics.With(new ConsoleLog(a.Has("verbose")));
    await using var controller = new WatcherController(options, new SshNetSftpSessionFactory(), log);
    Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
        $"sync dir={options.RemoteDirectory} rtt={rtt}ms concurrency={options.TransferConcurrency} connections={options.TransferConnections} depth={options.ListPipelineDepth} read-ahead={options.FolderReadAhead} detail-log={BenchDiagnostics.Detail is not null}"));

    var watch = Stopwatch.StartNew();
    using var heartbeat = BenchDiagnostics.Start(controller, options, a);

    // 「認証の入力が必要」で待ちに入ったときの扱い: --resume-after があれば、その秒数の後に (人が戻ってきたものとして) 再開する。
    // 無ければ、待ちに入ったことを記録して終わる (終了コード 3)。
    var resumeAfter = a.Get("resume-after") is null ? (double?)null : a.Double("resume-after", 0);
    double waitingSince = -1;
    var waits = 0;
    async Task<int?> CheckStateAsync(WatcherStatus s)
    {
        if (s.State is WatcherState.Error or WatcherState.Stopped)
        {
            Console.WriteLine($"停止: {s.State} {s.Detail}");
            return 1;
        }

        if (s.State != WatcherState.AuthenticationRequired)
        {
            waitingSince = -1;
            return null;
        }

        if (waitingSince < 0)
        {
            waitingSince = watch.Elapsed.TotalSeconds;
            waits++;
            Console.WriteLine($"認証の入力待ち ({waits} 回目): {s.Detail} [質問: {s.AuthenticationQuestion ?? "(不明)"}]");
            if (resumeAfter is null)
            {
                await controller.StopAsync();
                Console.WriteLine("認証の入力待ちのまま終了します (再開の指定なし)。");
                return 3;
            }
        }
        else if (watch.Elapsed.TotalSeconds - waitingSince >= resumeAfter)
        {
            Console.WriteLine($"再開します (入力待ちに入ってから {watch.Elapsed.TotalSeconds - waitingSince:F1} 秒): {controller.ResumeAuthentication()}");
            waitingSince = -1;
        }

        return null;
    }

    // 最初の走査が終わり、未取得が 0 になるまで待つ。
    double firstScanAt = -1, firstFileAt = -1, transferStartAt = -1;
    var lastReport = 0.0;
    while (true)
    {
        await Task.Delay(20);
        var s = controller.GetStatus();
        if (transferStartAt < 0 && s.Counts.Queued + s.Counts.Downloading + s.FilesDownloaded > 0)
        {
            transferStartAt = watch.Elapsed.TotalSeconds;
        }

        if (await CheckStateAsync(s) is { } exit)
        {
            return exit;
        }

        if (firstScanAt < 0 && s.LastSuccessfulScan is not null)
        {
            firstScanAt = watch.Elapsed.TotalSeconds;
        }

        if (firstFileAt < 0 && s.FilesDownloaded > 0)
        {
            firstFileAt = watch.Elapsed.TotalSeconds;
        }

        if (watch.Elapsed.TotalSeconds - lastReport >= 5)
        {
            lastReport = watch.Elapsed.TotalSeconds;
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"  t={lastReport,6:F1}s 取得済み={s.Counts.Completed} 未取得={s.Counts.Pending} (安定待ち {s.Counts.Stabilizing} / 転送待ち {s.Counts.Queued}) {s.BytesPerSecond / 1e6:F1} MB/s"));
        }

        if (firstScanAt >= 0 && s.Counts.Pending == 0 && s.Counts.Completed + s.Counts.NeedsAttention > 0)
        {
            break;
        }
    }

    var total = watch.Elapsed.TotalSeconds;
    var done = controller.GetStatus();
    var phase = Math.Max(0.001, total - transferStartAt);
    Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
        $"全件取得: {total:F2}s  取得 {done.FilesDownloaded} 件 / {done.TotalBytes / 1e6:F1} MB  要確認 {done.Counts.NeedsAttention}  エラー {done.Errors}  接続数 {done.ConnectionCount}"));
    Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
        $"  転送区間: {phase:F2}s  {done.FilesDownloaded / phase:F0} 件/s  {done.TotalBytes / 1e6 / phase:F1} MB/s  (それ以前の {transferStartAt:F2}s は接続・最初の走査・完成の確認待ち)"));
    Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
        $"  最初の走査の完了: {firstScanAt:F2}s  最初の 1 件の確定: {firstFileAt:F2}s  先行発行: {done.PipelinedListing}"));
    var transfer = controller.Metrics.TransferStats();
    Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
        $"  1 件の転送時間 (検証・確定を含む): median={transfer.Median * 1000:F1}ms p95={transfer.P95 * 1000:F1}ms max={transfer.Max * 1000:F1}ms"));

    // 定常状態 (全件取得済み) の走査時間を測る。
    var scans = a.Int("scans", 0);
    if (scans > 0)
    {
        var target = controller.Metrics.ScanCount + scans;
        while (controller.Metrics.ScanCount < target)
        {
            await Task.Delay(200);
            if (await CheckStateAsync(controller.GetStatus()) is { } exit)
            {
                return exit;
            }
        }

        var (median, p95, max, count) = controller.Metrics.ScanStats();
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"走査時間 (全 {count} 回): median={median:F3}s p95={p95:F3}s max={max:F3}s  実際の間隔={controller.GetStatus().ActualScanInterval?.TotalSeconds:F2}s"));
    }

    var last = controller.GetStatus();
    Console.WriteLine($"終了時: 取得済み {last.Counts.Completed} 件  状態 {last.State}  接続数 {last.ConnectionCount}  質問に答えた回数 {a.Answers?.Asked ?? 0}  入力待ちに入った回数 {waits}");
    await controller.StopAsync();
    return 0;
}

/// <summary>接続を始め、途中で取り消して、取り消しが効くまでの時間を出す (認証の待ちの途中で止められるかの確認)。</summary>
static async Task<int> ConnectCancelAsync(Args a)
{
    var after = TimeSpan.FromSeconds(a.Double("cancel-after", 3));
    await using var session = new SshNetSftpSession(a.Connection());
    using var cancel = new CancellationTokenSource();
    var watch = Stopwatch.StartNew();
    cancel.CancelAfter(after);
    try
    {
        await session.ConnectAsync(cancel.Token);
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"接続できた ({watch.Elapsed.TotalSeconds:F1} 秒)。取り消す前に認証が終わった。"));
        return 1;
    }
    catch (OperationCanceledException)
    {
        var late = watch.Elapsed - after;
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"取り消しが効いた: 合図から {late.TotalSeconds:F2} 秒後 (質問に答えた回数 {a.Answers?.Asked ?? 0})"));
        return late < TimeSpan.FromSeconds(3) ? 0 : 2;
    }
    catch (Exception ex)
    {
        Console.WriteLine($"取り消しではなく例外で終わった ({watch.Elapsed.TotalSeconds:F1} 秒): {ex.GetType().Name}: {ex.Message}");
        return 2;
    }
}

static async Task<int> ListAsync(Args a)
{
    var dir = a.Require("dir");
    var repeat = a.Int("repeat", 5);
    var depths = a.IntList("depth", 1);
    var rtt = a.Double("rtt", 0);

    await using var proxy = LatencyProxy.FromArgs(a);
    var settings = proxy is null ? a.Connection() : a.Connection(proxy.Port, "127.0.0.1");

    var connectWatch = Stopwatch.StartNew();
    await using var session = new SshNetSftpSession(settings);
    await session.ConnectAsync(CancellationToken.None);
    Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"connect: {connectWatch.Elapsed.TotalSeconds:F3}s  ({session.NegotiatedSummary})"));
    Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"dir={dir} rtt={rtt}ms"));

    // 照合の基準: 公開 API による逐次列挙で得た名前の集合。
    var reference = new HashSet<string>(StringComparer.Ordinal);
    await foreach (var entry in session.ListDirectoryAsync(dir, 1, CancellationToken.None))
    {
        reference.Add(entry.Name);
    }

    var failed = false;
    foreach (var depth in depths)
    {
        var totals = new List<double>();
        var firsts = new List<double>();
        var count = 0;
        int missing = 0, extra = 0, duplicates = 0;
        for (var i = 0; i < repeat; i++)
        {
            var seen = new HashSet<string>(reference.Count, StringComparer.Ordinal);
            var watch = Stopwatch.StartNew();
            double first = -1;
            count = 0;
            await foreach (var entry in session.ListDirectoryAsync(dir, depth, CancellationToken.None))
            {
                if (first < 0)
                {
                    first = watch.Elapsed.TotalSeconds;
                }

                count++;
                if (!seen.Add(entry.Name))
                {
                    duplicates++;
                }
            }

            totals.Add(watch.Elapsed.TotalSeconds);
            firsts.Add(first);
            missing += reference.Count(name => !seen.Contains(name));
            extra += seen.Count(name => !reference.Contains(name));
        }

        failed |= missing + extra + duplicates > 0;
        Console.WriteLine($"depth={depth,-3} pipelined={session.LastListingWasPipelined} entries={count}  total: {Stats.Summarize(totals)}");
        Console.WriteLine($"          first entry: {Stats.Summarize(firsts)}");
        Console.WriteLine($"          逐次列挙との照合: 欠落 {missing} / 余分 {extra} / 重複 {duplicates}");
    }

    return failed ? 1 : 0;
}


static async Task<int> DownloadAsync(Args a)
{
    var dir = a.Require("dir").TrimEnd('/');
    var repeat = a.Int("repeat", 3);
    var rtt = a.Double("rtt", 0);
    var local = a.Get("local");
    var filter = new FileNameFilter(a.Get("pattern") ?? "*.img");

    await using var proxy = LatencyProxy.FromArgs(a);
    var settings = proxy is null ? a.Connection() : a.Connection(proxy.Port, "127.0.0.1");

    await using var session = new SshNetSftpSession(settings);
    await session.ConnectAsync(CancellationToken.None);

    var files = new List<RemoteEntry>();
    await foreach (var entry in session.ListDirectoryAsync(dir, 16, CancellationToken.None))
    {
        if (entry.Kind == RemoteEntryKind.File && filter.IsMatch(entry.Name))
        {
            files.Add(entry);
        }
    }

    LocalFileStore? names = null;
    if (local is not null)
    {
        // リモートの名前をそのまま使って書くので、既存のファイルを壊さないよう、空のフォルダにだけ書く。
        local = Path.GetFullPath(local);
        if (Directory.Exists(local) && Directory.EnumerateFileSystemEntries(local).Any())
        {
            Console.Error.WriteLine($"--local には、まだ無いフォルダか空のフォルダを指定してください: {local}");
            return 2;
        }

        Directory.CreateDirectory(local);
        names = new LocalFileStore(local, "benchmark");
        files.RemoveAll(f => names.ValidateName(f.Name) is not null);
    }

    Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
        $"download dir={dir} files={files.Count} rtt={rtt}ms 書き込み先={(local ?? "なし (読み捨て)")} flush={a.Has("flush")}"));

    var times = new List<double>();
    long bytes = 0;
    var total = Stopwatch.StartNew();
    for (var round = 0; round < repeat; round++)
    {
        foreach (var file in files)
        {
            var watch = Stopwatch.StartNew();
            if (local is null)
            {
                await session.DownloadAsync(dir + "/" + file.Name, Stream.Null, CancellationToken.None);
            }
            else
            {
                var path = Path.Combine(local, file.Name);
                // 2 回目以降は、この実行が自分で作ったファイルを書き直す。
                await using var stream = new FileStream(path, round == 0 ? FileMode.CreateNew : FileMode.Create, FileAccess.Write, FileShare.Read, 0, FileOptions.Asynchronous | FileOptions.SequentialScan);
                await session.DownloadAsync(dir + "/" + file.Name, stream, CancellationToken.None);
                if (a.Has("flush"))
                {
                    stream.Flush(flushToDisk: true);
                }
            }

            var seconds = watch.Elapsed.TotalSeconds;
            times.Add(seconds);
            bytes += file.Size;
            if (seconds > 1.0)
            {
                Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"  遅い転送: {file.Name} {seconds:F2}s (回 {round + 1})"));
            }
        }
    }

    var elapsed = total.Elapsed.TotalSeconds;
    Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"  {bytes / 1e6:F0} MB / {elapsed:F2}s = {bytes / 1e6 / elapsed:F1} MB/s   1 件あたり: {Stats.Summarize(times)}"));
    return 0;
}

static WatchOptions BuildOptions(Args a, ConnectionSettings connection) => new()
{
    Connection = connection,
    RemoteDirectory = a.Require("dir"),

    // 中継 (--rtt / --mbps) を挟んでも、取得元は本当の接続先 (--host・--port) で見分ける。中継の待ち受けポートは実行のたびに変わるので、
    // それを識別子に入れると、同じ取得元でもう一度始めたときに「別の取得元の保存先」として拒まれる。
    Source = new DestinationSource(a.Require("user"), a.Require("host"), a.Int("port", 22), a.Require("dir").TrimEnd('/')),
    LocalDirectory = Path.GetFullPath(a.Require("local")),
    FilePattern = a.Get("pattern") ?? "*.img",
    // 取得しないファイルの名前 (アプリの「取得しないファイルの名前」と同じ書き方。既定は外さない)。
    ExcludePattern = a.Get("exclude") ?? string.Empty,
    ScanInterval = TimeSpan.FromSeconds(a.Double("interval", 5)),
    StabilityInterval = TimeSpan.FromSeconds(a.Double("stability", 2)),
    ExpectedFileSize = a.Get("expected-size") is { } size ? long.Parse(size, CultureInfo.InvariantCulture) : null,
    TransferConcurrency = a.Int("concurrency", 1),
    TransferConnections = a.Int("connections", 1),
    ConnectionSharing = a.Get("sharing") is { } sharing ? Enum.Parse<ConnectionSharing>(sharing, ignoreCase: true) : ConnectionSharing.Auto,
    ListPipelineDepth = a.Int("depth", 16),
    // 既定で有効 (アプリ本体と同じ)。--no-folder-skip で、走査のたびに全部のフォルダの中を読む (0.2.0 の動き) を測れる。
    SkipUnchangedFolders = !a.Has("no-folder-skip"),
    // 既定は 0 (空きの歯止めを外す。アプリ本体の既定は 512 MiB)。--min-free <バイト> で、残す空きを指定して容量の歯止めを試せる。
    MinimumFreeSpace = a.Get("min-free") is { } minFree ? long.Parse(minFree, CultureInfo.InvariantCulture) : 0,
    FlushToDisk = !a.Has("no-flush"),
    // 既定で有効 (アプリ本体と同じ)。--no-follow-symlinks で、リンクを対象外にしたときの動作を測れる。
    FollowSymlinks = !a.Has("no-follow-symlinks"),
    // 既定は無効 (アプリ本体と同じ)。--follow-folder-links で、フォルダを指すリンクの中も取得する設定を試せる。
    FollowFolderSymlinks = a.Has("follow-folder-links"),
    // 既定はアプリと同じ「古いものから」。--newest-first で新しいもの優先を測る (Args.TransferOrder。discovery も同じ読み方)。
    TransferOrder = a.TransferOrder(),
    // サブフォルダの中を同時に読む数 (既定はアプリと同じ 32)。--read-ahead 1 で、1 つずつ読む (0.3.1 の動き) を測れる。
    FolderReadAhead = a.Int("read-ahead", 32),
};

static async Task<int> LiveAsync(Args a)
{
    var rtt = a.Double("rtt", 0);
    var manifestPath = a.Require("manifest");
    var expect = a.Int("expect", 0);
    var timeout = TimeSpan.FromSeconds(a.Double("timeout", 900));

    await using var proxy = LatencyProxy.FromArgs(a);
    var connection = proxy is null ? a.Connection() : a.Connection(proxy.Port, "127.0.0.1");
    var options = BuildOptions(a, connection);

    // 合否は、保存先の完成フォルダ直下 (解析ソフトが読む場所) のファイルの内容で決める。アプリの通知は、時刻の手掛かりにだけ使う。
    var published = new PublishedWatch(options.LocalDirectory);
    published.Expect(PublishedInputs.Names(a));
    var discovered = new System.Collections.Concurrent.ConcurrentDictionary<string, DateTime>(StringComparer.Ordinal);

    // --stop-on <部分文字列>: その文字列を含むログの行が出たら止める (停止・強制終了の境界の試験)。
    // --stop-mode normal (既定) は監視を通常どおり停止して結果を出す。kill はこのプロセスをその場で強制終了する (後始末をしない)。
    var stopOn = a.Get("stop-on");
    var stopMode = a.Get("stop-mode") ?? "normal";
    if (stopOn is not null && stopMode is not ("normal" or "kill"))
    {
        throw new ArgumentException("--stop-mode は normal か kill です。");
    }

    var stopSignal = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
    IWatcherLog liveLog = BenchDiagnostics.With(new ConsoleLog(a.Has("verbose")));
    if (stopOn is not null)
    {
        liveLog = new StopOnLog(liveLog, stopOn, message =>
        {
            if (!stopSignal.TrySetResult(message))
            {
                return;
            }

            Console.WriteLine($"{DateTime.Now:HH:mm:ss.fff}  [停止の合図] 「{stopOn}」を含む行が出ました。{(stopMode == "kill" ? "このプロセスを強制終了します。" : "監視を通常どおり停止します。")}");
            if (stopMode == "kill")
            {
                Console.Out.Flush();
                Process.GetCurrentProcess().Kill();
            }
        });
    }

    await using var controller = new WatcherController(options, new SshNetSftpSessionFactory(), liveLog);
    var refetchNotices = 0;
    controller.FileCompleted += file =>
    {
        var now = DateTime.UtcNow;
        discovered.TryAdd(file.Name, now - file.SinceDiscovery);
        if (file.IsRefetch)
        {
            Interlocked.Increment(ref refetchNotices);
        }

        // 完成名に置いた (置き換えた) 時刻の手掛かり。内容が正しいかどうかは、完成名のファイルを読んで決める。
        published.Hint(file.Name, now);
    };
    Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
        $"live dir={options.RemoteDirectory} rtt={rtt}ms mbps={a.Double("mbps", 0)} interval={options.ScanInterval.TotalSeconds}s stability={options.StabilityInterval.TotalSeconds}s concurrency={options.TransferConcurrency} flush={options.FlushToDisk} expectedSize={options.ExpectedFileSize?.ToString(CultureInfo.InvariantCulture) ?? "なし"}"));

    var watch = Stopwatch.StartNew();
    controller.Start();

    // 完成フォルダ直下を、取得とは別の流れで見張る (現れた時刻と、内容が正しくなった時刻を覚える)。
    await using var manifestSource = await ManifestSource.OpenAsync(manifestPath, a.Connection(), a.Double("clock-offset", 0));
    IReadOnlyList<GeneratedFile> manifest = [];
    using var observeStop = new CancellationTokenSource();
    var observing = Task.Run(async () =>
    {
        while (!observeStop.IsCancellationRequested)
        {
            published.Observe(Volatile.Read(ref manifest), DateTime.UtcNow);
            await Task.Delay(100);
        }
    });

    // 生成器が予定の件数を書き終え、その全部が完成名に現れるまで待つ。
    var lastReport = 0.0;
    var finishedInTime = false;
    var stoppedOnSignal = false;
    while (watch.Elapsed < timeout)
    {
        await Task.WhenAny(Task.Delay(500), stopSignal.Task);
        if (stopSignal.Task.IsCompleted)
        {
            stoppedOnSignal = true;
            break;
        }

        var current = await manifestSource.ReadAsync();
        Volatile.Write(ref manifest, current);
        var s = controller.GetStatus();
        if (s.State is WatcherState.Error or WatcherState.Stopped)
        {
            Console.WriteLine($"停止: {s.State} {s.Detail}");
            observeStop.Cancel();
            await observing;
            return 1;
        }

        if (watch.Elapsed.TotalSeconds - lastReport >= 15)
        {
            lastReport = watch.Elapsed.TotalSeconds;
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"  t={lastReport,5:F0}s 生成済み={current.Count} 完成名に現れた={published.AppearedCount} 取得済み={s.Counts.Completed} 未取得={s.Counts.Pending} {s.BytesPerSecond / 1e6:F1} MB/s 走査={s.LastScanDuration?.TotalSeconds:F2}s"));
        }

        if (expect > 0 && current.Select(m => m.Name).Distinct(StringComparer.Ordinal).Count() >= expect && current.All(m => published.HasAppeared(m.Name)))
        {
            finishedInTime = true;
            break;
        }
    }

    if (stoppedOnSignal)
    {
        // 合図の直後に、通常の停止をする (結果の集計より先に)。
        var stopWatch = Stopwatch.StartNew();
        await controller.StopAsync();
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{DateTime.Now:HH:mm:ss.fff}  [停止の合図] 通常の停止を終えました ({stopWatch.Elapsed.TotalSeconds:F2} 秒)。"));
    }

    // 取得した後の内容の読み直しと、それに続く取り直しは、取得の少し後に走る。その結果まで見たいときは、指定の秒数だけ監視を続ける。
    var settle = TimeSpan.FromSeconds(a.Double("settle", 0));
    if (finishedInTime && settle > TimeSpan.Zero)
    {
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"  全件が完成名に現れました。内容の読み直しと取り直しを待つため、{settle.TotalSeconds:F0} 秒だけ監視を続けます。"));
    }

    // 待つ間も、生成器の記録を読み直す (サーバー側で作り直した版の行が、この間に足される)。待たないときも、最後にもう一度読む。
    await PublishedSettle.WatchAsync(
        async () => await manifestSource.ReadAsync(), current => Volatile.Write(ref manifest, current),
        finishedInTime ? settle : TimeSpan.Zero, TimeSpan.FromMilliseconds(500));

    var status = controller.GetStatus();
    await controller.StopAsync();
    observeStop.Cancel();
    await observing;
    var final = Volatile.Read(ref manifest);
    published.Observe(final, DateTime.UtcNow);

    // 照合: 生成器が書き終えた全ファイルが、同じ内容で、完成名にあるか (アプリの内部の状態は見ない)。
    // --judge-pattern: 「余分な画像」として数える名前の条件 (既定は対象のパターン)。既存の画像が多いフォルダに生成器で足す回で、
    // 既存の分を余分と数えないために使う (アプリの対象のパターンは --pattern のまま)。
    var summary = published.Judge(final, Path.Combine(options.LocalDirectory, LocalFileStore.StateDirectoryName, "pending"), DateTime.UtcNow,
        new FileNameFilter(a.Get("judge-pattern") ?? options.FilePattern).IsMatch, PublishedInputs.ProductFiles(a));
    var detection = new List<double>();
    foreach (var entry in final)
    {
        if (discovered.TryGetValue(entry.Name, out var seen))
        {
            // 書き終える前に (書き込み途中で) 見つけた場合は負になる。そのときは 0 として数える。
            detection.Add(Math.Max(0, (seen - entry.FinishedUtc).TotalSeconds));
        }
    }

    Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
        $"結果: 生成 {summary.Generated} 件 / 完成名に正しい内容 {summary.Correct} 件  完成名に無い {summary.MissingNames.Count}  完成名の内容が違う {summary.WrongNames.Count}  "
        + $"うち正しい版が pending にだけある (未公開) {summary.UnpublishedNames.Count}  生成器の記録に無いもの {summary.ExtraNames.Count}  要確認 {status.Counts.NeedsAttention}  エラー {status.Errors}  取得後の変化 {status.Counts.ChangedAfterCompletion}"));
    PublishedReport.Print(summary);
    Console.WriteLine($"  書き終えてから見つけるまで (発見遅延): {Stats.Summarize(detection)}");
    var corrupt = summary.WrongNames.Count;

    var queue = controller.Metrics.QueueStats();
    var transfer = controller.Metrics.TransferStats();
    var scan = controller.Metrics.ScanStats();
    Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
        $"  内訳: 転送待ち median={queue.Median:F2}s p95={queue.P95:F2}s max={queue.Max:F2}s / 転送 median={transfer.Median:F2}s p95={transfer.P95:F2}s max={transfer.Max:F2}s / 走査 median={scan.Median:F3}s p95={scan.P95:F3}s max={scan.Max:F3}s ({scan.Count} 回)"));

    // アプリが自分で判定・調整した結果 (判定には使わない。実サーバーでの確認用)。
    Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
        $"  自動判定: 取得後に内容の変化を検出 {status.Counts.ContentChangesDetected} 件 (いま完成名の内容が違う {corrupt} 件のうち) / 安定待ち 設定 {options.StabilityInterval.TotalSeconds:0.#} 秒 → 現在 {status.StabilityInterval.TotalSeconds:0.#} 秒"));
    Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
        $"  内容の読み直しにかかった時間 (走査時間とは別): 最大 {status.MaxContentRecheckDuration.TotalSeconds:F2} 秒 / 走査 1 回"));
    Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
        $"  自動の取り直し: {status.AutoRefetched} 件 (古い方を退避 {status.RefetchReplaced} / 確認待ち {status.RefetchHeldForUser} / 進行中・待ち {status.AutoRefetchInProgress} / 自動ではやめた {status.AutoRefetchGivenUp}{(status.AutoRefetchSuspended ? " / 多数のため停止中" : string.Empty)}{(status.AutoRefetchHeldForSpace > 0 ? $" / 空き不足で保留 {status.AutoRefetchHeldForSpace}" : string.Empty)})。"
        + $"退避した古い版 {status.ReplacedFiles} 件・{status.ReplacedBytes / (1024.0 * 1024):F1} MB。"
        + $"取り直しの通知 {refetchNotices} 回"));
    Console.WriteLine($"  {status.ServerProfile ?? "サーバーの判定: (計測なし)"}");
    if (status.StabilityNote is { } stabilityNote)
    {
        Console.WriteLine($"  自動の調整: {stabilityNote}");
    }

    foreach (var adjustment in status.Adjustments)
    {
        Console.WriteLine($"  自動の調整: {adjustment}");
    }

    // 合格の条件: 期待の件数を生成器が書き終え、その全部が時間内に完成名に現れ、いま完成名にある内容が生成器の記録と同じで、過不足が無いこと。
    // 正しい版を取得できていても、完成名に出ていなければ (差し替え待ち・確認待ち) 合格にしない。
    var problems = PublishedVerdict.Problems(summary, expect, finishedInTime);

    if (status.RefetchHeldForUser > 0)
    {
        problems.Add($"取り直した版が完成名に出ていない (入れ替えから手を引いた確認待ち {status.RefetchHeldForUser})");
    }

    // 誤った版を完成名に一度でも公開していたら、最後は正しくなっていても「合格」とだけは出さない。
    // --strict-publish を付けると、それだけで不合格 (終了コード 2) にする (確定の解析に使う条件)。
    var verdict = PublishedVerdict.Decide(problems, summary, a.Has("strict-publish"));
    Console.WriteLine(verdict.Text);
    return verdict.ExitCode;
}



static async Task<int> ProxyAsync(Args a)
{
    await using var proxy = LatencyProxy.FromArgs(a, a.Int("listen", 0), always: true)!;
    Console.WriteLine($"127.0.0.1:{proxy.Port} → {a.Require("host")}:{a.Int("port", 22)}  rtt={a.Double("rtt", 0)}ms");
    await Task.Delay(Timeout.Infinite);
    return 0;
}


static async Task<int> WatchLocalAsync(Args a)
{
    var local = Path.GetFullPath(a.Require("local"));
    var manifestPath = a.Require("manifest");
    var expect = a.Int("expect", 0);
    var timeout = TimeSpan.FromSeconds(a.Double("timeout", 600));
    Console.WriteLine($"watch-local local={local} expect={expect}");

    // live と同じ考え方で判定する: 完成名のファイルの内容を、生成器の記録と独立に照合する。
    // 「最初に何かが完成名に現れた時刻」と「正しい内容が初めて完成名に現れた時刻」を分けて覚える
    // (WinSCP の途中のファイルは .filepart という別名なので、ふつうは 2 つが一致する。完成名へ直接書く設定では、差が出る)。
    var published = new PublishedWatch(local);
    published.Expect(PublishedInputs.Names(a));
    await using var manifestSource = await ManifestSource.OpenAsync(manifestPath, manifestPath.StartsWith("sftp:", StringComparison.Ordinal) ? a.Connection() : null, a.Double("clock-offset", 0));
    IReadOnlyList<GeneratedFile> manifest = [];
    var watch = Stopwatch.StartNew();
    var lastManifestRead = -1000L;
    var finishedInTime = false;
    while (watch.Elapsed < timeout)
    {
        await Task.Delay(50);
        if (watch.ElapsedMilliseconds - lastManifestRead >= 500 || !manifestSource.IsRemote)
        {
            // リモートの一覧は、半秒に 1 回だけ読みに行く (保存先の見張りは 50 ms ごと)。
            manifest = await manifestSource.ReadAsync();
            lastManifestRead = watch.ElapsedMilliseconds;
        }

        published.Observe(manifest, DateTime.UtcNow);
        if (expect > 0 && manifest.Select(m => m.Name).Distinct(StringComparer.Ordinal).Count() >= expect && manifest.All(m => published.HasAppeared(m.Name)))
        {
            finishedInTime = true;
            break;
        }
    }

    // 最後のファイルが書き終わるのを少し待ってから照合する (--settle を付ければ、その秒数だけ見張りを続ける)。
    // その間も、生成器の記録を読み直す (サーバー側で作り直した版の行が、この間に足される)。
    manifest = await PublishedSettle.WatchAsync(
        async () => await manifestSource.ReadAsync(), current => published.Observe(current, DateTime.UtcNow),
        TimeSpan.FromSeconds(Math.Max(1.5, a.Double("settle", 0))), TimeSpan.FromMilliseconds(manifestSource.IsRemote ? 500 : 50));

    var summary = published.Judge(manifest, null, DateTime.UtcNow, new FileNameFilter(a.Get("pattern") ?? "*.img").IsMatch, PublishedInputs.ProductFiles(a));
    Console.WriteLine($"結果: 生成 {summary.Generated} 件 / 完成名に正しい内容 {summary.Correct} 件  完成名に無い {summary.MissingNames.Count}  完成名の内容が違う {summary.WrongNames.Count}  生成器の記録に無いもの {summary.ExtraNames.Count}  時間内に完了 {finishedInTime}");
    PublishedReport.Print(summary);
    var problems = PublishedVerdict.Problems(summary, expect, finishedInTime);

    var verdict = PublishedVerdict.Decide(problems, summary, a.Has("strict-publish"));
    Console.WriteLine(verdict.Text);
    return verdict.ExitCode;
}


/// <summary>指定の文字列を含むログの行が出たら、合図を出す (<c>--stop-on</c>)。行は、そのまま内側のログへ流す。</summary>
sealed class StopOnLog(IWatcherLog inner, string pattern, Action<string> onMatch) : IWatcherLog
{
    public void Write(LogLevel level, string message)
    {
        inner.Write(level, message);
        if (message.Contains(pattern, StringComparison.Ordinal))
        {
            onMatch(message);
        }
    }
}

/// <summary>完成名の照合に渡す、live と watch-local で共通の引数。</summary>
static class PublishedInputs
{
    /// <summary>
    /// 予定の名前 (<c>--names</c>): 1 行に 1 つ名前を書いたファイル、またはカンマ区切りの名前。生成器の記録に載る前から見張るために渡す。
    /// </summary>
    public static IEnumerable<string> Names(Args a)
    {
        if (a.Get("names") is not { Length: > 0 } spec)
        {
            return [];
        }

        var lines = File.Exists(spec) ? File.ReadAllLines(spec) : spec.Split(',');
        return [.. lines.Select(line => line.Split('\t')[0].Trim()).Where(name => name.Length > 0)];
    }

    /// <summary>取得したアプリが、完成フォルダ直下に作ってよいファイルの名前 (<c>--product-files</c>、カンマ区切り)。余分とは数えない。</summary>
    public static IEnumerable<string> ProductFiles(Args a) =>
        (a.Get("product-files") ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}

/// <summary>完成名の照合の結果を、live と watch-local で同じ形に出す。</summary>
static class PublishedReport
{
    public static void Print(PublishedSummary summary)
    {
        const int Shown = 20;
        foreach (var name in summary.MissingNames.Take(Shown))
        {
            Console.WriteLine($"  完成名に無い: {name}{(summary.UnpublishedNames.Contains(name) ? " (正しい版は pending にだけある = 未公開)" : string.Empty)}");
        }

        foreach (var name in summary.WrongNames.Take(Shown))
        {
            Console.WriteLine($"  完成名の内容が違う: {name}{(summary.UnpublishedNames.Contains(name) ? " (正しい版は pending にだけある = 未公開)" : string.Empty)}");
        }

        foreach (var name in summary.ExtraNames.Take(Shown))
        {
            Console.WriteLine($"  余分な画像 (生成器の記録に無い): {name}");
        }

        if (summary.OtherFiles.Count > 0)
        {
            Console.WriteLine($"  完成フォルダ直下の、そのほかのファイル (合否には使わない): {string.Join(", ", summary.OtherFiles.Take(Shown))}");
        }

        if (summary.UnobservedNames.Count > 0)
        {
            Console.WriteLine($"  完成名を読めなかったことがある (その間は観測できていない): {string.Join(", ", summary.UnobservedNames.Take(Shown))}");
        }

        static List<double> Seconds(IEnumerable<(GeneratedFile File, double Seconds)> items, Func<GeneratedFile, bool> filter) =>
            [.. items.Where(item => filter(item.File)).Select(item => item.Seconds)];

        Console.WriteLine($"  書き終えてから、正しい内容が完成名に現れるまで (全体): {Stats.Summarize(Seconds(summary.CorrectDelays, _ => true))}");
        Console.WriteLine($"  同 (通常の書き方のもの): {Stats.Summarize(Seconds(summary.CorrectDelays, f => f.Kind != "slow"))}");
        var slow = Seconds(summary.CorrectDelays, f => f.Kind == "slow");
        if (slow.Count > 0)
        {
            Console.WriteLine($"  同 (途中で止まる書き方のもの): {Stats.Summarize(slow)}");
        }

        Console.WriteLine($"  書き終えてから、最初に何かが完成名に現れるまで: {Stats.Summarize(Seconds(summary.FirstAppearanceDelays, _ => true))}");
        if (summary.UpdateDelays.Count > 0 || summary.RepublishedOlder > 0)
        {
            // サーバー側で、完成した版を、同じ名前で作り直した場合 (生成器の記録に、同じ名前の行が複数ある)。
            Console.WriteLine($"  作り直した版が、書き終えてから完成名に届くまで: {Stats.Summarize(Seconds(summary.UpdateDelays, _ => true))}  新しい版の後で古い版に戻した回数: {summary.RepublishedOlder}");
        }

        Console.WriteLine(summary.WrongPublished.Count == 0
            ? "  誤った版を完成名に公開した枚数: 0"
            : $"  誤った版を完成名に公開した枚数: {summary.WrongPublished.Count}  公開していた時間: {Stats.Summarize([.. summary.WrongPublished.Select(item => item.Seconds)])}");
    }
}


/// <summary>
/// 生成器が書いていく一覧 (ファイル名・大きさ・SHA-256・書き終えた時刻) を読む。
/// ローカルのファイルか、<c>sftp:/絶対パス</c> と書けばテストサーバー上のファイルを SFTP で読む (読み取りだけ)。
/// </summary>
sealed class ManifestSource : IAsyncDisposable
{
    private readonly string _path;
    private readonly SshNetSftpSession? _session;

    // 生成器のいるサーバーの時計と、この PC の時計のずれ (この PC の時刻 − サーバーの時刻、秒)。
    // 生成器が記録した「書き終えた時刻」を、この PC の時計に直すのに使う。
    private readonly double _clockOffset;

    private ManifestSource(string path, SshNetSftpSession? session, double clockOffset)
    {
        _path = path;
        _session = session;
        _clockOffset = clockOffset;
    }

    public bool IsRemote => _session is not null;

    public static async Task<ManifestSource> OpenAsync(string spec, ConnectionSettings? connection, double clockOffset)
    {
        if (!spec.StartsWith("sftp:", StringComparison.Ordinal))
        {
            return new ManifestSource(spec, null, clockOffset);
        }

        // 中継 (--rtt) は通さず、サーバーへ直接つなぐ。測りたい通信とは別の、記録を読むための接続。
        var session = new SshNetSftpSession(connection ?? throw new ArgumentException("sftp: の一覧を読むには接続の引数が必要です。"));
        await session.ConnectAsync(CancellationToken.None);
        return new ManifestSource(spec[5..], session, clockOffset);
    }

    public async Task<List<GeneratedFile>> ReadAsync()
    {
        var list = new List<GeneratedFile>();
        try
        {
            Stream stream;
            if (_session is null)
            {
                stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            }
            else
            {
                stream = new MemoryStream();
                await _session.DownloadAsync(_path, stream, CancellationToken.None);
                stream.Position = 0;
            }

            using var reader = new StreamReader(stream);
            while (reader.ReadLine() is { } line)
            {
                var parts = line.Split('\t');
                if (parts.Length >= 5)
                {
                    var finished = DateTime.UnixEpoch.AddSeconds(double.Parse(parts[3], CultureInfo.InvariantCulture) + _clockOffset);
                    list.Add(new GeneratedFile(parts[0], long.Parse(parts[1], CultureInfo.InvariantCulture), parts[2], finished, parts[4]));
                }
            }
        }
        catch (Exception ex) when (ex is IOException or RemoteNotFoundException)
        {
            // まだ生成器が一覧を作っていない。
        }

        return list;
    }

    public async ValueTask DisposeAsync()
    {
        if (_session is not null)
        {
            await _session.DisposeAsync();
        }
    }
}
