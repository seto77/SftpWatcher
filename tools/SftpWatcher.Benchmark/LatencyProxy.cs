using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading.Channels;

namespace SftpWatcher.Benchmark;

/// <summary>
/// 開発用: 往復遅延 (RTT) と帯域を模擬する TCP 中継。
/// localhost のテストサーバーに対して「遠隔地からつないだときの遅さ」を再現するために使う。
/// 片方向ごとに RTT/2 だけ遅らせて流すので、往復で指定の RTT になる。
/// 帯域の上限は、この中継を通る全接続で方向ごとに共有する (複数の接続で 1 本の回線を分け合う状況を模擬するため)。
/// </summary>
/// <remarks>
/// <para>
/// 中継が抱えるデータは、接続ごと・方向ごとに約 1 MiB まで (<see cref="MaxQueuedBytes"/>)。それ以上は、
/// 送り手のソケットから読むのをやめる (送り手に詰まりが伝わる)。上限が無いと、下流を止めても上流は送り続けられ、
/// 中継のメモリの増加を、試験しているアプリの異常と見誤る。
/// </para>
/// <para>
/// 筋書き (<see cref="Scenario"/>) を渡すと、時刻または転送バイト数で、次のことを起こせる: 指定の方向の転送を一時保留して再開 /
/// 指定の方向のソケットから読むこと自体を止めて再開 / 接続を途中で閉じる (その後しばらく、次の接続も受けない) /
/// 全接続の合計の帯域を途中で変える。発火と解除は、単調時計の時刻・接続番号・方向・その時点のバイト数と一緒に記録する。
/// 筋書きは、相手がこの PC (ループバック) のときだけ使える。
/// </para>
/// </remarks>
public sealed class LatencyProxy : IAsyncDisposable
{
    /// <summary>接続ごと・方向ごとに、中継が抱えるデータの上限 (バイト)。これを超えている間は、送り手のソケットから読まない。</summary>
    internal const int MaxQueuedBytes = 1024 * 1024;

    private readonly TcpListener _listener;
    private readonly string _targetHost;
    private readonly int _targetPort;
    private readonly TimeSpan _oneWayDelay;
    private readonly Limiter _upstream = new();
    private readonly Limiter _downstream = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _acceptLoop;
    private readonly Task? _scenarioLoop;
    private readonly long _startedAt = Stopwatch.GetTimestamp();
    private readonly object _gate = new();
    private readonly Dictionary<int, TcpClient[]> _connections = [];
    private readonly Scenario? _scenario;
    private readonly Action<string> _record;
    private readonly Hold[] _forwardHolds = [new(), new()];
    private readonly Hold[] _readHolds = [new(), new()];
    private double _bytesPerSecond;
    private long _refuseUntil;
    private long _bytesUp;
    private long _bytesDown;
    private int _nextConnection;

    static LatencyProxy()
    {
        // 既定では待ち時間の刻みが約 15 ms と粗く、10 ms の遅延を作れない。刻みを 1 ms にする (このプロセスの間だけ)。
        if (OperatingSystem.IsWindows())
        {
            _ = timeBeginPeriod(1);
        }
    }

    public LatencyProxy(
        string targetHost, int targetPort, TimeSpan roundTrip, double megabitsPerSecond = 0, int listenPort = 0, Scenario? scenario = null, Action<string>? record = null)
    {
        if (scenario is not null && !IsLoopback(targetHost))
        {
            throw new ArgumentException("中継の筋書き (--scenario) は、相手がこの PC (127.0.0.1) のときだけ使えます。");
        }

        _targetHost = targetHost;
        _targetPort = targetPort;
        _oneWayDelay = roundTrip / 2;
        _bytesPerSecond = megabitsPerSecond > 0 ? megabitsPerSecond * 1_000_000 / 8 : 0;
        _scenario = scenario;
        _record = record ?? Console.WriteLine;
        _listener = new TcpListener(IPAddress.Loopback, listenPort);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _acceptLoop = Task.Run(AcceptLoopAsync);
        _scenarioLoop = scenario is null ? null : Task.Run(ScenarioLoopAsync);
    }

    public int Port { get; }

