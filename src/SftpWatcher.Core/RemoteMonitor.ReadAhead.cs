using System.Runtime.ExceptionServices;
using SftpWatcher.Core.Sftp;

namespace SftpWatcher.Core;

/// <summary>
/// サブフォルダの中を、同時にいくつも読む (2026-12-04 作者の決定。0.3.1 の後)。
/// </summary>
/// <remarks>
/// <para>
/// サブフォルダ 1 個を読むのに、往復が 3 回ほどかかる (開く・読む・閉じる)。監視を始めた直後・起動し直した直後の全部を読む走査では、
/// これがフォルダの数だけ続く (5,000 個・往復 5 ms で約 86 秒)。そこで、読む順の列 (pending) の先頭から続くフォルダの一覧を、
/// 最大 <see cref="WatchOptions.FolderReadAhead"/> 本まで同時に始め、受けた結果を、これまでと同じ順に 1 つずつ処理する。
/// 処理の順と、1 つずつの後処理 (数の上限、続けて切れたフォルダの記録、省く判断の記録、子のフォルダの追加) は、変えない。
/// 変えるのは、サーバーへの要求を出す時期だけ。読む順の列からは、処理の番が来るまで外さない (数の上限で打ち切ったときは、
/// これまでどおり「入らなかったフォルダ」に入る。codex2 k6 B)。
/// </para>
/// <para>同時に読むのは、次のすべてを満たすフォルダだけ (1 つでも欠ければ、これまでどおり 1 つずつ、ほかの一覧と重ねずに読む):</para>
/// <list type="bullet">
/// <item>読むと決めたフォルダの列 (pending) にあり、その先頭から、条件を満たすものだけが続いている (条件を満たさないものが来たら、
/// その先は始めない。そのため、条件を満たさないフォルダを読むときは、ほかの一覧は走っていない)。</item>
/// <item>種別の確かめ (Probe)・リンク・リンクの先の下・順繰りの読み直し・後回し (late) のどれでもない。</item>
/// <item>走査の始め (省く仕組みの記録が無い走査では、初めてサブフォルダを読むとき) に、中に落ち着いていないファイル (完成待ち・
/// 取得待ち・取り直し・内容の読み直しの途中など。<see cref="FileStateTracker.BusyFolders"/>) が無かった。または、あっても待っているだけ
/// (完成待ち・転送待ち・転送中・取得したばかりのものだけ) で、前に中を最後まで読んだときから、中の名前が増えも減りもしていない
/// (<see cref="IsWaitingFolder"/>。0.3.6。それまでは、こうしたフォルダも 1 つずつ読んでいたので、取得待ちが何万件もある間は、走査が長くなった)。</item>
/// <item>前に同時に読んだとき、受けておく量 (<see cref="ReadAheadEntryLimit"/>) を超えなかった (<see cref="_bigFolders"/>)。</item>
/// <item>中を読んでいる途中で接続が切れた記録が無い (<see cref="_folderDrops"/>)。</item>
/// <item>この接続で、取得元の一覧に先行発行が働いた (逐次の一覧に落ちた接続・逐次へ切り替えている間は使わない。codex2 k8 B)。</item>
/// <item>同時に読んで失敗した後の、休みの間ではない (下)。</item>
/// </list>
/// <para>
/// 見た時刻: 先に受けた一覧を後で処理すると、ファイルを見た時刻が実際より遅く記録される。完成待ちのファイルでは、それで安定待ちを
/// 満たしたことになりかねない (codex2 k6 A1)。そこで、同時に読んだ一覧の項目は、読み始めた時刻を添えて状態管理へ渡し、同じ大きさ・
/// 日時を見たときの判定は、その時刻で行う (<see cref="FileStateTracker.Observe"/> の seenAt。変わったのを見たときは、処理した時刻で
/// 測り直すので、待つ時間は長くなる側)。走査の途中で、ほかの仕組み (個別の確認・転送の前後の確認) がファイルの状態を変えても、
/// この時刻より後に始まった安定待ちを、この一覧で満たすことはない (codex2 k8 B)。また、読み始めた後に、ほかの仕組みが状態・覚えている
/// 大きさと日時を変えた追跡には、この一覧の大きさ・日時を当てはめない (名前が見えたことだけを使う。seenSeq。0.3.6、codex2 f2 B:
/// 例えば、取得を終えたファイルに、取得前の大きさを「取得後に変わった」として記録しない)。
/// フォルダの記録の時間 (覚えるまでの 90 秒・名前が欠けたままの 10 分・増えたままの 2 分) も、満了の判定は読み始めた時刻で行う。
/// </para>
/// <para>
/// 同時に読んだ一覧が、接続断・サーバーの一般のエラー・思わぬ例外で終わったら、同時に読むのを休む (10 分、次は 1 時間、3 回目からは
/// この監視の間ずっと。前の失敗から 1 日失敗しなければ、回数を数え直す)。同時の要求を受け付けきれないサーバーで、切断を繰り返さないため (codex2 k8 B)。接続断は、どのフォルダの
/// 回数にも数えない (応答しないフォルダが 1 つあると、1 つずつ処理するサーバーでは、後ろの要求も巻き添えで止まり、どれのせいか
/// 決められない)。休みの間は 1 つずつ読むので、応答しないフォルダは、そこで、これまでどおり数えられる。サーバーの一般のエラーで
/// 終わった一覧は、その場で単独で読み直す (同時に読んだせいなら、単独では読める)。
/// </para>
/// <para>
/// 受けておく量: 1 本の一覧で <see cref="ReadAheadEntryLimit"/> 件まで。それより多いフォルダは、単独で読み直す (大きな一覧を
/// いくつもメモリに抱えない。単独なら、届いた順に処理する)。超えた一覧も最後まで読む (途中でやめると、後始末を待つ期限が 5 秒に
/// なり、応答の遅い回線では接続を張り直すことになる。codex2 k9 B)。超えたフォルダは覚えて、次からは同時に読まない
/// (1 つずつ読んで量に収まったら外す)。
/// </para>
/// <para>
/// 弱い点 (codex2 k9): 同時に読んだフォルダは、一覧を読み終えてから処理するので、その中の新しいファイルを見つけるのは、一覧 1 本を
/// 読む時間だけ遅れる (中の名前が増えていくフォルダ、つまり書いている途中の Run は、同時に読まないので遅れない。ただし、
/// 監視を始めた直後と、Run のフォルダを初めて読むときは、まだ追跡している名前が無いので同時に読む。同じ名前のまま書き足している
/// ファイルだけのフォルダは、待っているだけとして同時に読むので、書き足しに気付くのが同じだけ遅れる)。
/// 受けておく量を初めて超えたフォルダは、受けた分を手放し、同時に始めたほかの一覧を待ってから読み直すので、さらに遅れる
/// (その間に現れて消えるファイルは見つけられない。codex2 k10 A。標準の形の Run は 2 件なので当たらない)。
/// 数の上限で打ち切った走査では、始めたまま要らなくなった一覧も、終わるまで待ってから抜ける (取り消すと、後始末の期限が短くなる)。
/// </para>
/// </remarks>
internal sealed partial class RemoteMonitor
{
    /// <summary>同時に読む一覧 1 本で、受けておく項目の数の上限。超えるフォルダは、単独で読み直す。</summary>
    internal const int ReadAheadEntryLimit = 2000;

