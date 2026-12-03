using System.Security.Cryptography;
using SftpWatcher.Core.Sftp;

namespace SftpWatcher.Core;

/// <summary>
/// 転送待ちのファイルを 1 つずつ取り出してダウンロードし、検証してから完成名で確定する。
/// </summary>
/// <remarks>
/// 手順 (SPEC 4.4):
/// <list type="number">
/// <item>長く待っていたものは、転送の直前にもう一度属性を確かめる。</item>
/// <item>保存先と同じボリュームにある専用フォルダの一時ファイルへ書く。</item>
/// <item>受け取ったバイト数が、完成を確認したときのサイズと同じであることを確かめる。</item>
/// <item>転送後にもう一度属性を取り、サイズと更新日時が転送前と同じであることを確かめる。</item>
/// <item>すべて合えば、内容をディスクへ書き出させてから、完成名へ改名する (既存があれば上書きしない)。</item>
/// </list>
/// どこかで食い違えば完成扱いにせず、一時ファイルを消してやり直す。
/// </remarks>
internal sealed class DownloadWorker
{
    private static readonly TimeSpan IdleWait = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan DiskFullWait = TimeSpan.FromSeconds(10);

    private readonly WatchOptions _options;
    private readonly FileStateTracker _tracker;
    private readonly LocalFileStore _store;
    private readonly WatcherMetrics _metrics;
    private readonly IWatcherLog _log;
    private readonly TimeProvider _time;
    private readonly Func<string, string> _remotePathOf;
    private readonly Func<ISftpSession, string, CancellationToken, Task<RemoteEntry?>> _getAttributes;
    private readonly Action<CompletedFile>? _onCompleted;
    private readonly ActivityWatch? _watch;
    private readonly Func<Exception, bool>? _isDestinationFailure;
    private long _lastDiskWarningAt;
    private int _published;
    private int _timeoutsWithProgress;
    private string? _lastTimeoutStage;

    /// <summary>このワーカー (接続 1 回ぶん) が、取得済みにできた件数。</summary>
    internal int Published => Volatile.Read(ref _published);

    /// <summary>受信が進んでいたのに、応答待ちの時間切れで失敗した転送の数 (遅い回線の判定に使う)。</summary>
    internal int TimeoutsWithProgress => Volatile.Read(ref _timeoutsWithProgress);

    /// <summary>直近の時間切れが、どの段階だったか (記録用)。</summary>
    internal string? LastTimeoutStage => Volatile.Read(ref _lastTimeoutStage);

    // 照合する既存ファイルが使用中のとき、その場で待ってもう一度確かめる回数と間隔。
    // 短い使用中 (ウイルス対策ソフトの検査、別のプログラムの一時的な書き込み) なら、全量を取り直さずに済ませる。
    internal int VerifyBusyRetries { get; init; } = 3;
    internal TimeSpan VerifyBusyWait { get; init; } = TimeSpan.FromSeconds(2);

    public DownloadWorker(
        WatchOptions options,
        FileStateTracker tracker,
        LocalFileStore store,
        WatcherMetrics metrics,
        IWatcherLog log,
        TimeProvider time,
        Func<string, string> remotePathOf,
        Func<ISftpSession, string, CancellationToken, Task<RemoteEntry?>> getAttributes,
        Action<CompletedFile>? onCompleted,
        ActivityWatch? watch = null,
        Func<Exception, bool>? isDestinationFailure = null)
    {
        _watch = watch;
        _isDestinationFailure = isDestinationFailure;
        _options = options;
        _tracker = tracker;
        _store = store;
        _metrics = metrics;
        _log = log;
        _time = time;
        _remotePathOf = remotePathOf;
        _getAttributes = getAttributes;
        _onCompleted = onCompleted;
    }

    /// <summary>
    /// 転送を続ける。
    /// </summary>
    /// <param name="session">転送に使う接続。</param>
    /// <param name="stopToken">「新しい転送を始めない」の合図。進行中の転送は最後まで行う。</param>
    /// <param name="abortToken">「進行中の転送も打ち切る」の合図 (強制停止、または同じ接続の別の処理が失敗したとき)。</param>
    /// <param name="connection">見張りの記録に出す、接続の呼び名 (「転送用 1」など)。</param>
    public async Task RunAsync(ISftpSession session, CancellationToken stopToken, CancellationToken abortToken, string connection = "転送用")
    {
        try
        {
            await RunCoreAsync(session, stopToken, abortToken, connection).ConfigureAwait(false);
        }
        finally
        {
            // まとめて記録するつもりで溜めていた分を、残さず出す。
            FlushGone(force: true);
        }
    }

    // ---- 取得する前にリモートから消えたファイルの記録 ----
    // 溜まっている間にリモートが一括で消されると、1 件ずつ出すとログが埋まる。静かなときの 1 件目はそのまま出し、
    // 続けて起きた分は GoneLogInterval ごとに 1 行 (件数と先頭の数件の名前) にまとめる。

    /// <summary>消えたファイルの記録をまとめる間隔。</summary>
    internal static readonly TimeSpan GoneLogInterval = TimeSpan.FromSeconds(5);

