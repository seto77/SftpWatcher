using System.Globalization;
using System.Text;

namespace SftpWatcher.Core;

public sealed partial class LocalFileStore
{
    // ---- 実行中の印 ----
    // 監視の開始時 (保存先の準備が済んだとき) に、保存先の作業用フォルダへ「実行中」の印のファイルを置き、正常に閉じたときだけ消す。
    // 印が残っていた起動は、前回の実行が正常に終わっていない (強制終了・電源断、または必要な記録を書けないまま終わった)。
    // 「書けなかった」と分かった後で印を書く、という作りにはしない — 書けない状態では、その印も書けないかもしれないので、先に置いておく。
    private const string RunningMarkerName = "running";

    // 履歴の中の、正常に閉じた時刻の行 (注釈の形なので、この行を知らない読み手は読み飛ばす)。
    private const string ClosedLinePrefix = "# closed\t";

    private bool _sessionOpen;
    private DateTime? _lastClosedUtc;


    // 再開した後で、内容の読み直しをやり直すもの (名前 → 取得したときの内容の見本)。
    private readonly Dictionary<string, ContentSample[]> _recheckOnStart = new(StringComparer.Ordinal);

    /// <summary>前回の実行が、正常に終了していなかったか (実行中の印が残っていた)。</summary>
    public bool PreviousRunUnclean { get; private set; }

    /// <summary>試験用: 閉じるときに、強制終了したことにする (正常に閉じた記録を残さず、実行中の印も消さない)。</summary>
    internal bool SimulateCrashOnDispose { get; set; }

    /// <summary>
    /// この保存先を使う実行 (監視 1 回) の ID。実行中の印に書く。同じ実行の中で保存先を作り直したとき (保存先が外れて戻った)、
    /// 残っている印が自分の実行のものかを見分けるのに使う。
    /// </summary>
    internal string? RunId { get; init; }

    /// <summary>
    /// 同じ実行の中での作り直しで、前の保存先が、必要な記録を書けないものを残さずに使い終えたなら、その実行の ID。
    /// 残っている実行中の印がこの ID のものなら、「前回の実行は正常に終わっていない」とは扱わない
    /// (前の保存先は、媒体が外れていて「正常に閉じた」を書けなかっただけ)。そうでなければ null。
    /// </summary>
    internal string? TrustedRunMarker { get; init; }

    /// <summary>上の作り直しで、前の保存先を使うのをやめた時刻 (保存先に書けなくなった時刻)。再開の後の読み直しの範囲を決めるのに使う。</summary>
    internal DateTime? PredecessorStoppedUtc { get; init; }

    /// <summary>この起動が、同じ実行の中での作り直しで、前の保存先を信頼して引き継いだものか。</summary>
    public bool RestartedWithinRun { get; private set; }

    /// <summary>
    /// 必要な記録 (取得の履歴・変化・解決) を、すべて書けているか。同じ実行の中で保存先を作り直すとき、次の保存先が
    /// 残った実行中の印を信頼してよいかの判断に使う (訂正の一覧は、訂正だけの記録が残るので、含めない)。
    /// </summary>
    internal bool AllRecordsWritten
    {
        get
        {
            lock (_gate)
            {
                return _historyProblem is null && _unwrittenChanges.Count == 0 && _unwrittenSames.Count == 0;
            }
        }
    }