    /// <summary>同時に読んで失敗した後、同時に読むのを休む時間 (1 回目・2 回目。3 回目からは、この監視の間ずっと)。</summary>
    internal static readonly TimeSpan[] ReadAheadPauses = [TimeSpan.FromMinutes(10), TimeSpan.FromHours(1)];

    /// <summary>
    /// 前の失敗から、これだけ同時に読んで失敗しなければ、失敗の回数を数え直す (時々の失敗が何日もかけて積もり、
    /// ずっと 1 つずつ読むことにならないように)。
    /// </summary>
    internal static readonly TimeSpan ReadAheadForgive = TimeSpan.FromHours(24);

    /// <summary>1 回の走査の中で、同時に読んでいる一覧。</summary>
    private sealed class ReadAhead(Func<(HashSet<string> Busy, HashSet<string> Hot)> folders, int limit, CancellationToken scan) : IDisposable
    {
        // 走査が取り消されたら、同時に読んでいる一覧も取り消す。
        private readonly CancellationTokenSource _stop = CancellationTokenSource.CreateLinkedTokenSource(scan);
        private (HashSet<string> Busy, HashSet<string> Hot)? _folders;

        /// <summary>
        /// 中に落ち着いていないファイルがあるフォルダ。省く仕組みが走査の始めに調べていればそれを、無ければ、
        /// 初めて要るときに調べる (サブフォルダの無い取得元では調べない。調べるには、追跡している名前を全部なめる。codex2 k9 A)。
        /// </summary>
        public HashSet<string> Busy => (_folders ??= folders()).Busy;

