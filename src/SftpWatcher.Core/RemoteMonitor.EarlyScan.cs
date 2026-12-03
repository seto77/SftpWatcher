using SftpWatcher.Core.Sftp;

namespace SftpWatcher.Core;

// 変化の兆しで、次の走査を早める (2026-12-04 作者の決定「両方」の 2 つ目)。
//
// 新しいファイルが保存先に現れるまでの時間の半分ほどは、次の走査を待つ時間 (間隔 5 秒の平均の半分) だった。走査と走査の間に、
// 取得元と、いちばん新しいサブフォルダの更新日時を確かめ (STAT、往復 1 回ずつ)、変わっていたら、待ちを切り上げて走査する。
// フォルダの更新日時は、中に名前を作る・消す・名前を変えると変わる。標準の形 (取得元の下に Run のフォルダ、中に 2 件) では、
// 新しい Run のフォルダができると取得元が、いま書いている Run に 2 件目ができると、そのフォルダが変わる。
//
// 早めるだけで、いつもの間隔の走査はそのまま続ける。見逃しても (SFTP v3 の更新日時は 1 秒刻みなので、控えた時刻と同じ秒の変化は
// 見えない、同じ名前への書き足しではフォルダの更新日時は変わらない、など)、次のいつもの走査で拾うので、取りこぼしにはならない。
// 問い合わせには、次のいつもの走査までの残りを期限に付ける (応答が詰まっても、いつもの走査を遅らせない。codex2 k6 B)。
internal sealed partial class RemoteMonitor
{
    /// <summary>変化の兆しを確かめる間隔 (走査と走査の間)。</summary>
    internal static readonly TimeSpan ChangeSignPoll = TimeSpan.FromMilliseconds(500);

    /// <summary>兆しで早めるときも、走査の終わりからこれだけは空ける (サーバーに、休みなく一覧を作らせないため)。</summary>
    internal static readonly TimeSpan ChangeSignMinimumWait = TimeSpan.FromMilliseconds(500);

    /// <summary>兆しの問い合わせ 1 回の期限の上限 (これより早く、いつもの走査の時刻が来るなら、そこまで)。</summary>
    internal static readonly TimeSpan ChangeSignTimeout = TimeSpan.FromSeconds(2);

    // 走査の一覧で見た更新日時 (走査の始めに捨て、その走査の一覧で控え直す)。取得元は一覧の「.」(出さないサーバーでは null)。
    // サブフォルダは、取得元の一覧で見た、いちばん新しいもの (リンクでないもの。無ければ null)。
    private DateTime? _rootListed;
    private (string Folder, DateTime Modified)? _newestListed;

    // 走査と走査の間の問い合わせで、最後に見た更新日時 (走査をまたいで残す)。サブフォルダの日時が null なら、消えていた・フォルダとして
    // 答えなかった。
    private DateTime? _rootAsked;
    private (string Folder, DateTime? Modified)? _newestAsked;

    // 期限までに答えが無かった問い合わせ。期限で待つのをやめても、SSH ライブラリの中では答えを待ち続ける (接続ごとに数の限られた
    // 働き手を 1 つ使う)。答えが来る (または接続が切れる) までは、次の問い合わせを出さない (codex2 k7 B)。
    private Task? _signInFlight;

    // 取得元の更新日時を確かめられなかった (サーバーのエラー、フォルダとして答えない)。この監視の間は、兆しを見ない。
    private bool _changeSignOff;

    /// <summary>早める仕組みを、この走査の後に使えるか。</summary>
    /// <param name="completed">直前の走査が最後まで終わった。</param>
    /// <param name="duration">直前の走査にかかった時間。</param>
    private bool ChangeSignUsable(bool completed, TimeSpan duration) =>
        _options.EarlyScanOnChange && !_changeSignOff && completed && !_slowListing && duration <= _options.ScanInterval / 4;

    /// <summary>走査の始めに、前の走査の一覧で控えた日時を捨てる (この走査の一覧で、控え直す)。</summary>
    private void BeginChangeSigns()
    {
        _rootListed = null;
        _newestListed = null;
    }

    /// <summary>取得元の一覧の「.」(取得元そのもの) の更新日時を控える。</summary>
    private void NoteRootSign(in RemoteEntry entry)
    {
        if (entry.Kind == RemoteEntryKind.Directory)
        {
            _rootListed = entry.LastWriteTimeUtc;
        }
    }

    /// <summary>取得元の一覧で見た、いちばん新しいサブフォルダを控える (走査の一覧の中で呼ぶ)。</summary>
    private void NoteNewestSign(string? folder, DateTime modified) =>
        _newestListed = folder is null ? null : (folder, modified);