    /// <summary>まとめた行に載せる名前の数。</summary>
    internal const int GoneLogNames = 5;

    private readonly object _goneGate = new();
    private readonly List<string> _goneNames = [];
    private int _goneCount;
    private long? _goneLoggedAt;

    private void NoteGone(string name)
    {
        string? single = null;
        lock (_goneGate)
        {
            if (_goneCount == 0 && (_goneLoggedAt is not { } at || _time.GetElapsedTime(at) >= GoneLogInterval))
            {
                _goneLoggedAt = _time.GetTimestamp();
                single = $"{name} は取得する前にリモートから消えました。";
            }
            else
            {
                _goneCount++;
                if (_goneNames.Count < GoneLogNames)
                {
                    _goneNames.Add(name);
                }
            }
        }

        if (single is not null)
        {
            _log.Info(single);
        }
        else
        {
            FlushGone(force: false);
        }
    }

    /// <summary>まとめていた「消えた」の記録を、間隔が過ぎていれば (または <paramref name="force"/> なら) 1 行で出す。</summary>
    private void FlushGone(bool force)
    {
        string line;
        lock (_goneGate)
        {
            if (_goneCount == 0 || (!force && _goneLoggedAt is { } at && _time.GetElapsedTime(at) < GoneLogInterval))
            {
                return;
            }

            var names = string.Join("、", _goneNames) + (_goneCount > _goneNames.Count ? " ほか" : string.Empty);
            line = $"取得する前にリモートから消えたファイルが、さらに {_goneCount:N0} 件ありました ({names})。";
            _goneCount = 0;
            _goneNames.Clear();
            _goneLoggedAt = _time.GetTimestamp();
        }

        _log.Info(line);
    }