        /// <summary>落ち着いていないフォルダのうち、待っているだけではないもの (同時には読まない。<see cref="FileStateTracker.BusyFolders"/> の hot)。</summary>
        public HashSet<string> Hot => (_folders ??= folders()).Hot;

        /// <summary>同時に走らせる一覧の数の上限 (いま処理するフォルダを含む)。</summary>
        public int Limit => limit;

        /// <summary>始めた一覧 (フォルダの相対パスごと)。処理の番が来たら取り出す。</summary>
        public Dictionary<string, Task<FolderRead>> Started { get; } = new(StringComparer.Ordinal);

        /// <summary>同時に読んだ一覧が失敗した。この走査では、もう新しく始めない (始めた分は、番が来たら使う)。</summary>
        public bool Stopped;

        public CancellationToken Token => _stop.Token;

        public void Cancel()
        {
            try
            {
                _stop.Cancel();
            }
            catch (AggregateException)
            {
                // 取り消しの通知の先で例外が出ても、走査の後始末は続ける。
            }
        }

        public void Dispose() => _stop.Dispose();
    }

    /// <summary>
    /// 先に受けた一覧 1 本: 読み始めた時刻 (単調時計)、そのときの追跡の変更の通し番号 (<see cref="TrackedFile.ChangeSeqNow"/>)、受けた項目、
    /// 終わり方 (例外。最後まで読めたら null)、受けておく量を超えたか、一覧の計測 (この一覧のものと確かめられたときだけ)。
    /// </summary>
    private sealed record FolderRead(long Began, long BeganSeq, List<RemoteEntry> Entries, ExceptionDispatchInfo? Error, bool Overflow, ListingMeasurement? Measurement);

    // 同時に読むのを休む期限 (単調時計。0 なら休んでいない)、同時に読んで失敗した回数、最後に失敗した時刻。走査の流れの中だけで触る。
    private long _readAheadPausedUntil;
    private int _readAheadFailures;
    private long _readAheadFailedAt;

    // 同時に読んだら、受けておく量を超えたフォルダ。次からは同時に読まない (1 つずつ読んで、量を超えなかったら外す)。走査の流れの中だけで触る。
    private readonly HashSet<string> _bigFolders = new(StringComparer.Ordinal);

    /// <summary>同時に読む仕組みを使う設定か (設定の「一覧取得を高速化する」を外しているときは使わない)。</summary>
    private bool ReadAheadWanted => _options.FolderReadAhead > 1 && _options.ListPipelineDepth > 1;