    /// <summary>残っている実行中の印が、信頼してよい自分の実行のものか (_gate を握って、履歴を読む前に呼ぶ)。</summary>
    private bool MarkerIsTrustedOwnRun()
    {
        if (TrustedRunMarker is not { } trusted)
        {
            return false;
        }

        try
        {
            var parts = File.ReadAllText(RunningMarkerPath, Encoding.ASCII).TrimEnd('\n', '\r').Split('\t');
            return parts.Length >= 2 && string.Equals(parts[1], trusted, StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// 正常に閉じたときに、「閉じる直前に取得していたので、内容の読み直し (最後は取得の 60 秒後) が済んでいないかもしれない」とみなす長さ。
    /// 閉じた時刻より、これだけ前から後に取得したものは、再開の後で読み直しをやり直す。
    /// </summary>
    internal TimeSpan RecheckHorizon { get; set; } = TimeSpan.FromSeconds(75);

    /// <summary>
    /// 前回の実行が正常に終わっていないときに、「直近に取得した分」とみなす長さ (最後の記録の時刻から、これだけ前まで)。
    /// いつ止まったかが分からないので、正常に閉じたときより広く取る。
    /// </summary>
    internal TimeSpan UncleanRecheckHorizon { get; set; } = TimeSpan.FromMinutes(10);

    private string RunningMarkerPath => Path.Combine(StateDirectory, RunningMarkerName);

    /// <summary>試験用: 実行中の印を置く直前に呼ぶ (例外を投げて、印だけが書けない状態を作る)。</summary>
    internal Action? RunningMarkerHook { get; set; }

    /// <summary>
    /// 試験用: 履歴をディスクまで書き出す直前に呼ぶ (書いた行の種類 — "C"・"S"・"D"・"closed" — を渡す)。例外を投げると、
    /// 「OS には渡せたが、ディスクまで書き出せなかった」状態を作れる。
    /// </summary>
    internal Action<string>? HistoryFlushToDiskHook { get; set; }

    /// <summary>
    /// 実行中の印を置く (ディスクまで書き出す)。置けなければ <see cref="IOException"/> — 監視は始めない。
    /// </summary>
    /// <remarks>
    /// 2026-11-27 (codex2 r6 A6) までは、置けなくても取得を始めていた。次の起動は、印の有無だけで「前回は正常に終わっていない」を
    /// 判断するので、印の無いまま強制終了・電源断で止まると、それを見落とす (直近の取得を照合し直さない)。
    /// 印を置けない保存先は、ほかの記録も書けない見込みが高い。利用者に分かる文で止め、書けるようになってから始めてもらう。
    /// </remarks>
    private void PlaceRunningMarker()
    {
        try
        {
            RunningMarkerHook?.Invoke();
            using var stream = new FileStream(RunningMarkerPath, FileMode.Create, FileAccess.Write, FileShare.Read);
            // 「時刻 <TAB> 実行 ID」。以前の形 (時刻だけ) の印は、どの実行のものとも見なさない。
            var line = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture) + (RunId is { } run ? "\t" + run : string.Empty) + "\n";
            stream.Write(Encoding.ASCII.GetBytes(line));
            stream.Flush(flushToDisk: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new IOException(RunningMarkerProblem(ex.Message), ex);
        }

        _sessionOpen = true;
    }

    /// <summary>実行中の印を置けなかったときの、利用者向けの文。</summary>
    internal string RunningMarkerProblem(string reason) =>
        $"作業用フォルダ ({StateDirectory}) に、監視中であることを示す小さな印のファイルを書けません ({reason})。"
        + "停電などで監視が途中で止まったときに次の起動でそれと気付けるよう、この印を書けるまでは監視を始めません。"
        + "保存先の空き容量と書き込みの権限を確かめてから、もう一度始めてください。";

    /// <summary>
    /// 履歴を、ディスクまで書き出す (_gate を握って呼ぶ)。書き出せなければ例外 (呼び出し側が、書けなかったものとして扱う)。
    /// </summary>
    /// <remarks>
    /// <see cref="StreamWriter.Flush()"/> だけでは、OS に渡したところまでしか確かでない (電源断で消えうる)。画像本体・差し替えの記録・
    /// 訂正の一覧と同じく、変化 (C)・解決 (S) の行と、入れ替えの後の取得の行 (D)、正常に閉じた行は、ディスクまで書き出してから「書けた」とする
    /// (2026-11-27、codex2 r6 A6)。ほかの取得の行 (F) は 1 行ずつは書き出さない — 失っても、次の起動 (印が残るので「正常に終わっていない」) で
    /// 照合待ちに回り、全量を見比べてから採用し直す。正常に閉じるときの書き出しで、それまでの行もまとめてディスクに届く。
    /// </remarks>
    private void FlushHistoryToDisk(StreamWriter writer, string what)
    {
        writer.Flush();
        HistoryFlushToDiskHook?.Invoke(what);
        if (writer.BaseStream is FileStream stream)
        {
            stream.Flush(flushToDisk: true);
        }
    }

    /// <summary>
    /// 正常に閉じる: 履歴に閉じた時刻を残し、実行中の印を消す (_gate を握り、履歴を閉じる前に呼ぶ)。
    /// 必要な記録を書けないまま終わるとき (履歴に書けなかったことがある) は、印を残す。
    /// </summary>
    private void CloseSession()
    {
        if (!_sessionOpen)
        {
            return;
        }

        _sessionOpen = false;
        if (!SimulateCrashOnDispose)
        {

            // 書けていない「同じと確かめた」の行も、最後にもう一度書いてみる。
            foreach (var name in _unwrittenSames.Keys.ToArray())
            {
                FlushSame(name);
            }

            // 書けていない訂正も、最後にもう一度書いてみる。書けなくても、正常に閉じたことにする — 訂正だけの記録 (.owed) が残っていて、
            // 次の起動で書く (履歴は全部書けている)。
            RetryUnwrittenCorrections();
        }

        if (SimulateCrashOnDispose || _historyProblem is not null || _unwrittenChanges.Count > 0
            || _unwrittenSames.Count > 0 || _historyWriter is not { } writer)
        {
            return;
        }

        try
        {
            StartHistoryLine(writer);
            writer.Write(ClosedLinePrefix);
            writer.Write(DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            writer.Write('\n');

            // 印を消す前に、履歴 (閉じた行と、それまでの取得の行) をディスクまで書き出す。書き出せなければ印を残す
            // (消した後で電源が落ち、履歴の終わりが失われると、次の起動が「正常に終わった」と誤る)。
            FlushHistoryToDisk(writer, "closed");
            File.Delete(RunningMarkerPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
            // 閉じた記録を残せなかった。印は残るので、次の起動は「正常に終わっていない」として扱う。
        }
    }

    /// <summary>
    /// 再開した後で、内容の読み直しをやり直す対象なら、取得したときの内容の見本を返す (1 回だけ。追跡の側が、予定に入れる)。
    /// </summary>
    public ContentSample[]? TakeRecheckOnStart(string name)
    {
        lock (_gate)
        {
            return _recheckOnStart.Remove(name, out var samples) ? samples : null;
        }
    }

    /// <summary>再開した後で、内容の読み直しをやり直す件数 (起動時に決めた数)。</summary>
    public int RechecksRestoredOnStart { get; private set; }

    // ---- 取得後の内容の読み直しの記録 (2026-11-27、codex2 r6 A4) ----
    // 以前は、どの画像の読み直しが済んだかを記録せず、「閉じる前の 75 秒」(正常に終わっていなければ「最後の取得の前の 10 分」) に
    // 取得したものを、済んでいないとみなしていた。新着を取得した直後に回線が切れ、2 分後に利用者が停止すると、その画像は読み直しが
    // 1 回も済んでいないのに対象から外れ、大きさと日時を保ったまま中身が変わっても気付けなかった。
    // そこで、読み直しの対象にした版と、読み直しを終えた (または、あえて対象から外した) ことを、履歴に注釈の形で残す
    // (注釈なので、この行を知らない版のアプリと、別の取得元からの読み取りは、読み飛ばす):
    //   # recheck-target <名前> <その版の SHA-256>   読み直しの対象にした (SHA-256 が分からない版は「-」)
    //   # recheck-done <名前> <その版の SHA-256>     読み直しを終えた (毎回同じだった)、または、あえて対象から外した
    //   # recheck-records                             これより後の取得の行は、対象にしたなら必ず上の行がある (無ければ、対象ではなかった)
    // 再開の後は、対象にしたのに終えていない版を、閉じた時刻にかかわらず読み直す。違いを見つけた・読めずにあきらめた版は、終えたとは
    // 書かない (変化は C の行で残る。読めなかったものは、再開の後でもう一度試す)。
    private const string RecheckTargetLine = "# recheck-target";
    private const string RecheckDoneLine = "# recheck-done";
    private const string RecheckRecordsLine = "# recheck-records";

    // 読み直しの対象にして、まだ終えていない版 (名前 → その版の SHA-256)。履歴から読んだものと、この実行で書いたもの。
    private readonly Dictionary<string, string> _recheckTargets = new(StringComparer.Ordinal);

    // 履歴から読んだ、読み直しを終えた (あえて外した) 版 (名前 → その版の SHA-256)。
    private readonly Dictionary<string, string> _recheckDone = new(StringComparer.Ordinal);

    // 最後の取得の行を、読み直しの対象を記録する版のアプリが書いた名前 (対象の行が無ければ、対象ではなかったと分かる)。
    private readonly HashSet<string> _recheckAware = new(StringComparer.Ordinal);

    // 履歴を読んでいる間: 「# recheck-records」の行より後を読んでいるか。
    private bool _readingRecheckAware;

    /// <summary>履歴を読み始める前に、読み直しの記録と、取得の順を空にする (_gate を握って呼ぶ)。</summary>
    private void ResetRecheckRecords()
    {
        _recheckTargets.Clear();
        _recheckDone.Clear();
        _recheckAware.Clear();
        _readingRecheckAware = false;
        _historyRowOrder.Clear();
        _historyRows = 0;
    }

    // ---- 取得の順 (2026-11-27、codex2 r6 B「直近 32 件が再開で変わる」) ----
    // 追跡の側は、拡張子ごとに直近 32 件の大きさから「いつもの大きさ」を決める。以前は、再開すると、履歴にあるファイルを
    // サーバーの一覧で見つけた順に覚え直していたので、一覧の順が取得の順と違うと、大きさを変えた後の「いつもの大きさ」が
    // 停止前と変わり、2 秒と 10 秒の判定が入れ替わった。履歴の行の順 (= 取得した順) を覚えておき、起動のときに、その順で渡す。
    private readonly Dictionary<string, long> _historyRowOrder = new(StringComparer.Ordinal);
    private long _historyRows;

    /// <summary>履歴の取得の行を 1 行読んだ (_gate を握って呼ぶ)。その名前の最後の行の位置を覚える。</summary>
    private void NoteHistoryRowOrder(string name) => _historyRowOrder[name] = ++_historyRows;

    /// <summary>
    /// 履歴と保存先を照合して取得済みと分かったものを、取得した順 (履歴の行の順。同じ名前は最後の行) に、名前と大きさで返す
    /// (起動のときに、追跡の側が「いつもの大きさ」を、停止前と同じに戻すのに使う)。
    /// </summary>
    public IReadOnlyList<(string Name, long Size)> GetCompletedInHistoryOrder()
    {
        lock (_gate)
        {
            return [.. _completed
                .Where(pair => _historyRowOrder.ContainsKey(pair.Key))
                .OrderBy(pair => _historyRowOrder[pair.Key])
                .Select(pair => (pair.Key, pair.Value.Size))];
        }
    }

    /// <summary>
    /// 取得済みのファイルが入っていたフォルダ (取得元からの相対パス。途中のフォルダも全部)。前にフォルダだったと分かる名前を、
    /// 監視を始め直した後でも引けるようにする (種別を答えないサーバーで、リンクの先の下の項目を確かめられないとき。RemoteMonitor.HadFilesUnder)。
    /// </summary>
    internal HashSet<string> CompletedFolders()
    {
        var folders = new HashSet<string>(StringComparer.Ordinal);
        lock (_gate)
        {
            foreach (var name in _completed.Keys)
            {
                // 深い方から足していき、もう入っているフォルダに当たったら止める (その上は、入れたときに全部足してある)。
                var slash = name.LastIndexOf('/');
                while (slash > 0 && folders.Add(name[..slash]))
                {
                    slash = name.LastIndexOf('/', slash - 1);
                }
            }
        }

        return folders;
    }

    /// <summary>履歴の取得の行を 1 行読んだ (_gate を握って呼ぶ)。その版のアプリが、読み直しの対象を記録していたかを覚える。</summary>
    private void NoteHistoryRowForRecheck(string name)
    {
        if (_readingRecheckAware)
        {
            _recheckAware.Add(name);
        }
        else
        {
            _recheckAware.Remove(name);
        }
    }

    /// <summary>履歴の、読み直しの記録の行を反映する (<see cref="ApplyHistoryEvent"/> から)。読み直しの行でなければ false。</summary>
    private bool ApplyRecheckEvent(string[] parts)
    {
        if (parts.Length == 1 && parts[0] == RecheckRecordsLine)
        {
            _readingRecheckAware = true;
            return true;
        }

        if (parts.Length != 3 || parts[1].Length == 0 || !(parts[2] == UnknownVersion || IsSha256Hex(parts[2])))
        {
            return parts[0] is RecheckTargetLine or RecheckDoneLine;
        }

        if (parts[0] == RecheckTargetLine)
        {
            _recheckTargets[parts[1]] = parts[2];
            _recheckDone.Remove(parts[1]);
            return true;
        }

        if (parts[0] == RecheckDoneLine)
        {
            if (_recheckTargets.TryGetValue(parts[1], out var open) && open == parts[2])
            {
                _recheckTargets.Remove(parts[1]);
            }

            _recheckDone[parts[1]] = parts[2];
            return true;
        }

        return false;
    }

    /// <summary>この実行で書く取得の行は、読み直しの対象を記録する、という印を履歴に残す (_gate を握り、履歴を開いた後で呼ぶ)。</summary>
    private void MarkRecheckRecords() => WriteNoteLine(RecheckRecordsLine);

    // 版の SHA-256 が分からないときに、読み直しの記録に書く値 (その名前の、SHA-256 の分からない版を指す)。
    private const string UnknownVersion = "-";

    /// <summary>
    /// 取得した版の内容の読み直しを、予定に入れた。履歴に残す (再開の後で、終えていなければやり直すため)。
    /// 版は、いま完成名にある版の SHA-256 で表す。分からなければ「-」(SHA-256 の分からない版)。
    /// </summary>
    public void NoteRecheckTarget(string name)
    {
        lock (_gate)
        {
            var hash = _downloadedHashes.GetValueOrDefault(name) ?? UnknownVersion;
            _recheckTargets[name] = hash;
            WriteNoteLine(string.Join('\t', RecheckTargetLine, name, hash));
        }
    }

    /// <summary>
    /// 読み直しを終えた (予定の回がすべて同じだった)、または、あえて対象から外した (監視を始めたときに溜まっていた分のうち、
    /// 新しい 10 件から外れた・追いつかずに省いた)。履歴に残す (再開の後で、やり直さない)。対象の記録が無ければ、何も書かない。
    /// </summary>
    public void NoteRecheckDone(string name)
    {
        lock (_gate)
        {
            if (_recheckTargets.Remove(name, out var hash))
            {
                WriteNoteLine(string.Join('\t', RecheckDoneLine, name, hash));
            }
        }
    }

    /// <summary>試験用: 読み直しの対象にして、まだ終えていない名前があるか。</summary>
    internal bool HasOpenRecheckTarget(string name)
    {
        lock (_gate)
        {
            return _recheckTargets.ContainsKey(name);
        }
    }

    /// <summary>
    /// 履歴に、注釈の行を 1 行足す (_gate を握って呼ぶ)。ディスクまでは書き出さない (正常に閉じるときに、まとめて書き出す)。
    /// 書けなかったら、履歴の問題として覚える (書けないまま終われば、実行中の印が残る)。
    /// </summary>
    private void WriteNoteLine(string line)
    {
        if (_historyWriter is not { } writer)
        {
            return;
        }

        try
        {
            StartHistoryLine(writer);
            writer.Write(line);
            writer.Write('\n');
            writer.Flush();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
            NoteHistoryFailure(ex);
        }
    }

    /// <summary>
    /// 履歴を読んだ後で、内容の読み直しをやり直すものを決める (起動時。_gate を握って呼ぶ)。
    /// </summary>
    /// <param name="samples">履歴の取得の行に残っていた、内容の見本 (名前ごとの、最後の行のもの)。</param>
    /// <param name="lastRecordUtc">履歴の最後の取得の時刻。</param>
    private void PlanRechecksOnStart(Dictionary<string, ContentSample[]> samples, DateTime? lastRecordUtc)
    {
        _recheckOnStart.Clear();
        RechecksRestoredOnStart = 0;

        // 読み直しは、取得の 10 秒後と 60 秒後。止まっていた時間は、「2 回とも変わっていなかった」には数えない。
        // 対象にしたのに終えていない版 (# recheck-target の後に # recheck-done が無い) は、閉じた時刻にかかわらず、やり直す。
        // 記録の無い版 (以前の版のアプリが書いた行、または記録を失った) は、これまでどおり見積もる: 閉じる直前
        // (正常に終わっていなければ、最後の記録の少し前から) に取得したものは、読み直しが済んでいないとみなして、やり直す。
        // 同じ実行の中での作り直しでは、前の保存先を使うのをやめた時刻を、閉じた時刻の代わりにする。
        // 正常に終わっていないときは、記録の行が途中で失われたかもしれないので、記録のある版にも見積もりを重ねる (終えたと書いた版は除く)。
        DateTime? since = PreviousRunUnclean
            ? lastRecordUtc - UncleanRecheckHorizon
            : (RestartedWithinRun ? PredecessorStoppedUtc ?? lastRecordUtc : _lastClosedUtc) - RecheckHorizon;

        var demoted = 0;
        foreach (var (name, completedUtc) in _completedUtc)
        {
            if (!_completed.ContainsKey(name) || _held.ContainsKey(name))
            {
                continue;
            }

            var hash = _downloadedHashes.GetValueOrDefault(name) ?? UnknownVersion;
            var open = _recheckTargets.TryGetValue(name, out var target) && target == hash;
            var done = _recheckDone.TryGetValue(name, out var finished) && finished == hash;
            var recent = completedUtc is { } at && since is { } horizon && at >= horizon;
            if (!open && (done || !recent || (!PreviousRunUnclean && _recheckAware.Contains(name))))
            {
                continue;
            }

            if (samples.TryGetValue(name, out var kept))
            {
                _recheckOnStart[name] = kept;
            }
            else if (recent && PreviousRunUnclean && _downloadedHashes.ContainsKey(name)
                && !_unresolvedChanges.ContainsKey(name))
            {
                // (変わったと記録してある名前は、戻さない: 追跡の側が、取得済みの版から取り直す。取り直しは、置き換える前に、手元の版の全量を確かめる。)
                // 正常に終わっていない実行の、直近の取得で、見本も残っていない (以前の形の行)。読み直しができないので、
                // 取得済みとは扱わず、照合待ちに戻す (全量を取得して、手元の内容と見比べる)。
                _completed.Remove(name);
                demoted++;
            }
        }

        RechecksRestoredOnStart = _recheckOnStart.Count;
        if (PreviousRunUnclean)
        {
            RecoveryNotes = [.. RecoveryNotes, "前回の実行は、正常に終了していません (強制終了・電源断、または取得の履歴に書けないまま終わった)。"
                + $"直近に取得した {_recheckOnStart.Count:N0} 件は、サーバー側の内容をもう一度読み直します"
                + (demoted > 0 ? $" ({demoted:N0} 件は、読み直しの手掛かりが無いので、照合待ちに戻します)。" : "。")];
        }
    }

    /// <summary>内容の見本を、履歴の 1 項目の文字列にする (「位置:長さ:SHA-256」を「;」でつなぐ)。</summary>
    private static string EncodeSamples(ContentSample[] samples) =>
        string.Join(';', samples.Select(sample => string.Create(CultureInfo.InvariantCulture, $"{sample.Offset}:{sample.Length}:{sample.Hash}")));

    /// <summary>履歴の項目から、内容の見本を読む。形が合わなければ null。</summary>
    private static ContentSample[]? DecodeSamples(string text)
    {
        var items = text.Split(';');
        var samples = new ContentSample[items.Length];
        for (var i = 0; i < items.Length; i++)
        {
            var fields = items[i].Split(':');
            if (fields.Length != 3
                || !long.TryParse(fields[0], NumberStyles.None, CultureInfo.InvariantCulture, out var offset)
                || !int.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out var length)
                || !IsSha256Hex(fields[2]))
            {
                return null;
            }

            samples[i] = new ContentSample(offset, length, fields[2]);
        }

        return samples.Length > 0 ? samples : null;
    }
}
