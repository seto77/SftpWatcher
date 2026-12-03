namespace SftpWatcher.Core;

/// <summary>ある時点の計測値をまとめて読んだもの (画面表示用)。</summary>
public readonly record struct MetricsSnapshot(
    bool ScanInProgress,
    int ScanProgress,
    DateTime? LastSuccessfulScan,
    TimeSpan? LastScanDuration,
    TimeSpan? ActualScanInterval,
    bool? PipelinedListing,
    int FilesDownloaded,
    int Errors,
    bool DiskSpaceLow,
    long TotalBytes);

/// <summary>
/// 走査と転送の計測値。走査・転送のスレッドから書き、画面のスレッドから読むので、すべてロックの中で扱う。
/// </summary>
public sealed class WatcherMetrics
{
    private const int SampleCapacity = 2000;

    private readonly object _gate = new();
    private readonly TimeProvider _time;
    private readonly Queue<(long At, long Bytes)> _speedSamples = new();
    private readonly List<double> _scanSeconds = [];
    private readonly List<double> _availableSeconds = [];
    private readonly List<double> _queueSeconds = [];
    private readonly List<double> _transferSeconds = [];
    private long _totalBytes;
    private long _lastScanStartAt;

    // いまの接続で、一覧を最初に最後まで読めた時刻 (まだなら null)。
    private long? _liveSince;

    // その次の走査を始めた時刻 (まだなら null)。これ以後に見つけたファイルを「新着」に数える。
    private long? _liveFrom;

    public WatcherMetrics(TimeProvider? time = null)
    {
        _time = time ?? TimeProvider.System;
    }

    // ---- 走査 ----
    public bool ScanInProgress { get; private set; }

    /// <summary>走査中に、これまでに列挙した対象ファイルの件数 (途中経過であり、確定値ではない)。</summary>
    public int ScanProgress { get; private set; }

    public DateTime? LastSuccessfulScan { get; private set; }

    /// <summary><see cref="LastSuccessfulScan"/> と同じ時刻の UTC 版 (経過時間の計算と、記録に使う)。</summary>
    public DateTime? LastSuccessfulScanUtc { get; private set; }

    /// <summary>
    /// 監視中に新しく見つけた画像が、最後に手元へ確定した時刻 (UTC)。まだ 1 件も無ければ null。
    /// 監視を始めたときに溜まっていた分、再接続の直後に追い付いた分、取り直しでは進めない (<see cref="NewFileSaved"/>)。
    /// </summary>
    public DateTime? LastNewArrivalSavedUtc { get; private set; }

    /// <summary><see cref="LastNewArrivalSavedUtc"/> を進めた件数 (この監視の中で確定した新着の数)。</summary>
    public int NewArrivalsSaved { get; private set; }

    public TimeSpan? LastScanDuration { get; private set; }

    /// <summary>直前の走査の開始から今回の走査の開始までの実際の間隔。</summary>
    public TimeSpan? ActualScanInterval { get; private set; }

    public int LastScanEntries { get; private set; }

    public int LastScanMatched { get; private set; }

    public int ScanCount { get; private set; }

    public int ScanFailures { get; private set; }

    /// <summary>直近の一覧取得が READDIR の先行発行で行われたか。</summary>
    public bool? PipelinedListing { get; set; }

    // ---- 転送 ----
    public int FilesDownloaded { get; private set; }

    /// <summary>
    /// 取得した内容と保存先の既存ファイルを見比べ、一致したので既存のものを採用した件数。
    /// 新しいファイルは置いていないので、<see cref="FilesDownloaded"/> や待ち時間・転送時間の統計には数えない。
    /// </summary>
    public int ExistingFilesVerified { get; private set; }

    public int Errors { get; private set; }

    public bool DiskSpaceLow { get; set; }

    /// <summary>空きが足りずに転送を止めたときに測った、保存先の空き (バイト。測れなければ負)。足りているときは使わない。</summary>
    public long DiskFreeWhenLow { get; set; } = -1;

    public long TotalBytes
    {
        get
        {
            lock (_gate)
            {
                return _totalBytes;
            }
        }
    }

    public void ScanStarted()
    {
        var now = _time.GetTimestamp();
        lock (_gate)
        {
            if (_lastScanStartAt != 0)
            {
                ActualScanInterval = _time.GetElapsedTime(_lastScanStartAt, now);
            }

            _lastScanStartAt = now;
            if (_liveSince is not null)
            {
                // 一覧を最後まで読めた後の、最初の走査。ここから先に見つけたものが「新着」。
                _liveFrom ??= now;
            }

            ScanInProgress = true;
            ScanProgress = 0;
        }
    }

