namespace SftpWatcher.Core;

/// <summary>
/// 詳しいログへの、1 件ごとの状態の移り変わりの記録 (見つけた → 完成の判定 → … → 追跡をやめた)。
/// </summary>
/// <remarks>
/// <para>
/// 状態はロック (_gate) の中で変わるので、ロックの中では文字列を作らず、材料 (<see cref="Note"/>) を溜めるだけにする。
/// 書き出すのは、公開のメソッドがロックを出た後 (<see cref="FlushNotes"/>)。溜めた順を保つため、書き出しは別の小さなロックで 1 本にする
/// (状態のロックは握らない)。
/// </para>
/// <para>
/// 転送の開始・終了と確定は、転送の側 (<see cref="DownloadWorker"/>) が、どの接続か・何秒かかったかと併せて書くので、ここでは書かない。
/// 履歴で取得済みと分かったもの (監視を始めたときの 1 万件など) も、1 件ずつは書かない (保存先の準備の要約に件数が出る)。
/// 同じ種類の記録は、<see cref="NoteWindow"/> ごとに <see cref="NotesPerWindow"/> 件までにし、超えた分は数だけを残す
/// (溜まっていた 1 万件が一度に見つかる、要確認が一斉に出る、など)。
/// </para>
/// </remarks>
public sealed partial class FileStateTracker
{
    /// <summary>同じ種類の記録を、この時間ごとに数える。</summary>
    internal static readonly TimeSpan NoteWindow = TimeSpan.FromMinutes(1);

    /// <summary>同じ種類の記録を、<see cref="NoteWindow"/> ごとに 1 件ずつ書く上限 (超えた分は数だけ)。</summary>
    internal const int NotesPerWindow = 200;

    /// <summary>詳しいログ (null なら記録しない)。</summary>
    internal IWatcherLog? Log { get; init; }

    private enum NoteKind
    {
        Discovered,
        Queued,
        Adopted,
        BackToStabilizing,
        Requeued,
        RetryWait,
        Attention,
        Gone,
        Changed,
        TooOld,
        Other,
    }

    private static readonly int NoteKinds = Enum.GetValues<NoteKind>().Length;

    private static string KindName(NoteKind kind) => kind switch
    {
        NoteKind.Discovered => "見つけた",
        NoteKind.Queued => "完成と判定",
        NoteKind.Adopted => "既存のファイルを採用",
        NoteKind.BackToStabilizing => "安定待ちへ戻した",
        NoteKind.Requeued => "転送待ちへ戻した",
        NoteKind.RetryWait => "再試行待ち",
        NoteKind.Attention => "要確認",
        NoteKind.Gone => "追跡をやめた",
        NoteKind.Changed => "取得の後で変わった",
        NoteKind.TooOld => "指定の日時より前で対象外",
        NoteKind.Other => "状態が変わった",
        _ => kind.ToString(),
    };

    /// <summary>記録の材料 (ロックの中で、値を写すだけ)。</summary>
    private readonly record struct Note(
        NoteKind Kind,
        string Name,
        FileState? From,
        FileState To,
        long Size,
        DateTime Modified,
        long At,
        long FirstSeenAt,
        long SignatureSince,
        long Required,
        long RetryAt,
        int Attempts,
        string? Problem,
        string? Route,
        bool Backlog,
        bool Refetch,
        bool AutoRefetch,
        bool Verify,
        bool AdoptCandidate,
        long OtherSize = 0,
        DateTime OtherModified = default);

    // ここから下の 4 つは _gate を握って触る。
    private readonly List<Note> _notes = [];
    private readonly int[] _noteCounts = new int[NoteKinds];
    private readonly int[] _noteSuppressed = new int[NoteKinds];
    private long _noteWindowStart;
    private int _notesPending;

    // いまの観測がどの経路か (一覧・個別の確認・名前の予測など)。公開のメソッドがロックの中で設定し、出るときに戻す。
    private string? _route;

    private readonly object _noteFlushGate = new();

    /// <summary>状態の移り変わりを記録する (_gate を握って呼ぶ)。</summary>
    private void NoteTransition(TrackedFile file, FileState? from, FileState to)
    {
        if (Log is null)
        {
            return;
        }

        NoteKind kind;
        switch (from, to)
        {
            case (null, FileState.Stabilizing):
                kind = NoteKind.Discovered;
                break;
            case (null, FileState.Completed):
                // 履歴で取得済みと分かった (監視を始めたときの大量の照合)。1 件ずつは書かない。
                return;
            case (_, FileState.NeedsAttention):
                kind = NoteKind.Attention;
                break;
            case (FileState.Stabilizing, FileState.Queued) or (null, FileState.Queued):
                kind = NoteKind.Queued;
                break;
            case (FileState.Stabilizing, FileState.Completed):
                kind = NoteKind.Adopted;
                break;
            case (not null, FileState.Stabilizing):
                kind = NoteKind.BackToStabilizing;
                break;
            case (FileState.Downloading or FileState.RetryWait, FileState.Queued):
                kind = NoteKind.Requeued;
                break;
            case (_, FileState.RetryWait):
                kind = NoteKind.RetryWait;
                break;
            case (FileState.Queued, FileState.Downloading) or (FileState.Downloading, FileState.Completed):
                // 転送の始まりと確定: 転送の側が、接続と時間を添えて書く。
                return;
            default:
                kind = NoteKind.Other;
                break;
        }

        AddNote(kind, file, from, to);
    }