    /// <summary>取得元の一覧を読み終えたところで、同時に読む材料を用意する (使わないなら null)。</summary>
    /// <param name="session">接続 (取得元の一覧に、先行発行が働いたか)。</param>
    /// <param name="depth">この走査の一覧の深さ。</param>
    /// <param name="pass">省く判断の材料 (あれば、その中の、落ち着いていないフォルダを使い回す)。</param>
    /// <param name="cancellationToken">走査の取り消し。</param>
    private ReadAhead? BeginReadAhead(ISftpSession session, int depth, FolderPass? pass, CancellationToken cancellationToken)
    {
        if (!ReadAheadWanted || depth <= 1 || !session.LastListingWasPipelined
            || (_readAheadPausedUntil != 0 && _time.GetTimestamp() < _readAheadPausedUntil))
        {
            return null;
        }

        var known = pass is { BusyKnown: true } ? (pass.Busy, pass.Hot) : ((HashSet<string> Busy, HashSet<string> Hot)?)null;
        return new ReadAhead(() => known ?? Measure(), _options.FolderReadAhead, cancellationToken);

        (HashSet<string> Busy, HashSet<string> Hot) Measure()
        {
            var hot = new HashSet<string>(StringComparer.Ordinal);
            return (_tracker.BusyFolders(FolderSkip.Quiet, hot), hot);
        }
    }

    /// <summary>このフォルダを、ほかの一覧と同時に読んでよいか。</summary>
    private bool CanReadAhead(in FolderItem item, ReadAhead ahead, long scanId) =>
        !ahead.Stopped
        && !item.Probe && !item.Link && !item.UnderLink && !item.Rotation
        && (!ahead.Busy.Contains(item.Folder) || IsWaitingFolder(item, ahead, scanId))
        && !_folderDrops.ContainsKey(item.Folder)
        && (_bigFolders.Count == 0 || !_bigFolders.Contains(item.Folder));

    /// <summary>
    /// 落ち着いていないが、待っているだけのフォルダか (同時に読んでよい。2026-12-05 作者の決定): 中の追跡が、完成待ち・転送待ち・転送中・
    /// 取得したばかりのものだけで (<see cref="ReadAhead.Hot"/> に無い)、前に中を最後まで読んだときから、親の一覧の更新日時も大きさも
    /// 変わっていない (中の名前が増えも減りもしていない。書いている途中で、ファイルが増えていく Run は、これまでどおり 1 つずつ読み、
    /// 新しいファイルを見つけるのを遅らせない)。
    /// </summary>
    /// <remarks>
    /// 先に受けた一覧を後で処理する間に、ほかの経路 (個別の確認・転送) が追跡を変えることがある。その追跡には、一覧の大きさ・日時を
    /// 当てはめない (<see cref="FileStateTracker.Observe"/> の seenSeq)。完成待ちの判定は、これまでどおり読み始めた時刻で行う (seenAt)。
    /// </remarks>
    private bool IsWaitingFolder(in FolderItem item, ReadAhead ahead, long scanId) =>
        item.Plain && item.Modified > DateTime.UnixEpoch
        && !ahead.Hot.Contains(item.Folder)
        && _folderRecords.TryGetValue(item.Folder, out var record)
        && record.SeenScan == scanId && record.ListedAt != 0 && record.LastNames is not null
        && record.LastTicks == record.SeenTicks && record.LastSize == record.SeenSize;

    /// <summary>
    /// いま処理するフォルダ (<paramref name="current"/>。列から取り出し済み) と、列の先頭から続く、同時に読んでよいフォルダの一覧を、
    /// 上限まで始める。数の上限 (<see cref="FolderLimit"/>) の枠を超える位置のものは始めない。
    /// </summary>
    private void FillReadAhead(ISftpSession session, int depth, ReadAhead ahead, in FolderItem current, Queue<FolderItem> pending, TreeWalk walk)
    {
        Start(current.Folder);
        if (ahead.Stopped)
        {
            return;
        }

        // いま処理するものを含めて、この走査でまだ読める数。
        var room = FolderLimit - (walk.Folders + walk.Skipped.Count + walk.Unreadable.Count);
        var position = 1;
        foreach (var next in pending)
        {
            if (ahead.Started.Count >= ahead.Limit || position >= room || !CanReadAhead(next, ahead, walk.ScanId))
            {
                break;
            }

            Start(next.Folder);
            position++;
        }

        void Start(string folder)
        {
            if (!ahead.Started.ContainsKey(folder))
            {
                ahead.Started.Add(folder, ReadFolderAsync(session, PathOf(folder), depth, ahead.Token));
            }
        }
    }

