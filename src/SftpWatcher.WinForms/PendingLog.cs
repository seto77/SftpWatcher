using SftpWatcher.Core;

namespace SftpWatcher.WinForms;

/// <summary>
/// 画面のログの欄へ、まだ足していない行。取得の側のスレッドが足し、画面の 0.5 秒ごとの更新が取り出す。
/// </summary>
/// <remarks>
/// 以前は上限の無いキューで、画面の更新が止まっている間 (重い操作の途中、休止からの復帰の直後、など) の行を全部貯め、
/// 戻ったときに全部を 1 つの文字列につないで欄へ足していた (欄は 3,000 行までしか残さないので、ほとんどは足した直後に捨てる。
/// codex2 の点検、2026-11-27)。いまは、貯めるのを <c>capacity</c> 行までにし、あふれた古い行は捨てて、捨てた数を返す
/// (画面には 1 行で示す。ログのファイルには、全部が残っている)。1 回に取り出す行数にも上限を置く (残りは次の更新で)。
/// 小窓の知らせに拾う行 (<c>keep</c> が true のもの) は、あふれても捨てずに残す (16 行まで)。
/// </remarks>
internal sealed class PendingLog(int capacity, Func<LogEntry, bool>? keep = null)
{
    private const int MaxKept = 16;
    private readonly object _gate = new();
    private readonly Queue<LogEntry> _entries = new();
    private readonly List<LogEntry> _kept = [];
    private int _dropped;

    /// <summary>まだ取り出していない行が無く、捨てた行の知らせも無い。</summary>
    public bool IsEmpty
    {
        get
        {
            lock (_gate)
            {
                return _entries.Count == 0 && _kept.Count == 0 && _dropped == 0;
            }
        }
    }

    /// <summary>いま貯めている行の数 (試験用)。</summary>
    internal int Count
    {
        get
        {
            lock (_gate)
            {
                return _entries.Count + _kept.Count;
            }
        }
    }

    /// <summary>1 行足す (どのスレッドからでもよい)。上限を超えたら、いちばん古い行を捨てる。</summary>
    public void Add(LogEntry entry)
    {
        lock (_gate)
        {
            if (_entries.Count >= Math.Max(1, capacity))
            {
                var oldest = _entries.Dequeue();
                if (keep?.Invoke(oldest) == true && _kept.Count < MaxKept)
                {
                    _kept.Add(oldest);
                }
                else
                {
                    _dropped++;
                }
            }

            _entries.Enqueue(entry);
        }
    }

    /// <summary>
    /// 古い方から <paramref name="max"/> 行まで取り出す (捨てずに残した行は、その前に付ける)。
    /// <c>Dropped</c> は、前に取り出してから捨てた行の数 (返したら 0 から数え直す)。
    /// </summary>
    public (IReadOnlyList<LogEntry> Entries, int Dropped) Take(int max)
    {
        lock (_gate)
        {
            var entries = new List<LogEntry>(_kept.Count + Math.Min(Math.Max(0, max), _entries.Count));
            entries.AddRange(_kept);
            _kept.Clear();
            for (var i = 0; i < max && _entries.TryDequeue(out var entry); i++)
            {
                entries.Add(entry);
            }

            var dropped = _dropped;
            _dropped = 0;
            return (entries, dropped);
        }
    }
}