    /// <summary>
    /// いま問い合わせた更新日時が、直前の走査の後に変わったものか。
    /// </summary>
    /// <remarks>
    /// 一覧で見た値 (<paramref name="listed"/>) と違っても、前の問い合わせ (<paramref name="asked"/>。直前の走査の一覧より前) と同じなら、
    /// 一覧の時点から変わっていない — 一覧の値の付け方が問い合わせと違うサーバー (「.」にいまの時刻を返す、など) で、待つたびに
    /// 早めてしまわないため。前の問い合わせが無いときは、一覧の値とだけ比べる (食い違うサーバーでも、空振りは 1 回で止まる)。
    /// 一覧の値も無いときは、前の問い合わせとだけ比べる (一覧の前の変化で 1 回、余分に早めることがある)。
    /// </remarks>
    internal static bool ChangedSinceListing(DateTime current, DateTime? listed, DateTime? asked) =>
        asked is { } before
            ? current != before && current != listed
            : listed is { } shown && current != shown;

    /// <summary>
    /// 直前の走査の後に、取得元、またはいちばん新しいサブフォルダの更新日時が変わったか (消えたかを含む) を確かめる。変わっていれば、
    /// 変わった場所の説明を返す。変わっていない・期限 (<paramref name="limit"/>) までに答えが無いときは null。接続が切れたときは、
    /// そのまま流す (走査と同じく、つなぎ直す)。
    /// </summary>
    private async Task<string?> FindChangeSignAsync(ISftpSession session, TimeSpan limit, CancellationToken cancellationToken)
    {
        if (_signInFlight is { IsCompleted: false })
        {
            return null;
        }

        _signInFlight = null;
        var began = _time.GetTimestamp();
        var budget = Min(limit, ChangeSignTimeout);
        try
        {
            var root = await AskFolderAsync(session, _remoteDirectory, budget, cancellationToken).ConfigureAwait(false);
            if (root is not { Kind: RemoteEntryKind.Directory } current)
            {
                // フォルダとして答えない (初めからなら、この仕組みを使えないサーバー。途中からなら、取得元が消えた — 走査が知らせる)。
                // どちらでも、この監視の間はやめる (答えが変わらないまま、早め続けないため)。
                var seen = _rootAsked is not null;
                ChangeSignFailed(seen ? "取得元の更新日時の問い合わせに、フォルダとして答えなくなりました" : "取得元の更新日時の問い合わせに、フォルダとして答えませんでした");
                return seen ? "取得元" : null;
            }

            var rootChanged = ChangedSinceListing(current.LastWriteTimeUtc, _rootListed, _rootAsked);
            _rootAsked = current.LastWriteTimeUtc;
            if (rootChanged)
            {
                return "取得元";
            }

            // いちばん新しいサブフォルダ。中を読むと続けて接続が切れて、間を空けているフォルダには、問い合わせない (codex2 k6 B)。
            var left = budget - _time.GetElapsedTime(began);
            if (_newestListed is { } newest && DropHoldOf(newest.Folder) == DropHold.None && left > TimeSpan.Zero)
            {
                var last = _newestAsked is { } previous && previous.Folder == newest.Folder ? previous : default((string Folder, DateTime? Modified)?);
                var now = await AskFolderAsync(session, PathOf(newest.Folder), left, cancellationToken).ConfigureAwait(false);
                if (now is not { Kind: RemoteEntryKind.Directory } folder)
                {
                    // 消えた・フォルダとして答えない。同じフォルダで続けて見たときは早めない (答えが変わらないまま、早め続けないため。codex2 k7 B)。
                    _newestAsked = (newest.Folder, null);
                    return last is { Modified: null } ? null : "サブフォルダ " + PathOf(newest.Folder) + " ";
                }

                _newestAsked = (newest.Folder, folder.LastWriteTimeUtc);
                if (ChangedSinceListing(folder.LastWriteTimeUtc, newest.Modified, last?.Modified))
                {
                    return "サブフォルダ " + PathOf(newest.Folder) + " ";
                }
            }
        }
        catch (TimeoutException)
        {
            // 期限までに答えが無かった。早めずに、いつもの間隔で走査する。
        }
        catch (Exception ex) when (ex is RemoteNotFoundException or RemoteAccessDeniedException or RemoteOperationException)
        {
            ChangeSignFailed($"{DiagnosticText.Kind(ex)}: {DiagnosticText.OneLine(ex.Message)}");
        }

        return null;
    }

    /// <summary>
    /// フォルダの更新日時を問い合わせる (たどる問い合わせ)。期限 (<paramref name="limit"/>) までに答えが無ければ <see cref="TimeoutException"/>。
    /// そのときは、問い合わせを取り消さずに残し、答えが来るまで次を出さない (<see cref="_signInFlight"/>)。
    /// </summary>
    private async Task<RemoteEntry?> AskFolderAsync(ISftpSession session, string path, TimeSpan limit, CancellationToken cancellationToken)
    {
        var ask = session.GetTargetAttributesAsync(path, cancellationToken);
        try
        {
            return await ask.WaitAsync(limit, _time, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _signInFlight = ask;
            _ = ask.ContinueWith(static task => _ = task.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            throw;
        }
    }

    private void ChangeSignFailed(string why)
    {
        _changeSignOff = true;
        _log.Debug($"フォルダの更新日時を確かめられませんでした ({why})。この監視の間は、変化の兆しで走査を早めることはせず、いつもの間隔で走査します。");
    }
}