    public void ScanProgressed(int matched)
    {
        // 走査のループから 1 件ごとに呼ばれるので、ロックは取らない (int の代入は途中の値が見えても害が無い)。
        ScanProgress = matched;
    }

    public void ScanSucceeded(TimeSpan duration, int entries, int matched)
    {
        lock (_gate)
        {
            ScanInProgress = false;
            ScanCount++;
            LastSuccessfulScan = _time.GetLocalNow().DateTime;
            LastSuccessfulScanUtc = _time.GetUtcNow().UtcDateTime;
            _liveSince ??= _time.GetTimestamp();
            LastScanDuration = duration;
            LastScanEntries = entries;
            LastScanMatched = matched;
            Add(_scanSeconds, duration.TotalSeconds);
        }
    }

    public void ScanFailed()
    {
        lock (_gate)
        {
            ScanInProgress = false;
            ScanFailures++;
        }
    }

    public void BytesTransferred(int count)
    {
        Interlocked.Add(ref _totalBytes, count);
    }

    public void FileDownloaded(TimeSpan sinceDiscovery, TimeSpan queueDwell, TimeSpan transferTime, bool isBacklog)
    {
        lock (_gate)
        {
            FilesDownloaded++;
            Add(_queueSeconds, queueDwell.TotalSeconds);
            Add(_transferSeconds, transferTime.TotalSeconds);
            if (!isBacklog)
            {
                // 監視開始より前から溜まっていた分は、待ち時間が「遅延」の意味を持たないので数えない。
                Add(_availableSeconds, sinceDiscovery.TotalSeconds);
            }
        }
    }

    /// <summary>
    /// 新しい接続を試みる前に呼ぶ。次に一覧を最後まで読めるまでの間に見つけた・確定したファイルは、
    /// 切れている間に溜まった分 (追い付き分) なので、「新着」には数えない。
    /// </summary>
    public void ConnectionAttemptStarted() => ConnectionLost();

    /// <summary>
    /// いまの接続が使えなくなった (失敗で打ち切った)。「一覧を最後まで読めた」の印を、接続を閉じ終わるのを待たずに落とす
    /// (閉じる処理が戻らない間、画面に「監視中」の根拠を残さないため)。
    /// </summary>
    public void ConnectionLost()
    {
        lock (_gate)
        {
            _liveSince = null;
            _liveFrom = null;
        }
    }

    /// <summary>取得した後でサーバー側が変わったファイルを取り直した件数 (自動と手動の合計。<see cref="FilesDownloaded"/> には数えない)。</summary>
    public int FilesRefetched { get; private set; }

    /// <summary>上のうち、自動で取り直した件数。</summary>
    public int AutoRefetched { get; private set; }

    /// <summary>
    /// 取り直しで、古い方を退避して置き換えた件数 / 入れ替えから手を引き、新しい方を pending に置いた件数。
    /// </summary>
    public int RefetchReplaced { get; private set; }

    public int RefetchDeferred { get; private set; }

    /// <summary>
    /// 通常の転送でファイルを 1 つ確定した。監視中に新しく見つけたものなら、「新着保存」の時刻を進める。
    /// </summary>
    /// <param name="sinceDiscovery">最初に見つけてから確定するまでの時間。</param>
    /// <returns>新着として数えたら true。</returns>
    /// <remarks>
    /// 「新着」は、いまの接続で一覧を最後まで読めた後の走査で、初めて見つけたファイル。それより前に見つけたもの
    /// (監視を始めたときに溜まっていた分、再接続の直後の追い付き分、切れる前に見つけて切断で転送をやり直したもの) は数えない。
    /// 画面の「新着保存 ○秒前」が、過去の分を取っているだけで進んでしまい、いま画像が届いていると誤解させないため。
    /// <para>
    /// 見つけた時刻は「いま - 発見からの時間」で求めるので、確定からこの呼び出しまでにかかった分だけ、実際より後にずれる。
    /// 境目を「一覧を読み終えた時刻」ではなく「その次の走査を始めた時刻」に置いているのは、そのずれで、
    /// 読み終える直前に見つけた追い付き分を新着と数えてしまわないため (2 つの時刻の間には、走査の待ち時間ぶんの余裕がある)。
    /// </para>
    /// </remarks>
    public bool NewFileSaved(TimeSpan sinceDiscovery)
    {
        var now = _time.GetTimestamp();
        lock (_gate)
        {
            if (_liveFrom is not { } from || _time.GetElapsedTime(from, now) < sinceDiscovery)
            {
                return false;
            }

            LastNewArrivalSavedUtc = _time.GetUtcNow().UtcDateTime;
            NewArrivalsSaved++;
            return true;
        }
    }