    /// <summary>
    /// 引数 (--rtt、--mbps、--scenario) から中継を作る。どれも無ければ null (中継を挟まない)。
    /// 待ち受けのポートは、呼び出し側が渡さなければ --proxy-port (無ければ OS が選ぶ空きポート)。
    /// 同じ PC で使い道を分けたポートがあるとき (試験の範囲を決めて立てるとき) に指定する。
    /// </summary>
    public static LatencyProxy? FromArgs(Args a, int listenPort = 0, bool always = false)
    {
        if (listenPort == 0)
        {
            listenPort = a.Int("proxy-port", 0);
        }

        var rtt = a.Double("rtt", 0);
        var scenario = a.Get("scenario") is { } text ? Scenario.Parse(text) : null;
        if (!always && rtt <= 0 && !a.Has("mbps") && scenario is null)
        {
            return null;
        }

        return new LatencyProxy(a.Require("host"), a.Int("port", 22), TimeSpan.FromMilliseconds(rtt), a.Double("mbps", 0), listenPort, scenario);
    }

    private static bool IsLoopback(string host) =>
        host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || (IPAddress.TryParse(host, out var address) && IPAddress.IsLoopback(address));

    private double Elapsed => Stopwatch.GetElapsedTime(_startedAt).TotalSeconds;

    private async Task AcceptLoopAsync()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                var inbound = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
                if (Stopwatch.GetTimestamp() < Interlocked.Read(ref _refuseUntil))
                {
                    // 筋書きの「しばらく次の接続も受けない」の間。受けた直後に閉じる。
                    Record("新しい接続を受けずに閉じた (受け付けない時間の中)");
                    inbound.Dispose();
                    continue;
                }

