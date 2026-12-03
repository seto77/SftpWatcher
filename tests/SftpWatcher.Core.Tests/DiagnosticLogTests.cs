using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using SftpWatcher.Core;

namespace SftpWatcher.Core.Tests;

/// <summary>詳しいログ (DiagnosticLog) の土台: 1 行の形、水準の扱い、ファイルの切り替えと掃除、詰まっても止めないこと、秘密を書かないこと。</summary>
public sealed partial class DiagnosticLogTests : IDisposable
{
    private readonly TempDirectory _dir = new();

    public void Dispose() => _dir.Dispose();

    private string LogDirectory => _dir.File("logs");

    private static string ReadAll(string directory) =>
        string.Join("\n", DiagnosticLog.ListFiles(directory).Reverse().Select(f => ReadShared(f.FullName)));

    private static string ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static IEnumerable<string[]> Rows(string text) =>
        text.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0 && !l.StartsWith('#')).Select(l => l.Split('\t'));

    [GeneratedRegex(@"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d\.\d{3}[+-]\d\d:\d\d$")]
    private static partial Regex TimeFormat();

    [Fact]
    public void 水準の値と並びは従来のまま_Debugはそれより小さい()
    {
        Assert.Equal(0, (int)LogLevel.Info);
        Assert.Equal(1, (int)LogLevel.Warning);
        Assert.Equal(2, (int)LogLevel.Error);
        Assert.True(LogLevel.Debug < LogLevel.Info);
        Assert.Equal(LogLevel.Info, default(LogLevel));
    }

    [Fact]
    public async Task 一行は_時刻_経過_スレッド_水準_発生元_実行_接続_本文のタブ区切り()
    {
        using var detail = DiagnosticLog.Open(LogDirectory);
        IWatcherLog log = new CompositeLog(NullLog.Instance, detail);
        using (DiagnosticContext.EnterRun(7))
        {
            await Task.Run(async () =>
            {
                await InConnectionAsync(log);
                log.Info("接続の後");
            });
        }

        log.Warn("実行の外\tタブ\r\n改行");
        Assert.True(detail.Flush(TimeSpan.FromSeconds(10)));

        var text = ReadAll(LogDirectory);
        Assert.StartsWith("# SftpWatcher 詳しいログ", text, StringComparison.Ordinal);
        var rows = Rows(text).ToList();
        Assert.All(rows, row => Assert.Equal(8, row.Length));
        Assert.All(rows, row => Assert.Matches(TimeFormat(), row[0]));
        Assert.All(rows, row => Assert.True(double.TryParse(row[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) && seconds >= 0));
        Assert.All(rows, row => Assert.Matches(@"^T\d+$", row[2]));

        var inside = Assert.Single(rows, r => r[7] == "接続の中");
        Assert.Equal("DEBUG", inside[3]);
        Assert.Equal($"{nameof(DiagnosticLogTests)}.{nameof(InConnectionAsync)}", inside[4]);
        Assert.Equal("r7", inside[5]);
        Assert.Matches(@"^c\d+$", inside[6]);

        // 接続の番号は、接続の処理 (async のメソッド) から戻ったら、呼び出し側には残らない。実行の番号は残る。
        var after = Assert.Single(rows, r => r[7] == "接続の後");
        Assert.Equal("INFO", after[3]);
        Assert.Equal("r7", after[5]);
        Assert.Equal("-", after[6]);

        var outside = Assert.Single(rows, r => r[7].StartsWith("実行の外", StringComparison.Ordinal));
        Assert.Equal("WARN", outside[3]);
        Assert.Equal("-", outside[5]);
        Assert.Equal(@"実行の外\tタブ\n改行", outside[7]);
    }

    private static async Task InConnectionAsync(IWatcherLog log)
    {
        DiagnosticContext.BeginConnection();
        await Task.Yield();
        log.Debug("接続の中");
    }

    [Fact]
    public void Debugは詳しいログにだけ入り_画面とお知らせのログには出ない()
    {
        var shown = new List<LogEntry>();
        var ui = new EventLog();
        ui.Written += shown.Add;
        using var notices = new RotatingFileLog(LogDirectory);
        using var detail = DiagnosticLog.Open(LogDirectory);
        IWatcherLog log = new CompositeLog(ui, notices, detail);

        log.Debug("細かい記録");
        log.Info("ふつうの記録");
        log.Error("失敗の記録");
        notices.Dispose();
        Assert.True(detail.Flush(TimeSpan.FromSeconds(10)));

        Assert.Equal(["ふつうの記録", "失敗の記録"], shown.Select(e => e.Message));
        var noticeText = ReadShared(Path.Combine(LogDirectory, "sftpwatcher.log"));
        Assert.DoesNotContain("細かい記録", noticeText);
        Assert.Contains("ふつうの記録", noticeText);
        var detailText = ReadAll(LogDirectory);
        Assert.Contains("\tDEBUG\t", detailText);
        Assert.Contains("細かい記録", detailText);
        Assert.Contains("ふつうの記録", detailText);
        Assert.Contains("\tERROR\t", detailText);
    }

    [Fact]
    public void 大きさで次のファイルへ移り_見出しを書き直し_合計の上限を超えた古いファイルから消す()
    {
        Directory.CreateDirectory(LogDirectory);
        var old = Path.Combine(LogDirectory, "detail-20200101-000000-1.log");
        File.WriteAllText(old, new string('x', 30_000));
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(-30));
        var other = Path.Combine(LogDirectory, "sftpwatcher.log");
        File.WriteAllText(other, "お知らせのログは消さない");

        using (var detail = DiagnosticLog.Open(LogDirectory, fileBytes: 8_000, totalBytes: 40_000))
        {
            detail.WriteBlock("見出し", ["[起動] アプリ: 試験"], DiagnosticReport.StartupKey);
            for (var i = 0; i < 600; i++)
            {
                detail.Write(LogLevel.Info, $"行 {i:0000} " + new string('a', 80), "試験");
            }

            Assert.True(detail.Flush(TimeSpan.FromSeconds(10)));
        }

        var files = DiagnosticLog.ListFiles(LogDirectory);
        Assert.True(files.Count >= 3, $"ファイルの数 {files.Count}");
        Assert.True(files.Sum(f => f.Length) <= 40_000 + 8_000, $"合計 {files.Sum(f => f.Length)}");
        Assert.False(File.Exists(old));
        Assert.True(File.Exists(other));
        Assert.All(files, f => Assert.Matches(@"^detail-\d{8}-\d{6}-\d+(-\d+)?\.log$", f.Name));

        // 新しいファイルの先頭にも、見出しを書き直している (古いファイルが消えても、どの版の記録か分かる)。
        Assert.Contains("[再掲] [起動] アプリ: 試験", ReadShared(files[0].FullName));
        Assert.Contains("行 0599", ReadAll(LogDirectory));
    }

    [Fact]
    public void 書き込みが詰まっても書く側は待たず_あふれたらDebugから捨て_警告は捨てずに捨てた数を書く()
    {
        using var stuck = new ManualResetEventSlim(false);
        using var detail = DiagnosticLog.Open(LogDirectory);
        detail.BeforeBatch = () => stuck.Wait(TimeSpan.FromSeconds(30));
        detail.Write(LogLevel.Info, "最初の行", "試験");
        Thread.Sleep(1500); // 書き込みのスレッドが、最初の束で止まるまで

        var clock = Stopwatch.StartNew();
        for (var i = 0; i < 100_000; i++)
        {
            detail.Write(LogLevel.Debug, "細かい " + i, "試験");
        }

        for (var i = 0; i < 20; i++)
        {
            detail.Write(LogLevel.Warning, "警告 " + i, "試験");
        }

        clock.Stop();
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(3), $"書く側が {clock.ElapsedMilliseconds} ms 待たされた");

        detail.BeforeBatch = null;
        stuck.Set();
        Assert.True(detail.Flush(TimeSpan.FromSeconds(20)));
        var text = ReadAll(LogDirectory);
        for (var i = 0; i < 20; i++)
        {
            Assert.Contains("警告 " + i + "\r\n", text);
        }

        var note = Assert.Single(Rows(text), r => r[7].Contains("行を捨てました", StringComparison.Ordinal));
        Assert.Matches(@"詳細 [\d,]+ 行、情報 0 行、警告以上 0 行", note[7]);
        Assert.DoesNotContain("詳細 0 行", note[7]);
    }

    [Fact]
    public void ログの置き場所に書けなくても_書く側に例外を出さず_書けるようになったら続きを書く()
    {
        // 置き場所の名前で、ふつうのファイルがある (フォルダを作れない)。
        File.WriteAllText(LogDirectory, "フォルダではない");
        using var detail = DiagnosticLog.Open(LogDirectory);
        detail.ReopenInterval = TimeSpan.FromMilliseconds(200);
        for (var i = 0; i < 100; i++)
        {
            detail.Write(i % 10 == 0 ? LogLevel.Error : LogLevel.Info, "書けない間の行 " + i, "試験");
        }

        Assert.False(detail.Flush(TimeSpan.FromSeconds(2)));
        Assert.NotNull(detail.Problem);

        File.Delete(LogDirectory);
        Assert.True(detail.Flush(TimeSpan.FromSeconds(10)));
        var text = ReadAll(LogDirectory);
        Assert.Contains("書けない間の行 0\r\n", text);
        Assert.Contains("書けない間の行 99\r\n", text);
        Assert.Contains("また書けるようになりました", text);
        Assert.Null(detail.Problem);
    }

    [Fact]
    public void 登録した秘密は_書く直前に伏せる()
    {
        var secret = "Pw-" + Guid.NewGuid().ToString("N")[..12];
        DiagnosticSecrets.Register(secret);
        DiagnosticSecrets.Register("abc"); // 短すぎるものは登録しない (ふつうの文まで伏せないため)
        using var detail = DiagnosticLog.Open(LogDirectory);
        detail.Write(LogLevel.Error, $"何かの拍子に紛れた {secret} と abc", "試験");
        Assert.True(detail.Flush(TimeSpan.FromSeconds(10)));
        var text = ReadAll(LogDirectory);
        Assert.DoesNotContain(secret, text);
        Assert.Contains($"何かの拍子に紛れた {DiagnosticSecrets.Mask} と abc", text);
    }

    [Fact]
    public void SSHNETの記録は_Debugで流し_データのメッセージは書かずに数える()
    {
        using var detail = DiagnosticLog.Open(LogDirectory);
        SshNetLogging.Attach(detail);
        try
        {
            // SSH.NET に、ここの作り手が登録されている。
            var configured = typeof(Renci.SshNet.SshNetLoggingConfiguration)
                .GetProperty("LoggerFactory", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!.GetValue(null);
            Assert.Same(SshNetLogging.LoggerFactory, configured);

            // SSH.NET の Session と同じ書き方。
            var logger = SshNetLogging.LoggerFactory.CreateLogger("Renci.SshNet.Session");
            Assert.True(logger.IsEnabled(Microsoft.Extensions.Logging.LogLevel.Trace));
            var (_, skippedBefore) = SshNetLogging.Counts;
            const string template = "[{SessionId}] Received message {MessageName}({MessageNumber}) from server: '{Message}'.";
            logger.LogTrace(template, "AB12", "SSH_MSG_CHANNEL_DATA", 94, "SSH_MSG_CHANNEL_DATA : #0");
            logger.LogTrace(template, "AB12", "SSH_MSG_USERAUTH_FAILURE", 51, "SSH_MSG_USERAUTH_FAILURE password,keyboard-interactive (PartialSuccess:False)");
            logger.LogInformation(new InvalidOperationException("壊れた"), "[{SessionId}] Raised exception", "AB12");
            logger.LogDebug("[{SessionId}] Disposing session.", new string('F', 128)); // 長い識別子は頭の 8 桁に縮める
            Assert.True(SshNetLogging.Counts.Skipped > skippedBefore);
        }
        finally
        {
            SshNetLogging.Detach(detail);
        }

        Assert.True(detail.Flush(TimeSpan.FromSeconds(10)));
        var rows = Rows(ReadAll(LogDirectory)).ToList();
        Assert.DoesNotContain(rows, r => r[7].Contains("CHANNEL_DATA", StringComparison.Ordinal));
        var failure = Assert.Single(rows, r => r[7].Contains("USERAUTH_FAILURE", StringComparison.Ordinal));
        Assert.Equal("DEBUG", failure[3]);
        Assert.Equal("SSH.NET.Session", failure[4]);
        Assert.StartsWith("[Trace] [AB12] Received message", failure[7], StringComparison.Ordinal);
        var raised = Assert.Single(rows, r => r[7].Contains("Raised exception", StringComparison.Ordinal));
        Assert.Contains("InvalidOperationException: 壊れた", raised[7]);
        Assert.Contains(rows, r => r[7] == "[Debug] [FFFFFFFF…] Disposing session.");
    }

    [Fact]
    public void 監視の指定の見出しに_パスワードとパスフレーズの値は出さない()
    {
        var options = new WatchOptions
        {
            Connection = new ConnectionSettings
            {
                Host = "sacla.example", Port = 2222, UserName = "u1", Password = "Hidden-Pass-1", PrivateKeyPath = @"C:\keys\id", PrivateKeyPassphrase = "Hidden-Phrase-2",
                TrustedHostKeyFingerprints = ["SHA256:abc"], InteractivePromptHandler = _ => "Hidden-Answer-3",
            },
            RemoteDirectory = "/data/run1",
            LocalDirectory = @"D:\data\run1",
            FilePattern = "*.img;*.h5",
        };
        var lines = DiagnosticReport.RunStart(3, options);
        var text = string.Join("\n", lines);
        Assert.DoesNotContain("Hidden-", text);
        Assert.Contains("[監視の開始] 指定 Connection.Password = あり", text);
        Assert.Contains("[監視の開始] 指定 Connection.PrivateKeyPassphrase = あり", text);
        Assert.Contains("[監視の開始] 指定 Connection.InteractivePromptHandler = あり", text);
        Assert.Contains("[監視の開始] 指定 Connection.UnknownHostKeyHandler = なし", text);
        Assert.Contains("[監視の開始] 指定 Connection.Host = sacla.example", text);
        Assert.Contains("[監視の開始] 指定 Connection.TrustedHostKeyFingerprints = [SHA256:abc]", text);
        Assert.Contains("[監視の開始] 指定 Connection.InteractiveAnswerTimeout = 90.0 秒", text);
        Assert.Contains("[監視の開始] 指定 FilePattern = *.img;*.h5", text);
        Assert.Contains("[監視の開始] 指定 ScanInterval = 5.0 秒", text);
        Assert.Contains("[監視の開始] 指定 TransferConcurrency = 2", text);
        Assert.Contains("[監視の開始] 指定 FollowSymlinks = はい", text);
        Assert.Contains("実行 r3", lines[0]);
    }

    [Fact]
    public void 起動の見出しに_版とコミット_環境の値が出る()
    {
        var build = new BuildInfo("SftpWatcher", "0.1.0", "f6f0e10408aaac6329acff00d9f19e6d549a5dba", false, new DateTime(2026, 11, 26, 4, 0, 0, DateTimeKind.Utc));
        Assert.Equal("0.1.0 (f6f0e10)", build.Short);
        Assert.Equal("0.1.0 (コミット不明+変更)", (build with { Commit = BuildInfo.UnknownCommit, Dirty = true }).Short);

        var lines = DiagnosticReport.Startup(build, LogDirectory, ["[起動] 画面: 試験"]);
        var text = string.Join("\n", lines);
        Assert.Contains("コミット f6f0e10408aaac6329acff00d9f19e6d549a5dba、未コミットの変更 なし", text);
        Assert.Contains("[起動] Windows: ", text);
        Assert.Contains("[起動] .NET: .NET ", text);
        Assert.Contains("[起動] 言語と地域: 書式 ", text);
        Assert.Contains("[起動] 時間帯: ", text);
        Assert.Contains("[起動] ログの置き場所: ", text);
        Assert.Contains("空き ", text);
        Assert.Equal("[起動] 画面: 試験", lines[^1]);
        Assert.Matches(@"^\[起動\] exe の SHA-256: [0-9a-f]{64} ", DiagnosticReport.ExeHashLine());

        // 実物の組み立て: コミットは、ビルドのときに埋め込まれている (作業場の git から取れなければ「不明」)。
        var real = BuildInfo.From(typeof(DiagnosticLog).Assembly);
        Assert.True(real.Commit == BuildInfo.UnknownCommit || Regex.IsMatch(real.Commit, "^[0-9a-f]{40}$"), real.Commit);
    }

    [Fact]
    public async Task 一分ごとの様子は_保存先が固まって集計が戻らなくても_すぐに書ける()
    {
        var remote = new FakeRemote();
        remote.Put("a.img", 4000);
        using var free = new ManualResetEventSlim(true);
        var options = new WatchOptions
        {
            Connection = new ConnectionSettings { Host = "fake", UserName = "u", Password = "p" },
            RemoteDirectory = "/data/run1",
            LocalDirectory = _dir.File("data"),
            ScanInterval = TimeSpan.FromMilliseconds(100),
            StabilityInterval = TimeSpan.FromMilliseconds(100),
            MinimumFreeSpace = 0,
        };
        using var detail = DiagnosticLog.Open(LogDirectory);
        await using var controller = new WatcherController(options, remote, detail)
        {
            BeforeStatusRead = () => free.Wait(TimeSpan.FromSeconds(30)),
        };
        using var heartbeat = new DiagnosticHeartbeat(detail, TimeSpan.FromHours(1));
        heartbeat.Track(5, controller.GetStatus);
        using (DiagnosticContext.EnterRun(5))
        {
            controller.Start();
        }

        var deadline = Environment.TickCount64 + 10_000;
        while (controller.GetStatus().Counts.Completed < 1)
        {
            Assert.True(Environment.TickCount64 < deadline, "取得");
            await Task.Delay(20);
        }

        heartbeat.Beat();
        free.Reset();
        var clock = Stopwatch.StartNew();
        heartbeat.Beat();
        clock.Stop();
        free.Set();
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(3), $"様子の記録に {clock.ElapsedMilliseconds} ms かかった");

        await controller.StopAsync();
        heartbeat.Beat();
        heartbeat.Beat(); // 止まった後の分は 1 回だけ
        Assert.True(detail.Flush(TimeSpan.FromSeconds(10)));
        var rows = Rows(ReadAll(LogDirectory)).ToList();
        var states = rows.Where(r => r[7].StartsWith("[様子] 状態 ", StringComparison.Ordinal)).ToList();
        Assert.Equal(3, states.Count);
        Assert.All(states, r => Assert.Equal("r5", r[5]));
        Assert.All(states, r => Assert.Equal("DiagnosticHeartbeat.Beat", r[4]));
        Assert.Contains("取得済 1 /", states[0][7]);
        Assert.Contains("件数は前回の写し", states[1][7]);
        Assert.StartsWith("[様子] 状態 Stopped", states[2][7], StringComparison.Ordinal);
        Assert.Contains(rows, r => r[7].StartsWith("[様子] プロセス: ハンドル ", StringComparison.Ordinal));
        var json = rows.First(r => r[7].StartsWith("[状態の全項目] {", StringComparison.Ordinal))[7];
        Assert.Contains("\"State\":\"Watching\"", json);
        Assert.Contains("\"Counts\":{", json);

        // 監視の記録 (既存の Info の行) も、発生元と実行の番号つきで入っている。
        Assert.Contains(rows, r => r[3] == "INFO" && r[4].StartsWith("WatcherController.", StringComparison.Ordinal) && r[5] == "r5" && r[6].StartsWith('c'));
    }
}