    /// <summary>追跡をやめたことを記録する (_gate を握って呼ぶ)。</summary>
    private void NoteForget(TrackedFile file) => AddNote(NoteKind.Gone, file, file.State, file.State);

    /// <summary>
    /// 更新日時が指定の日時より前なので、取得の対象にしなかったことを記録する (_gate を握って呼ぶ)。
    /// 追跡していなかった名前は、初めて分かったときだけ。追跡していたもの (日時が戻った) は、外したときに。
    /// </summary>
    private void NoteTooOld(TrackedFile? file, in RemoteEntry entry)
    {
        if (Log is null)
        {
            return;
        }

        var shown = file ?? new TrackedFile(entry.Name) { Size = entry.Size, LastWriteTimeUtc = entry.LastWriteTimeUtc };
        AddNote(NoteKind.TooOld, shown, file?.State, file?.State ?? FileState.Stabilizing, entry.Size, entry.LastWriteTimeUtc);
    }

    /// <summary>取得の後でリモートが変わったと初めて分かったことを記録する (_gate を握って呼ぶ。手元の版の値を書き換える前に)。</summary>
    private void NoteChange(TrackedFile file, in RemoteEntry now, ChangeReason reason)
    {
        if (Log is null)
        {
            return;
        }

        AddNote(NoteKind.Changed, file, file.State, file.State, now.Size, now.LastWriteTimeUtc, reason == ChangeReason.Content ? "内容 (大きさと日時は同じ)" : "大きさか更新日時");
    }

    private void AddNote(NoteKind kind, TrackedFile file, FileState? from, FileState to, long otherSize = 0, DateTime otherModified = default, string? problem = null)
    {
        if (Log is null)
        {
            return;
        }

        var now = _time.GetTimestamp();
        if (now - _noteWindowStart >= ToTicks(NoteWindow))
        {
            RollNoteWindow(now);
        }

        var index = (int)kind;
        if (++_noteCounts[index] > NotesPerWindow)
        {
            _noteSuppressed[index]++;
            return;
        }

        _notes.Add(new Note(
            kind,
            file.Name,
            from,
            to,
            file.Size,
            file.LastWriteTimeUtc,
            now,
            file.FirstSeenAt,
            file.SignatureSince,
            kind == NoteKind.Queued ? RequiredStability(file) : 0,
            file.RetryAt,
            file.Attempts,
            problem ?? (kind is NoteKind.Attention or NoteKind.RetryWait ? file.Problem : null),
            _route,
            file.IsBacklog,
            file.IsRefetch,
            file.IsAutoRefetch,
            file.VerifyExisting,
            file.AdoptCandidate,
            otherSize,
            otherModified));
        _notesPending = _notes.Count;
    }

    /// <summary>数える時間の区切りを進める。省いた分があれば、その数を 1 行の材料にして残す (_gate を握って呼ぶ)。</summary>
    private void RollNoteWindow(long now)
    {
        for (var i = 0; i < NoteKinds; i++)
        {
            if (_noteSuppressed[i] > 0)
            {
                _notes.Add(new Note((NoteKind)i, string.Empty, null, FileState.Stabilizing, _noteSuppressed[i], default, now, _noteWindowStart, 0, 0, 0, 0,
                    "[間引き]", null, false, false, false, false, false));
            }

            _noteCounts[i] = 0;
            _noteSuppressed[i] = 0;
        }

        _noteWindowStart = now;
        _notesPending = _notes.Count;
    }

    /// <summary>
    /// 溜めた記録を書き出す。公開のメソッドが、ロックを出た後に呼ぶ (溜まっていなければ、ロックも取らずにすぐ戻る)。
    /// 監視の流れからも、走査の終わりに呼ぶ (間引いた数を、次の記録を待たずに出すため)。
    /// </summary>
    internal void FlushNotes(bool rollWindow = false)
    {
        // 状態のロックを握ったまま (公開のメソッドが、中から別の公開のメソッドを呼んだとき) は書かない。外側が出るときに書く
        // (ここで書き出しのロックを待つと、書き出しの側が状態のロックを待っていて、互いに止まる)。
        if (Log is not { } log || (Volatile.Read(ref _notesPending) == 0 && !rollWindow) || Monitor.IsEntered(_gate))
        {
            return;
        }

        lock (_noteFlushGate)
        {
            Note[] notes;
            lock (_gate)
            {
                var now = _time.GetTimestamp();
                if (rollWindow && now - _noteWindowStart >= ToTicks(NoteWindow))
                {
                    RollNoteWindow(now);
                }

                if (_notes.Count == 0)
                {
                    return;
                }

                notes = [.. _notes];
                _notes.Clear();
                _notesPending = 0;
            }

            foreach (var note in notes)
            {
                Write(log, note);
            }
        }
    }