    private async Task RunCoreAsync(ISftpSession session, CancellationToken stopToken, CancellationToken abortToken, string connection)
    {
        while (!stopToken.IsCancellationRequested)
        {
            FlushGone(force: false);
            abortToken.ThrowIfCancellationRequested();

            if (!_tracker.TryDequeue(out var file, out var queueDwell, out var sinceObserved))
            {
                try
                {
                    await _tracker.WaitForWorkAsync(IdleWait, stopToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stopToken.IsCancellationRequested)
                {
                    return;
                }

                continue;
            }

            if (stopToken.IsCancellationRequested)
            {
                // 取り出すのと同時に停止の指示が来た。この 1 件は始めずに行列へ戻す
                // (「停止を押した後は新しい転送を始めない」を、取り出しの瞬間まで含めて守る)。
                _tracker.ReturnToQueue(file);
                return;
            }

            await TransferAsync(session, connection, file, queueDwell, sinceObserved, stopToken, abortToken).ConfigureAwait(false);
        }
    }

    private async Task TransferAsync(
        ISftpSession session,
        string connection,
        TrackedFile file,
        TimeSpan queueDwell,
        TimeSpan sinceObserved,
        CancellationToken stopToken,
        CancellationToken abortToken)
    {
        var size = file.Size;
        var modified = file.LastWriteTimeUtc;
        var remotePath = _remotePathOf(file.Name);

        // 取り直し (自動も、利用者が指示したものも) は、新しい画像のための余裕を別に残して判定する。取り直しは古い版を消さずに
        // 退避するので、そのぶん保存先が増える。空きが少ないときに、取り直しが空きを使い切って新しい画像を取得できなくなるのを防ぐ。
        var refetchTransfer = file.IsRefetch;
        var headroom = refetchTransfer ? _tracker.AutoRefetchHeadroom() : 0;
        // 空き容量の問い合わせ (GetDiskFreeSpaceEx) は、保存先が NAS・共有だと戻らないことがある。見張りに出す。
        LocalFileStore.SpaceReservation? reserved;
        long available;
        bool fitsWithoutHeadroom;
        using (_watch?.Begin(ActivityStage.LocalCheck, connection, file.Name))
        {
            reserved = _store.ReserveSpace(size, _options.MinimumFreeSpace + headroom, out available);
            fitsWithoutHeadroom = reserved is null && refetchTransfer && _store.HasFreeSpace(size, _options.MinimumFreeSpace, out _);
        }

        using var reservation = reserved;
        if (fitsWithoutHeadroom)
        {
            _log.Debug($"転送を始めずに戻す: {file.Name} (取り直し。新しい画像のための余裕を残すと入らない: 空き {DiagnosticText.Bytes(available)}、残す余裕 {DiagnosticText.Bytes(headroom)})");
            // 余裕を残すと入らないだけ。取り直しを保留し (転送待ちへ戻す)、新しい画像の取得は続ける。空きが戻れば再開する。
            if (_tracker.HoldAutoRefetchesForSpace(file))
            {
                var text = available >= 0 ? $"{available / (1024.0 * 1024 * 1024):F1} GB" : "不明";
                _log.Warn($"保存先の空き容量が少なくなっています (空き {text})。新しい画像のための余裕 ({headroom / (1024.0 * 1024 * 1024):F1} GB) を残すため、"
                    + "取り直しを保留します (新しい画像の取得は続けます)。空きが戻れば、自動で再開します。");
            }

            return;
        }

        if (reservation is null)
        {
            // 容量が足りないときは完成扱いにせず、転送を止めて待つ。
            _log.Debug($"転送を始めずに戻す: {file.Name} (保存先の空きが足りない: 空き {DiagnosticText.Bytes(available)}、要る {DiagnosticText.Bytes(size)} + 残す {DiagnosticText.Bytes(_options.MinimumFreeSpace + headroom)})");
            _tracker.ReturnToQueue(file);
            _metrics.DiskSpaceLow = true;
            WarnDiskSpace(available, size, _options.MinimumFreeSpace + headroom);
            await DelayIgnoringStop(DiskFullWait, stopToken).ConfigureAwait(false);
            return;
        }

        _metrics.DiskSpaceLow = false;
        if (refetchTransfer && _tracker.ReleaseAutoRefetchSpaceHold())
        {
            _log.Info("保存先の空きが戻ったので、保留していた取り直しを再開します。");
        }

        // 取り直しで「書き終わった」と確かめたときの内容の見本。受け取った内容がこれと違えば、確かめた版ではない。
        var verifiedSamples = _tracker.GetVerifiedRefetchSamples(file);
        var startedAt = _time.GetTimestamp();
        string? tempPath = null;
        var recheck = sinceObserved >= _options.ScanInterval + _options.RecheckBeforeTransferAfter;
        _log.Debug($"転送の開始: {file.Name} {DiagnosticText.Bytes(size)}、更新 {DiagnosticText.Utc(modified)}、接続 {connection}、転送待ちで {DiagnosticText.Seconds(queueDwell)}"
            + (file.Attempts > 0 ? $"、失敗 {file.Attempts} 回の後" : string.Empty)
            + (refetchTransfer ? (file.IsAutoRefetch ? "、自動の取り直し" : "、取り直し (指示)") : string.Empty)
            + (file.VerifyExisting && !refetchTransfer ? "、保存先の同名ファイルと照合する" : string.Empty)
            + (recheck ? $"、最後の観測から {DiagnosticText.Seconds(sinceObserved)} たったので先に属性を確かめる" : string.Empty));
        long receiveStart = 0, receiveEnd = 0, flushEnd = 0, attributesEnd = 0, publishStart = 0;

        // 見張りの記録: この転送が、いまどの段階で、最後にいつ進んだか (受信済みバイトも)。
        using var activity = _watch?.Begin(ActivityStage.TransferAttributes, connection, file.Name);
        CountingStream? counting = null;
        var downloading = false;

        try
        {
            if (recheck)
            {
                // 転送待ちで長く待っていた。その間にリモートが変わっていないか、始める前に確かめる。
                var before = await _getAttributes(session, file.Name, abortToken).ConfigureAwait(false);
                if (before is null)
                {
                    _log.Debug($"転送をやめる: {file.Name} (転送の前に確かめたら、リモートに無かった)");
                    _tracker.MarkGone(file);
                    return;
                }

                if (!Matches(before.Value, size, modified))
                {
                    _log.Debug($"転送をやめる: {file.Name} (転送待ちの間にリモートが変わった: いま {DiagnosticText.Bytes(before.Value.Size)}、更新 {DiagnosticText.Utc(before.Value.LastWriteTimeUtc)}、種類 {before.Value.Kind})");
                    _tracker.MarkChanged(file, before);
                    return;
                }
            }

            if (refetchTransfer)
            {
                // ここから実際に転送する。自動の取り直しなら、同じ名前の回数と量の歯止めを、この時点で数える
                // (利用者が指示した取り直しは、数えない)。
                _tracker.NoteAutoRefetchTransfer(file);
            }

            long written;
            string hash;
            ContentSample[]? samples;
            // 一時ファイルを作る (事前の確保を含む) のは保存先の側の処理。通信の待ちと取り違えない。
            activity?.Enter(ActivityStage.LocalWrite);
            var local = _store.CreateTemp(size, out tempPath);
            await using (local.ConfigureAwait(false))
            {
                // 事前に確保できた分は、もうディスクの空きから引かれている。予約と二重に数えない。
                reservation.NoteAllocated(LocalFileStore.GetAllocatedBytes(local));
                // 流れてくる内容から、先頭・中央・末尾の見本を取っておく (あとで、リモートの内容が変わっていないかを確かめる相手)。
                using var sampler = new ContentSampler(size);
                using var stream = counting = new CountingStream(local, _metrics, reservation, sampler, activity);
                activity?.Enter(ActivityStage.Receiving);
                downloading = true;
                receiveStart = _time.GetTimestamp();
                await session.DownloadAsync(remotePath, counting, abortToken).ConfigureAwait(false);
                receiveEnd = _time.GetTimestamp();
                downloading = false;
                written = counting.BytesWritten;
                hash = counting.GetHashHex();
                samples = sampler.Finish();

                if (written == size && _options.FlushToDisk)
                {
                    // 完成名で見えるようにする前に、内容をディスクまで書き出させる
                    // (電源断のあとに、名前だけ完成で中身が欠けたファイルを残さないため)。
                    activity?.Enter(ActivityStage.Flush);
                    local.Flush(flushToDisk: true);
                }
            }

            flushEnd = _time.GetTimestamp();
            NoteSlowLocal(file.Name, "ディスクへの書き出しと一時ファイルを閉じる", _time.GetElapsedTime(receiveEnd, flushEnd));
            activity?.Enter(ActivityStage.TransferAttributes);

            if (written != size)
            {
                // 観測したサイズと実際に読めた量が違う = まだ書き込み中だった。
                _log.Debug($"転送をやめる: {file.Name} (受信した大きさ {DiagnosticText.Bytes(written)} が、完成と判定した大きさ {DiagnosticText.Bytes(size)} と違う。まだ書き込み中だった)");
                LocalFileStore.DeleteTemp(tempPath);
                _tracker.MarkChanged(file, null);
                return;
            }

            if (verifiedSamples is not null && samples is not null && !verifiedSamples.AsSpan().SequenceEqual(samples))
            {
                // 大きさは合っているが、完成を確かめたときとは内容が違う (確かめた後で、リンクの先が切り替わった・書き込みが再開した)。
                // 確かめていない版を完成名へ出さない。一時ファイルの段階で捨てて、安定待ち (見本の読み直しから) へ戻す。
                LocalFileStore.DeleteTemp(tempPath);
                _tracker.MarkChanged(file, null);
                _log.Warn($"{file.Name}: 転送した内容が、書き終わったと確かめたときの内容と違っています (確かめた後で、サーバー側の中身が入れ替わったか、書き込みが再開しました)。"
                    + "この版では置き換えず、確かめ直します。");
                return;
            }

            var after = await _getAttributes(session, file.Name, abortToken).ConfigureAwait(false);
            attributesEnd = _time.GetTimestamp();
            if (after is null)
            {
                _log.Debug($"転送をやめる: {file.Name} (受信した後に確かめたら、リモートに無かった)");
                LocalFileStore.DeleteTemp(tempPath);
                _tracker.MarkGone(file);
                return;
            }

            if (!Matches(after.Value, size, modified))
            {
                // 転送している間にリモートが変わった。読んだ内容は信用できない。
                _log.Debug($"転送をやめる: {file.Name} (受信している間にリモートが変わった: 受信前 {DiagnosticText.Bytes(size)}・{DiagnosticText.Utc(modified)} → いま {DiagnosticText.Bytes(after.Value.Size)}・{DiagnosticText.Utc(after.Value.LastWriteTimeUtc)})");
                LocalFileStore.DeleteTemp(tempPath);
                _tracker.MarkChanged(file, after);
                return;
            }

            if (file.IsRefetch && _tracker.IsRefetchOfDownloadedVersion(file) && _store.HasDownloadedContent(file.Name, hash))
            {
                // サーバー側が、手元の版を取得したときの大きさと更新日時に戻っていて、転送した全量の SHA-256 も手元の版と同じだった。
                // 置き換える必要は無い (置き換えても、同じ内容の版が退避先に増えるだけ)。手元の版のまま、取得済みに戻す。
                LocalFileStore.DeleteTemp(tempPath);
                _tracker.MarkRefetchUnchanged(file, samples);
                _log.Info($"{file.Name}: サーバー側は、取得したときの大きさと更新日時に戻っていました。全量を取得して確かめたところ、内容は、手元の版と同じでした。置き換えていません。");
                return;
            }

            // ここが「打ち切れる最後の地点」。この先 (完成名への改名と記録) は途中でやめない。
            abortToken.ThrowIfCancellationRequested();
            activity?.Enter(ActivityStage.Publish);
            publishStart = _time.GetTimestamp();

            string finalPath;
            string? refetchNote = null;
            var refetched = false;
            var placement = RefetchPlacement.Replaced;
            string? previousVersion = null;
            string? replaceNote = null;
            var autoRefetch = file.IsRefetch && file.IsAutoRefetch;
            var plainCommit = false;
            var adoptedExisting = false;
            try
            {
                var existing = ExistingVerification.Missing;
                if (!file.IsRefetch && file.VerifyExisting)
                {
                    // 別の取得元でも使った名前。保存先の同名ファイルには触れず、取得した内容と見比べる。
                    existing = await VerifyExistingAsync(file, size, modified, hash, abortToken).ConfigureAwait(false);
                    if (existing == ExistingVerification.Mismatch)
                    {
                        LocalFileStore.DeleteTemp(tempPath);
                        const string problem = "保存先にある同じ名前のファイルは、このアプリが取得した記録が無く、全量を取得して見比べたところ、サーバー側と内容が一致しません (または、通常のファイルとして照合できません)。上書きしません。別の Run の画像でないか、確かめてください。";
                        _tracker.MarkNeedsAttention(file, problem);
                        _metrics.ErrorOccurred();
                        _log.Warn($"要確認: {file.Name} — {problem}");
                        return;
                    }

                    if (existing == ExistingVerification.Busy)
                    {
                        // 一致とも不一致とも言えない。既存ファイルは残し、失敗の回数には数えずに、時間を置いて確かめ直す。
                        LocalFileStore.DeleteTemp(tempPath);
                        const string problem = "保存先の同名ファイルを他のプログラムが使用中のため、内容を照合できません。空きしだい確かめ直します。";
                        var wait = _tracker.RetryWhenLocalFileIsFree(file, problem);
                        _log.Warn($"{file.Name}: {problem} (約 {wait.TotalMinutes:F0} 分後)");
                        return;
                    }
                }

                if (file.IsRefetch)
                {
                    // 取得した後でリモートが変わったファイルの取り直し。新しい内容は、ここまでで取得・検証できている。
                    // 入れ替えは 1 回だけ試す (古い版は消さずに退避する)。普通でないことがあれば手を引く: 新しい内容は .sftpwatcher\pending に残し、
                    // 完成名のファイルは古い版のまま (上書きしない)、要確認で知らせる。
                    var result = _store.CommitRefetched(tempPath, file.Name, size, modified, hash, samples);
                    finalPath = result.Path;
                    refetched = true;
                    placement = result.Placement;
                    previousVersion = result.OldMovedTo;
                    replaceNote = result.Note;
                    var how = autoRefetch ? "自動で取り直しました" : "取り直しました";
                    refetchNote = placement != RefetchPlacement.Replaced ? null
                        : result.OldMovedTo is { } moved ? $"{how}: {file.Name} (古い方は {moved} に退避)"
                        : $"{how}: {file.Name}";
                }
                else if (existing == ExistingVerification.Match)
                {
                    // 既存ファイルが同じ内容だった (採用は記録済み)。取得した方は要らない。
                    LocalFileStore.DeleteTemp(tempPath);
                    finalPath = _store.GetFinalPath(file.Name);
                    adoptedExisting = true;
                }
                else
                {
                    // ふつうの確定。照合するはずだった既存ファイルが無くなっていた場合もここへ来る
                    // (見比べる相手が無いので、新しいファイルとして置く)。
                    // Commit は上書きしない。例外を出すのは改名までの失敗だけ (改名後に履歴を書けなかった場合は例外にならない)。
                    // だから、ここで完成名のファイルが在るなら、それは他のプログラムが作ったものである。
                    plainCommit = true;
                    finalPath = _store.Commit(tempPath, file.Name, size, modified, hash, samples);
                }
            }
            catch (PublishingClosedException ex)
            {
                // 最後の打ち切りの確認を通った後で、保存先への公開が閉じられた (強制中断・保存先の退役)。この転送は公開しない。
                // 打ち切りと同じ扱いにする (下で、一時ファイルを消して、転送待ちへ戻す)。
                throw new OperationCanceledException(ex.Message, ex);
            }
            catch (LocalFolderRefusedException ex)
            {
                // サブフォルダの中のファイルを、保存先の中のそのフォルダに置けない (リンク・別の保存先・綴りの違うフォルダ)。
                // 試し直しても変わらないので、失敗の回数には数えず、要確認にする。
                LocalFileStore.DeleteTemp(tempPath);
                _tracker.MarkNeedsAttention(file, ex.Message);
                _metrics.ErrorOccurred();
                _log.Warn($"要確認: {file.Name} — {ex.Message}");
                return;
            }
            catch (IOException ex) when (plainCommit && File.Exists(_store.GetFinalPath(file.Name)))
            {
                // 完成名のファイルが既にある (監視を始めた後に、他のプログラムが同じ名前で作った)。黙って上書きしない。
                LocalFileStore.DeleteTemp(tempPath);
                _tracker.MarkNeedsAttention(file, "保存先に同じ名前のファイルが既にあります。上書きしません。 (" + ex.Message + ")");
                _metrics.ErrorOccurred();
                _log.Warn($"要確認: {file.Name} — 保存先に同じ名前のファイルが既にあります。");
                return;
            }

            if (_store.TakeHistoryProblem() is { } historyProblem)
            {
                _metrics.ErrorOccurred();
                _log.Error($"取得履歴を書き込めません ({historyProblem})。画像の保存は続けますが、保存先の空き容量と書き込み権限を確認してください。");
            }

            var publishEnd = _time.GetTimestamp();
            NoteSlowLocal(file.Name, "確定 (完成名への改名と履歴の書き込み)", _time.GetElapsedTime(publishStart, publishEnd));
            if (replaceNote is not null)
            {
                // 要確認: 入れ替えから手を引いた (新しい版は pending)、または入れ替えの直前に保存された版を退避した。
                _metrics.ErrorOccurred();
                _log.Error($"要確認: {file.Name} — {replaceNote}");
            }

            if (refetched && placement == RefetchPlacement.Withdrawn)
            {
                // 完成名には置いていない。手元の版 (古い版) のまま「取得後に変わった」に戻し、利用者の確認を待つ (自動では試し直さない)。
                _metrics.FileRefetched(autoRefetch, replaced: false);
                var kept = _store.HasHeldCandidate(file.Name);
                _tracker.MarkRefetchWithdrawn(file, replaceNote!, keptNewVersion: kept);
                _log.Debug($"転送の終了 (入れ替えから手を引いた): {file.Name} {DiagnosticText.Bytes(written)}、"
                    + (kept ? $"新しい版 {finalPath}" : "新しい版は pending に置いていない (残したときは、要確認の文に場所がある)") + $"、SHA-256 {hash}");
                return;
            }

            // 改名に成功して初めて取得済みにする。
            var sinceDiscovery = _tracker.MarkCompleted(file, finalPath, samples);
            Interlocked.Increment(ref _published);
            var transferTime = _time.GetElapsedTime(startedAt);
            var receive = _time.GetElapsedTime(receiveStart, receiveEnd);
            var timings = $"受信 {DiagnosticText.Ms(receive)} ({DiagnosticText.Rate(written, receive)})、書き出し {DiagnosticText.Ms(_time.GetElapsedTime(receiveEnd, flushEnd))}、"
                + $"受信後の属性 {DiagnosticText.Ms(_time.GetElapsedTime(flushEnd, attributesEnd))}、確定 (改名と履歴) {DiagnosticText.Ms(_time.GetElapsedTime(publishStart, publishEnd))}、"
                + $"計 {DiagnosticText.Ms(transferTime)}、見つけてから {DiagnosticText.Seconds(sinceDiscovery)}";
            if (adoptedExisting)
            {
                _log.Debug($"転送の終了 (照合): {file.Name} {DiagnosticText.Bytes(written)}、保存先の同名ファイルと SHA-256 が一致したので、既存のものを取得済みとして採用 (取得した方は消した)。{timings}、SHA-256 {hash}");
                // 照合のために全量を読んだが、保存先に置いたファイルは無い (既存のものをそのまま採用した)。
                // 「Downloaded」とは記録せず、取得の件数・待ち時間・転送時間の統計にも、完了の通知にも入れない
                // (履歴の無い既存ファイルを、名前・サイズ・日時の一致で採用したときと同じ扱い)。
                _metrics.ExistingFileVerified();
                // 知らせは 1 件ずつ出さず、まとめて 1 行にする (1 万枚の照合で、ログを埋めない)。
                if (_tracker.NoteExistingAdopted() is { } adopted)
                {
                    _log.Info(adopted.ToString());
                }

                return;
            }

            if (refetched)
            {
                _metrics.FileRefetched(autoRefetch, replaced: true);
            }
            else
            {
                _metrics.FileDownloaded(sinceDiscovery, queueDwell, transferTime, file.IsBacklog);
            }

            var seconds = transferTime.TotalSeconds;
            var rate = seconds > 0 ? size / seconds / (1024 * 1024) : 0;
            _log.Info($"Downloaded: {file.Name} ({size / (1024.0 * 1024.0):F1} MB, {rate:F1} MB/s)");
            // 確定先は、ふつうは保存先 + 名前 (書かない)。取り直しでは、置いた場所と古い方の退避先を書く。
            _log.Debug($"転送の終了: {file.Name} {DiagnosticText.Bytes(written)}、{timings}、SHA-256 {hash}"
                + (refetched ? $"、取り直しの置き方 {placement}、置いた先 {finalPath}{(previousVersion is null ? string.Empty : "、古い方の退避先 " + previousVersion)}" : string.Empty));
            if (refetchNote is not null)
            {
                _log.Warn(refetchNote);
            }

            // 取り直しの通知は、それと分かる形で出す (受け取る側が、同じ名前の画像を読み直せるように)。
            _onCompleted?.Invoke(new CompletedFile(file.Name, finalPath, size, sinceDiscovery, queueDwell, transferTime, file.IsBacklog)
            {
                IsRefetch = refetched,
                IsAutoRefetch = refetched && autoRefetch,
                PreviousVersionPath = previousVersion,
            });
        }
        catch (OperationCanceledException)
        {
            // 強制停止など。途中までの一時ファイルは完成扱いにしない。
            _log.Debug($"転送を打ち切った: {file.Name} (停止・接続の打ち切り。受信 {DiagnosticText.Bytes(counting?.BytesWritten ?? 0)}、{DiagnosticText.Ms(_time.GetElapsedTime(startedAt))}。転送待ちへ戻す)");
            LocalFileStore.DeleteTemp(tempPath);
            _tracker.ReturnToQueue(file);
            throw;
        }
        catch (SftpConnectionLostException ex)
        {
            // 接続断。再接続後に最初から取り直す (失敗の回数には数えない)。
            _log.DebugException($"転送の途中で接続が使えなくなった: {file.Name} (受信 {DiagnosticText.Bytes(counting?.BytesWritten ?? 0)} / {DiagnosticText.Bytes(size)}、"
                + $"{DiagnosticText.Ms(_time.GetElapsedTime(startedAt))}、時間切れ {DiagnosticText.YesNo(ex.IsOperationTimeout)}、受信中 {DiagnosticText.YesNo(downloading)}。転送待ちへ戻す)", ex);
            if (ex.IsOperationTimeout && downloading)
            {
                NoteTransferTimeout(file.Name, size, counting?.BytesWritten ?? 0, activity);
            }

            LocalFileStore.DeleteTemp(tempPath);
            _tracker.ReturnToQueue(file);
            throw;
        }
        catch (RemoteSizeExceededException)
        {
            _log.Debug($"転送をやめる: {file.Name} (受信が、完成と判定した大きさ {DiagnosticText.Bytes(size)} を超えた。まだ書き込み中だった)");
            LocalFileStore.DeleteTemp(tempPath);
            _tracker.MarkChanged(file, null);
        }
        catch (RemoteNotFoundException ex)
        {
            _log.Debug($"転送をやめる: {file.Name} (リモートに無かった: {DiagnosticText.OneLine(ex.Message)})");
            LocalFileStore.DeleteTemp(tempPath);
            _tracker.MarkGone(file);
            NoteGone(file.Name);
        }
        catch (Exception ex) when (ex is RemoteAccessDeniedException or RemoteOperationException)
        {
            _log.DebugException($"転送に失敗 (あとで再試行): {file.Name}", ex);
            LocalFileStore.DeleteTemp(tempPath);
            Failed(file, ex.Message);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // ローカル側の失敗 (容量不足、権限、ウイルス対策ソフトによるロックなど)。
            _log.DebugException($"保存先の側の失敗: {file.Name} (HRESULT 0x{ex.HResult:X8}、段階 {(activity is null ? "-" : ActivityWatch.Describe(activity.Stage))})", ex);
            LocalFileStore.DeleteTemp(tempPath);
            if (IsDiskFull(ex))
            {
                _tracker.ReturnToQueue(file);
                _metrics.DiskSpaceLow = true;
                WarnDiskSpace(LocalFileStore.GetAvailableFreeSpace(_store.Directory), size, _options.MinimumFreeSpace);
                await DelayIgnoringStop(DiskFullWait, stopToken).ConfigureAwait(false);
            }
            else if (_isDestinationFailure?.Invoke(ex) == true)
            {
                // 保存先の全体に届かない (ドライブが外れた、共有が切れた)。この画像の失敗ではないので、失敗の回数には数えない。
                // 転送待ちへ戻し、保存先が戻るのを上位 (WatcherController) に待ってもらう。
                _tracker.ReturnToQueue(file);
                throw new LocalDestinationUnavailableException("保存先に書けません: " + ex.Message, ex);
            }
            else
            {
                Failed(file, "保存先への書き込みに失敗しました: " + ex.Message);
            }
        }
        catch (Exception ex)
        {
            // 想定していない失敗。「転送中」のまま取り残さないよう行列へ戻してから、上位 (再接続の判断) へ任せる。
            _log.DebugException($"転送で想定していない失敗: {file.Name} (転送待ちへ戻し、接続の判断に任せる)", ex);
            LocalFileStore.DeleteTemp(tempPath);
            _tracker.ReturnToQueue(file);
            throw;
        }
    }

    /// <summary>
    /// 取得した内容と保存先の既存ファイルを見比べる。既存ファイルが使用中なら、少し待って何回か確かめ直す。
    /// </summary>
    private async Task<ExistingVerification> VerifyExistingAsync(TrackedFile file, long size, DateTime modified, string hash, CancellationToken abortToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            var result = await _store.VerifyExistingAsync(file.Name, size, modified, hash, abortToken).ConfigureAwait(false);
            if (result != ExistingVerification.Busy || attempt >= VerifyBusyRetries)
            {
                return result;
            }

            await Task.Delay(VerifyBusyWait, _time, abortToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 転送が応答待ちの時間切れで失敗したときの記録: 受信済みバイト、最後に受信が進んでからの時間、段階。
    /// 受信が進んでいたのなら、回線が切れたのではなく遅い可能性がある (<see cref="TransferThrottle"/> の判定の材料)。
    /// </summary>
    private void NoteTransferTimeout(string name, long size, long received, Activity? activity)
    {
        // SSH.NET は、READ が時間切れになった後、後始末の CLOSE の応答も同じ期限まで待つ (表に出る例外は CLOSE のもの)。
        // どちらの待ちだったかは例外からは分からないので、受信済みバイトで段階を見分ける。
        var stage = received <= 0 ? "受信が始まる前 (OPEN・FSTAT・最初の READ)"
            : received < size ? "受信の途中 (READ。その後の後始末の CLOSE を含む)"
            : "全量を受信した後 (CLOSE)";
        var idle = activity?.SinceProgress(_time);
        _log.Warn($"{name}: 転送が、サーバーの応答待ちの時間切れになりました。段階: {stage}。受信 {received / (1024.0 * 1024.0):F1} / {size / (1024.0 * 1024.0):F1} MB"
            + (idle is { } since ? $"、最後に受信が進んでから {since.TotalSeconds:F0} 秒。" : "。"));
        if (received > 0)
        {
            Volatile.Write(ref _lastTimeoutStage, received < size ? "受信の途中" : "全量を受信した後");
            Interlocked.Increment(ref _timeoutsWithProgress);
        }
    }

    /// <summary>保存先の側の 1 段階が長くかかったら、詳しいログに残す (10 秒を超えたら目立つように)。1 秒以下は、終了の行の内訳だけ。</summary>
    private void NoteSlowLocal(string name, string what, TimeSpan took)
    {
        if (took > TimeSpan.FromSeconds(10))
        {
            _log.DetailWarn($"保存先の処理が遅い: {name} の{what}に {DiagnosticText.Seconds(took)} かかりました (保存先のドライブ・共有・ウイルス対策ソフトを疑う)。");
        }
        else if (took > TimeSpan.FromSeconds(1))
        {
            _log.Debug($"保存先の処理に時間がかかった: {name} の{what}に {DiagnosticText.Seconds(took)}");
        }
    }

    private static bool Matches(in RemoteEntry observed, long size, DateTime modified) =>
        observed.Kind == RemoteEntryKind.File && observed.Size == size && observed.LastWriteTimeUtc == modified;

    private void Failed(TrackedFile file, string problem)
    {
        _metrics.ErrorOccurred();
        if (_tracker.MarkFailed(file, problem))
        {
            _log.Error($"要確認: {file.Name} — 繰り返し失敗したため、自動の再試行をやめました。{problem}");
        }
        else
        {
            _log.Warn($"{file.Name} の取得に失敗しました。あとで再試行します。{problem}");
        }
    }

    /// <param name="available">いまの空き (測れなければ負)。</param>
    /// <param name="needed">この画像の大きさ。</param>
    /// <param name="keep">画像を置いた後も残しておく空き (<see cref="WatchOptions.MinimumFreeSpace"/>。取り直しなら、新しい画像のための余裕を足したもの)。</param>
    private void WarnDiskSpace(long available, long needed, long keep)
    {
        _metrics.DiskFreeWhenLow = available;
        // 同じ警告を転送のたびに繰り返さない (1 分に 1 回)。
        var now = _time.GetTimestamp();
        if (_lastDiskWarningAt != 0 && _time.GetElapsedTime(_lastDiskWarningAt, now) < TimeSpan.FromMinutes(1))
        {
            return;
        }

        _lastDiskWarningAt = now;
        var text = available >= 0 ? $"{available / (1024.0 * 1024 * 1024):F1} GB" : "不明";
        _log.Error($"保存先の空き容量が足りません (空き {text}。画像 {needed / (1024.0 * 1024):F1} MB を置いた後も、{keep / (1024.0 * 1024 * 1024):F1} GB の空きを残します)。空きができるまで転送を止めています。");
    }

    private async Task DelayIgnoringStop(TimeSpan delay, CancellationToken stopToken)
    {
        try
        {
            await Task.Delay(delay, _time, stopToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static bool IsDiskFull(Exception ex)
    {
        const int errorHandleDiskFull = unchecked((int)0x80070027);
        const int errorDiskFull = unchecked((int)0x80070070);
        return ex.HResult is errorHandleDiskFull or errorDiskFull;
    }

    /// <summary>
    /// 書き込んだバイト数を数え、SHA-256 を計算しながら、そのまま下のストリームへ流す。
    /// ハッシュは履歴に残し、あとで「以前受け取った内容と同じか」を確かめられるようにする。
    /// </summary>
    internal sealed class RemoteSizeExceededException : Exception { }

    internal sealed class CountingStream(
        Stream inner, WatcherMetrics metrics, LocalFileStore.SpaceReservation reservation, ContentSampler? sampler = null, Activity? activity = null) : Stream
    {
        private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        public long BytesWritten { get; private set; }

        public string GetHashHex() => Convert.ToHexString(_hash.GetCurrentHash()).ToLowerInvariant();

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => BytesWritten;
            set => throw new NotSupportedException();
        }

        // 見張りの記録: 保存先へ書いている間は「保存先への書き込み」、書き終えたら「受信」に戻す
        // (ここが呼ばれたこと自体が、サーバーからデータが届いた印。書き込みが戻らなければ、保存先の側で止まっている)。
        public override void Write(byte[] buffer, int offset, int count)
        {
            CheckLength(count);
            activity?.Enter(ActivityStage.LocalWrite);
            inner.Write(buffer, offset, count);
            Count(buffer.AsSpan(offset, count));
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            CheckLength(buffer.Length);
            activity?.Enter(ActivityStage.LocalWrite);
            inner.Write(buffer);
            Count(buffer);
        }

        public override async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            CheckLength(count);
            activity?.Enter(ActivityStage.LocalWrite);
            await inner.WriteAsync(buffer.AsMemory(offset, count), cancellationToken).ConfigureAwait(false);
            Count(buffer.AsSpan(offset, count));
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            CheckLength(buffer.Length);
            activity?.Enter(ActivityStage.LocalWrite);
            await inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
            Count(buffer.Span);
        }

        private void CheckLength(int count)
        {
            if (count > reservation.Remaining)
            {
                throw new RemoteSizeExceededException();
            }
        }

        private void Count(ReadOnlySpan<byte> written)
        {
            _hash.AppendData(written);
            sampler?.Append(BytesWritten, written);
            BytesWritten += written.Length;
            reservation.Written(written.Length);
            metrics.BytesTransferred(written.Length);
            if (activity is not null)
            {
                activity.Progress(written.Length);
                activity.Enter(ActivityStage.Receiving);
            }
        }

        public override void Flush() => inner.Flush();

        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _hash.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
