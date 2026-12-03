using Microsoft.Extensions.Time.Testing;
using SftpWatcher.Benchmark;
using SftpWatcher.Core.Sftp;

namespace SftpWatcher.Core.Tests;

/// <summary>
/// 応答を遅らせた偽のサーバーに対して診断の手順を最後まで走らせ、期限の配分・要求の上限・判定を確かめる。
/// 時間は偽の時計で進めるので、35 秒ぶんの手順が一瞬で終わり、結果は毎回同じになる。
/// </summary>
public sealed class DiagnoseSlowServerTests
{
    /// <summary>OpenSSH と同じく、要求を 1 つずつ順に処理するサーバー。</summary>
    private sealed class FakeServer : IDiagnoseSession
    {
        private DateTimeOffset _busyUntil;
        private int? _thread;
        private int _outstandingReadDirs;

        public FakeTimeProvider Time { get; } = new();

        /// <summary>往復遅延。</summary>
        public TimeSpan RoundTrip { get; init; } = TimeSpan.FromMilliseconds(4);

        /// <summary>READDIR 1 回ぶんの一覧を作るのにサーバーが使う時間。</summary>
        public TimeSpan ReadDirService { get; init; }

        /// <summary>ファイル 1 件の属性を取るのにサーバーが使う時間。</summary>
        public TimeSpan StatService { get; init; }

        /// <summary>ディレクトリそのものの属性を取るのにサーバーが使う時間。</summary>
        public TimeSpan DirectoryStatService { get; init; }

        public int Files { get; init; } = 10_000;

        public int Batch { get; init; } = 100;

        /// <summary>名前の何件に 1 件をシンボリックリンクにするか (0 = リンク無し)。</summary>
        public int LinkEvery { get; init; }

        /// <summary>リンクの何件に 1 件をリンク切れにするか (0 = 無し)。</summary>
        public int DanglingEvery { get; init; }

        public string Extension { get; init; } = ".img";

        /// <summary>この鍵で接続を断る (ホスト鍵が未登録のサーバー)。</summary>
        public SftpHostKeyException? HostKeyFailure { get; init; }

        /// <summary>ファイルの LSTAT をこの例外で失敗させる。</summary>
        public Exception? FileLStatFailure { get; init; }

        public int Connects { get; private set; }
        public int OpenDirs { get; private set; }
        public int ReadDirs { get; private set; }
        public int MaxOutstandingReadDirs { get; private set; }
        public int OpenHandles { get; private set; }
        public int LStats { get; private set; }
        public int Stats { get; private set; }
        public int FileOpens { get; private set; }
        public bool Disposed { get; private set; }

        public int Version => 3;
        public string[]? Extensions => ["limits@openssh.com", "vendor-private@example.invalid"];
        public string? Negotiated => "SSH-2.0-OpenSSH_9.6p1 secret-banner; kex=x; cipher=y; compression=none; sftp v3";
        public bool CanProbeDirectory => true;
        public bool CanProbeTarget => true;

        /// <summary>要求がサーバーへ届き、前の要求の処理が終わってから処理され、応答が戻るまでを待つ。</summary>
        private async Task<T> ReplyAsync<T>(TimeSpan service, T value, CancellationToken token)
        {
            // 診断の手順が別のスレッドへ移ると、偽の時計だけが先へ進んで結果が実行のたびに変わる。黙って通さない。
            if (Environment.CurrentManagedThreadId != (_thread ??= Environment.CurrentManagedThreadId))
            {
                throw new InvalidOperationException("診断の手順が、時計を進めているスレッドの外で動いています。");
            }

            token.ThrowIfCancellationRequested();
            var now = Time.GetUtcNow();
            var start = now + RoundTrip / 2;
            if (start < _busyUntil)
            {
                start = _busyUntil;
            }

            // 呼び出し側が待つのをやめても、サーバーはこの要求を処理し終えるまで次へ進まない。
            _busyUntil = start + service;

            // Task.Delay は使わない (取り消されたときだけ、続きをスレッドプールへ回すため)。
            var reply = new TaskCompletionSource<T>();
            using var timer = Time.CreateTimer(_ => reply.TrySetResult(value), null, _busyUntil + RoundTrip / 2 - now, Timeout.InfiniteTimeSpan);
            using var registration = token.UnsafeRegister(_ => reply.TrySetCanceled(token), null);
            return await reply.Task.ConfigureAwait(false);
        }

