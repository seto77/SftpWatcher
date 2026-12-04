using SftpWatcher.Core.Sftp;

namespace SftpWatcher.Core;

/// <summary>
/// 走査ごとの 1 行の要約 (詳しいログ)。何件見えたか、どれだけかかったか、その間に何が起きたか、次はいつか。
/// </summary>
/// <remarks>
/// 1 日に 1 万回を超えて書くので、1 行に収め、文字数を抑える。材料は走査の流れの中で集め (どれも数を数えるだけ)、
/// 文字列にするのは走査と補助の確認が終わった後の 1 回だけ。
/// </remarks>
internal sealed partial class RemoteMonitor
{
    /// <summary>走査が、これより長くかかったら (設定の間隔の 3 倍と 30 秒の長い方)、詳しいログに目立つ記録を残す。</summary>
    internal static TimeSpan LongScanThreshold(TimeSpan scanInterval) => Max(scanInterval * 3, TimeSpan.FromSeconds(30));

    /// <summary>長引いた走査の記録を、これより短い間隔では繰り返さない (間の回数は、次の記録に添える)。</summary>
    private static readonly TimeSpan LongScanLogInterval = TimeSpan.FromMinutes(10);

    // Report が受け取った結果の数 (走査の流れ・個別の確認・早く見つける仕組みから、並行して増える)。要約を書くたびに 0 に戻す。
    private readonly int[] _outcomes = new int[Enum.GetValues<ObserveOutcome>().Length];

    // 補助の確認の数 (走査の後の、内容の読み直しと取り直しの見本)。補助の確認を始めるたびに 0 に戻す。
    private int _auxSame;
    private int _auxDifferent;
    private int _auxUnavailable;
    private int _auxAbandoned;
    private int _auxProbes;
    private int _auxDeferredCount;
    private long _auxTicks;
    private bool _auxRan;

    private long _longScanLoggedAt;
    private int _longScansSkipped;

    /// <summary>直近の走査の材料 (成功したときだけ)。</summary>
    private ScanNote? _lastScan;

    private sealed record ScanNote(
        long Id,
        int Entries,
        int Matched,
        int Links,
        int UnresolvedLinks,
        int SkippedLinks,
        int UnknownUntracked,
        int UnknownDeferred,
        int Gone,
        int RequestedDepth,
        TimeSpan Listing,
        TimeSpan Duration,
        ListingMeasurement? Measurement,
        bool Transferring,
        int Folders,
        int SkippedFolders,
        int RotatedFolders,
        TimeSpan OldestIdle,
        int TogetherFolders);

    private void CountOutcome(ObserveOutcome outcome) => Interlocked.Increment(ref _outcomes[(int)outcome]);

    private void BeginAuxiliaryCounts()
    {
        _auxSame = _auxDifferent = _auxUnavailable = _auxAbandoned = _auxProbes = _auxDeferredCount = 0;
        _auxTicks = 0;
        _auxRan = false;
    }