                _ = Task.Run(() => RelayAsync(inbound));
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (SocketException)
        {
        }
    }

    private async Task RelayAsync(TcpClient inbound)
    {
        var number = Interlocked.Increment(ref _nextConnection);
        using var _ = inbound;
        using var outbound = new TcpClient();
        try
        {
            inbound.NoDelay = true;
            outbound.NoDelay = true;
            await outbound.ConnectAsync(_targetHost, _targetPort, _cts.Token).ConfigureAwait(false);
            lock (_gate)
            {
                _connections[number] = [inbound, outbound];
            }

            var a = PumpAsync(number, Direction.Up, inbound.GetStream(), outbound.GetStream(), _upstream);
            var b = PumpAsync(number, Direction.Down, outbound.GetStream(), inbound.GetStream(), _downstream);
            await Task.WhenAny(a, b).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // 開発用の中継なので、片側が切れたら黙って両方閉じる。
        }
        finally
        {
            lock (_gate)
            {
                _connections.Remove(number);
            }
        }
    }

    private async Task PumpAsync(int connection, Direction direction, NetworkStream from, NetworkStream to, Limiter limiter)
    {
        // 抱える量に上限を付ける。いっぱいになったら、読む側 (下のループ) が待つ = 送り手のソケットから読まなくなる。
        // 個数ではなくバイト数で数える (小さな応答がたくさん流れるときに、個数の上限で流れを絞ってしまわないように)。
        var queue = Channel.CreateUnbounded<(long releaseAt, byte[] data)>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
        long queued = 0;
        var drained = new SemaphoreSlim(0);
        var forwardHold = _forwardHolds[(int)direction];
        var readHold = _readHolds[(int)direction];

        var writer = Task.Run(async () =>
        {
            await foreach (var (releaseAt, data) in queue.Reader.ReadAllAsync(_cts.Token).ConfigureAwait(false))
            {
                // 筋書きの「転送を保留」: 受け取った分は抱えたまま、先へ流さない (順序は保つ)。
                await forwardHold.WaitAsync(connection, _cts.Token).ConfigureAwait(false);

                // 帯域の上限があるときは、全接続で共有する「次に送ってよい時刻」を進めながら順番を待つ。
                var rate = Volatile.Read(ref _bytesPerSecond);
                var due = rate > 0 ? limiter.Reserve(releaseAt, data.Length, rate) : releaseAt;
                var now = Stopwatch.GetTimestamp();
                if (due > now)
                {
                    await PreciseDelayAsync(Stopwatch.GetElapsedTime(now, due), due).ConfigureAwait(false);
                }

                await to.WriteAsync(data, _cts.Token).ConfigureAwait(false);
                Interlocked.Add(ref queued, -data.Length);
                if (drained.CurrentCount == 0)
                {
                    drained.Release();
                }

                if (direction == Direction.Up)
                {
                    Interlocked.Add(ref _bytesUp, data.Length);
                }
                else
                {
                    Interlocked.Add(ref _bytesDown, data.Length);
                }
            }
        });

        var buffer = new byte[64 * 1024];
        try
        {
            while (true)
            {
                // 筋書きの「読むこと自体を止める」: 送り手のソケットから読まない (送り手の側が詰まる)。
                await readHold.WaitAsync(connection, _cts.Token).ConfigureAwait(false);
                var read = await from.ReadAsync(buffer, _cts.Token).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                var releaseAt = Stopwatch.GetTimestamp() + (long)(_oneWayDelay.TotalSeconds * Stopwatch.Frequency);
                Interlocked.Add(ref queued, read);
                queue.Writer.TryWrite((releaseAt, buffer.AsSpan(0, read).ToArray()));
                while (Interlocked.Read(ref queued) >= MaxQueuedBytes)
                {
                    await drained.WaitAsync(_cts.Token).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            queue.Writer.TryComplete();
        }

        await writer.ConfigureAwait(false);
    }

    // ---------------------------------------------------------------- 筋書き

    private async Task ScenarioLoopAsync()
    {
        var pending = new List<Scenario.Step>(_scenario!.Steps);
        var releases = new List<(double At, Action Release)>();
        try
        {
            while (!_cts.IsCancellationRequested && (pending.Count > 0 || releases.Count > 0))
            {
                var now = Elapsed;
                foreach (var step in pending.ToList())
                {
                    var due = step.Trigger switch
                    {
                        Scenario.TriggerKind.Time => now >= step.Threshold,
                        Scenario.TriggerKind.BytesDown => Interlocked.Read(ref _bytesDown) >= step.Threshold,
                        _ => Interlocked.Read(ref _bytesUp) >= step.Threshold,
                    };
                    if (!due)
                    {
                        continue;
                    }

                    pending.Remove(step);
                    if (Fire(step) is { } release)
                    {
                        releases.Add((now + step.Seconds, release));
                    }
                }

                foreach (var item in releases.Where(r => Elapsed >= r.At).ToList())
                {
                    releases.Remove(item);
                    item.Release();
                }

                await Task.Delay(10, _cts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>筋書きの 1 手を実行する。時間を置いて解除するものは、解除の処理を返す。</summary>
    private Action? Fire(Scenario.Step step)
    {
        var target = step.Connection is { } n ? $"接続 {n}" : "全接続";
        switch (step.Action)
        {
            case Scenario.ActionKind.HoldForward:
            case Scenario.ActionKind.StopRead:
            {
                var hold = (step.Action == Scenario.ActionKind.HoldForward ? _forwardHolds : _readHolds)[(int)step.Direction];
                var what = step.Action == Scenario.ActionKind.HoldForward ? "転送を保留 (読むのは続ける)" : "ソケットから読むのを止める";
                var side = step.Direction == Direction.Down ? "下り (サーバー → アプリ)" : "上り (アプリ → サーバー)";
                hold.Set(step.Connection, held: true);
                Record($"発火: {side} の{what}、{target}" + (step.Seconds > 0 ? $"、{step.Seconds:F1} 秒間" : "、解除なし"));
                if (step.Seconds <= 0)
                {
                    return null;
                }

                return () =>
                {
                    hold.Set(step.Connection, held: false);
                    Record($"解除: {side} の{what}、{target}");
                };
            }

            case Scenario.ActionKind.Close:
            {
                if (step.Seconds > 0)
                {
                    Interlocked.Exchange(ref _refuseUntil, Stopwatch.GetTimestamp() + (long)(step.Seconds * Stopwatch.Frequency));
                }

                List<(int Number, TcpClient[] Sockets)> victims;
                lock (_gate)
                {
                    victims = [.. _connections.Where(c => step.Connection is null || c.Key == step.Connection).Select(c => (c.Key, c.Value))];
                }

                foreach (var (_, sockets) in victims)
                {
                    foreach (var socket in sockets)
                    {
                        try
                        {
                            socket.Close();
                        }
                        catch (Exception)
                        {
                        }
                    }
                }

                Record($"発火: 接続を閉じる、{target} ({string.Join(", ", victims.Select(v => v.Number))})"
                    + (step.Seconds > 0 ? $"、その後 {step.Seconds:F1} 秒は次の接続も受けない" : string.Empty));
                return step.Seconds > 0 ? () => Record("解除: 次の接続を受け付ける") : null;
            }

            case Scenario.ActionKind.Rate:
            {
                var before = Volatile.Read(ref _bytesPerSecond);
                Volatile.Write(ref _bytesPerSecond, step.Value > 0 ? step.Value * 1_000_000 / 8 : 0);
                Record(string.Create(CultureInfo.InvariantCulture,
                    $"発火: 全接続の合計の帯域を {(before > 0 ? (before * 8 / 1e6).ToString("F2", CultureInfo.InvariantCulture) + " Mbit/s" : "制限なし")} から {(step.Value > 0 ? step.Value.ToString("F2", CultureInfo.InvariantCulture) + " Mbit/s" : "制限なし")} に変える"));
                return null;
            }

            default:
                return null;
        }
    }

    private void Record(string text)
    {
        int open;
        lock (_gate)
        {
            open = _connections.Count;
        }

        _record(string.Create(CultureInfo.InvariantCulture,
            $"[中継 t={Elapsed,8:F3}s] {text} — 下り 累計 {Interlocked.Read(ref _bytesDown):N0} バイト / 上り 累計 {Interlocked.Read(ref _bytesUp):N0} バイト / 開いている接続 {open}"));
    }

    /// <summary>
    /// 指定の時刻まで待つ。大半は通常の待ち (CPU を使わない) で過ごし、最後の 2 ms 弱だけ空回りして時刻を合わせる。
    /// </summary>
    private static async Task PreciseDelayAsync(TimeSpan delay, long until)
    {
        var coarse = delay - TimeSpan.FromMilliseconds(2);
        if (coarse > TimeSpan.Zero)
        {
            await Task.Delay(coarse).ConfigureAwait(false);
        }

        while (Stopwatch.GetTimestamp() < until)
        {
            Thread.SpinWait(50);
        }
    }

    /// <summary>方向。</summary>
    public enum Direction
    {
        /// <summary>上り (アプリ → サーバー)。</summary>
        Up,

        /// <summary>下り (サーバー → アプリ)。</summary>
        Down,
    }

    /// <summary>方向ごとに 1 つ、全接続で共有する帯域の順番待ち。</summary>
    private sealed class Limiter
    {
        private readonly object _gate = new();
        private long _nextFreeAt;

        /// <summary>このデータを送り始めてよい時刻を返し、その分だけ回線を予約する。</summary>
        public long Reserve(long notBefore, int bytes, double bytesPerSecond)
        {
            lock (_gate)
            {
                var start = Math.Max(notBefore, _nextFreeAt);
                _nextFreeAt = start + (long)(bytes / bytesPerSecond * Stopwatch.Frequency);
                return start;
            }
        }
    }

    /// <summary>筋書きの「止める」。全接続、または番号を指定した接続を、解除されるまで待たせる。</summary>
    private sealed class Hold
    {
        private readonly object _gate = new();
        private readonly HashSet<int> _connections = [];
        private bool _all;
        private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Set(int? connection, bool held)
        {
            TaskCompletionSource previous;
            lock (_gate)
            {
                if (connection is { } n)
                {
                    _ = held ? _connections.Add(n) : _connections.Remove(n);
                }
                else
                {
                    _all = held;
                }

                previous = _changed;
                _changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            previous.TrySetResult();
        }

        public async ValueTask WaitAsync(int connection, CancellationToken token)
        {
            while (true)
            {
                Task changed;
                lock (_gate)
                {
                    if (!_all && !_connections.Contains(connection))
                    {
                        return;
                    }

                    changed = _changed.Task;
                }

                await changed.WaitAsync(token).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// 中継の筋書き: 時刻または転送バイト数で発火する手の並び。
    /// </summary>
    /// <remarks>
    /// 書き方: 手を <c>;</c> で並べる。手は <c>きっかけ:動作</c>。
    /// <list type="bullet">
    /// <item>きっかけ: <c>t=秒</c> (中継を始めてからの時間)、<c>down=バイト数</c>・<c>up=バイト数</c> (その方向に流した累計。K・M を付けられる)。</item>
    /// <item><c>hold-down=秒</c>・<c>hold-up=秒</c>: その方向の転送を保留し (中継は約 1 MiB まで読んで抱える)、秒数の後に再開する。</item>
    /// <item><c>stopread-down=秒</c>・<c>stopread-up=秒</c>: その方向のソケットから読むこと自体を止め、秒数の後に再開する。</item>
    /// <item><c>close</c>: いまの接続を閉じる。<c>close=秒</c> なら、閉じた後その秒数は次の接続も受けない。</item>
    /// <item><c>rate=Mbit/s</c>: 全接続の合計の帯域を変える (0 で制限なし)。</item>
    /// <item>動作の名前の後に <c>@番号</c> を付けると、その番号の接続だけ (例: <c>hold-down@2=30</c>、<c>close@1</c>)。番号は、つながった順に 1 から。</item>
    /// <item>秒数を 0 または省略した保留・停止は、解除しない。</item>
    /// </list>
    /// 例: <c>down=8M:hold-down=150;t=400:rate=0</c>
    /// </remarks>
    public sealed class Scenario
    {
        private Scenario(IReadOnlyList<Step> steps)
        {
            Steps = steps;
        }

        internal IReadOnlyList<Step> Steps { get; }

        internal enum TriggerKind
        {
            Time,
            BytesDown,
            BytesUp,
        }

        internal enum ActionKind
        {
            HoldForward,
            StopRead,
            Close,
            Rate,
        }

        internal sealed record Step(TriggerKind Trigger, double Threshold, ActionKind Action, Direction Direction, int? Connection, double Seconds, double Value);

        public static Scenario Parse(string text)
        {
            var steps = new List<Step>();
            foreach (var item in text.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var colon = item.IndexOf(':');
                if (colon <= 0)
                {
                    throw new ArgumentException($"筋書きの手は「きっかけ:動作」の形で書いてください: {item}");
                }

                var (triggerName, triggerValue) = SplitPair(item[..colon]);
                var trigger = triggerName switch
                {
                    "t" => TriggerKind.Time,
                    "down" => TriggerKind.BytesDown,
                    "up" => TriggerKind.BytesUp,
                    _ => throw new ArgumentException($"筋書きのきっかけは t=・down=・up= のどれかです: {item}"),
                };
                var threshold = trigger == TriggerKind.Time ? Number(triggerValue, item) : Bytes(triggerValue, item);

                var (actionName, actionValue) = SplitPair(item[(colon + 1)..]);
                int? connection = null;
                var at = actionName.IndexOf('@');
                if (at > 0)
                {
                    connection = int.Parse(actionName[(at + 1)..], CultureInfo.InvariantCulture);
                    actionName = actionName[..at];
                }

                var number = actionValue.Length > 0 ? Number(actionValue, item) : 0;
                steps.Add(actionName switch
                {
                    "hold-down" => new Step(trigger, threshold, ActionKind.HoldForward, Direction.Down, connection, number, 0),
                    "hold-up" => new Step(trigger, threshold, ActionKind.HoldForward, Direction.Up, connection, number, 0),
                    "stopread-down" => new Step(trigger, threshold, ActionKind.StopRead, Direction.Down, connection, number, 0),
                    "stopread-up" => new Step(trigger, threshold, ActionKind.StopRead, Direction.Up, connection, number, 0),
                    "close" => new Step(trigger, threshold, ActionKind.Close, Direction.Down, connection, number, 0),
                    "rate" => new Step(trigger, threshold, ActionKind.Rate, Direction.Down, null, 0, number),
                    _ => throw new ArgumentException($"筋書きの動作が分かりません: {item}"),
                });
            }

            return new Scenario(steps);
        }

        private static (string Name, string Value) SplitPair(string text)
        {
            var equals = text.IndexOf('=');
            return equals < 0 ? (text.Trim(), string.Empty) : (text[..equals].Trim(), text[(equals + 1)..].Trim());
        }

        private static double Number(string text, string item) =>
            double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
                ? value
                : throw new ArgumentException($"筋書きの数値を読めません: {item}");

        private static double Bytes(string text, string item)
        {
            var scale = 1.0;
            if (text.EndsWith('K') || text.EndsWith('k'))
            {
                scale = 1024;
                text = text[..^1];
            }
            else if (text.EndsWith('M') || text.EndsWith('m'))
            {
                scale = 1024 * 1024;
                text = text[..^1];
            }

            return Number(text, item) * scale;
        }
    }

    [DllImport("winmm.dll", ExactSpelling = true)]
    private static extern uint timeBeginPeriod(uint milliseconds);

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _listener.Stop();
        try
        {
            await _acceptLoop.ConfigureAwait(false);
            if (_scenarioLoop is not null)
            {
                await _scenarioLoop.ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
        }

        _cts.Dispose();
    }
}