        public Task ConnectAsync(CancellationToken token)
        {
            Connects++;
            return HostKeyFailure is { } failure ? Task.FromException(failure) : ReplyAsync(TimeSpan.FromMilliseconds(46), 0, token);
        }

        private string NameAt(int index) => $"shot_{index:D5}{Extension}";

        private bool IsLink(int index) => LinkEvery > 0 && index % LinkEvery == 0;

        private RemoteEntry EntryAt(int index) => IsLink(index)
            ? new(NameAt(index), 21, DateTime.UnixEpoch.AddDays(20000), RemoteEntryKind.Symlink)
            : new(NameAt(index), 1 << 20, DateTime.UnixEpoch.AddDays(20000), RemoteEntryKind.File);

        public Task<DirectorySample> ProbeDirectoryAsync(string path, int depth, int count, ProbeDeadline issue, ProbeDeadline finish)
        {
            var position = 0;
            return DirectoryProbe.RunAsync(depth, count, issue, finish,
                async token =>
                {
                    OpenDirs++;
                    var handle = await ReplyAsync<byte[]>(TimeSpan.Zero, [1], token).ConfigureAwait(false);
                    OpenHandles++;
                    return handle;
                },
                async (_, token) =>
                {
                    ReadDirs++;
                    MaxOutstandingReadDirs = Math.Max(MaxOutstandingReadDirs, ++_outstandingReadDirs);

                    // 逐次処理なので、どの範囲を返すかは要求を出した順に決まる。
                    var from = position;
                    position = Math.Min(Files, position + Batch);
                    var entries = from >= Files ? null : Enumerable.Range(from, position - from).Select(EntryAt).ToArray();
                    try
                    {
                        return await ReplyAsync(entries is null ? TimeSpan.Zero : ReadDirService, entries, token).ConfigureAwait(false);
                    }
                    finally
                    {
                        _outstandingReadDirs--;
                    }
                },
                async (_, token) =>
                {
                    await ReplyAsync(TimeSpan.Zero, 0, token).ConfigureAwait(false);
                    OpenHandles--;
                });
        }

        private int? IndexOf(string path)
        {
            var name = path[(path.LastIndexOf('/') + 1)..];
            return name.StartsWith("shot_", StringComparison.Ordinal) && int.TryParse(name.AsSpan(5, 5), out var index) ? index : null;
        }

        public Task<RemoteEntry?> GetAttributesAsync(string path, CancellationToken token)
        {
            LStats++;
            if (FileLStatFailure is { } failure && IndexOf(path) is not null)
            {
                return Task.FromException<RemoteEntry?>(failure);
            }

            return IndexOf(path) is { } index
                ? ReplyAsync<RemoteEntry?>(StatService, EntryAt(index), token)
                : ReplyAsync<RemoteEntry?>(DirectoryStatService, new RemoteEntry("run", 4096, DateTime.UnixEpoch.AddDays(20000), RemoteEntryKind.Directory), token);
        }

        public Task<RemoteEntry?> GetTargetAttributesAsync(string path, CancellationToken token)
        {
            Stats++;
            var index = IndexOf(path)!.Value;
            var dangling = IsLink(index) && DanglingEvery > 0 && index / LinkEvery % DanglingEvery == 0;
            return ReplyAsync<RemoteEntry?>(StatService,
                dangling ? null : new RemoteEntry(NameAt(index), 1 << 20, DateTime.UnixEpoch.AddDays(20000), RemoteEntryKind.File), token);
        }

