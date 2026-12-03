using System.Diagnostics;
using System.Globalization;
using SftpWatcher.Core;
using SftpWatcher.Core.Sftp;

namespace SftpWatcher.Benchmark;

/// <summary>
/// 開発用: 遅い回線で、同時に何件かを転送したときに、どの要求が時間切れになるかを確かめる。
/// </summary>
/// <remarks>
/// 監視の本体は、時間切れを「接続断」に変換して張り直すので、どの段階で時間切れになったかがログからは分からない。
/// ここでは、1 本の接続で複数のファイルを同時に <see cref="ISftpSession.DownloadAsync"/> し、ファイルごとに受信済みバイトと
/// 経過時間を記録して、失敗したときの例外の連なり (SSH.NET のどの要求の待ちだったか) をそのまま出す。
/// </remarks>
public static class SlowLink
{
    public static async Task<int> RunAsync(Args a)
    {
        var dir = a.Require("dir").TrimEnd('/');
        var count = a.Int("count", 4);
        var rtt = a.Double("rtt", 0);
        var limit = TimeSpan.FromSeconds(a.Double("seconds", 150));
        var filter = new FileNameFilter(a.Get("pattern") ?? "*.img");

        await using var proxy = LatencyProxy.FromArgs(a);
        var settings = proxy is null ? a.Connection() : a.Connection(proxy.Port, "127.0.0.1");
        if (a.Get("operation-timeout") is not null)
        {
            settings = settings with { OperationTimeout = TimeSpan.FromSeconds(a.Double("operation-timeout", 60)) };
        }

        await using var session = new SshNetSftpSession(settings);
        await session.ConnectAsync(CancellationToken.None);

        var files = new List<RemoteEntry>();
        await foreach (var entry in session.ListDirectoryAsync(dir, 1, CancellationToken.None))
        {
            if (entry.Kind == RemoteEntryKind.File && filter.IsMatch(entry.Name))
            {
                files.Add(entry);
            }
        }

        files = [.. files.OrderBy(f => f.Name, StringComparer.Ordinal).Take(count)];
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"slow-download dir={dir} 同時 {files.Count} 件 (各 {files.FirstOrDefault().Size / 1e6:F1} MB) mbps={a.Get("mbps") ?? "制限なし"} 応答待ち={settings.OperationTimeout.TotalSeconds:F0} 秒"));

        var watch = Stopwatch.StartNew();
        using var cancel = new CancellationTokenSource(limit);
        var sinks = files.Select(_ => new CountingSink()).ToList();
        var tasks = files.Select((file, i) => Task.Run(async () =>
        {
            try
            {
                await session.DownloadAsync(dir + "/" + file.Name, sinks[i], cancel.Token);
                Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"[{watch.Elapsed.TotalSeconds,6:F1}s] {file.Name}: 完了 ({sinks[i].Bytes / 1e6:F1} MB)"));
                return true;
            }
            catch (Exception ex)
            {
                var stage = sinks[i].Bytes == 0 ? "まだ 1 バイトも受け取っていない (OPEN / FSTAT / 最初の READ)"
                    : sinks[i].Bytes < file.Size ? "受信の途中 (READ)"
                    : "全量を受け取った後 (CLOSE)";
                Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"[{watch.Elapsed.TotalSeconds,6:F1}s] {file.Name}: 失敗 — {stage}。受信 {sinks[i].Bytes / 1e6:F2} / {file.Size / 1e6:F1} MB、最後に受信が進んでから {sinks[i].SinceLastByte.TotalSeconds:F1} 秒"));
                for (var e = ex; e is not null; e = e.InnerException)
                {
                    Console.WriteLine($"    {e.GetType().Name}: {e.Message}");
                    foreach (var line in (e.StackTrace ?? string.Empty).Split('\n').Where(l => l.Contains("Renci.SshNet", StringComparison.Ordinal)).Take(6))
                    {
                        Console.WriteLine("      " + line.Trim());
                    }
                }

                return false;
            }
        })).ToList();

        // 5 秒ごとに、ファイルごとの受信済みバイトを出す。
        var all = Task.WhenAll(tasks);
        while (await Task.WhenAny(all, Task.Delay(5000)) != all)
        {
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"[{watch.Elapsed.TotalSeconds,6:F1}s] 受信済み (MB): {string.Join(" / ", sinks.Select(s => (s.Bytes / 1e6).ToString("F2", CultureInfo.InvariantCulture)))}"));
        }

        var ok = tasks.Count(t => t.Result);
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"結果: 完了 {ok} / {tasks.Count} 件、{watch.Elapsed.TotalSeconds:F1} 秒"));
        return ok == tasks.Count ? 0 : 1;
    }

    /// <summary>受け取ったバイト数と、最後に受け取った時刻だけを覚える捨て先。</summary>
    private sealed class CountingSink : Stream
    {
        private long _bytes;
        private long _lastAt = Stopwatch.GetTimestamp();

        public long Bytes => Interlocked.Read(ref _bytes);

        public TimeSpan SinceLastByte => Stopwatch.GetElapsedTime(Interlocked.Read(ref _lastAt));

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => Bytes;

        public override long Position
        {
            get => Bytes;
            set => throw new NotSupportedException();
        }

        public override void Write(byte[] buffer, int offset, int count) => Add(count);

        public override void Write(ReadOnlySpan<byte> buffer) => Add(buffer.Length);

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            Add(count);
            return Task.CompletedTask;
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Add(buffer.Length);
            return ValueTask.CompletedTask;
        }

        private void Add(int count)
        {
            Interlocked.Add(ref _bytes, count);
            Interlocked.Exchange(ref _lastAt, Stopwatch.GetTimestamp());
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