    /// <summary>一覧 1 本を、最後まで (または例外まで) 受ける。例外は投げずに、結果に入れて返す。</summary>
    private async Task<FolderRead> ReadFolderAsync(ISftpSession session, string path, int depth, CancellationToken cancellationToken)
    {
        // 通し番号は、時刻より先に控える (控えた後、要求を出すまでに変わった追跡には、この一覧を当てはめない側に倒す)。
        var beganSeq = TrackedFile.ChangeSeqNow;
        var began = _time.GetTimestamp();
        var entries = new List<RemoteEntry>();
        var overflow = false;
        try
        {
            await foreach (var entry in session.ListDirectoryAsync(path, depth, cancellationToken).ConfigureAwait(false))
            {
                if (overflow)
                {
                    continue;
                }

                if (entries.Count >= ReadAheadEntryLimit)
                {
                    // 大きなフォルダ。受けた分は手放し、番が来たら単独で読み直す。一覧は最後まで読む (途中でやめると、後始末を待つ期限が
                    // 短くなり、応答の遅い回線では、接続を張り直すことになる。codex2 k9 B)。
                    overflow = true;
                    entries = [];
                    continue;
                }

                entries.Add(entry);
            }

            // 接続ごとの計測は、最後に終わった一覧のもの。同時に終わったほかの一覧のものかもしれないので、項目の数が合うときだけ使う。
            var measured = !overflow && session.LastListing is { } listing && listing.Entries == entries.Count ? listing : null;
            return new FolderRead(began, beganSeq, entries, null, overflow, measured);
        }
        catch (Exception ex)
        {
            return new FolderRead(began, beganSeq, entries, ExceptionDispatchInfo.Capture(ex), overflow, null);
        }
    }

    /// <summary>
    /// 処理の番が来たフォルダの一覧を受け取る。null なら、単独で読み直す (受けておく量を超えた・サーバーの一般のエラーで終わった)。
    /// 接続断・思わぬ例外で終わっていたら、同時に読むのを休み、どのフォルダの回数にも数えない (<see cref="TreeWalk.Current"/> を null に)。
    /// </summary>
    private async Task<FolderRead?> TakeReadAsync(ReadAhead ahead, string folder, TreeWalk walk, long scanId)
    {
        var task = ahead.Started[folder];
        ahead.Started.Remove(folder);
        var read = await task.ConfigureAwait(false);
        if (read.Overflow)
        {
            // 次からは、同時に読まない (受けておく量を超えるフォルダを、走査のたびに 2 回読まない)。
            _bigFolders.Add(folder);
        }

        switch (read.Error?.SourceException)
        {
            case null:
            case RemoteNotFoundException:
            case RemoteAccessDeniedException:
                // 最後まで読めた、またはこのフォルダだけの事情 (無くなっていた・権限が無い)。これまでどおりに扱う。
                // 受けておく量を超えていたら、単独で読み直す。
                if (read.Overflow)
                {
                    return null;
                }

                walk.Together++;
                return read;

            case OperationCanceledException:
                // 取り消し。これまでどおりに扱う。
                walk.Together++;
                return read;

            case RemoteOperationException ex:
                // サーバーの一般のエラー。同時の要求を受け付けきれないサーバーかもしれない。休んで、このフォルダは単独で読み直す。
                PauseReadAhead(ahead, scanId, folder, ex);
                return null;

            case var ex:
                // 接続断、または思わぬ例外。どのフォルダのせいかは決めない (休みの間の、1 つずつの走査で数える)。
                PauseReadAhead(ahead, scanId, folder, ex);
                walk.Current = null;
                walk.Together++;
                return read;
        }
    }