        public async Task<PrefixSample> ProbePrefixAsync(string path, ProbeDeadline finish)
        {
            // 32 KiB ずつ 1 本で読むので、1 回ごとに往復 1 回ぶん待つ。
            FileOpens++;
            var sample = new PrefixSample();
            var budget = finish.Limit(TimeSpan.FromSeconds(2));
            using var timer = budget.Timer();
            var began = budget.Elapsed;
            try
            {
                await ReplyAsync(TimeSpan.Zero, 0, timer.Token).ConfigureAwait(false);
                sample.Open = budget.Elapsed - began;
                began = budget.Elapsed;
                while (sample.Bytes < 4 << 20)
                {
                    await ReplyAsync(TimeSpan.Zero, 0, timer.Token).ConfigureAwait(false);
                    sample.Bytes += 32 << 10;
                    sample.Reads++;
                }
            }
            catch (OperationCanceledException) when (sample.Open.HasValue)
            {
                sample.TimedOut = true;
            }
            catch (OperationCanceledException ex)
            {
                sample.Error = ex;
            }

            sample.Data = budget.Elapsed - began;
            return sample;
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    private sealed record Outcome(int ExitCode, Diagnosis Result, string Output, TimeSpan Elapsed);

    /// <summary>診断を最後まで走らせる。偽の時計を 1 ms ずつ進め、そのたびに期限と応答が進む。</summary>
    private static Outcome Run(FakeServer server, params string[] extra)
    {
        Outcome? outcome = null;
        Exception? error = null;

        // 同期コンテキストの無いスレッドで動かす。await の継続がすべて、時計を進めたこのスレッドの上で続くので、
        // 要求と期限の前後関係が実行のたびに変わらない。
        var thread = new Thread(() =>
        {
            try
            {
                var output = new StringWriter();
                var began = server.Time.GetTimestamp();
                var diagnose = new Diagnose(new Args(["diagnose", "--host", "server.example.invalid", "--user", "someone", "--dir", "/data/run", .. extra]),
                    _ => server, server.Time, output);
                var task = diagnose.MeasureAsync();
                for (var step = 0; !task.IsCompleted; step++)
                {
                    if (step > 60_000)
                    {
                        throw new TimeoutException("偽の時計を 60 秒進めても診断が終わりません。");
                    }

                    server.Time.Advance(TimeSpan.FromMilliseconds(1));
                }

                outcome = new(task.GetAwaiter().GetResult(), diagnose.Result!, output.ToString(), server.Time.GetElapsedTime(began));
            }
            catch (Exception ex)
            {
                error = ex;
            }
        });
        thread.Start();
        thread.Join();
        if (error is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
        }

        return outcome!;
    }

    /// <summary>読み取りだけ・上限つき・35 秒以内、という診断の約束。</summary>
    private static void AssertWithinLimits(FakeServer server, Outcome outcome)
    {
        Assert.True(outcome.Elapsed <= TimeSpan.FromSeconds(35), $"経過 {outcome.Elapsed}");
        Assert.InRange(server.OpenDirs, 0, 3);
        Assert.InRange(server.ReadDirs, 0, 36);
        Assert.InRange(server.MaxOutstandingReadDirs, 0, 4);
        Assert.InRange(server.LStats + server.Stats, 0, 128);
        Assert.InRange(server.FileOpens, 0, 1);
        Assert.Equal(1, server.Connects);
        Assert.True(server.Disposed);
    }

    private static string LineOf(Outcome outcome, string head) =>
        outcome.Output.Split('\n').First(line => line.StartsWith(head, StringComparison.Ordinal));

    [Theory]
    [InlineData(600)] // 1 万件の一覧に 60 秒かかるサーバー
    [InlineData(1000)]
    [InlineData(2500)]
    [InlineData(3500)]
    public void 一覧の応答が遅いサーバーでも最後まで測ってサーバー側が遅いと判定する(int readDirMs)
    {
        // 一覧が遅い原因は、項目ごとの属性取得 (READDIR 1 回 = 100 件ぶん)。
        var server = new FakeServer
        {
            ReadDirService = TimeSpan.FromMilliseconds(readDirMs),
            StatService = TimeSpan.FromMilliseconds(readDirMs / 100.0),
        };
        var outcome = Run(server);

        Assert.Equal(0, outcome.ExitCode);
        AssertWithinLimits(server, outcome);
        Assert.Equal(0, server.OpenHandles);

        // 初回・再読・深さ 4 の 3 回とも読め、個別の属性取得と先頭の読み出しまで進んでいる。
        Assert.Equal(3, server.OpenDirs);
        Assert.Equal(3, outcome.Output.Split('\n').Count(line => line.StartsWith("一覧 d", StringComparison.Ordinal)));
        Assert.True(server.MaxOutstandingReadDirs > 1);
        Assert.True(server.LStats > 8, $"LSTAT {server.LStats}");
        Assert.True(server.Stats > 0);
        Assert.Equal(1, server.FileOpens);

        Assert.StartsWith("診断　完了", outcome.Output);
        Assert.Contains("サーバー側の一覧生成が遅い (", LineOf(outcome, "総合"));
        Assert.NotNull(outcome.Result.Speedup);
        Assert.InRange(outcome.Result.Speedup!.Value, 0.9, 1.1);
        Assert.InRange(outcome.Result.ResidualMs!.Value, readDirMs / 100.0 * 0.95, readDirMs / 100.0 * 1.05);
        Assert.Equal("有力", outcome.Result.Findings[1].Status);
        Assert.DoesNotContain("接続断", outcome.Output);
        Assert.DoesNotContain("期限に到達", outcome.Output);
    }

    [Fact]
    public void 一覧だけが遅く個別の属性取得は速いサーバーは一覧固有の処理と判定する()
    {
        var server = new FakeServer { ReadDirService = TimeSpan.FromMilliseconds(600) };
        var outcome = Run(server);

        Assert.Equal(0, outcome.ExitCode);
        AssertWithinLimits(server, outcome);
        Assert.Contains("サーバー側の一覧生成が遅い (", LineOf(outcome, "総合"));
        Assert.Equal("判定保留", outcome.Result.Findings[1].Status);
        Assert.Equal("有力", outcome.Result.Findings[5].Status);
    }

    [Fact]
    public void 属性取得が一律に遅いサーバーでも項目ごとの属性取得と判定する()
    {
        // ディレクトリそのものの LSTAT もファイルと同じだけ遅い。これを往復の基準にすると、ファイルとの差が消えてしまう。
        var server = new FakeServer
        {
            ReadDirService = TimeSpan.FromMilliseconds(600),
            StatService = TimeSpan.FromMilliseconds(6),
            DirectoryStatService = TimeSpan.FromMilliseconds(6),
        };
        var outcome = Run(server);

        Assert.Equal(0, outcome.ExitCode);
        Assert.Contains("往復の基準　CLOSE n=3 p50 4 ms (属性取得を含まない)　参考: ディレクトリへの LSTAT p50 10 ms", outcome.Output);
        Assert.Equal("有力", outcome.Result.Findings[1].Status);
        Assert.Equal("判定保留", outcome.Result.Findings[5].Status);
        Assert.Contains("サーバー側の一覧生成が遅い (", LineOf(outcome, "総合"));
    }

    [Fact]
    public void 応答が期限内に1回しか返らないほど遅いサーバーは可能性として報告する()
    {
        var server = new FakeServer { ReadDirService = TimeSpan.FromSeconds(5), StatService = TimeSpan.FromMilliseconds(50) };
        var outcome = Run(server);

        AssertWithinLimits(server, outcome);
        Assert.Equal(0, server.OpenHandles);
        Assert.Equal(3, server.OpenDirs);
        Assert.Equal(3, server.ReadDirs);
        Assert.Null(outcome.Result.Speedup);
        Assert.Contains("サーバー側の一覧生成が遅い可能性", LineOf(outcome, "総合"));
        Assert.True(server.LStats > 8);
    }

    [Fact]
    public void 最初の応答が期限までに返らないサーバーは接続を捨ててその旨を報告する()
    {
        var server = new FakeServer { ReadDirService = TimeSpan.FromSeconds(20) };
        var outcome = Run(server);

        Assert.Equal(3, outcome.ExitCode);
        AssertWithinLimits(server, outcome);
        Assert.Equal(1, server.ReadDirs);
        Assert.Contains("READDIR の最初の応答が期限までに返らない", LineOf(outcome, "総合"));
        Assert.Contains("備考　一覧 1　READDIR の最初の応答が", outcome.Output);
    }

    [Fact]
    public void 速いサーバーは一覧の生成が遅くないと判定する()
    {
        var server = new FakeServer { ReadDirService = TimeSpan.FromMilliseconds(2), StatService = TimeSpan.FromMilliseconds(0.02) };
        var outcome = Run(server);

        Assert.Equal(0, outcome.ExitCode);
        AssertWithinLimits(server, outcome);
        Assert.Equal(36, server.ReadDirs);
        Assert.Contains("一覧の生成は遅くない", LineOf(outcome, "総合"));
        Assert.All(outcome.Result.Findings, f => Assert.NotEqual("有力", f.Status));
    }

    [Fact]
    public void 少数件ずつ返すサーバーは往復の回数が支配的と判定する()
    {
        var server = new FakeServer { RoundTrip = TimeSpan.FromMilliseconds(20), Batch = 5 };
        var outcome = Run(server);

        Assert.Equal(0, outcome.ExitCode);
        AssertWithinLimits(server, outcome);
        Assert.Contains("往復の回数が支配的", LineOf(outcome, "総合"));
        Assert.Equal("有力", outcome.Result.Findings[2].Status);
        Assert.True(outcome.Result.Speedup >= 1.35);
    }

    [Fact]
    public void 往復の遅い回線で先頭の読み出しが持ち時間に達しても部分結果にしない()
    {
        // 32 KiB ずつ 128 回の往復は、往復 20 ms では 2 秒に収まらない。読めた分を標本として、正常に終わる。
        var server = new FakeServer { RoundTrip = TimeSpan.FromMilliseconds(20) };
        var outcome = Run(server);

        Assert.Equal(0, outcome.ExitCode);
        Assert.StartsWith("診断　完了", outcome.Output);
        var line = LineOf(outcome, "逐次 READ");
        Assert.Contains("往復が上限で、回線の速さではない", line);
        Assert.Contains("READ 98 回 1980 ms (1 回 20.2 ms)", line);
        Assert.Contains("持ち時間 2 秒で区切り (読めた分は有効)", line);
        Assert.DoesNotContain("範囲 READ", outcome.Output);
        Assert.Equal("判定保留", outcome.Result.Findings[3].Status);
    }

    [Theory]
    [InlineData(false, "ホスト鍵が未登録のため、接続していない。提示された鍵: ssh-ed25519 SHA256:AbCdEf0123。")]
    [InlineData(true, "ホスト鍵が --hostkey の指定と一致しないため、接続していない。提示された鍵: ssh-ed25519 SHA256:AbCdEf0123。")]
    public void ホスト鍵を信頼できないときは鍵の種類と指紋を出して接続しない(bool mismatch, string expected)
    {
        var presented = new HostKeyInfo("server.example.invalid", 22, "ssh-ed25519", 256, "AbCdEf0123", "00:11");
        var server = new FakeServer { HostKeyFailure = new SftpHostKeyException("拒否", presented, mismatch) };
        var outcome = Run(server);

        Assert.Equal(1, outcome.ExitCode);
        Assert.StartsWith("診断　接続失敗", outcome.Output);
        Assert.Contains("備考　接続　" + expected, outcome.Output);
        Assert.Equal(!mismatch, outcome.Output.Contains("--hostkey SHA256:AbCdEf0123 を付けて実行し直す"));

        // 指紋のほかは出さない。サーバーへは何も要求していない。
        Assert.DoesNotContain("example.invalid", outcome.Output);
        Assert.DoesNotContain("00:11", outcome.Output);
        Assert.Equal(0, server.OpenDirs + server.LStats + server.Stats + server.FileOpens);
        Assert.True(server.Disposed);
    }

    [Fact]
    public void リンク切れが少しあっても部分結果にしない()
    {
        // 名前の半分がリンクで、そのうち 8 本に 1 本は先が無い。動いているディレクトリでは普通の姿。
        var server = new FakeServer { LinkEvery = 2, DanglingEvery = 8 };
        var outcome = Run(server);

        Assert.Equal(0, outcome.ExitCode);
        Assert.StartsWith("診断　完了", outcome.Output);
        Assert.Contains("備考　個別属性　STAT 32 件のうち、対象が無い (リンク切れ・一覧の後で消えた) 4 件、読めない 0 件を中央値から除いた", outcome.Output);
        Assert.DoesNotContain("半数を超えて", outcome.Output);
        Assert.Contains("STAT リンク 1 回目　n=8 対象なし 2 失敗 0", outcome.Output);
        Assert.Equal("有力", outcome.Result.Findings[0].Status);
    }

    [Fact]
    public void リンクの先が半数を超えて無いときは部分結果にする()
    {
        var server = new FakeServer { LinkEvery = 1, DanglingEvery = 1 };
        var outcome = Run(server);

        Assert.Equal(3, outcome.ExitCode);
        Assert.Contains("備考　個別属性　STAT は半数を超えて測れなかったため、数字は参考にとどめる", outcome.Output);
        Assert.NotEqual("有力", outcome.Result.Findings[0].Status);
        Assert.Contains("リンク先の STAT の標本が 0 回 (6 回以上が必要)", outcome.Result.Findings[0].Reason);
    }

    [Fact]
    public void パターンに合う名前が無いときは黙って省かずに知らせる()
    {
        var server = new FakeServer { Extension = ".h5" };
        var outcome = Run(server);

        Assert.Equal(3, outcome.ExitCode);
        Assert.Contains("備考　個別属性　初回の標本 1200 件の中に、--pattern に合う通常ファイルもリンクも無い。", outcome.Output);
        Assert.Contains("--pattern (既定 *.img) を対象のファイル名に合わせて実行し直す", outcome.Output);
        Assert.Equal(8, server.LStats); // 基準の往復だけ
        Assert.Equal(0, server.Stats + server.FileOpens);
        Assert.Contains("逐次 READ　未測定", outcome.Output);

        // 名前を出してよいと指定されたときだけ、使ったパターンも書く。
        Assert.Contains("--pattern (*.img) に合う", Run(new FakeServer { Extension = ".h5" }, "--show-names").Output);

        var matched = new FakeServer { Extension = ".h5" };
        var fixedRun = Run(matched, "--pattern", "*.h5");
        Assert.Equal(0, fixedRun.ExitCode);
        Assert.Equal(1, matched.FileOpens);
    }

    [Fact]
    public void 応答の期限超過と接続断を出力で区別する()
    {
        var slow = new FakeServer
        {
            FileLStatFailure = new SftpConnectionLostException("属性取得: 応答なし", new Renci.SshNet.Common.SshOperationTimeoutException("timeout")),
        };
        var lost = new FakeServer { FileLStatFailure = new SftpConnectionLostException("属性取得: 接続が切れました") };

        Assert.Contains("備考　個別属性　応答の期限超過 (接続は切れていない)", Run(slow).Output);
        Assert.Contains("備考　個別属性　接続断", Run(lost).Output);
        Assert.True(slow.Disposed && lost.Disposed);
    }

    [Fact]
    public void 既定の出力に接続先や名前を含めない()
    {
        var server = new FakeServer { ReadDirService = TimeSpan.FromMilliseconds(600) };
        var outcome = Run(server);

        Assert.DoesNotContain("example.invalid", outcome.Output);
        Assert.DoesNotContain("someone", outcome.Output);
        Assert.DoesNotContain("/data/run", outcome.Output);
        Assert.DoesNotContain("shot_", outcome.Output);
        Assert.DoesNotContain("secret-banner", outcome.Output);
        Assert.DoesNotContain("vendor-private", outcome.Output);
    }
}
