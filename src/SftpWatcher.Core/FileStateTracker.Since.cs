namespace SftpWatcher.Core;

/// <summary>
/// 「指定した日時以降のファイルだけ取得する」(<see cref="WatchOptions.ModifiedSinceUtc"/>) の選び方。
/// </summary>
/// <remarks>
/// <para>
/// 選ぶのは、追跡に入れる入口 (<see cref="FileStateTracker.Observe"/>) と、まだ取得していないものの属性を見直すところ
/// (一覧・個別の確認・リンクの先・転送の直前と直後の取り直し)。名前の予測・名前だけの一覧で見つけた名前も、同じ入口を通る。
/// 更新日時が指定より前なら、追跡に入れない (取得しない。未取得・要確認・照合待ちのどれにも数えない)。数は別に覚えて
/// <see cref="TrackerCounts.OlderThanSince"/> に出す。後から更新されて指定以降になれば、ふつうの新しいファイルとして追跡に入る。
/// </para>
/// <para>
/// 当てないもの: この保存先の履歴で取得済みのもの (いまの指定より前でも、取得済みのまま。サーバー側で変われば、ふだんどおり
/// 「取得した後で変わった」)、取り直しの途中のもの、要確認になっているもの。
/// </para>
/// </remarks>
public sealed partial class FileStateTracker
{
    /// <summary>指定の日時より前と分かっている名前 1 件。</summary>
    private sealed class OldName
    {
        /// <summary>最後に見えた走査。</summary>
        public long Scan;

        /// <summary>シンボリックリンクか (リンクの先の日時は 1 件ずつ問い合わせるので、間隔を空けて確かめ直す)。</summary>
        public bool IsLink;

        /// <summary>リンクの先を確かめて、続けて指定より前だった回数。</summary>
        public int Rounds;

        /// <summary>リンクの先を、次に確かめ直してよい時刻 (単調な時計)。</summary>
        public long RetryAt;
    }

    /// <summary>
    /// 指定の日時より前のリンクの先を、確かめ直すまでの間隔 (続けて指定より前だったら広げる。最後の値を繰り返す)。
    /// リンクの先の日時は一覧に出ないので、毎回の走査で全件を問い合わせると、件数に比例して遅くなる (取得しないリンクは、いつまでも残る)。
    /// 後から更新されたリンクの先には、遅くともこの間隔で気付く。
    /// </summary>
    internal static readonly TimeSpan[] OldLinkRecheckDelays =
        [TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(120), TimeSpan.FromSeconds(300)];

    // 指定の日時 (協定世界時)。指定が無ければ null。
    private readonly DateTime? _since;

    // 指定の日時より前と分かっている名前 (追跡していないもの)。_gate を握って触る。
    private readonly Dictionary<string, OldName> _tooOld = new(StringComparer.Ordinal);

    /// <summary>指定の日時 (協定世界時)。指定が無ければ null。</summary>
    public DateTime? ModifiedSinceUtc => _since;

    /// <summary>この観測の更新日時が、指定の日時より前か (同じなら取る)。</summary>
    private bool IsBeforeSince(in RemoteEntry entry) => _since is { } since && entry.LastWriteTimeUtc.Ticks < since.Ticks;

    /// <summary>
    /// 追跡していない名前を初めて (または改めて) 観測した。指定の日時より前なら、追跡に入れずに数えだけを残す (_gate を握って呼ぶ)。
    /// 履歴で取得済みの名前は、指定より前でも追跡に入れる (取得済みのまま、ふだんどおり見張る)。
    /// </summary>
    /// <returns>追跡に入れないなら true。</returns>
    private bool ExcludeIfOld(in RemoteEntry entry, long scanId, bool viaLink, long now)
    {
        if (_since is null)
        {
            return false;
        }

        if (!IsBeforeSince(entry) || _store.TryGetCompleted(entry.Name, out _) || _store.HeldNote(entry.Name) is not null
            || _store.TryGetUnresolvedChange(entry.Name, out _))
        {
            // 指定以降になった (後から更新された)、取得済み、利用者の確認待ち (要確認に出し、[取り直す] を効かせる)、
            // または取得した後で変わったと記録してある (起動のときに照合できなかった、など。変化を要確認から落とさない)。ふつうに追跡する。
            _tooOld.Remove(entry.Name);
            return false;
        }

        NoteOld(null, entry, scanId, viaLink, now);
        return true;
    }