    /// <summary>同時に読んだ一覧が失敗した。この走査では新しく始めず、しばらく同時に読むのを休む。</summary>
    private void PauseReadAhead(ReadAhead ahead, long scanId, string folder, Exception ex)
    {
        if (ahead.Stopped)
        {
            // 同じ走査の中で、同時に始めていたほかの一覧も失敗した。数えるのは、走査ごとに 1 回。
            return;
        }

        ahead.Stopped = true;
        var now = _time.GetTimestamp();
        if (_readAheadFailures > 0 && _time.GetElapsedTime(_readAheadFailedAt, now) >= ReadAheadForgive)
        {
            _readAheadFailures = 0;
        }

        _readAheadFailedAt = now;
        _readAheadFailures++;
        var what = $"走査 #{scanId}: サブフォルダ {PathOf(folder)} を、ほかのフォルダと同時に読んでいる途中で失敗しました ({DiagnosticText.Kind(ex)}: {DiagnosticText.OneLine(ex.Message)})。";
        if (_readAheadFailures <= ReadAheadPauses.Length)
        {
            var pause = ReadAheadPauses[_readAheadFailures - 1];
            _readAheadPausedUntil = now + (long)(pause.TotalSeconds * _time.TimestampFrequency);
            _log.Debug(what + $" {pause.TotalMinutes:0} 分の間、サブフォルダを 1 つずつ読みます。");
        }
        else
        {
            _readAheadPausedUntil = long.MaxValue;
            _log.Warn($"サブフォルダを同時に読むと、失敗が続きました ({_readAheadFailures} 回)。この監視の間は、サブフォルダを 1 つずつ読みます (走査に時間がかかります)。");
            _log.Debug(what);
            SetAdjustment("read-ahead", "サブフォルダを 1 つずつ読んでいます (同時に読むと、失敗が続いたため)。走査に時間がかかります");
        }
    }

    /// <summary>走っている一覧が終わるのを待つ (結果は捨てない)。単独で読む前に、ほかの一覧と重ならないようにする。</summary>
    private static async Task DrainReadAheadAsync(ReadAhead ahead)
    {
        if (ahead.Started.Count > 0)
        {
            await Task.WhenAll(ahead.Started.Values).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 走査の一覧を終える。始めたまま処理しなかった一覧 (数の上限の打ち切り・例外・取り消し) を、終わるまで待ってから抜ける
    /// (接続を、要求が残ったまま次へ渡さない。例外や取り消しで抜けるときは、先に取り消す)。
    /// </summary>
    private static async Task EndReadAheadAsync(ReadAhead? ahead, bool cancel)
    {
        if (ahead is null)
        {
            return;
        }

        try
        {
            if (ahead.Started.Count > 0)
            {
                if (cancel)
                {
                    ahead.Cancel();
                }

                await Task.WhenAll(ahead.Started.Values).ConfigureAwait(false);
                ahead.Started.Clear();
            }
        }
        finally
        {
            ahead.Dispose();
        }
    }

    /// <summary>
    /// 先に受けた一覧を、項目ごとに流す。最後まで流したら、受けたときの例外を、同じ場所で投げる。走査が取り消されたら、そこで止める
    /// (サーバーから読む一覧と同じに。受け終えた一覧の残りで、取り消された走査を最後まで進めない。codex2 k9 B)。
    /// </summary>
    private sealed class Replay(FolderRead read, CancellationToken cancellationToken) : IAsyncEnumerator<RemoteEntry>
    {
        private int _next = -1;

        public RemoteEntry Current => read.Entries[_next];

        public ValueTask<bool> MoveNextAsync()
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_next + 1 < read.Entries.Count)
            {
                _next++;
                return ValueTask.FromResult(true);
            }

            read.Error?.Throw();
            return ValueTask.FromResult(false);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