    private void Write(IWatcherLog log, in Note n)
    {
        const string Source = "FileStateTracker";
        if (n.Problem == "[間引き]")
        {
            log.WriteDetail(LogLevel.Debug, $"[間引き] 「{KindName(n.Kind)}」の記録が {NoteWindow.TotalSeconds:0} 秒に {NotesPerWindow} 件を超えたので、{DiagnosticText.Count(n.Size)} 件を省きました (件数は状態の集計に出ます)。", Source);
            return;
        }

        var attributes = $"{DiagnosticText.Bytes(n.Size)}、更新 {DiagnosticText.Utc(n.Modified)}";
        var route = n.Route is null ? string.Empty : $"、経路 {n.Route}";
        var flags = (n.Backlog ? "、監視の開始時から在った" : string.Empty)
            + (n.Refetch ? (n.AutoRefetch ? "、自動の取り直し" : "、取り直し (指示)") : string.Empty)
            + (n.Verify ? "、保存先の同名ファイルと照合する" : string.Empty)
            + (n.AdoptCandidate ? "、保存先に名前・大きさ・日時の同じファイルあり (履歴なし。完成の判定の後で採用)" : string.Empty);
        var since = Span(n.FirstSeenAt, n.At);
        switch (n.Kind)
        {
            case NoteKind.Discovered:
                log.WriteDetail(LogLevel.Debug, $"見つけた: {n.Name} {attributes}{route}{flags}", Source);
                break;

            case NoteKind.Queued:
                log.WriteDetail(LogLevel.Debug,
                    $"完成と判定: {n.Name} {attributes}、{DiagnosticText.Seconds(Span(n.SignatureSince, n.At))} 変化なし (必要 {DiagnosticText.Seconds(TimeSpan.FromSeconds(n.Required / (double)_time.TimestampFrequency))})、"
                    + $"見つけてから {DiagnosticText.Seconds(since)}{route}{flags}", Source);
                break;

            case NoteKind.Adopted:
                log.WriteDetail(LogLevel.Debug, $"既存のファイルを取得済みとして採用: {n.Name} {attributes} (履歴なし。完成の判定の後で、名前・大きさ・日時が保存先のファイルと一致)", Source);
                break;

            case NoteKind.BackToStabilizing:
                log.WriteDetail(LogLevel.Debug, $"安定待ちへ戻した: {n.Name} (前の状態 {DiagnosticText.State(n.From!.Value)})、いまの値 {attributes}{route}{flags}", Source);
                break;

            case NoteKind.Requeued:
                log.WriteDetail(LogLevel.Debug, n.From == FileState.RetryWait
                    ? $"再試行の時刻が来たので転送待ちへ: {n.Name} (失敗 {n.Attempts} 回の後)"
                    : $"転送待ちへ戻した: {n.Name} (転送を始めずに・途中で戻した。停止・接続断・空き不足など。失敗には数えない){flags}", Source);
                break;

            case NoteKind.RetryWait:
                log.WriteDetail(LogLevel.Debug,
                    $"再試行待ち: {n.Name} {DiagnosticText.Seconds(Span(n.At, n.RetryAt))}後に再試行 (失敗 {n.Attempts} 回目): {DiagnosticText.OneLine(n.Problem, 300)}", Source);
                break;

            case NoteKind.Attention:
                log.WriteDetail(LogLevel.Warning,
                    $"要確認になった: {n.Name} (前の状態 {(n.From is { } from ? DiagnosticText.State(from) : "未追跡")}、{attributes}{flags}) — {DiagnosticText.OneLine(n.Problem, 400)}", Source);
                break;

            case NoteKind.Gone:
                log.WriteDetail(LogLevel.Debug, $"追跡をやめた (リモートで見えなくなった): {n.Name} (状態 {DiagnosticText.State(n.To)}、{attributes})", Source);
                break;

            case NoteKind.Changed:
                log.WriteDetail(LogLevel.Debug,
                    $"取得の後でリモートが変わった: {n.Name} 手元の版 {attributes} → リモート {DiagnosticText.Bytes(n.OtherSize)}、更新 {DiagnosticText.Utc(n.OtherModified)} (気付いた手がかり: {n.Problem}){route}", Source);
                break;

            case NoteKind.TooOld:
                log.WriteDetail(LogLevel.Debug,
                    $"指定の日時より前なので取得の対象にしない: {n.Name} {DiagnosticText.Bytes(n.OtherSize)}、更新 {DiagnosticText.Utc(n.OtherModified)}"
                    + (n.From is { } state ? $" (追跡していた。状態 {DiagnosticText.State(state)}、外した)" : string.Empty) + route, Source);
                break;

            default:
                log.WriteDetail(LogLevel.Debug,
                    $"状態が変わった: {n.Name} {(n.From is { } before ? DiagnosticText.State(before) : "未追跡")} → {DiagnosticText.State(n.To)}、{attributes}{route}{flags}", Source);
                break;
        }
    }

    private TimeSpan Span(long from, long to) => from <= 0 || to < from ? TimeSpan.Zero : TimeSpan.FromSeconds((to - from) / (double)_time.TimestampFrequency);
}