    /// <summary>
    /// 2 つの時計 (正常走査・新着保存) に使う値を、ロックの中でまとめて読む。
    /// 最後の項目は、いまの接続で一覧を最後まで読めたことがあるか (再接続のたびに false へ戻る)。
    /// </summary>
    public (DateTime? LastSuccessfulScanUtc, DateTime? LastNewArrivalSavedUtc, int NewArrivalsSaved, bool ScanSucceededThisConnection) ArrivalSnapshot()
    {
        lock (_gate)
        {
            return (LastSuccessfulScanUtc, LastNewArrivalSavedUtc, NewArrivalsSaved, _liveSince is not null);
        }
    }

    /// <summary>
    /// 取り直しを 1 件終えた。新しい画像の取得ではないので、取得の件数や、発見から確定までの時間の統計には入れない
    /// (最初に見つけた時刻から数えると、とても長い「遅延」に見えてしまう)。
    /// </summary>
    public void FileRefetched(bool auto, bool replaced)
    {
        lock (_gate)
        {
            FilesRefetched++;
            if (auto)
            {
                AutoRefetched++;
            }

            if (replaced)
            {
                RefetchReplaced++;
            }
            else
            {
                RefetchDeferred++;
            }
        }
    }

    public void ExistingFileVerified()
    {
        lock (_gate)
        {
            ExistingFilesVerified++;
        }
    }

    public void ErrorOccurred()
    {
        lock (_gate)
        {
            Errors++;
        }
    }

    /// <summary>画面に出す値を、ロックの中でまとめて読む。</summary>
    public MetricsSnapshot Snapshot()
    {
        lock (_gate)
        {
            return new MetricsSnapshot(
                ScanInProgress,
                ScanProgress,
                LastSuccessfulScan,
                LastScanDuration,
                ActualScanInterval,
                PipelinedListing,
                FilesDownloaded,
                Errors,
                DiskSpaceLow,
                Interlocked.Read(ref _totalBytes));
        }
    }

    /// <summary>直近およそ 5 秒の転送速度 (バイト/秒)。画面の更新のたびに呼ぶ。</summary>
    public double SampleSpeed()
    {
        var now = _time.GetTimestamp();
        var total = Interlocked.Read(ref _totalBytes);
        lock (_gate)
        {
            _speedSamples.Enqueue((now, total));
            while (_speedSamples.Count > 2 && _time.GetElapsedTime(_speedSamples.Peek().At, now) > TimeSpan.FromSeconds(5))
            {
                _speedSamples.Dequeue();
            }

            var (firstAt, firstBytes) = _speedSamples.Peek();
            var seconds = _time.GetElapsedTime(firstAt, now).TotalSeconds;
            return seconds > 0.2 ? (total - firstBytes) / seconds : 0;
        }
    }

    public (double Median, double P95, double Max, int Count) ScanStats() => Summarize(_scanSeconds);

    /// <summary>監視開始後に現れたファイルについて、発見からローカル確定までの秒数。</summary>
    public (double Median, double P95, double Max, int Count) AvailableStats() => Summarize(_availableSeconds);

    /// <summary>転送待ちに入ってから転送が始まるまでの秒数。</summary>
    public (double Median, double P95, double Max, int Count) QueueStats() => Summarize(_queueSeconds);

    /// <summary>1 ファイルの転送 (検証と確定を含む) にかかった秒数。</summary>
    public (double Median, double P95, double Max, int Count) TransferStats() => Summarize(_transferSeconds);

    private (double, double, double, int) Summarize(List<double> source)
    {
        double[] sorted;
        lock (_gate)
        {
            if (source.Count == 0)
            {
                return (0, 0, 0, 0);
            }

            sorted = [.. source];
        }

        Array.Sort(sorted);
        return (Rank(sorted, 0.5), Rank(sorted, 0.95), sorted[^1], sorted.Length);
    }

    /// <summary>
    /// 並べた値の、割合 <paramref name="q"/> の値 (最近順位法: 小さい方から数えて ⌈q × 件数⌉ 番目)。中央値と 95 パーセンタイルを
    /// 同じ決め方で取るので、件数が少なくても 95 パーセンタイルが中央値より小さくならない (以前は、中央値を [件数 / 2]、
    /// 95 パーセンタイルを [(件数 − 1) × 0.95] の切り捨てで取っていて、2 件なら中央値 = 大きい方、95 パーセンタイル = 小さい方になった)。
    /// </summary>
    internal static double Rank(double[] sorted, double q) =>
        sorted[Math.Clamp((int)Math.Ceiling(q * sorted.Length) - 1, 0, sorted.Length - 1)];

    private static void Add(List<double> list, double value)
    {
        // 長時間運転でも増え続けないよう、古い半分を捨てる。
        if (list.Count >= SampleCapacity)
        {
            list.RemoveRange(0, SampleCapacity / 2);
        }

        list.Add(value);
    }
}