    /// <summary>
    /// 追跡している、まだ取得していないものの属性を見直した。更新日時が指定の日時より前になっていたら (サーバー側で日時が戻った)、
    /// 追跡をやめて、指定より前の名前として数える (_gate を握って呼ぶ)。取得済み・取り直しの途中・要確認のものには当てない。
    /// </summary>
    /// <param name="transferring">
    /// 転送を受け持つ側が、転送の直前・直後に取り直した属性か。そうでなければ、転送中のものには当てない
    /// (転送中の変化は、転送の後の照合で拾う。その結果がここへ来る)。
    /// </param>
    /// <returns>追跡をやめたら true。</returns>
    private bool LeaveIfOld(TrackedFile file, in RemoteEntry entry, long scanId, long now, bool transferring = false)
    {
        if (_since is null || file.IsRefetch || !IsPending(file.State) || (file.State == FileState.Downloading && !transferring) || !IsBeforeSince(entry))
        {
            return false;
        }

        NoteOld(file, entry, scanId, file.IsLink, now);
        Forget(file, note: false);
        return true;
    }

    private void NoteOld(TrackedFile? file, in RemoteEntry entry, long scanId, bool viaLink, long now)
    {
        if (!_tooOld.TryGetValue(entry.Name, out var old))
        {
            _tooOld[entry.Name] = old = new OldName();
            NoteTooOld(file, entry);
        }

        old.Scan = scanId;
        old.IsLink = viaLink;
        if (viaLink)
        {
            old.Rounds = Math.Min(old.Rounds + 1, OldLinkRecheckDelays.Length);
            old.RetryAt = now + ToTicks(OldLinkRecheckDelays[old.Rounds - 1]);
        }
        else
        {
            old.Rounds = 0;
            old.RetryAt = 0;
        }
    }

    /// <summary>
    /// 一覧に、指定の日時より前と分かっているリンクが出た。確かめ直す時刻がまだなら「この走査で見えた」とだけ記録して true を返す
    /// (呼び出し側は、リンクの先を問い合わせない)。時刻が来ていれば false (ふつうのリンクと同じく、先を問い合わせる)。
    /// </summary>
    internal bool DeferOldLink(string name, long scanId)
    {
        lock (_gate)
        {
            if (_since is null || !_tooOld.TryGetValue(name, out var old) || !old.IsLink)
            {
                return false;
            }

            old.Scan = scanId;
            return _time.GetTimestamp() < old.RetryAt;
        }
    }

    /// <summary>この走査で見えなかった、指定の日時より前の名前を忘れる (走査が最後まで終わったときに、_gate を握って呼ぶ)。</summary>
    private void ForgetOldNotSeen(long scanId)
    {
        if (_tooOld.Count == 0)
        {
            return;
        }

        foreach (var name in _tooOld.Where(p => p.Value.Scan != scanId).Select(p => p.Key).ToArray())
        {
            _tooOld.Remove(name);
        }
    }

    /// <summary>
    /// 名前で先に探す仕組み (<see cref="FastDiscovery"/>) のための口: この名前を、既に知っているか (追跡している、または指定の日時より前と分かっている)。
    /// 知っている名前は、名前だけで問い合わせ直さない (指定より前のものの変化は、全体の一覧で気付く)。
    /// </summary>
    internal bool IsKnown(string name)
    {
        lock (_gate)
        {
            return _files.ContainsKey(name) || _tooOld.ContainsKey(name);
        }
    }

    /// <summary>試験用: 指定の日時より前と分かっていて、追跡していない名前か。</summary>
    internal bool IsOlderThanSince(string name)
    {
        lock (_gate)
        {
            return _tooOld.ContainsKey(name);
        }
    }
}
