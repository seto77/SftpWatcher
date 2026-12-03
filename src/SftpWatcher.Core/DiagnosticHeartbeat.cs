namespace SftpWatcher.Core;

/// <summary>
/// 監視中、一定の間隔 (既定 1 分) で、プロセスの様子と監視の状態を詳しいログに書く。
/// 状態は <see cref="WatcherController.GetStatus"/> で読む (保存先が固まっていても、短い時間で前回の写しを返す作り)。
/// 記録はタイマーのスレッドで行い、監視の処理を待たせない。前の記録がまだ終わっていなければ、今回は飛ばして、そのことを書く。
/// </summary>
public sealed class DiagnosticHeartbeat : IDisposable
{
    public static readonly TimeSpan DefaultInterval = TimeSpan.FromMinutes(1);

    /// <summary>状態の読み出しが、これより長くかかったら、そのことも書く。</summary>
    internal static readonly TimeSpan SlowRead = TimeSpan.FromSeconds(1);

    /// <summary>監視していない間は、この回数に 1 回だけプロセスの様子を書く (放置しているときの増え方を見るため)。</summary>
    private const int IdleEvery = 10;

    private readonly IWatcherLog _log;
    private readonly ITimer _timer;
    private readonly TimeProvider _time;
    private readonly object _gate = new();
    private Func<WatcherStatus?>? _status;
    private int _run;
    private bool _finalWritten;
    private int _busy;
    private long _beats;

    public DiagnosticHeartbeat(IWatcherLog log, TimeSpan? interval = null, TimeProvider? time = null)
    {
        _log = log;
        _time = time ?? TimeProvider.System;
        var period = interval ?? DefaultInterval;
        _timer = _time.CreateTimer(_ => Beat(), null, period, period);
    }

    /// <summary>記録する監視を切り替える (監視を始めたとき)。</summary>
    public void Track(int run, Func<WatcherStatus?> status)
    {
        lock (_gate)
        {
            _run = run;
            _status = status;
            _finalWritten = false;
        }
    }

    /// <summary>1 回ぶんを記録する (タイマーから呼ばれる。試験からも呼ぶ)。</summary>
    public void Beat()
    {
        if (Interlocked.Exchange(ref _busy, 1) == 1)
        {
            _log.Warn("[様子] 前回の様子の記録が、まだ終わっていません (状態の読み出しが戻っていません)。今回は飛ばします。");
            return;
        }

        try
        {
            Func<WatcherStatus?>? status;
            int run;
            lock (_gate)
            {
                status = _finalWritten ? null : _status;
                run = _run;
            }

            var beat = Interlocked.Increment(ref _beats);
            if (status is null)
            {
                if (beat % IdleEvery == 1)
                {
                    _log.Debug(DiagnosticReport.ProcessLine() + " (監視していません)");
                }

                return;
            }

            using var scope = DiagnosticContext.EnterRun(run);
            _log.Debug(DiagnosticReport.ProcessLine());
            var started = _time.GetTimestamp();
            var s = status();
            var took = _time.GetElapsedTime(started);
            if (took >= SlowRead)
            {
                _log.Debug($"[様子] 状態の読み出しに {DiagnosticReport.Span(took)} かかりました。");
            }

            if (s is null)
            {
                return;
            }

            var (written, skipped) = SshNetLogging.Counts;
            _log.Debug(DiagnosticReport.StatusLine(s, _time.GetUtcNow().UtcDateTime) + $"、SSH.NET の記録 {written:N0} 行 (データの行 {skipped:N0} 件は省略)");
            _log.Debug(DiagnosticReport.StatusJsonLine(s));
            if (s.State is WatcherState.Stopped or WatcherState.Error)
            {
                // 止まった後の分は 1 回だけ書いて、次の監視の開始まで休む。
                lock (_gate)
                {
                    if (ReferenceEquals(_status, status))
                    {
                        _finalWritten = true;
                    }
                }
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _log.Debug($"[様子] 記録の途中で失敗しました: {ex}");
        }
        finally
        {
            Volatile.Write(ref _busy, 0);
        }
    }

    public void Dispose() => _timer.Dispose();
}