    /// <summary>走査 1 回分の要約を書く (走査・補助の確認・差し替えの後、次の走査までの待ちに入る前)。</summary>
    private void LogScanSummary(TimeSpan normalWait, TimeSpan earlyWait)
    {
        var note = _lastScan;
        _lastScan = null;
        if (note is null)
        {
            // 失敗した走査は、ScanFailed が書いている。結果の数は、次の成功した走査の要約に含める。
            return;
        }

        var outcomes = new int[_outcomes.Length];
        for (var i = 0; i < outcomes.Length; i++)
        {
            outcomes[i] = Interlocked.Exchange(ref _outcomes[i], 0);
        }

        var counts = _tracker.GetCounts();
        var m = note.Measurement;
        var listing = m is null
            ? "計測なし"
            : $"{(m.Pipelined ? "先行発行" : "逐次")} 深さ {note.RequestedDepth}/{m.Depth}、応答 {m.Responses} 回"
                + (m.OpenRoundTrip is { } open ? $"、OPENDIR {DiagnosticText.Ms(open)}" : string.Empty)
                + (m.FirstResponse is { } first ? $"、初回 {DiagnosticText.Ms(first)}" : string.Empty);
        var extras = (note.Links > 0 ? $"、リンク {note.Links} (先を読めない {note.UnresolvedLinks})" : string.Empty)
            + (note.SkippedLinks > 0 ? $"、取らないリンク {note.SkippedLinks}" : string.Empty)
            + (note.UnknownUntracked + note.UnknownDeferred > 0 ? $"、種類不明 {note.UnknownUntracked} (次へ回した {note.UnknownDeferred})" : string.Empty)
            + (note.Folders + note.SkippedFolders > 0
                ? $"、フォルダ: 読んだ {DiagnosticText.Count(note.Folders)}{(note.RotatedFolders > 0 ? $" (うち順繰りの読み直し {note.RotatedFolders})" : string.Empty)}"
                    + (note.TogetherFolders > 0 ? $" (うち同時に読んだ {DiagnosticText.Count(note.TogetherFolders)})" : string.Empty)
                    + $"・変わらず省いた {DiagnosticText.Count(note.SkippedFolders)}"
                    + (note.OldestIdle > TimeSpan.Zero ? $" (最後に読んでから最長 {note.OldestIdle.TotalMinutes:0.#} 分)" : string.Empty)
                : string.Empty);
        var results = $"新規 {outcomes[(int)ObserveOutcome.Discovered]}・完成 {outcomes[(int)ObserveOutcome.Queued]}"
            + $"・履歴で済 {outcomes[(int)ObserveOutcome.AlreadyCompleted]}"
            + $"・取得後に変化 {outcomes[(int)ObserveOutcome.ChangedAfterCompletion] + outcomes[(int)ObserveOutcome.ContentChangedAfterCompletion]}"
            + $"・要確認に {outcomes[(int)ObserveOutcome.NeedsAttention]}・消えた {note.Gone}";
        var auxiliary = !_auxRan ? string.Empty
            : $"。補助の確認 {DiagnosticText.Ms(TimeSpan.FromTicks(Interlocked.Read(ref _auxTicks)))}: 内容の読み直し 同じ {_auxSame}・違う {_auxDifferent}・読めず {_auxUnavailable}"
                + (_auxAbandoned > 0 ? $"・あきらめ {_auxAbandoned}" : string.Empty)
                + (_auxProbes > 0 ? $"、取り直しの見本 {_auxProbes}" : string.Empty)
                + (_auxDeferredCount > 0 ? $"、時間の枠で次へ回した {_auxDeferredCount}" : string.Empty);
        // 早める待ちは、安定待ちが多くて実際に早めるときだけ書く。
        var wait = normalWait == earlyWait || !_tracker.HasBulkConfirmationsPending() ? DiagnosticText.Seconds(normalWait) : $"{DiagnosticText.Seconds(earlyWait)} (安定待ちが多いので早める)";
        var fast = _fast.DiagnosticBrief();
        _log.Debug($"走査 #{note.Id}: {DiagnosticText.Count(note.Entries)} 項目 (対象 {DiagnosticText.Count(note.Matched)}{extras})、一覧 {DiagnosticText.Ms(note.Listing)} [{listing}]、"
            + $"計 {DiagnosticText.Ms(note.Duration)}{(note.Transferring ? " (転送と並行)" : string.Empty)}。結果: {results}。"
            + $"未取得 {counts.Pending} (安定待ち {counts.Stabilizing}・転送待ち {counts.Queued}・転送中 {counts.Downloading}・再試行待ち {counts.RetryWait})、取得済み {DiagnosticText.Count(counts.Completed)}、要確認 {counts.NeedsAttention}"
            + $"{auxiliary}。次まで {wait}{(fast is null ? string.Empty : "。" + fast)}");

        if (note.Duration > LongScanThreshold(_options.ScanInterval))
        {
            var now = _time.GetTimestamp();
            if (_longScanLoggedAt == 0 || _time.GetElapsedTime(_longScanLoggedAt, now) >= LongScanLogInterval)
            {
                var skipped = _longScansSkipped;
                _longScanLoggedAt = now;
                _longScansSkipped = 0;
                _log.DetailWarn($"走査が長引きました: 走査 #{note.Id} に {DiagnosticText.Seconds(note.Duration)} (一覧 {DiagnosticText.Seconds(note.Listing)}、設定の間隔 {_options.ScanInterval.TotalSeconds:0.#} 秒)。"
                    + (skipped > 0 ? $" 前の記録から、ほかに長引いた走査 {skipped} 回。" : string.Empty)
                    + $" サーバーの判定: {_profileText ?? "(まだ無い)"}");
            }
            else
            {
                _longScansSkipped++;
            }
        }
    }
}
