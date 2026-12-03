using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using SftpWatcher.Benchmark;

namespace SftpWatcher.Core.Tests;

/// <summary>
/// 開発用の中継 (帯域・遅延の模擬) そのものの試験。中継が嘘をつくと、それを使った試験の結果も信用できない。
/// </summary>
public sealed class LatencyProxyTests
{
    /// <summary>つないできた相手に、決まった模様のバイト列を送り続けるだけのサーバー。</summary>
    private sealed class Source : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loop;
        private long _sent;

        public Source(long total)
        {
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _loop = Task.Run(async () =>
            {
                try
                {
                    while (!_cts.IsCancellationRequested)
                    {
                        var client = await _listener.AcceptTcpClientAsync(_cts.Token);
                        _ = Task.Run(() => ServeAsync(client, total));
                    }
                }
                catch (Exception)
                {
                }
            });
        }

        public int Port { get; }

        public long Sent => Interlocked.Read(ref _sent);

        public static byte PatternAt(long offset) => (byte)((offset * 31 + (offset >> 8)) & 0xFF);

        private async Task ServeAsync(TcpClient client, long total)
        {
            using var owned = client;
            try
            {
                var stream = client.GetStream();
                var buffer = new byte[32 * 1024];
                long offset = 0;
                while (offset < total)
                {
                    var count = (int)Math.Min(buffer.Length, total - offset);
                    for (var i = 0; i < count; i++)
                    {
                        buffer[i] = PatternAt(offset + i);
                    }

                    await stream.WriteAsync(buffer.AsMemory(0, count), _cts.Token);
                    offset += count;
                    Interlocked.Add(ref _sent, count);
                }

                // 送り終えたら、相手が閉じるまで待つ。
                _ = await stream.ReadAsync(new byte[1], _cts.Token);
            }
            catch (Exception)
            {
            }
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _listener.Stop();
            try
            {
                await _loop;
            }
            catch (Exception)
            {
            }
        }
    }

    [Fact]
    public void 筋書きの書き方()
    {
        var scenario = LatencyProxy.Scenario.Parse("down=8M:hold-down=150; t=2.5:stopread-up@2=30;t=400:rate=1.6;up=4k:close=20;t=1:close@3");
        Assert.Equal(5, scenario.Steps.Count);

        var hold = scenario.Steps[0];
        Assert.Equal((LatencyProxy.Scenario.TriggerKind.BytesDown, 8.0 * 1024 * 1024), (hold.Trigger, hold.Threshold));
        Assert.Equal((LatencyProxy.Scenario.ActionKind.HoldForward, LatencyProxy.Direction.Down, 150.0), (hold.Action, hold.Direction, hold.Seconds));
        Assert.Null(hold.Connection);

        var stop = scenario.Steps[1];
        Assert.Equal((LatencyProxy.Scenario.TriggerKind.Time, 2.5), (stop.Trigger, stop.Threshold));
        Assert.Equal((LatencyProxy.Scenario.ActionKind.StopRead, LatencyProxy.Direction.Up, 2, 30.0), (stop.Action, stop.Direction, stop.Connection, stop.Seconds));

        Assert.Equal((LatencyProxy.Scenario.ActionKind.Rate, 1.6), (scenario.Steps[2].Action, scenario.Steps[2].Value));
        Assert.Equal((LatencyProxy.Scenario.TriggerKind.BytesUp, 4096.0, 20.0), (scenario.Steps[3].Trigger, scenario.Steps[3].Threshold, scenario.Steps[3].Seconds));
        Assert.Equal((LatencyProxy.Scenario.ActionKind.Close, 3), (scenario.Steps[4].Action, scenario.Steps[4].Connection));

        Assert.Throws<ArgumentException>(() => LatencyProxy.Scenario.Parse("hold-down=3"));
        Assert.Throws<ArgumentException>(() => LatencyProxy.Scenario.Parse("t=1:explode"));
    }

    [Fact]
    public void 筋書きは_この_PC_が相手のときだけ使える()
    {
        var scenario = LatencyProxy.Scenario.Parse("t=1:close");
        Assert.Throws<ArgumentException>(() => new LatencyProxy("example.invalid", 22, TimeSpan.Zero, 0, 0, scenario));
    }

    [Fact]
    public async Task 受け手が読まなければ_中継は抱え込まず_送り手が詰まる()
    {
        const long total = 256L * 1024 * 1024;
        await using var source = new Source(total);
        await using var proxy = new LatencyProxy("127.0.0.1", source.Port, TimeSpan.Zero, record: _ => { });
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);

        // 受け手は何も読まない。中継が上限なく抱えるなら、送り手は 256 MB を送り切ってしまう。
        await Task.Delay(1500);
        var sent = source.Sent;
        await Task.Delay(500);

        Assert.InRange(sent, 1, 64L * 1024 * 1024);           // 中継の約 1 MiB と、OS のソケットの分だけで止まる
        Assert.InRange(source.Sent - sent, 0, 1024 * 1024);   // その後も増えていかない
    }

    [Fact]
    public async Task 転送の保留は_指定の方向だけを止め_解除の後に順序どおり届く()
    {
        // 帯域を 40 Mbit/s (毎秒 5 MB) に絞って、4 MiB を流す。1 MiB を過ぎたところで、下りを 1.2 秒保留する。
        const int total = 4 * 1024 * 1024;
        var records = new List<string>();
        await using var source = new Source(total);
        var scenario = LatencyProxy.Scenario.Parse("down=1M:hold-down=1.2");
        await using var proxy = new LatencyProxy("127.0.0.1", source.Port, TimeSpan.Zero, 40, 0, scenario, text => { lock (records) { records.Add(text); } });
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        var stream = client.GetStream();

        var buffer = new byte[64 * 1024];
        long received = 0;
        var longestGap = TimeSpan.Zero;
        var last = Stopwatch.GetTimestamp();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (received < total)
        {
            var read = await stream.ReadAsync(buffer, limit.Token);
            Assert.True(read > 0, "途中で閉じられた");
            var gap = Stopwatch.GetElapsedTime(last);
            last = Stopwatch.GetTimestamp();
            if (gap > longestGap)
            {
                longestGap = gap;
            }

            for (var i = 0; i < read; i += 997)
            {
                Assert.Equal(Source.PatternAt(received + i), buffer[i]); // 欠けも入れ替わりも無い
            }

            received += read;
        }

        Assert.InRange(longestGap.TotalSeconds, 1.0, 5.0); // 保留の間、届かなかった
        lock (records)
        {
            Assert.Contains(records, r => r.Contains("発火: 下り") && r.Contains("転送を保留"));
            Assert.Contains(records, r => r.Contains("解除: 下り"));
            Assert.All(records, r => Assert.Contains("累計", r)); // 発火・解除の時点のバイト数を記録している
        }
    }

    [Fact]
    public async Task 接続を閉じた後しばらくは_次の接続も受けない()
    {
        var records = new List<string>();
        await using var source = new Source(1L * 1024 * 1024 * 1024);
        var scenario = LatencyProxy.Scenario.Parse("down=256K:close=1.5");
        await using var proxy = new LatencyProxy("127.0.0.1", source.Port, TimeSpan.Zero, 0, 0, scenario, text => { lock (records) { records.Add(text); } });

        static async Task<long> ReadUntilClosedAsync(int port, TimeSpan limit)
        {
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, port);
            var buffer = new byte[64 * 1024];
            long received = 0;
            using var cts = new CancellationTokenSource(limit);
            try
            {
                while (true)
                {
                    var read = await client.GetStream().ReadAsync(buffer, cts.Token);
                    if (read == 0)
                    {
                        return received;
                    }

                    received += read;
                }
            }
            catch (IOException)
            {
                return received;
            }
            catch (OperationCanceledException)
            {
                return -1; // 時間内には閉じられなかった
            }
        }

        // 最初の接続は、256 KiB を過ぎたところで閉じられる。
        var first = await ReadUntilClosedAsync(proxy.Port, TimeSpan.FromSeconds(10));
        Assert.InRange(first, 256 * 1024, 64L * 1024 * 1024);

        // その直後の接続は、受けてもらえない (何も届かずに閉じる)。
        Assert.Equal(0, await ReadUntilClosedAsync(proxy.Port, TimeSpan.FromSeconds(5)));

        // 受け付けない時間が過ぎたら、またつながって流れる。
        await Task.Delay(1700);
        Assert.Equal(-1, await ReadUntilClosedAsync(proxy.Port, TimeSpan.FromMilliseconds(700)));
        lock (records)
        {
            Assert.Contains(records, r => r.Contains("発火: 接続を閉じる"));
            Assert.Contains(records, r => r.Contains("新しい接続を受けずに閉じた"));
        }
    }
}
