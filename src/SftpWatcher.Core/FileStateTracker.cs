namespace SftpWatcher.Core;

/// <summary>1 つのリモートファイルの取得状態。</summary>
public enum FileState
{
    /// <summary>見つけたが、書き込みが終わったとまだ確認できていない。</summary>
    Stabilizing,

    /// <summary>完成を確認済みで、転送の順番を待っている。</summary>
    Queued,

    /// <summary>転送中。</summary>
    Downloading,

    /// <summary>一時的な失敗のあと、再試行の時刻を待っている。</summary>
    RetryWait,

    /// <summary>ローカルに完成名で確定した。</summary>
    Completed,

    /// <summary>自動では進められない (保存名の衝突、繰り返す失敗など)。利用者の確認が要る。</summary>
    NeedsAttention,
}

/// <summary>追跡しているリモートファイル 1 件。</summary>
public sealed class TrackedFile
{
    internal TrackedFile(string name)
    {
        Name = name;
    }

    public string Name { get; }

    public FileState State
    {
        get => _state;
        internal set
        {
            _state = value;
            Touch();
        }
    }

    /// <summary>最後に観測した (転送中は転送開始時点の) サイズ。</summary>
    public long Size
    {
        get => _size;
        internal set
        {
            _size = value;
            Touch();
        }
    }

    /// <summary>最後に観測した (転送中は転送開始時点の) 更新日時。</summary>
    public DateTime LastWriteTimeUtc
    {
        get => _lastWriteTimeUtc;
        internal set
        {
            _lastWriteTimeUtc = value;
            Touch();
        }
    }

    private FileState _state;
    private long _size;
    private DateTime _lastWriteTimeUtc;
    private long _remoteSizeNow;
    private DateTime _remoteLastWriteTimeUtcNow;
    private bool _isLink;

    // 変更の通し番号 (全部の追跡で共通。状態・覚えている大きさと日時・リンクかどうかを変えるたびに進む)。
    private static long s_changeSeq;

    /// <summary>いまの変更の通し番号 (<see cref="ChangeSeq"/> と比べる)。</summary>
    internal static long ChangeSeqNow => Volatile.Read(ref s_changeSeq);

    /// <summary>
    /// この追跡の状態・覚えている大きさと日時・リンクかどうかを、最後に変えたときの通し番号。サブフォルダを同時に読んで先に受けた一覧を
    /// 後で処理するとき、読み始めた後に変わった追跡には、その一覧の大きさ・日時を当てはめない (<see cref="FileStateTracker.Observe"/> の seenSeq)。
    /// </summary>
    internal long ChangeSeq { get; private set; }

    private void Touch() => ChangeSeq = NextChangeSeq();

    /// <summary>通し番号を 1 つ進めて返す (追跡を外したときの記録にも使う。<see cref="FileStateTracker"/> の _forgottenAt)。</summary>
    internal static long NextChangeSeq() => Interlocked.Increment(ref s_changeSeq);

    /// <summary>要確認・再試行待ちになった理由。</summary>
    public string? Problem { get; internal set; }

    /// <summary>監視を始めて最初の走査で見つかった (= 以前から溜まっていた) ファイルか。</summary>
    public bool IsBacklog { get; internal set; }

    /// <summary>
    /// 取得した後でリモートが変わったため、利用者の指示で取り直している最中か。
    /// このときは、保存先に古いファイルがあるので、確定のしかたが変わる (古い方を退避してから置く)。
    /// </summary>
    public bool IsRefetch { get; internal set; }

    internal long FirstSeenAt;
    internal long SignatureSince;
    internal long LastObservedAt;
    internal long NextCheckAt;
    internal int ObservationSeq;
    internal int WaitRounds;
    internal bool WaitingForSize;
    internal bool AdoptCandidate;
    internal bool VerifyExisting;
    internal string? CollidesWith;
    internal long QueuedAt;
    internal int QueueToken;

    // 新しい画像の転送待ちに入ったことを、転送待ちの見立ての「新しく入った数」に数えたか (再試行で戻ったときに、2 回数えない)。
    internal bool CountedArrival;
    internal long RetryAt;
    internal int Attempts;

    // 照合する既存ファイルが使用中で確かめられなかった回数 (失敗の回数とは別。待つ間隔を広げるのに使う)。
    internal int BusyRounds;
    internal long LastSeenScan;
    internal long LastAttributeScan;
    internal bool ChangeAfterCompletionReported;
    internal long SizeAtDownload;
    internal DateTime LastWriteTimeUtcAtDownload;

    internal long RemoteSizeNow
    {
        get => _remoteSizeNow;
        set
        {
            _remoteSizeNow = value;
            Touch();
        }
    }

    internal DateTime RemoteLastWriteTimeUtcNow
    {
        get => _remoteLastWriteTimeUtcNow;
        set
        {
            _remoteLastWriteTimeUtcNow = value;
            Touch();
        }
    }

    // シンボリックリンクとして一覧に出ているか (リンクの先の属性は一覧に含まれないので、1 件ずつ問い合わせて確かめる)。
    internal bool IsLink
    {
        get => _isLink;
        set
        {
            _isLink = value;
            Touch();
        }
    }

    // この実行の中で取得を終えた時刻 (履歴で取得済みと分かったものは 0)。
    internal long CompletedAt;
    internal DateTime? CompletedUtc;

    // この実行の中で、最後に動きがあった時刻: 転送して取得を終えた、取得後の変化が元に戻った・同じ内容と確かめた
    // (履歴や、手元の既存ファイルの採用で取得済みになっただけのものは 0)。
    // 動きがあった直後のファイルのあるフォルダは、しばらく毎回読む (変わっていないフォルダの一覧を省く判断に使う)。
    internal long ActiveAt;

    // 取得のたびに 1 つ進む。取得し直す前に出した確かめ直しの応答を、取り違えないため。
    internal int CompletionEpoch;

    // リンクの確かめ直しの予定: 何回目まで済んだか、次はいつか、最後に確かめたのはいつか。
    internal int LinkRecheckRound;
    internal long NextLinkRecheckAt;
    internal long LastLinkRecheckAt;
    internal long LastLinkAttemptAt;
    internal long RetryLinkAt;
    internal int LinkFailures;

    // 取得した後の内容の読み直し: 何回目まで済んだか、次はいつか (予定が無ければ long.MaxValue)、
    // 何と比べるか (転送したときの内容の見本。読み直しが済んだら捨てる)。
    internal int ContentRecheckRound;
    internal int ContentRecheckFailures;

    // 完成とみなしたときに使っていた安定待ちの長さ (自動で延ばすかどうかの判断に使う)。
    internal long StabilityUsedTicks;
    internal long NextContentRecheckAt = long.MaxValue;
    internal ContentSample[]? ContentSamples;

    // 「取得した後で変わった」と分かった理由 (最初に見つけたときのもの)。
    internal ChangeReason ChangeReason;

    // 自動の取り直し: いつ始めるか、いま自動の取り直しの最中か、上限に達して自動ではやめたか。
    internal long AutoRefetchAt;
    internal bool IsAutoRefetch;
    internal bool AutoRefetchGivenUp;

    // 急がない転送 (自動の取り直し・照合のための取得) として取り出され、いま転送中か。
    internal bool LowPriorityTransfer;

    // 自動の取り直しでの完成の確認: 待ちの始めに読んだ内容の見本とその時刻、終わりにも同じだったか、読めなかった回数。
    internal ContentSample[]? RefetchBaseline;
    internal long RefetchBaselineAt;
    internal bool RefetchContentStable;
    internal int RefetchProbeFailures;

    // 取り直しのための内容の見本を、最後に読んだ (読もうとした) 時刻。まだ読んでいなければ、最小値。
    // 1 回の走査で読む件数には上限があるので、これの古いものから選ぶ (同じものばかりが枠を占めないように)。
    internal long RefetchProbedAt = long.MinValue;

    // サーバー側の内容を続けて読めずに、取り直しを見送った回数 (読めたら 0 に戻す。次に確かめるまでの間隔を決める)。
    internal int RefetchProbeRounds;

    // サーバー側の版が手元の版より小さいので、自動では置き換えずに様子を見ているか。
    internal bool RefetchHeldSmaller;

    // その保留が、利用者の指示した取り直しのもの (「それでも置き換えるときは、もう一度指示してください」と知らせた) か。
    // 次の指示で小さい版を許すのは、このときだけ (自動の取り直しの保留では、画面は「今回は置き換えずに保留します」と知らせるため)。
    internal bool RefetchSmallerByRequest;

    // その保留のときの、サーバー側の版の大きさと更新日時。承認は、この版にだけ効く (指示までにサーバー側が変われば、もう一度保留する)。
    internal long SmallerHeldSize;
    internal DateTime SmallerHeldTimeUtc;

    // 全量が手元の版と同じだと確かめた (が、履歴に書けていない) ときの、サーバー側の大きさと更新日時。
    // これと違う属性を見たら、その「同じ」は古い (確かめた後で、サーバー側がまた変わった)。
    internal long SameConfirmedSize;
    internal DateTime SameConfirmedTimeUtc;

    // 利用者が「サーバー側の版が小さい」という保留の理由を見たうえで、もう一度取り直しを指示した。
    // この取り直しでは、小さいことを理由には保留しない (ほかの確認は、そのまま通す)。
    internal bool RefetchAllowSmaller;

    // いまの自動の取り直しを、回数と量の歯止めに数えたか (実際に転送を始めたときに数える。1 回の取り直しにつき 1 回)。
    internal bool AutoRefetchCounted;

    // いまの取り直しのきっかけが、内容の読み直しだったか (大きさも更新日時も同じまま、内容が違っていた)。
    // そうでなければ、大きさか更新日時の変化で気付いたもの。
    internal bool RefetchDetectedByContent;

    // 「サーバー側が変わった」と気付いたときに持っていた、取得時の内容の見本。サーバー側が取得時の大きさと日時に戻って
    // 取り直しを取り消したときに、内容まで同じかを読み直して確かめるのに使う。
    internal ContentSample[]? SamplesAtChange;

    // 「取得した後で変わった」の一覧に添える説明 (自動では置き換えなかった理由)。
    internal string? ChangeNote;
}

/// <summary><see cref="FileStateTracker.Observe"/> の結果。ログや件数の集計に使う。</summary>
public enum ObserveOutcome
{
    /// <summary>特に変化なし。</summary>
    None,

    /// <summary>新しく見つけた。</summary>
    Discovered,

    /// <summary>完成を確認して転送待ちに入れた。</summary>
    Queued,

    /// <summary>過去に取得済みと分かった (履歴、または名前・サイズ・日時の同じ既存ファイル)。</summary>
    AlreadyCompleted,

    /// <summary>要確認になった。</summary>
    NeedsAttention,

    /// <summary>取得済みのファイルが、あとからリモートで変わっているのを初めて見つけた。</summary>
    ChangedAfterCompletion,

    /// <summary>
    /// 取得済みのファイルの内容が、大きさも更新日時も同じまま、あとからリモートで変わっているのを初めて見つけた
    /// (取得した後の内容の読み直しによる)。
    /// </summary>
    ContentChangedAfterCompletion,
}

/// <summary>個別の属性取得で完成を確かめるための引換券。問い合わせを出した時点の状態を覚えておく。</summary>
public readonly record struct ConfirmationTicket(TrackedFile File, int ObservationSeq);

/// <summary>一覧に名前が出た時点の対象。新規の名前だけ File が null になる。</summary>
internal readonly record struct LinkResolutionTicket(string Name, long Scan, TrackedFile? File, int ObservationSeq);

/// <summary>取得済みのリンクの先を確かめ直すための引換券。問い合わせを出した時点の「何回目の取得か」を覚えておく。</summary>
public readonly record struct LinkRecheckTicket(TrackedFile File, int CompletionEpoch);

/// <summary>「取得した後でリモートが変わった」と分かった理由。</summary>
public enum ChangeReason
{
    /// <summary>大きさまたは更新日時が変わった (一覧や属性の見比べで分かった)。</summary>
    Attributes,

    /// <summary>大きさも更新日時も同じまま、内容が変わった (取得した後の内容の読み直しで分かった)。</summary>
    Content,
}

/// <summary>取得した後で、リモートのサイズ・更新日時、または内容が変わっていたファイル。</summary>
public sealed record ChangedAfterCompletion(string Name, long SizeAtDownload, DateTime LastWriteTimeUtcAtDownload, long SizeNow, DateTime LastWriteTimeUtcNow)
{
    /// <summary>変わったと分かった理由 (最初に見つけたときのもの)。</summary>
    public ChangeReason Reason { get; init; }

    /// <summary>自動で上限の回数まで取り直しても変わり続けたので、自動の取り直しをやめたもの (手動では取り直せる)。</summary>
    public bool AutoRefetchGivenUp { get; init; }

    /// <summary>自動の取り直しを待っているもの (前の取り直しから間隔を空けている)。</summary>
    public bool AutoRefetchWaiting { get; init; }

    /// <summary>自動では置き換えなかった理由 (利用者の確認が要るもの)。特に無ければ null。</summary>
    public string? Note { get; init; }

    /// <summary>
    /// 入れ替えから手を引いたもの (新しい版は取得済みで pending にあり、保存先にあるのは古い版。利用者の確認待ち)。
    /// 自動では取り直さない。[取り直す] で、もう 1 回だけ試す。
    /// </summary>
    public bool Withdrawn { get; init; }
}

/// <summary>
/// 自動の取り直しで、サーバー側の内容の見本を読むための引換券。<see cref="Baseline"/> が null なら待ちの始めの 1 回目、
/// あれば終わりの 2 回目 (同じなら完成とみなす)。
/// </summary>
public readonly record struct RefetchProbeTicket(TrackedFile File, long Size, DateTime LastWriteTimeUtc, ContentSample[]? Baseline);

/// <summary>自動の取り直しを 1 回の走査ぶん進めた結果 (ログ用)。</summary>
/// <param name="Started">この回に取り直しを始めた名前。</param>
/// <param name="GivenUp">上限に達して、自動の取り直しをやめた名前。</param>
/// <param name="SuspendedCount">
/// この回に自動の取り直しを止めたなら、始めずに残した件数 (止めていなければ 0)。理由は <see cref="SuspendReason"/>。
/// </param>
public readonly record struct AutoRefetchBatch(IReadOnlyList<string> Started, IReadOnlyList<string> GivenUp, int SuspendedCount)
{
    /// <summary>この回に自動の取り直しを止めたなら、その理由 (止めていなければ null)。</summary>
    public string? SuspendReason { get; init; }

    /// <summary>自動では置き換えず、利用者の確認に回したもの (名前と理由)。</summary>
    public IReadOnlyList<(string Name, string Note)> Held { get; init; } = [];

    /// <summary>サーバー側が、取得したときの大きさと更新日時に戻ったので、取り直し (とその予定) を取り消した名前。</summary>
    public IReadOnlyList<string> Reverted { get; init; } = [];
}

/// <summary>
/// 取得したファイルの内容を読み直すための引換券。問い合わせを出した時点の「何回目の取得か」と、
/// 比べる相手 (転送したときの内容の見本: 先頭・中央・末尾のハッシュ) を覚えておく。
/// </summary>
public readonly record struct ContentRecheckTicket(TrackedFile File, int CompletionEpoch, IReadOnlyList<ContentSample> Samples);

/// <summary>取得した後の内容の読み直しの結果。</summary>
public enum ContentComparison
{
    /// <summary>リモートと手元で同じだった。</summary>
    Same,

    /// <summary>違っていた。</summary>
    Different,

    /// <summary>比べられなかった (リモートを読めない・無くなった・時間切れ、など)。変わったとは扱わない。</summary>
    Unavailable,
}

/// <summary>状態ごとの件数など、ある時点の集計。</summary>
public readonly record struct TrackerCounts(
    int Stabilizing,
    int Queued,
    int Downloading,
    int RetryWait,
    int Completed,
    int NeedsAttention,
    int AdoptedWithoutHistory,
    int ChangedAfterCompletion,
    int RemoteCountAtLastScan,
    int WaitingForSize,
    int PendingLive,
    long PendingBytes)
{
    /// <summary>
    /// まだ取得できていない件数 (要確認を除く)。照合待ち (<see cref="VerificationPending"/>) を含む。
    /// 画面の「未取得」には、これではなく <see cref="NotFetched"/> を使う。
    /// </summary>
    public int Pending => Stabilizing + Queued + Downloading + RetryWait;

    // ---- 件数の 5 つの区分 ----
    // 追跡している名前は、どれも次の 5 つのうち 1 つだけに入る (合計が Tracked):
    //   取得済み = Completed / 差し替え待ち [未公開] = Unpublished / 未取得 = NotFetched / 照合待ち = VerificationPending / 要確認 = NeedsAttention
    // 画面は、この 5 つをそのまま出す (引き算を書かない。二重に数える誤りを防ぐ)。
    // 「サーバー側で更新 [未解決]」(WatcherStatus.UnresolvedChanges) は、この区分にまたがる印で、6 つ目の区分ではない。

    /// <summary>
    /// 未取得の件数: 保存先にまだ無い (または、取り直しの途中で、新しい版をまだ受け取っていない) もの。
    /// 安定待ち・転送待ち・転送中・再試行待ちのうち、照合待ち (<see cref="VerificationPending"/>) を除いた数。
    /// </summary>
    public int NotFetched => Math.Max(0, Pending - VerificationPending);

    /// <summary>
    /// 追跡している名前の総数。5 つの区分 (<see cref="Completed"/>・<see cref="Unpublished"/>・<see cref="NotFetched"/>・
    /// <see cref="VerificationPending"/>・<see cref="NeedsAttention"/>) の合計と一致する。
    /// </summary>
    public int Tracked { get; init; }

    /// <summary>
    /// <see cref="ChangedAfterCompletion"/> のうち、大きさも更新日時も同じまま内容が変わっていた件数
    /// (いま残っているもの。利用者の指示で取り直したら減る)。
    /// </summary>
    public int ContentChangedAfterCompletion { get; init; }

    /// <summary>取得した後の内容の読み直しで、内容の変化を見つけた件数 (この実行での累計。取り直しても減らない)。</summary>
    public int ContentChangesDetected { get; init; }

    /// <summary>自動の取り直しを始めた回数 / 取り直しを終えた回数 (この実行での累計)。</summary>
    public int AutoRefetchStarted { get; init; }

    public int AutoRefetchCompleted { get; init; }

    /// <summary>上限の回数まで取り直しても変わり続け、自動の取り直しをやめた件数。</summary>
    public int AutoRefetchGivenUp { get; init; }

    /// <summary>自動の取り直しを待っている件数 (前の取り直しから間隔を空けているもの)。</summary>
    public int AutoRefetchWaiting { get; init; }

    /// <summary>自動の取り直しが進行中の件数 (安定待ち・転送待ち・転送中・再試行待ち)。</summary>
    public int AutoRefetchActive { get; init; }

    /// <summary>取り直しが多すぎると判定して、自動の取り直しを止めているか (一度に多数・一定時間の累計・取得済みに対する割合)。</summary>
    public bool AutoRefetchSuspended { get; init; }

    /// <summary>自動の取り直しを止めている理由 (止めていなければ null)。</summary>
    public string? AutoRefetchSuspendReason { get; init; }

    /// <summary>
    /// 保存先の空きが少ないために、転送を保留している自動の取り直しの件数 (新しい画像のための余裕を残している。空きが戻れば再開する)。
    /// </summary>
    public int AutoRefetchHeldForSpace { get; init; }

    /// <summary>
    /// 照合待ちの件数: 保存先に同じ名前のファイルがあるが、このアプリの取得の記録が無い (ほかの道具が置いた、など) ので、
    /// 全量を取得して SHA-256 を見比べるのを待っているもの。新しい画像より後に回す。一致すれば取得済みに数える。
    /// それまでは、<see cref="Completed"/> には入らない (未取得の側に入っている)。
    /// </summary>
    public int VerificationPending { get; init; }

    /// <summary>
    /// 保存先にあるが、サーバーの一覧には無い名前の件数 (このアプリの取得の記録も無いもの)。照合のしようが無いので、何もしない。
    /// 最後まで成功した走査のたびに数え直す (まだ 1 度も成功していなければ 0)。
    /// </summary>
    public int LocalOnlyFiles { get; init; }

    /// <summary>
    /// 取得後の変化を見つけたが、それを履歴に書けなかった (保存先の空きが無い、など) ために、取り直しを保留しているものの件数。
    /// 記録が残らないまま新しい版を公開すると、途中で終わったときに「変わっていた」ことを失うので、書けるようになるまで待つ。
    /// </summary>
    public int ChangeRecordFailures { get; init; }

    /// <summary>
    /// 未公開の件数: 取り直した新しい版を取得済みだが、入れ替えから手を引いたので <c>.sftpwatcher\pending</c> にあり、
    /// 利用者の確認を待っているもの。完成名にあるのは古い版なので、<see cref="Completed"/> には数えない。
    /// </summary>
    public int Unpublished { get; init; }

    /// <summary>
    /// 名前は対象に合うが、サーバー側の更新日時が「この日時以降だけ取得する」の指定 (<see cref="WatchOptions.ModifiedSinceUtc"/>) より前なので、
    /// 取得の対象にしていない件数 (直近の走査で見えたもの)。5 つの区分のどれにも入らない (追跡していない)。指定が無ければ 0。
    /// </summary>
    public int OlderThanSince { get; init; }
}

/// <summary>
/// リモートファイルの取得状態をまとめて管理する。重複転送の防止、完成判定、転送の順序、再試行がここに集まる。
/// </summary>
/// <remarks>
/// <para>
/// 完成判定: サイズと更新日時の組が、<see cref="WatchOptions.StabilityInterval"/> 以上離れた 2 回の観測で同じなら
/// 書き込みが終わったとみなす。時間はこの PC の単調な時計で測る (サーバーの時計とのずれに左右されない)。
/// 観測は一覧取得でも個別の属性取得でもよい。これは経験則であり、厳密な保証ではない — 最終サイズまで先に確保してから
/// 数秒休む書き方や、同じ秒の中での書き換えは見分けられない。転送の直前と直後にもう一度比べることで補う。
/// </para>
/// <para>
/// 転送待ちの行列はこのクラスの中に持つ。候補はすべて辞書に載っているので、行列はその並び順にすぎず、
/// 溢れて候補を失うことがない。待っている件数ぶんの O(N) のメモリを使う。
/// </para>
/// <para>
/// 状態を変える操作は、「その操作を出した時点の状態」が今も続いているときだけ反映する。
/// たとえば個別の属性取得の応答は、問い合わせている間に走査がそのファイルを先へ進めていたら捨てる。
/// 遅れて届いた古い知らせが、いま進行中の転送を壊さないようにするためである。
/// </para>
/// </remarks>
/// <summary>まだ取得していない名前の 1 件。</summary>
/// <param name="Name">リモートの名前。</param>
/// <param name="Size">サーバー側の大きさ (最後に見た値)。</param>
/// <param name="LastWriteTimeUtc">サーバー側の更新日時 (最後に見た値)。</param>
/// <param name="State">いまの状態 (安定待ち・転送待ち・転送中・再試行待ち)。</param>
/// <param name="IsRefetch">取り直しの途中なら true (保存先には、古い版がある)。</param>
public readonly record struct NotFetchedFile(string Name, long Size, DateTime LastWriteTimeUtc, FileState State, bool IsRefetch);

/// <summary>まだ取得していない名前の一覧。</summary>
/// <param name="Files">サーバー側の更新日時の新しい順 (同じなら、名前の大きい順)。求めた件数まで。</param>
/// <param name="Total">まだ取得していない名前の総数 (<see cref="TrackerCounts.NotFetched"/> と同じ数え方)。</param>
public sealed record NotFetchedList(IReadOnlyList<NotFetchedFile> Files, int Total)
{
    /// <summary>何も無い一覧。</summary>
    public static NotFetchedList Empty { get; } = new([], 0);
}

/// <summary>照合して採用した既存ファイルの、まとめの知らせ。</summary>
/// <param name="Count">前の知らせの後で採用した件数。</param>
/// <param name="Remaining">まだ照合を待っている件数。</param>
public readonly record struct AdoptionSummary(int Count, int Remaining)
{
    /// <summary>ログに出す文。</summary>
    public override string ToString() =>
        $"既存の画像 {Count:N0} 枚を照合して採用しました (残り {Remaining:N0} 枚)。保存先の既存ファイルと内容 (SHA-256) が一致したので、取得済みとして記録しました。ファイルは書き換えていません。";
}

public sealed partial class FileStateTracker
{
    private const int FairShare = 4; // 新しいもの優先のとき、この回数に 1 回は最も長く待っているものを取る
    private const int ChangedListLimit = 200;

    private readonly object _gate = new();
    private readonly WatchOptions _options;
    private readonly LocalFileStore _store;
    private readonly TimeProvider _time;
    // 安定待ち。取得した後で内容が変わったファイルを見つけると、自動で延ばす (短くはしない)。
    private long _stabilityTicks;
    private int _stabilityExtensions;
    private bool _stabilityExtendedInBatch;
    private static readonly TimeSpan AutoStabilityLimit = TimeSpan.FromSeconds(30);

    // 取得した後の内容の読み直しを待っているもの (この実行で取得したものだけ。読み直しが済んだら外す)。
    // 取得済みの全件をなめずに済むよう、別に持つ。
    private readonly HashSet<TrackedFile> _contentWatch = [];
    private readonly long[] _contentRecheckDelays;
    private const int BacklogContentRechecks = 10;
    private readonly List<TrackedFile> _backlogContent = [];
    private int _contentChanged;
    private int _contentChangesDetected;
    private int _contentRechecksDropped;
    private int _contentRechecksAbandoned;

    /// <summary>内容の読み直しで、比べられなかった回が続いたときに、あきらめるまでの回数 (1 ファイルあたり、続けて)。</summary>
    internal const int ContentRecheckAttempts = 5;

    private readonly Dictionary<string, TrackedFile> _files = new(StringComparer.Ordinal);

    // 安定待ちのもの。個別確認の対象を探すとき、辞書全体 (数万件) をなめずに済むように別に持つ。
    private readonly HashSet<TrackedFile> _stabilizing = [];

    // 転送待ち。更新日時の順 (同じ日時は名前で区別するので、同じ秒の複数ファイルも別の要素になる)。
    private readonly SortedSet<TrackedFile> _queue = new(QueueOrder.Instance);

    // 転送待ちのうち、保存先の既存ファイルとの照合のために取得するもの (別の取得元でも使った名前)。
    // 保存先には既に同じ名前のファイルがあり、急がない。新しい画像の取得を遅らせないよう、上の行列が空のときだけ取り出す。
    private readonly SortedSet<TrackedFile> _verifyQueue = new(QueueOrder.Instance);

    // 転送待ちのうち、自動の取り直しのもの。保存先には (古い版ではあるが) 同じ名前のファイルがあるので、新しい画像より後に回す。
    // 照合のための取得よりは先にする — こちらは「途中の状態と分かっている画像」の差し替えで、解析に使われる前に直したい。
    private readonly SortedSet<TrackedFile> _refetchQueue = new(QueueOrder.Instance);

    /// <summary>同じファイルを自動で取り直す回数の上限。超えたら自動ではやめる (書き込みが延々と続く・同じ名前で作り直され続ける場合の歯止め)。</summary>
    internal const int AutoRefetchLimit = 3;

    /// <summary>
    /// 一度にこの件数を超えるファイルが「変わった」と判定されたら、自動の取り直しを止める。
    /// 書き込みの途中を取得した、という本来の場合は、1 回の走査で見つかるのは数件どまり。数百件が一度に変わるのは、
    /// サーバー側での日時の付け替えや、フォルダの入れ替えなどで、全件を取り直すと保存先 (退避した古い版) が倍に膨らむ。
    /// </summary>
    internal const int AutoRefetchStormLimit = 100;

    // 自動の取り直しを始めるまでの間隔 (1 回目はすぐ。2 回目以降は、前の取り直しで足りなかったので、間隔を空ける)。
    private static readonly TimeSpan[] AutoRefetchDelays = [TimeSpan.Zero, TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(300)];

    /// <summary>
    /// この時間のあいだに、自動の取り直しが <see cref="AutoRefetchWindowLimit"/> 件を超えたら、自動の取り直しを止める。
    /// 「一度に多数」には当たらない、じわじわ続く変化 (サーバー側でファイルが順に書き換えられていく、など) の歯止め。
    /// </summary>
    internal static readonly TimeSpan AutoRefetchWindow = TimeSpan.FromMinutes(10);

    internal const int AutoRefetchWindowLimit = 100;

    /// <summary>
    /// 自動で取り直したファイル (名前の数) が、この件数を超え、かつ取得済みの件数に対する <see cref="AutoRefetchShareLimit"/> を
    /// 超えたら、自動の取り直しを止める。書き込みの途中を取得するのは一部のファイルだけのはずで、1 割を超えるなら、
    /// 完成の判定がこのサーバーに合っていないか、サーバー側で一斉に書き換えが起きている。
    /// </summary>
    internal const int AutoRefetchShareMinimum = 50;

    internal const double AutoRefetchShareLimit = 0.1;

    /// <summary>同じ名前の自動の取り直しの回数を、覚えておく長さ (最後の取り直しからこの時間がたてば、数え直す)。</summary>
    internal static readonly TimeSpan AutoRefetchCountMemory = TimeSpan.FromHours(24);

    /// <summary>
    /// 自動の取り直しを転送するときに、新しい画像のために残しておく空きの余裕: いつもの大きさのこの枚数ぶんか、
    /// <see cref="AutoRefetchHeadroomBytes"/> の大きい方 (設定の「最小空き容量」に上乗せする)。
    /// </summary>
    internal const int AutoRefetchHeadroomFiles = 20;

    internal const long AutoRefetchHeadroomBytes = 2L * 1024 * 1024 * 1024;

    /// <summary>空きが少なくて自動の取り直しを保留している間、空きが戻ったかを確かめ直す間隔。</summary>
    internal static readonly TimeSpan AutoRefetchSpaceRetry = TimeSpan.FromSeconds(30);

    // 名前ごとの、自動で取り直した回数 (追跡をやめて見つけ直したときも、起動し直したときも、数え直さない) と、最後に取り直した時刻。
    private readonly Dictionary<string, int> _autoRefetchCounts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _autoRefetchLastAt = new(StringComparer.Ordinal);

    // 自動の取り直しを始めた時刻 (直近の AutoRefetchWindow の分だけ)。
    private readonly Queue<long> _autoRefetchStartTimes = new();
    private string? _autoRefetchSuspendReason;

    // 急がない転送 (自動の取り直し・照合のための取得) で、いま転送中の件数と、その上限。
    // 上限は、転送の本数 - 1 (1 本のときは 1)。急がない転送が全部の本数を埋めてしまうと、その間に現れた新しい画像が、
    // どれかが終わるまで待たされる。1 本は、いつも新しい画像のために空けておく。
    private int _lowPriorityDownloading;
    private int _lowPriorityLimit;

    /// <summary>
    /// 急がない転送が、転送待ちでこれより長く待っていたら、新しい画像が残っていても、ときどき順番を回す。
    /// 新しい画像が途切れずに現れ続けると (転送が追いついていない)、取り直しや照合は、いつまでも始まらないため。
    /// </summary>
    internal static readonly TimeSpan LowPriorityWaitLimit = TimeSpan.FromMinutes(5);

    /// <summary>長く待った急がない転送に回す順番: 新しい画像の取り出し、この回数につき 1 回。</summary>
    internal const int LowPriorityTurn = 8;

    /// <summary>取り直しが途切れないときに、長く待った照合へ回す順番: 急がない転送の取り出し、この回数につき 1 回。</summary>
    internal const int VerificationTurn = 4;

    // 急がない転送が、転送待ちに入った順 (最も長く待っているものを探すため)。行列から外れた古い記録は、読み飛ばす。
    private readonly LinkedList<(TrackedFile File, int Token)> _lowArrival = new();
    private int _normalDequeues;
    private int _lowPriorityDequeues;

    // 空きが少なくて、自動の取り直しの転送を保留しているか。保留の間は、_refetchSpaceRetryAt が来るたびに 1 件だけ取り出して確かめる。
    private bool _refetchSpaceHeld;
    private long _refetchSpaceRetryAt;
    private readonly HashSet<TrackedFile> _autoRefetchPending = [];

    // 自動の取り直しに入ったもの (終えたら外す。失敗して要確認になったものは、進行中には数えない)。
    private readonly HashSet<TrackedFile> _autoRefetchActive = [];
    private List<string>? _autoRefetchGivenUpNames;
    private List<(string Name, string Note)>? _refetchHeldNotes;
    private List<string>? _refetchReverted;

    /// <summary>自動の取り直しで、サーバー側の内容を続けて読めなかったときに、その回の取り直しを見送るまでの回数。</summary>
    internal const int RefetchProbeAttempts = 5;

    /// <summary>
    /// 内容を読めずに取り直しを見送った後、もう一度確かめるまでの間隔 (見送るたびに広げる。最後の値を繰り返す)。
    /// 読めない理由は、サーバーの一時的な不調や、書いている最中の排他であることが多い。その監視の間ずっとあきらめるのではなく、
    /// 間隔を空けて確かめ直す。確かめられるまでは置き換えない、という安全側は変えない。
    /// </summary>
    internal static readonly TimeSpan[] RefetchProbeRetryDelays = [TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(15), TimeSpan.FromMinutes(60)];

    /// <summary>1 回の走査で、自動の取り直しのために内容の見本を読む件数の上限。</summary>
    internal const int RefetchProbesPerScan = 16;
    private int _autoRefetchStarted;
    private int _autoRefetchCompleted;
    private int _autoRefetchGivenUp;
    private bool _autoRefetchSuspended;

    // 転送待ちに入った順。公平枠で「最も長く待っているもの」を選ぶのと、最長の待ち時間を出すのに使う。
    // 行列から外れたものは先頭から読み飛ばす (QueueToken で見分ける)。
    private readonly LinkedList<(TrackedFile File, int Token)> _arrival = new();

    // 再試行の時刻を待っているもの。件数が多いとき (保存先や回線の不調で、まとめて失敗したとき) に、取り出しのたびの全件の走査と、
    // 外すたびの線形探索を避ける: 集合で持ち、最も早い再試行の時刻を覚えておいて、それが来るまでは走査しない。
    private readonly HashSet<TrackedFile> _retrying = [];

    // 保存先の既存ファイルとの照合を待っているもの (安定待ち・転送待ち・転送中・再試行待ち)。件数を出すために持つ。
    private readonly HashSet<TrackedFile> _verifying = [];

    // 入れ替えから手を引いたもの (未公開。新しい版は pending、完成名は古い版のまま。利用者の確認待ち)。取得済みの件数からは除く。
    // どれも「取得後に変わった」(_changed) にも入っていて、[取り直す] で取り直せる。自動では取り直さない (保存先の確認待ちの印で止める)。
    private readonly HashSet<TrackedFile> _unpublished = [];

    // 取得後の変化を見つけたが、履歴に「変わった」と書けなかったもの。書けるまで、自動の取り直しを保留する。
    private readonly HashSet<TrackedFile> _unrecordedChanges = [];

    // 取り直しで全量が手元の版と同じだと確かめたが、解決 (S の行) を履歴に書けなかったもの。書けるまで「変わった」のまま残す。
    private readonly HashSet<TrackedFile> _unrecordedSames = [];

    // 保存先にあるが、サーバーの一覧に無い名前の件数 (最後まで成功した走査のたびに数え直す)。
    private int _localOnlyFiles;

    // 対象のファイルの名前の決まり (「手元だけの名前」を数えるとき、対象外のファイル (Run のフォルダの中のメモなど) を数えないため)。
    private readonly FileNameFilter _nameFilter;

    // すべてのファイルを取得するか (名前の決まりが「*」。0.3.0 からの既定)。そのときは、画像の拡張子のもの (LatestImageChoice.ImageExtensions)
    // だけを「最新画像」に選び、大きさの決まり (期待サイズ・空のファイルを待つ・いつもの大きさ) も画像にだけ当てる
    // (付属のテキストやログを「最新画像」として画像のソフトに渡したり、期待サイズに合わないので取得しなかったりしないため)。
    private readonly bool _allFiles;
    private long _earliestRetryAt = long.MaxValue;

    // 取得した後で、リモートのサイズか更新日時が変わっていたもの。
    private readonly HashSet<TrackedFile> _changed = [];

    // 「大文字小文字だけが違う相手の名前」→ その相手のせいで要確認になっている項目。
    // 相手が消えたときに、要確認を解いて判定し直すために使う。
    private readonly Dictionary<string, List<TrackedFile>> _collisions = new(StringComparer.Ordinal);
    private readonly int[] _counts = new int[6];
    private readonly AsyncSignal _workAvailable = new();

    // リンクとして追跡している件数。0 のとき (通常のファイルだけのフォルダ) は、リンクのための処理を一切しない。
    private int _links;
    private int _unverifiedCompletedLinks;
    private readonly Dictionary<string, (long Scan, int Failures, long RetryAt)> _unresolvedLinks = new(StringComparer.Ordinal);

    /// <summary>直近の完了した走査で見え、先を確認できていない取得済みリンクの件数。</summary>
    public int UnverifiedCompletedLinks
    {
        get { lock (_gate) { return _unverifiedCompletedLinks; } }
    }

    private long LinkRetryDelay(int failures) =>
        ToTicks(TimeSpan.FromSeconds(Math.Min(60, 1 << Math.Min(failures - 1, 6))));

    internal bool DeferUnresolvedLink(string name, long scanId)
    {
        lock (_gate)
        {
            if (!_unresolvedLinks.TryGetValue(name, out var retry))
            {
                return false;
            }

            _unresolvedLinks[name] = (scanId, retry.Failures, retry.RetryAt);
            if (_time.GetTimestamp() >= retry.RetryAt)
            {
                return false;
            }

            MarkSeen(name, scanId);
            return true;
        }
    }

    internal void LinkResolutionFailed(string name, long scanId)
    {
        lock (_gate)
        {
            var failures = Math.Min(7, _unresolvedLinks.GetValueOrDefault(name).Failures + 1);
            _unresolvedLinks[name] = (scanId, failures, _time.GetTimestamp() + LinkRetryDelay(failures));

            // 先を読めなくなったリンクは、「指定の日時より前」とは数えない (読めないリンクの方で数える)。
            _tooOld.Remove(name);
            MarkSeen(name, scanId);
        }
    }
    private readonly long[] _linkRecheckDelays;

    private bool _firstScanCompleted;
    private long _lastCompletedScan;
    private int _dequeueCounter;
    private int _adopted;
    private int _changedAfterCompletion;
    private int _remoteCount;
    private int _waitingForSize;
    private int _pendingLive;
    private long _pendingBytes;
    private DateTime _latestModified = DateTime.MinValue;

    // 直近に完成したファイルの大きさ (大きさのそろったファイルの中の「小さすぎるもの」を見分けるため)。
    // 拡張子ごとに覚える (画像 .img と実験情報のテキスト .txt が組で来るような場合に、テキストを「小さすぎる画像」とみなさない。
    // 2026-11-27 作者の決定)。拡張子は大文字小文字を区別せず、拡張子の無い名前は "" で 1 種類。覚えるのは 3 種類まで
    // (4 種類目が来たら、いちばん長く完成していない拡張子のものを忘れる)。
    // 各拡張子の Usual は、その拡張子の直近の中で規定の回数以上現れた大きさのうち最大のもの。無ければ -1
    // (途中で取り込んでしまった小さいファイルが同じ大きさで何件か混ざっても、基準がそちらへ引きずられない)。
    private const int RecentSizeWindow = 32;   // 2026-11-27 作者の決定で 64 → 32 (サーバー側の書き込みはとても速いので、これで十分)
    internal const int MaxSizeKinds = 3;
    private readonly Dictionary<string, SizeHistory> _sizesByExtension = new(StringComparer.OrdinalIgnoreCase);
    private long _sizeNotes;

    private sealed class SizeHistory
    {
        public readonly Queue<long> Recent = new();
        public readonly Dictionary<long, int> Counts = [];
        public long Usual = -1;
        public long LastNoted;
    }

    private static string SizeKind(string name) => Path.GetExtension(name);
    private (string Name, string Path, DateTime CompletedUtc)? _latest;

    // 「最新画像」の候補が失効した (サーバー側が変わった) ので、次に読むときに、開ける取得済みの中から選び直す。
    // 選び直すまでの間に確定したものでは、候補を決めない (それより新しい、開ける画像があるかもしれないため)。
    private bool _latestStale;

    // いまの「最新画像」の順位 (LatestImageChoice.Rank。画像を、後から書かれたテキストより先に選ぶ)。候補が無ければ int.MaxValue。
    private int _latestRank = int.MaxValue;

    // [最新画像を開く] で、保存先に見つからなかった名前 (利用者が動かした・消した)。もう一度取得するまで、最新画像に選ばない。
    private readonly HashSet<string> _latestMissing = new(StringComparer.Ordinal);

    public FileStateTracker(WatchOptions options, LocalFileStore store, TimeProvider? time = null)
    {
        _options = options;
        _store = store;
        _time = time ?? TimeProvider.System;
        _since = ModifiedSince.ToUtc(options.ModifiedSinceUtc);
        _stabilityTicks = ToTicks(options.StabilityInterval);
        _contentRecheckDelays = options.ContentRecheckPerScan > 0
            ? [.. options.ContentRecheckDelays.Where(delay => delay >= TimeSpan.Zero).Order().Select(ToTicks)]
            : [];

        // 予定に沿った確かめ直しを行わない設定のときは、取得したリンクをすぐに順繰りの確かめ直しへ回す。
        _linkRecheckDelays = options.LinkRecheckPerScan > 0 ? [.. options.LinkRecheckDelays.Select(ToTicks)] : [];
        for (var i = 1; i < _linkRecheckDelays.Length; i++)
        {
            _linkRecheckDelays[i] += _linkRecheckDelays[i - 1];
        }

        _lowPriorityLimit = Math.Max(1, (Math.Max(1, options.TransferConcurrency) * Math.Max(1, options.TransferConnections)) - 1);

        // 前回までの実行で自動で取り直した回数を、履歴から引き継ぐ (起動し直すたびに上限まで取り直す、ということが無いように)。
        var now = _time.GetTimestamp();
        var utcNow = _time.GetUtcNow().UtcDateTime;
        foreach (var (name, count, lastUtc) in store.GetAutoRefetchCounts())
        {
            var age = utcNow > lastUtc ? utcNow - lastUtc : TimeSpan.Zero;
            if (count > 0 && age < AutoRefetchCountMemory)
            {
                _autoRefetchCounts[name] = count;
                _autoRefetchLastAt[name] = now - ToTicks(age);
            }
        }

        // 「いつもの大きさ」を、履歴の取得の順で一度だけ覚え直す (拡張子ごとの直近 32 件が、停止前と同じになる)。
        // 以前は、再開した後にサーバーの一覧で見つけた順に覚えていたので、一覧の順が取得の順と違うと、大きさを変えた後の判定
        // (2 秒で取るか 10 秒待つか) が停止前と入れ替わった (2026-11-27、codex2 r6 B)。対象の名前の決まりに合うものだけを使う
        // (一覧で見つけて受け入れる名前と、同じ範囲)。
        var filter = _nameFilter = FileNameFilter.For(options);
        _allFiles = filter.MatchesAll;
        foreach (var (name, size) in store.GetCompletedInHistoryOrder())
        {
            if (filter.IsMatch(name))
            {
                NoteCompletedSize(name, size);
            }
        }
    }

    /// <summary>
    /// いまの接続で実際に同時に転送する数 (<see cref="WatcherController.TransferWorkers"/>) を知らせる。急がない転送 (取り直し・照合) の
    /// 同時の上限を、保存した設定値ではなく、この数から決め直す (<c>max(1, 実際の数 - 1)</c>)。
    /// </summary>
    /// <remarks>
    /// 監視と転送を 1 本にまとめているとき (設定で選んだとき、ワンタイムコードの後に「自動」がまとめたとき) は、設定が 2 × 4 でも
    /// 実際は 2 件しか転送しない。設定値から上限 (7) を作ると、急がない転送が 2 件とも占めて、その間に現れた新しい画像が待たされる。
    /// </remarks>
    internal void SetTransferWorkers(int workers)
    {
        lock (_gate)
        {
            _lowPriorityLimit = Math.Max(1, workers - 1);
        }
    }

    /// <summary>ある名前を、これまでに自動で取り直した回数 (最後の取り直しから長くたっていれば、忘れて 0)。</summary>
    private int AutoRefetchCountOf(string name, long now)
    {
        if (!_autoRefetchCounts.TryGetValue(name, out var count))
        {
            return 0;
        }

        if (_autoRefetchLastAt.TryGetValue(name, out var last) && now - last >= ToTicks(AutoRefetchCountMemory))
        {
            _autoRefetchCounts.Remove(name);
            _autoRefetchLastAt.Remove(name);
            return 0;
        }

        return count;
    }

    /// <summary>ある名前を自動で取り直した回数を変える (_gate を握って呼ぶ)。履歴に残すのは、呼び出し側がロックの外で行う。</summary>
    /// <returns>履歴に残す回数。</returns>
    private int SetAutoRefetchCount(string name, int count, long now)
    {
        if (count > 0)
        {
            _autoRefetchCounts[name] = count;
            _autoRefetchLastAt[name] = now;
        }
        else
        {
            _autoRefetchCounts.Remove(name);
            _autoRefetchLastAt.Remove(name);
        }

        return Math.Max(0, count);
    }

    /// <summary>
    /// 開ける取得済みのうち、リモートの更新日時が最も新しいファイル。
    /// 「最後に転送が終わったもの」ではない — 公平枠で古いファイルを取った直後でも、最新の画像を指し続ける。
    /// 画像と実験情報のテキストを一緒に取得しているときは、テキストより画像を先に選ぶ (<see cref="LatestImageChoice"/>)。
    /// 候補がサーバー側で変わったと分かったら、次に読むときに、開ける取得済み (完成名に公開済みで、未解決の変化が無く、
    /// 取り直しの途中でも差し替え待ちでもないもの) の中から選び直す。保存先に見つからなかったときは <see cref="ReselectLatestPresent"/>。
    /// </summary>
    public (string Name, string Path, DateTime CompletedUtc)? Latest
    {
        get
        {
            lock (_gate)
            {
                if (_latestStale)
                {
                    ReselectLatest();
                }

                return _latest;
            }
        }
    }

    /// <summary>
    /// 失効した候補の代わりを、追跡表を 1 回なめて選ぶ (_gate を握って呼ぶ)。並べ替えも、保存先の列挙もしない。
    /// 選び直した時刻を、新しい保存の時刻としては記録しない (その画像を確定した時刻のまま)。
    /// </summary>
    private void ReselectLatest()
    {
        _latestStale = false;
        ClearLatest();
        TrackedFile? best = null;
        var bestRank = int.MaxValue;
        foreach (var file in _files.Values)
        {
            if (!OpensAsLatest(file))
            {
                continue;
            }

            var rank = LatestImageChoice.Rank(file.Name);
            if (best is null || rank < bestRank
                || (rank == bestRank && (file.LastWriteTimeUtc > best.LastWriteTimeUtc
                    || (file.LastWriteTimeUtc == best.LastWriteTimeUtc && file.CompletedAt > best.CompletedAt))))
            {
                best = file;
                bestRank = rank;
            }
        }

        if (best is not null)
        {
            _latestRank = bestRank;
            _latestModified = best.LastWriteTimeUtc;
            _latest = (best.Name, _store.GetFinalPath(best.Name), best.CompletedUtc ?? _store.GetCompletedUtc(best.Name) ?? DateTime.MinValue);
        }
    }

    // 「最新画像」の候補を空にする (_gate を握って呼ぶ)。
    private void ClearLatest()
    {
        _latest = null;
        _latestModified = DateTime.MinValue;
        _latestRank = int.MaxValue;
    }

    // 開ける取得済みか (完成名に公開済みで、未解決の変化が無く、取り直しの途中でも差し替え待ちでもなく、保存先から消えていない)。
    private bool OpensAsLatest(TrackedFile file) =>
        file.State == FileState.Completed && !_changed.Contains(file) && !_unpublished.Contains(file) && !_unrecordedChanges.Contains(file)
        && !_latestMissing.Contains(file.Name) && IsLatestKind(file.Name);

    /// <summary>「最新画像」に選んでよい種類か (すべてのファイルを取得するときは、画像の拡張子のものだけ)。</summary>
    private bool IsLatestKind(string name) => !_allFiles || LatestImageChoice.Rank(name) == 0;

    /// <summary>大きさの決まり (期待サイズ・空のファイルを待つ・いつもの大きさ) を当てるか (すべてのファイルを取得するときは、画像の拡張子のものだけ)。</summary>
    private bool AppliesSizeRules(string name) => !_allFiles || LatestImageChoice.Rank(name) == 0;

    /// <summary>
    /// [最新画像を開く] を押したら、<see cref="Latest"/> のファイルが保存先に無かった (利用者が動かした・消した)。
    /// 開ける取得済みのうち、保存先にあるものから選び直す。
    /// </summary>
    /// <param name="missingName">保存先に無かった名前。もう一度取得するまで、最新画像に選ばない。</param>
    /// <param name="exists">
    /// そのパスのファイルが保存先にあるか。追跡の鍵を握らずに、新しい方から 64 件ずつ尋ねる
    /// (64 件とも無ければ、次の 64 件へ進む。保存先にあるものが見つかるか、候補が尽きるまで)。
    /// </param>
    /// <returns>選び直した最新画像。開ける取得済みが無ければ null。</returns>
    /// <remarks>
    /// 取得済みの数は変えない。監視中の走査はサーバー側だけを見るので、手元から動かした画像は、次に監視を始めたときの照合で
    /// 「手元から消えたもの」として取り直すまで、取得済みに数えたままになる。
    /// 以前は上位 64 件で打ち切っていたので、上位 66 枚をまとめて動かすと、下位に画像が残っていても「開ける画像が無い」となった (codex2_261126b r7-out.md B)。
    /// </remarks>
    public (string Name, string Path, DateTime CompletedUtc)? ReselectLatestPresent(string missingName, Func<string, bool> exists)
    {
        const int ChecksPerRound = 64;
        lock (_gate)
        {
            _latestMissing.Add(missingName);
        }

        while (true)
        {
            // 無かった名前は _latestMissing に入れてあるので、次の回の候補には出ない (回るたびに候補が減り、必ず終わる)。
            List<(string Name, string Path)> candidates;
            lock (_gate)
            {
                candidates = [.. _files.Values
                    .Where(OpensAsLatest)
                    .OrderBy(file => LatestImageChoice.Rank(file.Name))
                    .ThenByDescending(file => file.LastWriteTimeUtc)
                    .ThenByDescending(file => file.CompletedAt)
                    .Take(ChecksPerRound)
                    .Select(file => (file.Name, _store.GetFinalPath(file.Name)))];
            }

            // 保存先のファイルを見るのは、鍵の外で (保存先が遅くても、取得の側を待たせない)。
            var gone = new List<string>();
            var found = false;
            foreach (var (name, path) in candidates)
            {
                if (exists(path))
                {
                    found = true;
                    break;
                }

                gone.Add(name);
            }

            lock (_gate)
            {
                _latestMissing.UnionWith(gone);
                if (found || candidates.Count < ChecksPerRound)
                {
                    ReselectLatest();
                    return _latest;
                }
            }
        }
    }

    private long ToTicks(TimeSpan span) => (long)(span.TotalSeconds * _time.TimestampFrequency);

    /// <summary>
    /// 対象ファイルを 1 回観測した結果を反映する。
    /// </summary>
    /// <param name="entry">観測内容 (通常ファイルで、フィルタに合うものだけを渡すこと)。</param>
    /// <param name="scanId">一覧取得による観測ならその走査の番号。</param>
    /// <param name="viaLink">一覧ではシンボリックリンクで、<paramref name="entry"/> はリンクの先を問い合わせた結果か。</param>
    /// <param name="route">詳しいログに残す、見つけた経路 (null なら一覧)。</param>
    /// <param name="seenAt">
    /// この観測を、サーバーで読み始めた時刻 (単調時計)。先に受けた一覧を後で処理するとき (サブフォルダを同時に読んだとき。
    /// RemoteMonitor.ReadAhead.cs) に渡す。null なら、いまの時刻。大きさと日時が前と同じだったときの判定 (安定待ちを満たしたか) は、
    /// この時刻で行う (処理した時刻で測ると、見た時刻が実際より遅くなり、安定待ちを満たしたことになりかねない)。
    /// 変わったのを見たときは、いまの時刻から測り直す (待つ時間は長くなる側)。
    /// </param>
    /// <param name="seenSeq">
    /// その一覧を読み始めたときの変更の通し番号 (<see cref="TrackedFile.ChangeSeqNow"/>。<paramref name="seenAt"/> と一緒に渡す)。
    /// それより後に、ほかの経路 (個別の確認・転送・取り直し・利用者の指示など) がこの追跡を変えていたら、一覧の大きさ・日時は古いので
    /// 当てはめず、名前が見えたことだけを使う (消えたとはみなさない。2026-12-05、codex2 f2 B: 落ち着いていないフォルダも同時に読むため)。
    /// </param>
    public ObserveOutcome Observe(in RemoteEntry entry, long scanId, bool viaLink = false, string? route = null, long? seenAt = null, long? seenSeq = null)
    {
        try
        {
            return ObserveCore(entry, scanId, viaLink, route ?? (viaLink ? "一覧 (リンクの先)" : "一覧"), seenAt, seenSeq);
        }
        finally
        {
            FlushNotes();
        }
    }

    /// <summary>
    /// 先に受けた一覧 (読み始めたときの通し番号 <paramref name="readSeq"/>) を、この名前に当てはめてはいけないか (鍵の中で呼ぶ)。
    /// 読み始めた後で、この追跡が変わった (状態・覚えている大きさと日時・リンクかどうか): 一覧の大きさ・日時・種別は、それより古いので
    /// 当てはめない (当てはめると、例えば取得を終えたファイルに、取得前の大きさを「取得後に変わった」として記録しうる。codex2 f2 B)。
    /// 名前が見えたことだけを使う (この走査の終わりに、消えたとはみなさない)。属性を当てた印 (LastAttributeScan) は付けない
    /// (同じ走査の後の観測で、新しい属性を当てられるように。codex2 f3 B)。個別の確認の引換券も古くしない (一覧の方が古いので)。
    /// 読み始めた後で、この名前の追跡を外した (消えたと分かった): 一覧に残っていても、追跡に戻さない (codex2 f3 B)。
    /// </summary>
    private bool StaleFor(string name, long readSeq, long scanId)
    {
        if (_files.TryGetValue(name, out var changed))
        {
            if (changed.ChangeSeq <= readSeq)
            {
                return false;
            }

            changed.LastSeenScan = scanId;
            return true;
        }

        return _forgottenAt.TryGetValue(name, out var forgotten) && forgotten > readSeq;
    }

    /// <summary>
    /// 先に受けた一覧の、リンクの項目 (<paramref name="readSeq"/> は読み始めたときの通し番号。null なら先に受けた一覧ではない) を当てはめてはいけないか。
    /// 当てはめてはいけなければ、名前が見えたことだけを使う (通常のファイルの <see cref="Observe"/> と同じ守り。codex2 f3 B)。
    /// </summary>
    internal bool SeenAfterChange(string name, long scanId, long? readSeq)
    {
        if (readSeq is not { } seq)
        {
            return false;
        }

        lock (_gate)
        {
            return StaleFor(name, seq, scanId);
        }
    }

    /// <summary>
    /// 走査を始める。前の走査の間に追跡を外した名前の記録 (<see cref="StaleFor"/>) を捨てる (この走査の一覧は、どれもこの後に読み始めるので要らない)。
    /// </summary>
    internal void BeginListing()
    {
        lock (_gate)
        {
            _forgottenAt.Clear();
        }
    }

    private ObserveOutcome ObserveCore(in RemoteEntry entry, long scanId, bool viaLink, string route, long? seenAt, long? seenSeq)
    {
        var now = _time.GetTimestamp();
        var seen = seenAt is { } at && at < now ? at : now;
        lock (_gate)
        {
            _route = route;
            try
            {
                return ObserveLocked(entry, scanId, viaLink, now, seen, seenSeq);
            }
            finally
            {
                _route = null;
            }
        }
    }

    private ObserveOutcome ObserveLocked(in RemoteEntry entry, long scanId, bool viaLink, long now, long seen, long? seenSeq)
    {
        {
            if (seenSeq is { } readSeq && StaleFor(entry.Name, readSeq, scanId))
            {
                return ObserveOutcome.None;
            }

            _unresolvedLinks.Remove(entry.Name);
            if (!_files.TryGetValue(entry.Name, out var file))
            {
                if (ExcludeIfOld(entry, scanId, viaLink, now))
                {
                    // 更新日時が指定の日時より前。追跡に入れない (取得せず、どの件数にも数えない)。
                    return ObserveOutcome.None;
                }

                file = new TrackedFile(entry.Name)
                {
                    Size = entry.Size,
                    LastWriteTimeUtc = entry.LastWriteTimeUtc,
                    FirstSeenAt = now,
                    SignatureSince = now,
                    LastObservedAt = now,
                    NextCheckAt = now + _stabilityTicks,
                    IsBacklog = !_firstScanCompleted,
                    LastSeenScan = scanId,
                    LastAttributeScan = scanId,
                };
                _files.Add(entry.Name, file);
                SetIsLink(file, viaLink);
                return Admit(file, entry);
            }

            if (file.LastAttributeScan == scanId)
            {
                // 同じ走査の中で同じ名前が 2 回出た。別々の観測としては数えない。
                return ObserveOutcome.None;
            }

            file.LastSeenScan = scanId;
            file.LastAttributeScan = scanId;
            SetIsLink(file, viaLink);
            if (LeaveIfOld(file, entry, scanId, now))
            {
                return ObserveOutcome.None;
            }

            return ObserveKnown(file, entry, now, seen);
        }
    }

    private void SetIsLink(TrackedFile file, bool isLink)
    {
        if (file.IsLink != isLink)
        {
            file.IsLink = isLink;
            file.LinkFailures = 0;
            file.RetryLinkAt = 0;
            _links += isLink ? 1 : -1;
        }
    }

    internal bool SawRegularFile(string name, long scanId)
    {
        lock (_gate)
        {
            return _files.TryGetValue(name, out var file) && !file.IsLink && file.LastAttributeScan == scanId;
        }
    }

    /// <summary>
    /// 一覧で種別の分からなかった名前を、個別の問い合わせで確かめる優先度。
    /// 0: 追跡していない (新着かもしれない)、1: 完成の確認を待っている (安定待ち)、2: それ以外 (転送待ち・取得済みなど)。
    /// </summary>
    internal int UnknownProbePriority(string name)
    {
        lock (_gate)
        {
            // 指定の日時より前と分かっている名前は、新着の候補として毎回は確かめない (順繰りの枠で確かめ直す)。
            return !_files.TryGetValue(name, out var file) ? (_tooOld.ContainsKey(name) ? 2 : 0) : file.State == FileState.Stabilizing ? 1 : 2;
        }
    }

    /// <summary>
    /// 対象の名前に合うシンボリックリンクの先を、ファイルの側 (走査の中の、リンクの先の問い合わせ・取得済みのリンクの確かめ直し) が調べるか。
    /// 調べないのは、転送に失敗して待っている・要確認になっているリンク (その状態のリンクは、利用者が動かすまで、先を調べ直さない)。
    /// </summary>
    internal bool ResolvesLinkTarget(string name)
    {
        lock (_gate)
        {
            return !_files.TryGetValue(name, out var file) || file.State is not (FileState.RetryWait or FileState.NeedsAttention);
        }
    }

    /// <summary>この名前を、シンボリックリンクとして追跡しているか (属性を、リンクをたどって取るかどうかの判断に使う)。</summary>
    public bool IsLink(string name)
    {
        lock (_gate)
        {
            return _files.TryGetValue(name, out var file) && file.IsLink;
        }
    }

    /// <summary>
    /// 一覧に、対象の名前のシンボリックリンクが出た。リンクの先の属性は一覧に含まれないので、
    /// 今すぐ先を問い合わせる必要があるか (= 初めて見たか、完成の確認を待っているか) を返す。
    /// </summary>
    /// <returns>
    /// true なら、呼び出し側が先を問い合わせて <see cref="Observe"/> で反映する。
    /// false なら、ここで「この走査で見えた」と記録した — 転送待ち以降のものは毎回は問い合わせ直さない
    /// (待っている間の変化は転送の直前と直後の確認で、取得後の変化は <see cref="TakeLinkRechecks"/> の確かめ直しで拾う)。
    /// </returns>
    public bool NoteLinkSeen(string name, long scanId) => NoteLinkSeen(name, scanId, out _);

    /// <param name="readSeq">
    /// 同時に読んで先に受けた一覧の項目なら、読み始めたときの通し番号 (<see cref="Observe"/> の seenSeq と同じ)。読み始めた後に追跡が変わっていれば、
    /// 名前が見えたことだけを記録して false を返す (呼び出し側の確かめの後、鍵を放した間に転送を終えると、古い一覧で取得済みの追跡をリンクに
    /// 戻していた。codex2 f4 B)。
    /// </param>
    internal bool NoteLinkSeen(string name, long scanId, out LinkResolutionTicket ticket, long? readSeq = null)
    {
        var now = _time.GetTimestamp();
        lock (_gate)
        {
            if (readSeq is { } seq && StaleFor(name, seq, scanId))
            {
                ticket = default;
                return false;
            }

            if (!_files.TryGetValue(name, out var file))
            {
                ticket = new(name, scanId, null, 0);
                return true;
            }

            if (file.State == FileState.Stabilizing)
            {
                SetIsLink(file, true);
                file.LastSeenScan = scanId;
                ticket = new(name, scanId, file, ++file.ObservationSeq);
                return true;
            }

            ticket = default;

            if (!file.IsLink || (file.State == FileState.Completed && file.LastSeenScan < _lastCompletedScan))
            {
                // 通常のファイルとして追跡していたものが、リンクに置き換わった。中身が別物かもしれないので、すぐに先を確かめる。
                SetIsLink(file, true);
                file.LinkRecheckRound = 0;
                // 再出現・置き換わりは次の期限枠（予定が無ければ順繰り枠）の先頭へ回す。
                file.NextLinkRecheckAt = long.MinValue + 1;
                file.LastLinkAttemptAt = long.MinValue + 1;
                file.RetryLinkAt = 0;
            }

            file.LastSeenScan = scanId;

            // いま見えた。これより前に出した個別確認の応答 (「存在しない」など) が後から届いても、古いものとして捨てさせる。
            file.ObservationSeq++;
            return false;
        }
    }

    internal ObserveOutcome ApplyLinkResolution(LinkResolutionTicket ticket, RemoteEntry? target, out bool unresolved)
    {
        try
        {
            lock (_gate)
            {
                _route = "一覧 (リンクの先を問い合わせ)";
                try
                {
                    return ApplyLinkResolutionLocked(ticket, target, out unresolved);
                }
                finally
                {
                    _route = null;
                }
            }
        }
        finally
        {
            FlushNotes();
        }
    }

    private ObserveOutcome ApplyLinkResolutionLocked(LinkResolutionTicket ticket, RemoteEntry? target, out bool unresolved)
    {
        {
            unresolved = false;
            _files.TryGetValue(ticket.Name, out var current);
            if (!ReferenceEquals(current, ticket.File) || (current is not null
                && (current.State != FileState.Stabilizing || current.ObservationSeq != ticket.ObservationSeq
                    || current.LastSeenScan != ticket.Scan)))
            {
                return ObserveOutcome.None;
            }

            if (target is { Kind: RemoteEntryKind.File } entry)
            {
                return Observe(entry with { Name = ticket.Name }, ticket.Scan, viaLink: true);
            }

            LinkResolutionFailed(ticket.Name, ticket.Scan);
            unresolved = true;
            return ObserveOutcome.None;
        }
    }

    /// <summary>
    /// 取得を終えたファイルについて、(リンクだった場合の) 確かめ直しの予定を始める。
    /// fresh は、この実行の中で取得した (または採用した) なら true、履歴で取得済みと分かっただけなら false。
    /// </summary>
    private void StartLinkWatch(TrackedFile file, long now, bool fresh, DateTime? completedUtc = null)
    {
        file.CompletionEpoch++;
        file.RemoteSizeNow = file.Size;
        file.RemoteLastWriteTimeUtcNow = file.LastWriteTimeUtc;
        file.LastLinkRecheckAt = now;
        file.LastLinkAttemptAt = now;
        file.LinkFailures = 0;
        file.RetryLinkAt = 0;
        var utcNow = _time.GetUtcNow().UtcDateTime;
        file.CompletedUtc = fresh ? utcNow : completedUtc;
        file.CompletedAt = now;
        file.LinkRecheckRound = fresh ? 0 : _linkRecheckDelays.Length;
        if (!fresh && completedUtc is { } timestamp && _linkRecheckDelays.Length > 0)
        {
            var elapsed = Math.Max(0, (utcNow - timestamp).TotalSeconds * _time.TimestampFrequency);
            if (elapsed < _linkRecheckDelays[^1])
            {
                // 起動時の STAT で既に到来した期限を満たし、残りだけを単調時計へ移す。
                file.CompletedAt -= (long)elapsed;
                file.LinkRecheckRound = Array.FindIndex(_linkRecheckDelays, delay => delay > elapsed);
            }
        }

        file.NextLinkRecheckAt = file.LinkRecheckRound < _linkRecheckDelays.Length
            ? file.CompletedAt + _linkRecheckDelays[file.LinkRecheckRound] : long.MaxValue;
    }

    /// <summary>
    /// 取得済みのリンクのうち、この走査で先を確かめ直すものを選ぶ (走査の一覧を読み終えた後に呼ぶ)。
    /// </summary>
    /// <remarks>
    /// リンクの先の属性は 1 件ずつ問い合わせないと分からないので、通常のファイルのように毎回全件を見比べることができない。
    /// そこで、変わっている見込みの高いものから順に、決まった件数だけ選ぶ:
    /// <list type="number">
    /// <item>直近に取得したものと、リモートの更新日時が新しいもの (各 <see cref="WatchOptions.LinkRecheckRecent"/> 件) — 毎回必ず。</item>
    /// <item>取得してから日の浅いもの — 間隔を広げながら何度か (<see cref="WatchOptions.LinkRecheckDelays"/>)。
    /// 1 回の走査では <see cref="WatchOptions.LinkRecheckPerScan"/> 件まで、更新日時の新しい順。</item>
    /// <item>それ以外 — 最後に確かめてから最も時間の経ったものから <see cref="WatchOptions.LinkRecheckRotation"/> 件ずつ、順繰りに。</item>
    /// </list>
    /// この走査の一覧に出なかったもの (リモートから消えたもの) は選ばない。
    /// </remarks>
    public IReadOnlyList<LinkRecheckTicket> TakeLinkRechecks(long scanId)
    {
        var held = _heldFolders;
        var recent = Math.Max(0, _options.LinkRecheckRecent);
        // 予定の枠と順繰りの枠は、一覧を作るのが遅いサーバーでは減らす (直近の枠は減らさない)。
        var divisor = Volatile.Read(ref _linkRecheckDivisor);
        var budget = Scale(_options.LinkRecheckPerScan, divisor);
        var rotation = Scale(_options.LinkRecheckRotation, divisor);
        var now = _time.GetTimestamp();
        lock (_gate)
        {
            if (_links == 0 || (recent == 0 && budget == 0 && rotation == 0))
            {
                return [];
            }

            // それぞれ「値の大きい方から K 件」を残す (最小のものが先頭に来る山を K 件に保つ)。
            var newestCompleted = new PriorityQueue<TrackedFile, long>();
            var newestModified = new PriorityQueue<TrackedFile, long>();
            var longestUnchecked = new PriorityQueue<TrackedFile, long>();
            var oldestDue = new PriorityQueue<TrackedFile, long>();
            var newestDue = new PriorityQueue<TrackedFile, long>();
            var fair = Math.Max(1, budget / 4);

            foreach (var file in _files.Values)
            {
                if (!file.IsLink || file.State != FileState.Completed || file.LastSeenScan != scanId || (file.LinkFailures > 0 && now < file.RetryLinkAt)
                    || IsUnderAny(file.Name, held))
                {
                    continue;
                }

                if (recent > 0)
                {
                    if (file.CompletedUtc is { } completedUtc)
                    {
                        KeepLargest(newestCompleted, file, completedUtc.Ticks, recent);
                    }

                    KeepLargest(newestModified, file, file.RemoteLastWriteTimeUtcNow.Ticks, recent);
                }

                if (file.LinkRecheckRound < _linkRecheckDelays.Length)
                {
                    if (budget > 0 && file.NextLinkRecheckAt <= now)
                    {
                        // 公平の枠は、「最後に試してから最も時間の経ったもの」から選ぶ (期限を最も過ぎたもの、ではなく)。
                        // 先が読めないリンクは、予定が進まないので期限を過ぎたままになる。期限の順だと、走査の間隔が
                        // 失敗の後の待ち (最大 60 秒) より長いとき、読めないリンク群がこの枠を毎回埋め、新しい順の枠にも
                        // 入れない正常なリンクが、いつまでも確かめられない。試した順なら、期限の来た全項目に順番が回る。
                        KeepLargest(oldestDue, file, -file.LastLinkAttemptAt, fair);
                        KeepLargest(newestDue, file, file.RemoteLastWriteTimeUtcNow.Ticks, budget);
                    }
                }
                else if (rotation > 0)
                {
                    KeepLargest(longestUnchecked, file, -file.LastLinkAttemptAt, rotation);
                }
            }

            var chosen = new HashSet<TrackedFile>();
            var tickets = new List<LinkRecheckTicket>();
            void Choose(TrackedFile file)
            {
                if (chosen.Add(file))
                {
                    tickets.Add(new LinkRecheckTicket(file, file.CompletionEpoch));
                }
            }

            foreach (var (file, _) in newestCompleted.UnorderedItems)
            {
                Choose(file);
            }

            foreach (var (file, _) in newestModified.UnorderedItems)
            {
                Choose(file);
            }

            // 両方に選ばれた項目は一件と数え、空いた枠は新しい順に埋める。
            var scheduled = new HashSet<TrackedFile>();
            foreach (var (file, _) in oldestDue.UnorderedItems)
            {
                scheduled.Add(file);
                Choose(file);
            }

            foreach (var (file, _) in newestDue.UnorderedItems.OrderByDescending(item => item.Priority))
            {
                if (scheduled.Count >= budget)
                {
                    break;
                }

                if (scheduled.Add(file))
                {
                    Choose(file);
                }
            }

            foreach (var (file, _) in longestUnchecked.UnorderedItems)
            {
                Choose(file);
            }

            return tickets;
        }

        static void KeepLargest(PriorityQueue<TrackedFile, long> heap, TrackedFile file, long value, int count)
        {
            if (heap.Count < count)
            {
                heap.Enqueue(file, value);
            }
            else if (heap.TryPeek(out _, out var smallest) && value > smallest)
            {
                heap.EnqueueDequeue(file, value);
            }
        }
    }

    private int _linkRecheckDivisor = 1;

    /// <summary>
    /// 取得済みのリンクの確かめ直しのうち、予定の枠 (<see cref="WatchOptions.LinkRecheckPerScan"/>) と
    /// 順繰りの枠 (<see cref="WatchOptions.LinkRecheckRotation"/>) を、この数で割る (1 なら設定のまま)。
    /// サーバーの負荷を控えるための調整で、直近の枠 (<see cref="WatchOptions.LinkRecheckRecent"/>) は変えない。
    /// </summary>
    internal void SetLinkRecheckDivisor(int divisor) => Volatile.Write(ref _linkRecheckDivisor, Math.Max(1, divisor));

    /// <summary>枠を割る。0 (無効) は 0 のまま、有効な枠は 1 件より小さくしない。</summary>
    private static int Scale(int configured, int divisor) => configured <= 0 ? 0 : Math.Max(1, configured / divisor);

    /// <summary>
    /// 取得済みのリンクの先を確かめ直した結果を反映する。取得したときと大きさか更新日時が違えば、
    /// 通常のファイルと同じく「取得した後で変わった」として知らせる (自動では取り直さない)。
    /// 問い合わせている間に取り直しが始まっていたら、この結果は古いので捨てる。
    /// </summary>
    /// <param name="ticket"><see cref="TakeLinkRechecks"/> が返した引換券。</param>
    /// <param name="target">リンクの先の属性。通常ファイルとして読めなかったら null。</param>
    public ObserveOutcome ApplyLinkRecheck(LinkRecheckTicket ticket, RemoteEntry? target)
    {
        try
        {
            return ApplyLinkRecheckCore(ticket, target);
        }
        finally
        {
            FlushNotes();
        }
    }

    private ObserveOutcome ApplyLinkRecheckCore(LinkRecheckTicket ticket, RemoteEntry? target)
    {
        var now = _time.GetTimestamp();
        lock (_gate)
        {
            var file = ticket.File;
            if (!_files.TryGetValue(file.Name, out var current)
                || !ReferenceEquals(current, file)
                || file.State != FileState.Completed
                || !file.IsLink
                || file.CompletionEpoch != ticket.CompletionEpoch)
            {
                return ObserveOutcome.None;
            }

            file.LastLinkAttemptAt = now;
            if (target is not { Kind: RemoteEntryKind.File } entry)
            {
                file.LinkFailures = Math.Min(file.LinkFailures + 1, 7);
                file.RetryLinkAt = now + LinkRetryDelay(file.LinkFailures);
                return ObserveOutcome.None;
            }

            file.LinkFailures = 0;
            file.RetryLinkAt = 0;
            file.LastLinkRecheckAt = now;
            file.RemoteSizeNow = entry.Size;
            file.RemoteLastWriteTimeUtcNow = entry.LastWriteTimeUtc;
            ResumeHeldRefetch(file, entry.Size);
            if (file.LinkRecheckRound < _linkRecheckDelays.Length && file.NextLinkRecheckAt <= now)
            {
                file.LinkRecheckRound++;
                file.NextLinkRecheckAt = file.LinkRecheckRound < _linkRecheckDelays.Length
                    ? file.CompletedAt + _linkRecheckDelays[file.LinkRecheckRound]
                    : long.MaxValue;
            }

            if (entry.Size != file.Size || entry.LastWriteTimeUtc != file.LastWriteTimeUtc)
            {
                return NoteChangedAfterCompletion(file, entry) ? ObserveOutcome.ChangedAfterCompletion : ObserveOutcome.None;
            }

            return ObserveOutcome.None;
        }
    }

    /// <summary>
    /// 一覧には出たが属性が分からなかったファイルを、「この走査で見えた」とだけ記録する。
    /// 見えたのに「消えた」と誤って判定しないためで、完成判定には使わない。
    /// </summary>
    public void MarkSeen(string name, long scanId)
    {
        lock (_gate)
        {
            if (_files.TryGetValue(name, out var file))
            {
                file.LastSeenScan = scanId;

                // いま見えた。これより前に出した個別確認の応答 (「存在しない」など) が後から届いても、古いものとして捨てさせる。
                file.ObservationSeq++;
            }
            else if (_tooOld.TryGetValue(name, out var old))
            {
                // 指定の日時より前と分かっている名前も、この走査で見えた (走査の終わりに、消えたものとして数えから外さない)。
                old.Scan = scanId;
            }
        }
    }

    /// <summary>
    /// この走査で中を読めなかったサブフォルダ (<paramref name="folders"/>、取得元からの相対パス) の下の名前を、「この走査で見えた」扱いにする。
    /// 読めなかっただけで、消えたとは限らない — 走査の終わりに、追跡をやめない (取得待ちのまま次の走査で確かめる)。
    /// 見えたわけではないので、個別確認の応答を古いものにはしない (<see cref="MarkSeen"/> と違い、観測の番号を進めない)。
    /// フォルダが多くても、追跡中の名前を 1 回なめるだけにする (名前ごとに、上のフォルダを順に引く)。
    /// </summary>
    /// <param name="folders">サブフォルダ (取得元からの相対パス)。</param>
    /// <param name="scanId">いまの走査。</param>
    /// <returns>「見えた」扱いにした名前の数 (追跡中のものと、指定の日時より前で取得しないもの) と、そのうちのリンクの数。</returns>
    public (int Names, int Links) KeepUnder(IReadOnlyCollection<string> folders, long scanId)
    {
        if (folders.Count == 0)
        {
            return (0, 0);
        }

        var lastRead = new Dictionary<string, long>(folders.Count, StringComparer.Ordinal);
        foreach (var folder in folders)
        {
            lastRead[folder] = long.MinValue;
        }

        return KeepUnder(lastRead, scanId);
    }

    /// <summary>
    /// 中身が変わっていないので中を読まなかったサブフォルダ (RemoteMonitor.FolderSkip.cs) の下の名前を、「この走査で見えた」扱いにする。
    /// 「見えた」扱いにするのは、そのフォルダの中を最後に読んだとき (<paramref name="lastRead"/> の走査)、一覧にあった名前だけ。
    /// そのとき、もう一覧に無かった取得済みの名前 (取得済みの追跡は、サーバーから消えても外さない) は、読まなかった走査でも「見えた」に戻さない
    /// (戻すと、件数が走査ごとに増減し、消えたリンクを確かめに行ってしまう)。
    /// </summary>
    /// <remarks>
    /// 「直前に最後まで終わった走査で見えていたか」では決めない (codex2 k2 B): 最後まで終わらなかった走査 (別のフォルダで接続が切れた、など)
    /// でそのフォルダの中を読み、名前が消えているのを見ていても、最後まで終わった走査は前のままなので、消えた名前を戻してしまう。
    /// </remarks>
    /// <param name="lastRead">サブフォルダ (取得元からの相対パス) と、その中を最後に読んだ走査。</param>
    /// <param name="scanId">いまの走査。</param>
    /// <returns>「見えた」扱いにした名前の数 (追跡中のものと、指定の日時より前で取得しないもの) と、そのうちのリンクの数。</returns>
    public (int Names, int Links) KeepUnder(Dictionary<string, long> lastRead, long scanId)
    {
        if (lastRead.Count == 0)
        {
            return (0, 0);
        }

        var kept = 0;
        var links = 0;
        var lookup = lastRead.GetAlternateLookup<ReadOnlySpan<char>>();
        lock (_gate)
        {
            foreach (var file in _files.Values)
            {
                if (FloorOf(file.Name, lookup) is { } floor && file.LastSeenScan >= floor)
                {
                    file.LastSeenScan = scanId;
                    kept++;
                    if (file.IsLink)
                    {
                        links++;
                    }
                }
            }

            foreach (var (name, old) in _tooOld)
            {
                // 指定の日時より前のファイルも同じ (そのフォルダの中を最後に読んだ走査で見えていた名前だけ。codex2 k3 C)。
                if (FloorOf(name, lookup) is { } floor && old.Scan >= floor)
                {
                    old.Scan = scanId;
                    kept++;
                }
            }
        }

        return (kept, links);

        // この名前の上のフォルダが入っていれば、そのフォルダの中を最後に読んだ走査 (いちばん上のフォルダのもの)。
        static long? FloorOf(string name, Dictionary<string, long>.AlternateLookup<ReadOnlySpan<char>> folders)
        {
            for (var slash = name.IndexOf('/'); slash >= 0; slash = name.IndexOf('/', slash + 1))
            {
                if (folders.TryGetValue(name.AsSpan(0, slash), out var floor))
                {
                    return floor;
                }
            }

            return null;
        }
    }

    /// <summary>
    /// 追跡中の名前の入っているサブフォルダ (取得元からの相対パス。上の階層も含む)。前にフォルダだったと分かる名前を引く
    /// (中の一覧の途中で接続が切れると、中の名前は追跡を始めているが、フォルダと確かめた記録はまだ無い。RemoteMonitor.HadFilesUnder。codex2 m7 A)。
    /// 追跡中の名前を 1 回なめるだけ (件数に比例)。
    /// </summary>
    internal HashSet<string> TrackedFolders()
    {
        var folders = new HashSet<string>(StringComparer.Ordinal);
        lock (_gate)
        {
            foreach (var file in _files.Values)
            {
                if (file.Name.Contains('/'))
                {
                    AddFolders(folders, file.Name);
                }
            }
        }

        return folders;
    }

    /// <summary>
    /// 中の追跡が落ち着いていないサブフォルダ (取得元からの相対パス。上の階層も含む)。変わっていないフォルダの一覧を省くかどうかの判断に使う:
    /// ここに入っているフォルダは、毎回読む。落ち着いている = 取得済みで、取り直し・照合・変化の記録・内容の読み直し・リンクの確かめ直しの
    /// 途中でなく、この実行で転送したものなら転送から <paramref name="quiet"/> がたっている。先を読めていないリンクのあるフォルダと、
    /// 中の名前の追跡を外した後、まだ中を読み直していないフォルダ (<see cref="SettleDirtyFolders"/>) も入れる。
    /// 追跡中の名前を 1 回なめるだけ (件数に比例)。
    /// </summary>
    /// <param name="quiet">この実行で転送したものを、落ち着いたとみなすまでの時間。</param>
    /// <param name="hot">
    /// 渡せば、落ち着いていないフォルダのうち、待っているだけではないもの (<see cref="IsWaitingOnly"/> でない追跡のあるフォルダ・
    /// 先を読めていないリンクのあるフォルダ・中を読み直していないフォルダ。上の階層も含む) を入れる。それ以外の落ち着いていないフォルダは、
    /// ほかの一覧と同時に読んでよい (RemoteMonitor.ReadAhead.cs)。
    /// </param>
    internal HashSet<string> BusyFolders(TimeSpan quiet, HashSet<string>? hot = null)
    {
        var busy = new HashSet<string>(StringComparer.Ordinal);
        var now = _time.GetTimestamp();
        var quietTicks = ToTicks(quiet);
        lock (_gate)
        {
            foreach (var file in _files.Values)
            {
                if (file.Name.Contains('/') && !IsSettled(file, now, quietTicks))
                {
                    AddFolders(busy, file.Name);
                    if (hot is not null && !IsWaitingOnly(file))
                    {
                        AddFolders(hot, file.Name);
                    }
                }
            }

            // 中の名前の追跡を外した後、まだ中を読み直していないフォルダ (NoteFolderActivity)。
            foreach (var folder in _dirtyFolders.Keys)
            {
                if (busy.Add(folder))
                {
                    AddFolders(busy, folder);
                }

                if (hot is not null && hot.Add(folder))
                {
                    AddFolders(hot, folder);
                }
            }

            foreach (var name in _unresolvedLinks.Keys)
            {
                AddFolders(busy, name);
                if (hot is not null)
                {
                    AddFolders(hot, name);
                }
            }
        }

        return busy;
    }

    /// <summary>名前の上のフォルダを、全部の階層について足す (直上のフォルダが既に入っていれば、その上も入っている)。</summary>
    private static void AddFolders(HashSet<string> folders, string name)
    {
        for (var slash = name.LastIndexOf('/'); slash > 0; slash = name.LastIndexOf('/', slash - 1))
        {
            if (!folders.Add(name[..slash]))
            {
                break;
            }
        }
    }

    // 中の名前の追跡を外したサブフォルダ (取得元からの相対パス) と、外したときの通し番号 (最後のもの)。追跡が外れても、サーバー側の
    // フォルダの更新日時が変わらないことがある (一覧から一時的に名前が欠けた、個別の確認で一時的に見えなかった、大文字小文字だけが違う
    // 相手が消えて判定をやり直す、など)。そのフォルダを「変わっていない」として読まずにいると、まだあるファイルを見つけ直せない。
    // 外した後に始めた走査で、そのフォルダの中を最後まで読めるまで、毎回読ませる (BusyFolders)。時間では切らない: 次の走査が
    // 何分も後になることがある (走査の間隔の設定・つなぎ直しの待ち・長い走査。codex2 k1 B3)。
    private readonly Dictionary<string, long> _dirtyFolders = new(StringComparer.Ordinal);

    // この走査の間に追跡を外した名前と、外したときの通し番号 (TrackedFile.ChangeSeq と同じ数え方)。同時に読んで先に受けた一覧に、
    // 外した名前が残っていても、追跡に戻さない (StaleFor)。走査の始めに捨てる (BeginListing)。
    private readonly Dictionary<string, long> _forgottenAt = new(StringComparer.Ordinal);
    private long _dirtySeq;

    /// <summary>サブフォルダの中の名前の追跡を外した。そのフォルダを、中を読み直すまで毎回読ませる (鍵の中で呼ぶ)。</summary>
    private void NoteFolderActivity(string name)
    {
        var slash = name.LastIndexOf('/');
        if (slash > 0)
        {
            _dirtyFolders[name[..slash]] = ++_dirtySeq;
        }
    }

    /// <summary>
    /// 「追跡を外したフォルダ」の印の、いまの通し番号。走査の始め (<see cref="BusyFolders"/> より前) に控え、
    /// その走査の終わりに <see cref="SettleDirtyFolders"/> へ渡す (走査の途中で付いた印を、読み直す前に消さないため)。
    /// </summary>
    internal long DirtyFolderSeq
    {
        get
        {
            lock (_gate)
            {
                return _dirtySeq;
            }
        }
    }

    /// <summary>中の名前の追跡を外した後、まだ中を読み直していないフォルダがあるか。</summary>
    internal bool HasDirtyFolders
    {
        get
        {
            lock (_gate)
            {
                return _dirtyFolders.Count > 0;
            }
        }
    }

    /// <summary>
    /// 一覧を最後まで読めた走査の後で、「追跡を外したフォルダ」の印を片付ける。消すのは、走査の始めまでに付いた印
    /// (<paramref name="upTo"/> 以下) のうち、この走査で中を最後まで読めたフォルダと、もう無いフォルダのもの。
    /// </summary>
    /// <param name="listed">この走査で、中を最後まで読めたサブフォルダ。</param>
    /// <param name="unknown">
    /// この走査で、中を確かめていないサブフォルダ (読めなかった・上限で入らなかった・フォルダか確かめられなかった・変わっていないので
    /// 読まなかった)。これらと、その下のフォルダの印は残す。
    /// </param>
    /// <param name="upTo">走査の始めに控えた通し番号 (<see cref="DirtyFolderSeq"/>)。</param>
    internal void SettleDirtyFolders(IEnumerable<string> listed, IReadOnlyCollection<string> unknown, long upTo)
    {
        lock (_gate)
        {
            if (_dirtyFolders.Count == 0)
            {
                return;
            }

            var read = new HashSet<string>(listed, StringComparer.Ordinal);
            var keep = new HashSet<string>(unknown, StringComparer.Ordinal).GetAlternateLookup<ReadOnlySpan<char>>();
            List<string>? done = null;
            foreach (var (folder, seq) in _dirtyFolders)
            {
                // 読めたフォルダ、または、一覧に出なかったフォルダ (無くなった。中を確かめていないフォルダの下には無い)。
                if (seq <= upTo && (read.Contains(folder) || !AtOrUnder(folder, keep)))
                {
                    (done ??= []).Add(folder);
                }
            }

            if (done is not null)
            {
                foreach (var folder in done)
                {
                    _dirtyFolders.Remove(folder);
                }
            }
        }

        static bool AtOrUnder(string folder, HashSet<string>.AlternateLookup<ReadOnlySpan<char>> folders)
        {
            if (folders.Contains(folder))
            {
                return true;
            }

            for (var slash = folder.IndexOf('/'); slash >= 0; slash = folder.IndexOf('/', slash + 1))
            {
                if (folders.Contains(folder.AsSpan(0, slash)))
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>この追跡が落ち着いているか (<see cref="BusyFolders"/>)。鍵の中で呼ぶ。迷うものは「落ち着いていない」に倒す。</summary>
    private bool IsSettled(TrackedFile file, long now, long quietTicks) =>
        file.State == FileState.Completed
        && (file.ActiveAt == 0 || now - file.ActiveAt >= quietTicks)
        && IsCalm(file);

    /// <summary>
    /// この追跡は、待っているだけか: リンクではなく、完成待ち・転送待ち・転送中、または取得済みで、取り直し・照合・変化の記録・内容の読み直し
    /// の途中でない (取得したばかりで、落ち着くまでの時間の中にあるものを含む)。こうした追跡しかない (落ち着いていない) フォルダは、
    /// ほかの一覧と同時に読んでよい (<see cref="BusyFolders"/> の hot。2026-12-05 作者の決定: 書き込みの終わりや転送を待っているだけの
    /// フォルダが多いとき、1 つずつ読むと走査が長くなるため)。鍵の中で呼ぶ。迷うものは「待っているだけではない」に倒す。
    /// </summary>
    private bool IsWaitingOnly(TrackedFile file) =>
        file.State is FileState.Stabilizing or FileState.Queued or FileState.Downloading or FileState.Completed
        && !file.IsLink
        && IsCalm(file);

    /// <summary>取り直し・照合・変化の記録・内容の読み直し・リンクの確かめ直しの途中でないか (<see cref="IsSettled"/>・<see cref="IsWaitingOnly"/>)。</summary>
    private bool IsCalm(TrackedFile file) =>
        !file.IsRefetch
        && !file.IsAutoRefetch
        && !file.RefetchHeldSmaller
        // リンクは、先の確かめ直しが済んでいること。ただし、直前の最後まで終わった走査で見えなかったリンク (サーバーから消えた) は、
        // 確かめ直しの予定が進まないので、ここでは数えない (消えたリンクのために、そのフォルダを毎回読み続けない)。
        && (!file.IsLink || file.LastSeenScan < _lastCompletedScan || (file.LinkFailures == 0 && file.NextLinkRecheckAt == long.MaxValue))
        && file.NextContentRecheckAt == long.MaxValue
        && !_contentWatch.Contains(file)
        && !_changed.Contains(file)
        && !_verifying.Contains(file)
        && !_unpublished.Contains(file)
        && !_autoRefetchPending.Contains(file)
        && !_autoRefetchActive.Contains(file)
        && !_unrecordedChanges.Contains(file)
        && !_unrecordedSames.Contains(file);

    /// <summary>
    /// これらの名前が、どれも取得済みのリンクとして追跡されているか (1 つも無ければ true)。
    /// リンクのあるフォルダを「変わっていなければ読まない」対象にしてよいかの判断に使う。
    /// </summary>
    internal bool AreCompletedLinks(IReadOnlyCollection<string> names)
    {
        if (names.Count == 0)
        {
            return true;
        }

        lock (_gate)
        {
            foreach (var name in names)
            {
                if (!_files.TryGetValue(name, out var file) || !file.IsLink || file.State != FileState.Completed)
                {
                    return false;
                }
            }
        }

        return true;
    }

    /// <param name="seen">この観測を、サーバーで読み始めた時刻 (<see cref="Observe"/> の seenAt。ふつうは <paramref name="now"/> と同じ)。</param>
    private ObserveOutcome ObserveKnown(TrackedFile file, in RemoteEntry entry, long now, long seen)
    {
        file.ObservationSeq++;
        switch (file.State)
        {
            case FileState.Stabilizing:
                return ObserveStabilizing(file, entry, now, seen);

            case FileState.Queued:
            case FileState.RetryWait:
                if (entry.Size != file.Size || entry.LastWriteTimeUtc != file.LastWriteTimeUtc)
                {
                    // 完成とみなした後で変わった。安定待ちからやり直す。
                    BackToStabilizing(file, entry.Size, entry.LastWriteTimeUtc, now);
                }
                else
                {
                    file.LastObservedAt = now;
                }

                return ObserveOutcome.None;

            case FileState.Completed:
                file.RemoteSizeNow = entry.Size;
                file.RemoteLastWriteTimeUtcNow = entry.LastWriteTimeUtc;
                ResumeHeldRefetch(file, entry.Size);
                if (entry.Size != file.Size || entry.LastWriteTimeUtc != file.LastWriteTimeUtc)
                {
                    // 自動では再取得しない (SPEC 2 章の前提)。気付けるよう一度だけ知らせ、一覧に残す。
                    // その後さらに変わっても、一覧の「現在の属性」は最新のものに更新する。
                    return NoteChangedAfterCompletion(file, entry) ? ObserveOutcome.ChangedAfterCompletion : ObserveOutcome.None;
                }

                // 「変わった」と気付いていたものが、取得したときの大きさと更新日時に戻っていても、ここでは一覧から外さない。
                // 大きさと日時が同じでも、内容が同じとは限らない。取り直しの中で内容を確かめてから外す (IsRefetchOfDownloadedAttributes)。
                return ObserveOutcome.None;

            default:
                // 転送中は、転送後の照合で変化を拾う。要確認は利用者の操作を待つ。
                return ObserveOutcome.None;
        }
    }

    /// <summary>
    /// 取り直しの対象 (サーバー側の、いまの大きさと更新日時) が、手元の版を取得したときと同じか。
    /// 大きさか日時の変化で気付いた後に、元の値へ戻った場合に当たる。内容の読み直しで気付いた変化 (初めから同じ) は別。
    /// </summary>
    /// <remarks>
    /// このとき、内容も元のままなら、取り直す必要は無い (置き換えても、退避した版が増えるだけ)。ただし、大きさと日時が同じでも
    /// 内容が同じとは限らないので、内容を確かめてからでなければ取り消さない:
    /// 取得時の内容の見本が残っていれば、サーバー側の見本と見比べる (<see cref="ApplyRefetchProbe"/>)。
    /// 残っていなければ、そのまま取り直しを進め、転送した全量の SHA-256 を手元の版と見比べる (<see cref="MarkRefetchUnchanged"/>)。
    /// </remarks>
    private static bool IsRefetchOfDownloadedAttributes(TrackedFile file) =>
        file.IsRefetch && !file.RefetchDetectedByContent
        && file.Size == file.SizeAtDownload && file.LastWriteTimeUtc == file.LastWriteTimeUtcAtDownload;

    /// <summary>
    /// 転送の側が尋ねる: この取り直しの対象は、手元の版を取得したときと同じ大きさ・更新日時か
    /// (そうなら、転送した内容が手元の版と同じだったときに、置き換えずに済ませられる)。
    /// </summary>
    public bool IsRefetchOfDownloadedVersion(TrackedFile file)
    {
        lock (_gate)
        {
            return Owns(file) && IsRefetchOfDownloadedAttributes(file);
        }
    }

    /// <summary>
    /// 取り直しで全量を転送したところ、内容 (SHA-256) が手元の版と同じだった。置き換えずに、手元の版のまま「取得済み」に戻す
    /// (サーバー側は、取得したときの大きさと更新日時に戻っていて、内容も元のまま)。
    /// </summary>
    /// <param name="file">転送を終えたファイル。</param>
    /// <param name="samples">いま転送した内容の見本 (手元の版と同じ内容なので、以後の読み直しの相手に使う)。</param>
    public void MarkRefetchUnchanged(TrackedFile file, ContentSample[]? samples)
    {
        try
        {
            MarkRefetchUnchangedCore(file, samples);
        }
        finally
        {
            FlushNotes();
        }
    }

    private void MarkRefetchUnchangedCore(TrackedFile file, ContentSample[]? samples)
    {
        lock (_gate)
        {
            if (!Owns(file))
            {
                return;
            }

            switch (_store.RecordSame(file.Name))
            {
                case SameRecording.Closed:
                    // 保存先への公開が閉じられている (強制中断・保存先の退役)。解決としては記録できないので、取り直しのまま、転送待ちへ戻す。
                    Enqueue(file, _time.GetTimestamp());
                    return;

                case SameRecording.Unwritten:
                    // 同じ内容だと確かめたが、そのことを履歴に書けない。解決にはせず、「取得後に変わった」のまま残し、走査のたびに
                    // 記録だけを書き直す (全量を取り直しはしない)。書けないまま解決にすると、起動し直したときに古い C の行から
                    // 未解決に戻り、余分に取り直す (2026-11-27、codex2 r6 B)。
                    LeaveRefetch(file);
                    file.SamplesAtChange = samples;
                    file.ChangeNote = UnrecordedSameNote;
                    file.SameConfirmedSize = file.RemoteSizeNow;
                    file.SameConfirmedTimeUtc = file.RemoteLastWriteTimeUtcNow;
                    _unrecordedSames.Add(file);
                    return;
            }

            LeaveRefetch(file);
            file.SamplesAtChange = samples;
            ClearChange(file, report: false);
        }
    }

    private const string UnrecordedChangeNote =
        "サーバー側が変わったことを、取得の履歴に書けないため、自動の取り直しを保留しています (保存先の空き容量と、書き込みの権限を確かめてください)。";

    private const string UnrecordedSameNote =
        "サーバー側の内容は、手元の版と同じだと確かめました。そのことを取得の履歴に書けないため、記録できるまで「変わった」のまま残しています (保存先の空き容量と、書き込みの権限を確かめてください)。";

    /// <summary>
    /// 全量が手元の版と同じだと確かめたのに、解決として履歴に書けなかったものについて、もう一度書いてみる (走査のたびに呼ぶ)。
    /// 書けたら、「取得後に変わった」の扱いをやめる。
    /// </summary>
    private void RetryUnrecordedSames()
    {
        if (_unrecordedSames.Count == 0)
        {
            return;
        }

        foreach (var file in _unrecordedSames.ToArray())
        {
            if (!_changed.Contains(file) || !_files.TryGetValue(file.Name, out var current) || !ReferenceEquals(current, file))
            {
                // 利用者が取り直しを指示した、追跡をやめた、など。
                _unrecordedSames.Remove(file);
            }
            else if (_store.RecordSame(file.Name) == SameRecording.Recorded)
            {
                _unrecordedSames.Remove(file);
                file.ChangeNote = null;
                ClearChange(file, report: false);
            }
        }
    }

    /// <summary>
    /// 「取得した後でサーバー側が変わった」という扱いをやめる (サーバー側が、取得したときの大きさと更新日時に戻った)。
    /// 大きさと日時が戻っても、内容まで同じとは限らない。取得時の内容の見本が残っていれば、もう一度読み直して確かめる
    /// (違っていれば、内容の変化として、改めて取り直しの対象になる)。
    /// </summary>
    /// <param name="file">対象のファイル。</param>
    /// <param name="report">走査ごとの結果 (<see cref="AutoRefetchBatch.Reverted"/>) に載せて、ログに出させるか。</param>
    private void ClearChange(TrackedFile file, bool report)
    {
        if (!_changed.Remove(file))
        {
            return;
        }

        // 行ったり来たりしているファイルかもしれない。そのフォルダは、しばらく毎回読む (BusyFolders)。
        file.ActiveAt = _time.GetTimestamp();
        _changedAfterCompletion--;
        if (file.ChangeReason == ChangeReason.Content)
        {
            _contentChanged--;
            file.ChangeReason = ChangeReason.Attributes;
        }

        file.ChangeAfterCompletionReported = false;
        _autoRefetchPending.Remove(file);
        SetGivenUp(file, false);
        file.RefetchHeldSmaller = false;
        file.RefetchSmallerByRequest = false;
        file.RefetchProbeRounds = 0;
        file.ChangeNote = null;
        file.RemoteSizeNow = file.Size;
        file.RemoteLastWriteTimeUtcNow = file.LastWriteTimeUtc;
        if (file.SamplesAtChange is { } samples)
        {
            file.SamplesAtChange = null;
            StartContentWatch(file, samples, refetched: true);
        }

        // サーバー側が手元の版に戻った。保存先にあるのは、いまのサーバー側の版 (古い版ではない)。
        _unpublished.Remove(file);
        NoteLatest(file, _store.GetFinalPath(file.Name));

        if (report)
        {
            (_refetchReverted ??= []).Add(file.Name);
        }
    }

    /// <returns>この変化を初めて見つけたなら true。</returns>
    private bool NoteChangedAfterCompletion(TrackedFile file, in RemoteEntry entry, ChangeReason reason = ChangeReason.Attributes)
    {
        file.RemoteSizeNow = entry.Size;
        file.RemoteLastWriteTimeUtcNow = entry.LastWriteTimeUtc;

        // 呼び出し側が先に RemoteSizeNow を書き換えることがあるので、確かめたときの属性と比べる。
        if (_unrecordedSames.Contains(file)
            && (entry.Size != file.SameConfirmedSize || entry.LastWriteTimeUtc != file.SameConfirmedTimeUtc)
            && _unrecordedSames.Remove(file))
        {
            // 全量が手元の版と同じだと確かめたが、そのこと (S) を履歴に書けないうちに、サーバー側がまた変わった。
            // 古い「同じ」は捨て (書き直しも、終了のときの書き出しもしない)、変化の記録 (C) を書き直す。新しい版は、ふつうの取り直しの対象にする。
            if (_store.DiscardUnwrittenSame(file.Name, entry.Size, entry.LastWriteTimeUtc))
            {
                file.ChangeNote = null;
                ScheduleAutoRefetch(file);
            }
            else
            {
                // C の行も書けない。書けるまで、自動の取り直しを保留する (走査のたびに、もう一度書いてみる)。
                _unrecordedChanges.Add(file);
                file.ChangeNote = UnrecordedChangeNote;
            }

            return true;
        }

        if (file.ChangeAfterCompletionReported)
        {
            return false;
        }

        file.ChangeAfterCompletionReported = true;
        file.ChangeReason = reason;
        NoteChange(file, entry, reason);

        // 変わったと分かったものは、もう読み直さない (利用者の指示で取り直せば、また対象になる)。
        // 取得時の内容の見本は、サーバー側が元の大きさと日時に戻ったときのために、取っておく。
        file.SamplesAtChange = file.ContentSamples;
        StopContentWatch(file);
        file.SizeAtDownload = file.Size;
        file.LastWriteTimeUtcAtDownload = file.LastWriteTimeUtc;
        _changed.Add(file);
        _changedAfterCompletion++;

        // 履歴に「変わった」と残す。停止・再開をまたいでも、新しい版を完成名に置くか、全量が同じと確かめるまで、変わったものとして扱い続ける
        // (既に未解決の記録がある名前には、重ねて書かない)。
        if (_store.RecordChanged(file.Name, file.Size, file.LastWriteTimeUtc, reason == ChangeReason.Content, entry.Size, entry.LastWriteTimeUtc))
        {
            ScheduleAutoRefetch(file);
        }
        else
        {
            // 「変わった」と履歴に書けなかった (保存先の空きが無い、など)。記録の無いまま新しい版を公開すると、その途中で終わったときに
            // 「変わっていた」ことを失う。書けるようになるまで、自動の取り直しを保留する (走査のたびに、もう一度書いてみる)。
            _unrecordedChanges.Add(file);
            file.ChangeNote = UnrecordedChangeNote;
        }

        // 中身が古いと分かったファイルを「最新画像」として開かせない。次に読むときに、開ける取得済みの中から選び直す
        // (次に確定したものを最新にすると、それより新しい、開ける画像があっても、古い方を「最新」として開いてしまう)。
        if (_latest?.Name == file.Name)
        {
            ClearLatest();
            _latestStale = true;
        }

        return true;
    }

    /// <summary>いまの安定待ち (設定値、または自動で延ばした後の値)。</summary>
    public TimeSpan CurrentStabilityInterval
    {
        get
        {
            lock (_gate)
            {
                return TimeSpan.FromSeconds(_stabilityTicks / (double)_time.TimestampFrequency);
            }
        }
    }

    /// <summary>安定待ちを自動で延ばした回数。</summary>
    public int StabilityExtensions
    {
        get { lock (_gate) { return _stabilityExtensions; } }
    }

    /// <summary>リモートを読めない回が続いて、内容の読み直しをあきらめた件数。</summary>
    public int ContentRechecksAbandoned
    {
        get { lock (_gate) { return _contentRechecksAbandoned; } }
    }

    /// <summary>内容の読み直しが追いつかず、読み直さずに済ませた件数 (生成が速すぎるとき。新しいものを優先して残す)。</summary>
    public int ContentRechecksDropped
    {
        get { lock (_gate) { return _contentRechecksDropped; } }
    }

    /// <summary>
    /// この実行で取得を終えたファイルについて、内容の読み直しの予定を始める。
    /// </summary>
    /// <remarks>
    /// 監視を始めたときに既に溜まっていた分は、更新日時の新しい <see cref="BacklogContentRechecks"/> 件だけを対象にする
    /// (溜まっていた分は書き終えてから時間がたっているものが大半で、全件を読み直す意味が薄い。新しいものだけは、
    /// 監視を始めた時点でまだ書いている途中だったかもしれない)。
    /// </remarks>
    private void StartContentWatch(TrackedFile file, ContentSample[]? samples, bool refetched)
    {
        StopContentWatch(file);
        file.ContentRecheckRound = 0;
        file.ContentRecheckFailures = 0;
        _backlogContent.Remove(file);
        if (_contentRecheckDelays.Length == 0 || samples is not { Length: > 0 })
        {
            // 読み直さない設定、または見本が無い (採用しただけで転送していない、空のファイル)。
            return;
        }

        // 利用者の指示で取り直したものは、溜まっていた分でも必ず読み直す。
        if (file.IsBacklog && !refetched)
        {
            // 溜まっていた分のうち、これまでに取得した中で更新日時の新しい 10 件を覚えておく (読み直しが済んだ後も、基準として残す)。
            // それより古いものは対象にしない。新しいものが来たら、いちばん古いものを対象から外して入れ替える。
            if (_backlogContent.Count >= BacklogContentRechecks)
            {
                var oldest = _backlogContent.MinBy(f => f.LastWriteTimeUtc)!;
                if (file.LastWriteTimeUtc <= oldest.LastWriteTimeUtc)
                {
                    return;
                }

                _backlogContent.Remove(oldest);
                StopContentWatch(oldest, finished: true); // あえて外した (再開の後でも、やり直さない)
            }

            _backlogContent.Add(file);
        }

        file.ContentSamples = samples;
        file.NextContentRecheckAt = file.CompletedAt + _contentRecheckDelays[0];
        _contentWatch.Add(file);

        // 読み直しの対象にしたことを、履歴に残す (読み直しを終える前に停止・強制終了しても、再開の後でやり直すため。2026-11-27、codex2 r6 A4)。
        _store.NoteRecheckTarget(file.Name);

        // 読み直しが追いつかないほど速く取得が進んでいるときは、際限なく溜めない。リモートの更新日時が古いものから諦める。
        var limit = Math.Max(64, Math.Max(0, _options.ContentRecheckPerScan) * 32);
        if (_contentWatch.Count > limit)
        {
            StopContentWatch(_contentWatch.MinBy(f => f.LastWriteTimeUtc)!, finished: true); // あえて外した
            _contentRechecksDropped++;
        }
    }

    /// <summary>内容の読み直しの対象から外し、覚えていた見本を捨てる。</summary>
    /// <param name="file">対象のファイル。</param>
    /// <param name="finished">
    /// 読み直しを終えた (予定の回がすべて同じだった)、または、あえて対象から外したなら true。履歴に「終えた」と残し、再開の後でやり直さない。
    /// false (違いを見つけた・読めずにあきらめた・取り直しに入った・予定を組み直す) なら、何も書かない — 再開の後でやり直す側に倒す。
    /// </param>
    private void StopContentWatch(TrackedFile file, bool finished = false)
    {
        if (_contentWatch.Remove(file) && finished)
        {
            _store.NoteRecheckDone(file.Name);
        }

        file.NextContentRecheckAt = long.MaxValue;
        file.ContentSamples = null;
    }

    /// <summary>
    /// この実行で取得したファイルのうち、いま内容を読み直すものを選ぶ (走査の一覧を読み終えた後に呼ぶ)。
    /// </summary>
    /// <remarks>
    /// 1 回の走査では <see cref="WatchOptions.ContentRecheckPerScan"/> 件まで。期限の来たものがそれより多いときは、
    /// 期限を最も長く過ぎているものに枠の 1/4 (少なくとも 1 件) を割り、残りはリモートの更新日時が新しい順に選ぶ
    /// (新しいものほど、書いている途中を取得した見込みが高い。古い順の枠は、後回しが続いて永久に読み直されないのを防ぐ)。
    /// </remarks>
    public IReadOnlyList<ContentRecheckTicket> TakeContentRechecks()
    {
        var budget = Math.Max(0, _options.ContentRecheckPerScan);
        var now = _time.GetTimestamp();
        // 中を読むと続けて接続が切れるので間を空けているフォルダの下は、読み直さない (期限は過ぎたまま残し、フォルダを読めるようになってから選ぶ)。
        // 一覧を休んでも、内容を読みに行けば、また応答が返らずに接続が切れ、別の Run の転送まで巻き添えで打ち切られうる (codex2 m1。k4 の完成の確認と同じ)。
        var held = _heldFolders;
        lock (_gate)
        {
            if (budget == 0 || _contentWatch.Count == 0)
            {
                return [];
            }

            // 安定待ちを延ばすのは、1 回の読み直し (1 回の走査ぶん) につき 1 段まで。
            _stabilityExtendedInBatch = false;
            List<TrackedFile>? due = null;
            List<TrackedFile>? finished = null;
            foreach (var file in _contentWatch)
            {
                if (file.State != FileState.Completed || file.ContentSamples is null || file.ContentRecheckRound >= _contentRecheckDelays.Length)
                {
                    (finished ??= []).Add(file);
                }
                else if (file.NextContentRecheckAt <= now && !IsUnderAny(file.Name, held))
                {
                    (due ??= []).Add(file);
                }
            }

            if (finished is not null)
            {
                foreach (var file in finished)
                {
                    // 予定の回を終えたものだけ「終えた」と残す (取得済みでなくなった — 取り直しに入った、など — ものは残さない)。
                    StopContentWatch(file, finished: file.State == FileState.Completed && file.ContentRecheckRound >= _contentRecheckDelays.Length);
                }
            }

            if (due is null)
            {
                return [];
            }

            if (due.Count > budget)
            {
                var fair = Math.Max(1, budget / 4);
                due.Sort(static (a, b) => a.NextContentRecheckAt.CompareTo(b.NextContentRecheckAt));
                var rest = due.GetRange(fair, due.Count - fair);
                rest.Sort(static (a, b) => b.LastWriteTimeUtc.CompareTo(a.LastWriteTimeUtc));
                due.RemoveRange(fair, due.Count - fair);
                due.AddRange(rest.Take(budget - fair));
            }
            else
            {
                // 期限を最も長く過ぎているものから読む。読む側は、時間の予算を使い切ると残りを次の機会へ回すので、
                // 並びが決まっていないと、同じものばかりが後回しになりうる。
                due.Sort(static (a, b) => a.NextContentRecheckAt.CompareTo(b.NextContentRecheckAt));
            }

            return [.. due.Select(file => new ContentRecheckTicket(file, file.CompletionEpoch, file.ContentSamples!))];
        }
    }

    /// <summary>
    /// 取得した後の内容の読み直しのうち、予定の時刻を過ぎたのに、まだ確かめていない件数と、その中で最も古い遅れ。
    /// サーバーが遅くて読み直しが追いついていないことを、画面で分かるようにするためのもの。
    /// </summary>
    public (int Count, TimeSpan OldestDelay) GetContentRecheckBacklog()
    {
        var now = _time.GetTimestamp();
        lock (_gate)
        {
            var count = 0;
            var oldest = long.MaxValue;
            foreach (var file in _contentWatch)
            {
                if (file.State == FileState.Completed && file.ContentSamples is not null
                    && file.ContentRecheckRound < _contentRecheckDelays.Length && file.NextContentRecheckAt <= now)
                {
                    count++;
                    oldest = Math.Min(oldest, file.NextContentRecheckAt);
                }
            }

            return (count, count == 0 ? TimeSpan.Zero : _time.GetElapsedTime(oldest, now));
        }
    }

    /// <summary>
    /// 内容を読み直した結果を反映する。違っていたら、通常の「取得した後で変わった」と同じく知らせる (自動では取り直さない)。
    /// 問い合わせている間に取り直しが始まっていたら、この結果は古いので捨てる。
    /// </summary>
    /// <param name="ticket"><see cref="TakeContentRechecks"/> が返した引換券。</param>
    /// <param name="result">
    /// 見比べた結果。比べられなかったときは、変わったとは扱わず、その回を済んだことにもしない — 間隔を空けて (5 秒から倍々、
    /// 最大 60 秒) やり直す。続けて <see cref="ContentRecheckAttempts"/> 回比べられなかったら、そのファイルの読み直しをあきらめる。
    /// </param>
    public ObserveOutcome ApplyContentRecheck(ContentRecheckTicket ticket, ContentComparison result) =>
        ApplyContentRecheck(ticket, result, out _);

    /// <param name="ticket"><see cref="TakeContentRechecks"/> が返した引換券。</param>
    /// <param name="result">見比べた結果。</param>
    /// <param name="abandoned">比べられない回が続いたので、このファイルの読み直しをあきらめたら true (呼び出し側が記録する)。</param>
    public ObserveOutcome ApplyContentRecheck(ContentRecheckTicket ticket, ContentComparison result, out bool abandoned)
    {
        try
        {
            return ApplyContentRecheckCore(ticket, result, out abandoned);
        }
        finally
        {
            FlushNotes();
        }
    }

    private ObserveOutcome ApplyContentRecheckCore(ContentRecheckTicket ticket, ContentComparison result, out bool abandoned)
    {
        abandoned = false;
        var now = _time.GetTimestamp();
        lock (_gate)
        {
            var file = ticket.File;
            if (!_files.TryGetValue(file.Name, out var current)
                || !ReferenceEquals(current, file)
                || file.State != FileState.Completed
                || file.CompletionEpoch != ticket.CompletionEpoch
                || !_contentWatch.Contains(file))
            {
                return ObserveOutcome.None;
            }

            if (result == ContentComparison.Unavailable)
            {
                file.ContentRecheckFailures++;
                if (file.ContentRecheckFailures >= ContentRecheckAttempts)
                {
                    // 「終えた」とは残さない (読めなかっただけ。再開の後で、もう一度試す)。
                    StopContentWatch(file);
                    _contentRechecksAbandoned++;
                    abandoned = true;
                }
                else
                {
                    file.NextContentRecheckAt = now + ToTicks(TimeSpan.FromSeconds(Math.Min(60, 5 << (file.ContentRecheckFailures - 1))));
                }

                return ObserveOutcome.None;
            }

            file.ContentRecheckFailures = 0;
            file.ContentRecheckRound++;
            if (result == ContentComparison.Different)
            {
                // 違いを見つけた。変化を記録する (取得時の見本は、そこで「変わったと分かったときの見本」として取っておく)。
                // 読み直しを終える処理 (見本を手放す) より先に行う — 最後の回で見つけたときに、記録の前に見本を失わないため。
                var entry = new RemoteEntry(file.Name, file.RemoteSizeNow, file.RemoteLastWriteTimeUtcNow, RemoteEntryKind.File);
                if (NoteChangedAfterCompletion(file, entry, ChangeReason.Content))
                {
                    _contentChanged++;
                    _contentChangesDetected++;
                    ExtendStability(file);
                    return ObserveOutcome.ContentChangedAfterCompletion;
                }

                // 大きさか日時の変化として、既に知らせてある。
            }

            if (file.ContentRecheckRound < _contentRecheckDelays.Length)
            {
                file.NextContentRecheckAt = file.CompletedAt + _contentRecheckDelays[file.ContentRecheckRound];
            }
            else
            {
                // 予定の回がすべて済んだ。違いを見つけていれば (上で、大きさか日時の変化として既に知らせてあった場合も) 「終えた」とは残さない。
                StopContentWatch(file, finished: result != ContentComparison.Different);
            }

            return ObserveOutcome.None;
        }
    }


    /// <summary>
    /// 「大きさが確定して見えても書き込みが続いていることがあるサーバー」と分かったので、以後の安定待ちを 2 倍に延ばす
    /// (上限 <see cref="AutoStabilityLimit"/>。設定がそれより長ければ変えない。短くすることは無い)。
    /// </summary>
    /// <remarks>
    /// 延ばしすぎると、新しい画像の取得がその分だけ遅れる。そこで、延ばすのは「いまの安定待ち以上の長さで待ったのに、
    /// 途中だった」ファイルが見つかったときだけにする。いまより短い待ちで取得した分が後から何件見つかっても、それは既に
    /// 延ばした待ちで対策済みなので数えない (同じ時期に取得した数枚の検出だけで、上限まで延びてしまうのを防ぐ)。
    /// 1 回の読み直しで延ばすのは 1 段だけ。
    /// </remarks>
    private void ExtendStability(TrackedFile file)
    {
        if (!_options.AutoExtendStability || _stabilityExtendedInBatch || file.StabilityUsedTicks < _stabilityTicks)
        {
            return;
        }

        var doubled = Math.Max(_stabilityTicks * 2, ToTicks(TimeSpan.FromSeconds(1)));
        var extended = Math.Max(_stabilityTicks, Math.Min(doubled, ToTicks(AutoStabilityLimit)));
        if (extended > _stabilityTicks)
        {
            _stabilityTicks = extended;
            _stabilityExtensions++;
            _stabilityExtendedInBatch = true;
        }
    }

    /// <summary>
    /// 取得した後でリモートが変わっていたファイルを、取り直しの対象にする (利用者の指示による)。
    /// ふつうのファイルと同じ完成判定を通ってから転送され、確定のときに古いローカルファイルは退避される。
    /// </summary>
    /// <returns>取り直しの対象にした件数。</returns>
    public int RequestRefetch(IEnumerable<string> names)
    {
        try
        {
            return RequestRefetchCore(names);
        }
        finally
        {
            FlushNotes();
        }
    }

    private int RequestRefetchCore(IEnumerable<string> names)
    {
        // 1. 受け付ける名前を選ぶ (取得の状態のロックの中)。
        var accepted = new List<string>();
        lock (_gate)
        {
            foreach (var name in names)
            {
                if (!IsRefetchable(name, out var file))
                {
                    continue;
                }

                if (_unrecordedChanges.Contains(file)
                    && !_store.RecordChanged(file.Name, file.SizeAtDownload, file.LastWriteTimeUtcAtDownload, file.ChangeReason == ChangeReason.Content, file.RemoteSizeNow, file.RemoteLastWriteTimeUtcNow))
                {
                    // 「変わった」と履歴に書けないまま。利用者の指示でも、取り直しは保留する — 履歴に書けない保存先へ新しい版を置くと、
                    // 次の起動で、その版の由来が分からなくなる。保存先の問題 (空き・権限) が直れば、取り直せる。確認待ちにも触れない。
                    continue;
                }

                if (_unrecordedSames.Contains(file))
                {
                    // 全量が手元の版と同じだと確かめたが、そのこと (S) を履歴に書けないまま。利用者の指示でも、取り直さない
                    // (取り直すと、書けていない古い S が後で書かれ、その後の変化の記録を打ち消す)。書けるまで、走査のたびに書き直す。
                    continue;
                }

                _unrecordedChanges.Remove(file);
                accepted.Add(name);
            }
        }

        // 2. 受け付けた名前の、利用者の確認待ち (入れ替えから手を引いた・入れ替えの途中の跡があった) を片付ける。保存先のファイルを動かすので、
        // 取得の状態のロックの外で行う (保存先が遅いと、走査・取り出し・集計がまとめて止まるため)。片付けられなかった名前は、確認待ちのまま残し、取り直さない。
        var wasHeld = accepted.Where(name => _store.HeldNote(name) is not null).ToHashSet(StringComparer.Ordinal);
        var stillHeld = accepted.Where(name => wasHeld.Contains(name) && !_store.ReleaseHeld(name)).ToHashSet(StringComparer.Ordinal);

        // 3. 取り直しを始める (取得の状態のロックの中で、もう一度確かめる)。
        var now = _time.GetTimestamp();
        var count = 0;
        lock (_gate)
        {
            const string cannot = "確認待ちを片付けられないので (保存先のファイルを動かせない・訂正の一覧に書けない)、取り直していません。保存先を見てから、もう一度 [取り直す] を押してください。";
            foreach (var name in accepted)
            {
                if (!IsRefetchable(name, out var file))
                {
                    // 片付けの間に、状態が変わった (走査・停止など)。
                    if (stillHeld.Contains(name) || wasHeld.Contains(name))
                    {
                        (_refetchHeldNotes ??= []).Add((name, stillHeld.Contains(name) ? cannot
                            : "確認待ちを外しましたが、取り直しを始めていません。もう一度 [取り直す] を押してください。"));
                    }

                    continue;
                }

                if (stillHeld.Contains(name))
                {
                    // 要確認の一覧にも、片付けられなかったことを出す (確認待ちの文と場所は、保存先の側の行として別に出る)。
                    (_refetchHeldNotes ??= []).Add((name, cannot));
                    file.ChangeNote = cannot;
                    continue;
                }

                if (_store.HeldNote(name) is not null)
                {
                    // 片付けた後、または集めた後に、新しく確認待ちになった (自動の取り直しが、ちょうど手を引いた、など)。候補を残したまま取り直さない。
                    (_refetchHeldNotes ??= []).Add((name, "確認待ちになったので、取り直しを始めていません。保存先を見てから、もう一度 [取り直す] を押してください。"));
                    continue;
                }

                if (_unrecordedSames.Contains(file) || _unrecordedChanges.Contains(file))
                {
                    // 片付けの間に、「同じ」または「変わった」を履歴に書けなくなった (自動の取り直しが、ちょうど終わった、など)。受付のときと同じく見送る。
                    if (wasHeld.Contains(name))
                    {
                        (_refetchHeldNotes ??= []).Add((name, "確認待ちを外しましたが、取り直しを始めていません。もう一度 [取り直す] を押してください。"));
                    }

                    continue;
                }

                // 利用者の指示した取り直しを「サーバー側の版が小さい」と保留してあったものを、もう一度指示された。理由を承知のうえの指示とみなす。
                // 自動の取り直しの保留は、そうみなさない (画面は「今回は置き換えずに保留します」と知らせている。この指示でも、小さければ保留する)。
                // 承認は、保留したときの版にだけ効く (その後でサーバー側が変わっていれば、この指示でも、小さければ保留する)。
                var allowSmaller = file.RefetchHeldSmaller && file.RefetchSmallerByRequest
                    && file.RemoteSizeNow == file.SmallerHeldSize && file.RemoteLastWriteTimeUtcNow == file.SmallerHeldTimeUtc;
                BeginRefetch(file, now, auto: false);
                file.RefetchAllowSmaller = allowSmaller;
                count++;
            }
        }

        return count;
    }

    /// <summary>利用者の指示で取り直せる状態か (追跡していて、取得済みで、「取得後に変わった」にある)。_gate を握って呼ぶ。</summary>
    private bool IsRefetchable(string name, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out TrackedFile? file) =>
        _files.TryGetValue(name, out file) && file.State == FileState.Completed && _changed.Contains(file);

    /// <summary>
    /// 「取得した後で変わった」と分かったファイルを、取り直しの経路へ入れる (安定待ちからやり直し → 転送 → 検証 → 置き換え)。
    /// 手動 (利用者の指示) と自動で共通。
    /// </summary>
    private void BeginRefetch(TrackedFile file, long now, bool auto)
    {
        _unpublished.Remove(file);
        _changed.Remove(file);
        _autoRefetchPending.Remove(file);
        _changedAfterCompletion--;
        if (file.ChangeReason == ChangeReason.Content)
        {
            _contentChanged--;
        }

        if (auto)
        {
            // 回数と量の歯止めには、ここでは数えない。実際に転送を始めたときに数える (NoteAutoRefetchTransfer) —
            // 書き終わるのを待つうちに取りやめたもの (サーバー側が小さくなった・元に戻った) は、何も取得していないので。
            _autoRefetchStarted++;
        }

        // 利用者が指示した取り直しも、自動のものと同じ完成の確認 (長い待ち・内容の見本 2 回・小さい版の保留) を通す。
        // 違うのは、回数と量の歯止めに数えないことだけ。進行中の集まりには、どちらも入れる (見本を読む対象を、ここから選ぶ)。
        _autoRefetchActive.Add(file);
        file.RefetchAllowSmaller = false;

        if (!auto)
        {
            file.RefetchProbeRounds = 0;
        }

        file.AutoRefetchCounted = false;
        file.RefetchDetectedByContent = file.ChangeReason == ChangeReason.Content;
        SetGivenUp(file, false);
        file.RefetchHeldSmaller = false;
        file.RefetchSmallerByRequest = false;
        file.ChangeNote = null;
        ResetRefetchProbe(file);
        file.ChangeReason = ChangeReason.Attributes;
        file.ChangeAfterCompletionReported = false;
        file.IsRefetch = true;
        file.IsAutoRefetch = auto;
        file.Attempts = 0;
        file.Size = file.RemoteSizeNow;
        file.LastWriteTimeUtc = file.RemoteLastWriteTimeUtcNow;
        file.SignatureSince = now;
        file.LastObservedAt = now;
        file.NextCheckAt = now + _stabilityTicks;
        file.WaitRounds = 0;
        file.ObservationSeq++;
        SetState(file, FileState.Stabilizing);
    }

    /// <summary>
    /// 取り直しで「書き終わった」と確かめたときに、最後に使った内容の見本 (先頭・中央・末尾)。転送の側が、転送を始めるときに受け取る。
    /// </summary>
    /// <remarks>
    /// 完成を確かめてから転送するまでには、転送待ちの時間がある。その間にリンクの先が切り替わったり、大きさも更新日時も同じまま
    /// 書き込みが再開したりすると、確かめたのとは別の内容を受け取る。転送の側は、受け取った内容から同じ 3 か所の見本を作っているので、
    /// これと見比べれば、追加の通信なしで食い違いに気付ける。
    /// 見本を使って完成を確かめていない転送 (ふつうの新しい画像) では null — そのときは、見比べない。
    /// </remarks>
    public ContentSample[]? GetVerifiedRefetchSamples(TrackedFile file)
    {
        lock (_gate)
        {
            return Owns(file) && file.IsRefetch && file.RefetchContentStable ? file.RefetchBaseline : null;
        }
    }

    /// <summary>
    /// 自動の取り直しの転送を、実際に始める (転送の側が、サーバーから読み始める直前に呼ぶ)。
    /// 同じ名前の回数 (上限 <see cref="AutoRefetchLimit"/>) と、量の歯止め (一定時間の累計・取得済みに対する割合) は、ここで数える。
    /// 1 回の取り直しにつき 1 回だけ (転送の失敗による再試行や、転送中に変わってやり直した分は、数え直さない)。
    /// </summary>
    public void NoteAutoRefetchTransfer(TrackedFile file)
    {
        var now = _time.GetTimestamp();
        int count;
        lock (_gate)
        {
            if (!Owns(file) || !file.IsRefetch || !file.IsAutoRefetch || file.AutoRefetchCounted)
            {
                return;
            }

            file.AutoRefetchCounted = true;
            count = SetAutoRefetchCount(file.Name, AutoRefetchCountOf(file.Name, now) + 1, now);
            _autoRefetchStartTimes.Enqueue(now);
        }

        // 履歴への書き込みは、取得の状態のロックの外で行う (保存先が遅いと、走査・取り出し・集計がまとめて止まるため)。
        // 回数は、上のロックの中でメモリに反映してある。履歴の行は再起動のときの数え直しにだけ使うので、名前ごとの順序が保てれば足りる
        // (同じ名前の回数を数えるのは、この 1 件の転送だけ)。
        _store.NoteAutoRefetchCount(file.Name, count, _time.GetUtcNow().UtcDateTime);
    }

    /// <summary>変わったと分かったファイルを、自動の取り直しの予定に入れる (上限に達していたら、自動ではやめたものとして残す)。</summary>
    private void ScheduleAutoRefetch(TrackedFile file)
    {
        if (_store.HeldNote(file.Name) is { } held)
        {
            // 利用者の確認待ち (入れ替えから手を引いた・入れ替えの途中の跡がある)。片付けられるまで、自動では取り直さない
            // (二重の取り直しを起こさない)。要確認に理由を出し、[取り直す] を待つ。
            if (file.ChangeNote != held)
            {
                file.ChangeNote = held;
                (_refetchHeldNotes ??= []).Add((file.Name, held));
            }

            return;
        }

        if (!_options.AutoRefetchChanged || _autoRefetchSuspended)
        {
            return;
        }

        if (_store.AliasWriting is { } alias)
        {
            // 接続先の書き方が持ち主の記録と違い、ホスト鍵の一致で同じ取得元と判定した実行。同じイメージから複製した別のサーバーでも
            // ホスト鍵は同じになりうるので、同名の画像の変化を「取得後にサーバー側で変わった」と決めて、手元の画像を置き換えない。
            // 要確認に残し、利用者が同じサーバーと確かめてから取り直す (手動の取り直しは、そのまま使える)。
            var note = $"接続先の書き方が、この保存先を前に使ったときと違うので、自動では置き換えません (前: {alias.Before} / 今: {alias.Now})。"
                + "同じサーバーであることを確かめてから、[取り直す] を押してください。";
            if (file.ChangeNote != note)
            {
                file.ChangeNote = note;
                (_refetchHeldNotes ??= []).Add((file.Name, note));
            }

            return;
        }

        var done = AutoRefetchCountOf(file.Name, _time.GetTimestamp());
        if (done >= AutoRefetchLimit)
        {
            if (!file.AutoRefetchGivenUp)
            {
                SetGivenUp(file, true);
                file.ChangeNote = $"自動で {AutoRefetchLimit} 回取り直した後も、サーバー側で変わり続けています。自動の取り直しをやめました (手動では取り直せます)。";
                (_autoRefetchGivenUpNames ??= []).Add(file.Name);
            }

            return;
        }

        file.AutoRefetchAt = _time.GetTimestamp() + ToTicks(AutoRefetchDelays[Math.Min(done, AutoRefetchDelays.Length - 1)]);
        _autoRefetchPending.Add(file);
    }

    /// <summary>「自動の取り直しをやめた」の印と件数を、そろえて変える。</summary>
    private void SetGivenUp(TrackedFile file, bool givenUp)
    {
        if (file.AutoRefetchGivenUp != givenUp)
        {
            file.AutoRefetchGivenUp = givenUp;
            _autoRefetchGivenUp += givenUp ? 1 : -1;
        }
    }

    /// <summary>
    /// 取り直しの途中 (安定待ち・転送待ち・再試行待ち) のファイルを、取り直さずに「取得済み (サーバー側は変わったまま)」へ戻す。
    /// 手元の版はそのまま残る。理由を一覧に添え、利用者の確認に回す。
    /// </summary>
    private void CancelRefetch(TrackedFile file, string note, bool givenUp, bool heldSmaller, bool report = true)
    {
        var byRequest = !file.IsAutoRefetch;
        LeaveRefetch(file);
        file.ChangeNote = note;
        file.RefetchHeldSmaller = heldSmaller;
        file.RefetchSmallerByRequest = heldSmaller && byRequest;
        file.SmallerHeldSize = file.RemoteSizeNow;
        file.SmallerHeldTimeUtc = file.RemoteLastWriteTimeUtcNow;
        SetGivenUp(file, givenUp);
        if (report)
        {
            (_refetchHeldNotes ??= []).Add((file.Name, note));
        }
    }

    /// <summary>
    /// 取り直しの途中のファイルを、手元の版のまま「取得済み (サーバー側は変わったまま)」の状態へ戻す (理由や印は、呼び出し側が付ける)。
    /// </summary>
    private void LeaveRefetch(TrackedFile file)
    {
        if (file.State == FileState.Queued)
        {
            RemoveFromQueue(file);
            file.QueueToken++;
        }
        else if (file.State == FileState.RetryWait)
        {
            _retrying.Remove(file);
        }

        SetWaitingForSize(file, false);
        var remoteSize = file.Size;
        var remoteTime = file.LastWriteTimeUtc;

        // 未取得の合計から引くのは、いま待っていた (サーバー側の) 大きさ。状態を戻してから、手元の版の大きさと日時へ戻す。
        SetState(file, FileState.Completed);
        file.Size = file.SizeAtDownload;
        file.LastWriteTimeUtc = file.LastWriteTimeUtcAtDownload;
        file.RemoteSizeNow = remoteSize;
        file.RemoteLastWriteTimeUtcNow = remoteTime;
        file.IsRefetch = false;
        file.IsAutoRefetch = false;
        _autoRefetchActive.Remove(file);
        ResetRefetchProbe(file);
        file.ChangeAfterCompletionReported = true;
        if (_changed.Add(file))
        {
            _changedAfterCompletion++;
            if (file.RefetchDetectedByContent)
            {
                // きっかけが内容の変化だったことを、一覧と件数に戻す (取り直しに入るときに外してあった)。
                file.ChangeReason = ChangeReason.Content;
                _contentChanged++;
            }
        }
    }

    /// <summary>
    /// 「サーバー側の版が小さいので置き換えなかった」ファイルについて、サーバー側が手元の版以上の大きさになったら、
    /// また自動の取り直しの対象にする (同じ名前で作り直している途中だったものが、書き終わった)。
    /// </summary>
    private void ResumeHeldRefetch(TrackedFile file, long remoteSize)
    {
        if (file.RefetchHeldSmaller && remoteSize > 0 && remoteSize >= file.Size && _changed.Contains(file))
        {
            file.RefetchHeldSmaller = false;
            file.RefetchSmallerByRequest = false;
            file.ChangeNote = null;
            ScheduleAutoRefetch(file);
        }
    }

    /// <summary>
    /// 自動の取り直しで安定待ちにあるもののうち、いまサーバー側の内容の見本を読むものを選ぶ (走査のたびに呼ぶ)。
    /// 待ちの始めの 1 回目と、待ちが済んだ後の 2 回目。2 回目が 1 回目と同じなら、完成とみなして転送待ちへ進める。
    /// </summary>
    public IReadOnlyList<RefetchProbeTicket> TakeRefetchProbes()
    {
        var now = _time.GetTimestamp();
        // 中を読むと続けて接続が切れるので間を空けているフォルダの下は、見本を読まない (読めるようになってから選ぶ。待ちはそのまま)。
        // 読みに行けば、また応答が返らずに接続が切れ、別の Run の転送まで巻き添えで打ち切られうる (codex2 m2。内容の読み直しと同じ)。
        var held = _heldFolders;
        lock (_gate)
        {
            if (_autoRefetchActive.Count == 0)
            {
                return [];
            }

            List<TrackedFile>? due = null;
            foreach (var file in _autoRefetchActive)
            {
                if (file.State != FileState.Stabilizing || !file.IsRefetch || file.RefetchContentStable
                    || file.Size <= 0 || (file.Size < file.SizeAtDownload && !file.RefetchAllowSmaller)
                    || IsUnderAny(file.Name, held))
                {
                    continue;
                }

                if (file.RefetchBaseline is not null)
                {
                    var required = RequiredStability(file);
                    if (now - file.RefetchBaselineAt < required || now - file.SignatureSince < required)
                    {
                        continue;
                    }
                }

                (due ??= []).Add(file);
            }

            if (due is null)
            {
                return [];
            }

            // 件数に上限があるので、最後に読んでから最も長いもの (まだ読んでいないものが先) から選ぶ。
            // 集まりの先頭から選ぶと、走査が遅くて毎回同じものの期限が来るとき (書き込みが続いて、見本が変わり続ける) に、
            // 後ろのものへ順番が回らない。読む側が時間の予算で後回しにしたものも、読んでいないので、次に先に選ばれる。
            if (due.Count > RefetchProbesPerScan)
            {
                due.Sort(static (a, b) => a.RefetchProbedAt.CompareTo(b.RefetchProbedAt));
                due.RemoveRange(RefetchProbesPerScan, due.Count - RefetchProbesPerScan);
            }

            return [.. due.Select(file => new RefetchProbeTicket(file, file.Size, file.LastWriteTimeUtc, file.RefetchBaseline))];
        }
    }

    /// <summary>
    /// 自動の取り直しのために読んだ、サーバー側の内容の見本を反映する。
    /// </summary>
    /// <param name="ticket"><see cref="TakeRefetchProbes"/> が返した引換券。</param>
    /// <param name="samples">読んだ見本。読めなかったら null (続けて読めなければ、自動の取り直しをやめて利用者の確認に回す)。</param>
    public ObserveOutcome ApplyRefetchProbe(RefetchProbeTicket ticket, ContentSample[]? samples)
    {
        try
        {
            return ApplyRefetchProbeCore(ticket, samples);
        }
        finally
        {
            FlushNotes();
        }
    }

    private ObserveOutcome ApplyRefetchProbeCore(RefetchProbeTicket ticket, ContentSample[]? samples)
    {
        var now = _time.GetTimestamp();
        lock (_gate)
        {
            var file = ticket.File;
            if (!_files.TryGetValue(file.Name, out var current) || !ReferenceEquals(current, file)
                || file.State != FileState.Stabilizing || !file.IsRefetch
                || file.Size != ticket.Size || file.LastWriteTimeUtc != ticket.LastWriteTimeUtc
                || !ReferenceEquals(file.RefetchBaseline, ticket.Baseline))
            {
                // 読んでいる間に、大きさや日時が変わった・取り直しをやめた。この結果は古いので捨てる。
                return ObserveOutcome.None;
            }

            file.RefetchProbedAt = now;
            if (samples is null)
            {
                if (++file.RefetchProbeFailures >= RefetchProbeAttempts)
                {
                    // 続けて読めない。この回の取り直しは見送り、手元の版のままにする (確かめられないものは、置き換えない)。
                    // 自動の取り直しが働いているなら、間隔を空けて、もう一度確かめる。知らせるのは、最初に見送ったときだけ。
                    // 利用者が指示した取り直しでは、確かめ直しの予定は入れない (もう一度指示してもらう)。
                    var manual = !file.IsAutoRefetch;
                    var retry = !manual && _options.AutoRefetchChanged && !_autoRefetchSuspended;
                    var delay = RefetchProbeRetryDelays[Math.Min(file.RefetchProbeRounds, RefetchProbeRetryDelays.Length - 1)];
                    var first = file.RefetchProbeRounds++ == 0;
                    var note = manual
                        ? "サーバー側の内容を読めないため、書き終わったことを確かめられません。確かめられないので、置き換えていません (もう一度、取り直しを指示できます)。"
                        : "サーバー側の内容を読めないため、書き終わったことを確かめられません。確かめられるまで、自動では置き換えません ("
                            + (retry ? $"約 {delay.TotalMinutes:0} 分後に、もう一度確かめます。" : string.Empty)
                            + "手動では取り直せます)。";
                    CancelRefetch(file, note, givenUp: !manual && !retry, heldSmaller: false, report: first || !retry);
                    if (retry)
                    {
                        file.AutoRefetchAt = now + ToTicks(delay);
                        _autoRefetchPending.Add(file);
                    }
                }

                return ObserveOutcome.None;
            }

            file.RefetchProbeFailures = 0;
            file.RefetchProbeRounds = 0;
            if (IsRefetchOfDownloadedAttributes(file) && file.SamplesAtChange is { } downloaded && !downloaded.AsSpan().SequenceEqual(samples))
            {
                // サーバー側が、手元の版を取得したときの大きさと更新日時に戻っているが、内容の見本は違う。内容の変化として、取り直しを続ける。
                // (見本が同じでも、ここでは取り消さない。見本は 3 か所だけなので、同じでも内容が同じとは言い切れない。
                //  いったん「変わった」と記録したものは、全量を取得して SHA-256 が同じと確かめるまで、解決にしない。)
                file.RefetchDetectedByContent = true;
            }

            if (ticket.Baseline is null || !ticket.Baseline.AsSpan().SequenceEqual(samples))
            {
                // 1 回目、または前と違っていた (まだ書いている)。ここから待ちをやり直す。
                file.RefetchBaseline = samples;
                file.RefetchBaselineAt = now;
                return ObserveOutcome.None;
            }

            file.RefetchContentStable = true;
            return JudgeStable(file, now);
        }
    }

    /// <summary>
    /// 自動の取り直しの予定のうち、時刻の来たものを取り直しの経路へ入れる (走査のたびに、変化の検出が済んだ後で呼ぶ)。
    /// </summary>
    /// <remarks>
    /// 取り直しが多すぎるときは、自動の取り直しを止める (この監視の間)。全件を取り直すと、退避した古い版で保存先が膨らむため。
    /// <list type="bullet">
    /// <item>一度に <see cref="AutoRefetchStormLimit"/> 件を超える予定が溜まっていた (どれも始めない)。</item>
    /// <item><see cref="AutoRefetchWindow"/> の間に始めた取り直しが <see cref="AutoRefetchWindowLimit"/> 件を超える。</item>
    /// <item>自動で取り直した名前が <see cref="AutoRefetchShareMinimum"/> 件を超え、かつ取得済みの件数の
    /// <see cref="AutoRefetchShareLimit"/> を超える。</item>
    /// </list>
    /// 止めた分は「取得後に変わったもの」の一覧に残り、利用者の指示で取り直せる。既に始めていた分は、最後まで行う。
    /// </remarks>
    public AutoRefetchBatch StartDueAutoRefetches()
    {
        try
        {
            return StartDueAutoRefetchesCore();
        }
        finally
        {
            FlushNotes();
        }
    }

    private AutoRefetchBatch StartDueAutoRefetchesCore()
    {
        var now = _time.GetTimestamp();
        lock (_gate)
        {
            IReadOnlyList<string> givenUp = _autoRefetchGivenUpNames ?? (IReadOnlyList<string>)[];
            _autoRefetchGivenUpNames = null;
            IReadOnlyList<(string Name, string Note)> held = _refetchHeldNotes ?? (IReadOnlyList<(string Name, string Note)>)[];
            _refetchHeldNotes = null;
            IReadOnlyList<string> reverted = _refetchReverted ?? (IReadOnlyList<string>)[];
            _refetchReverted = null;
            RetryUnrecordedChanges();
            RetryUnrecordedSames();
            if (_autoRefetchPending.Count == 0)
            {
                return new AutoRefetchBatch([], givenUp, 0) { Held = held, Reverted = reverted };
            }

            if (_autoRefetchPending.Count > AutoRefetchStormLimit)
            {
                var reason = $"取得済みのファイル {_autoRefetchPending.Count:N0} 件が、一度に「サーバー側で変わった」と判定されました (サーバー側での日時の付け替えや、フォルダの入れ替えが疑われます)";
                return new AutoRefetchBatch([], givenUp, SuspendAutoRefetch(reason)) { Held = held, Reverted = reverted, SuspendReason = reason };
            }

            List<string>? started = null;
            foreach (var file in _autoRefetchPending.ToArray())
            {
                if (file.State != FileState.Completed || !_changed.Contains(file)
                    || !_files.TryGetValue(file.Name, out var current) || !ReferenceEquals(current, file))
                {
                    // 利用者が先に取り直しを指示した、追跡をやめた、など。予定から外すだけ。
                    _autoRefetchPending.Remove(file);
                }
                else if (file.AutoRefetchAt <= now)
                {
                    if (AutoRefetchBrake(file, now) is { } reason)
                    {
                        // これ以上は始めない (ここまでに始めた分は、そのまま続ける)。
                        return new AutoRefetchBatch(started ?? (IReadOnlyList<string>)[], givenUp, SuspendAutoRefetch(reason)) { Held = held, Reverted = reverted, SuspendReason = reason };
                    }

                    BeginRefetch(file, now, auto: true);
                    (started ??= []).Add(file.Name);
                }
            }

            return new AutoRefetchBatch(started ?? (IReadOnlyList<string>)[], givenUp, 0) { Held = held, Reverted = reverted };
        }
    }

    /// <summary>履歴に書けなかった「変わった」の記録を、もう一度書いてみる。書けたら、保留していた自動の取り直しの予定に入れる。</summary>
    private void RetryUnrecordedChanges()
    {
        if (_unrecordedChanges.Count == 0)
        {
            return;
        }

        foreach (var file in _unrecordedChanges.ToArray())
        {
            if (!_changed.Contains(file) || !_files.TryGetValue(file.Name, out var current) || !ReferenceEquals(current, file))
            {
                // 利用者が取り直しを指示した、追跡をやめた、など。
                _unrecordedChanges.Remove(file);
            }
            else if (_store.RecordChanged(file.Name, file.SizeAtDownload, file.LastWriteTimeUtcAtDownload, file.ChangeReason == ChangeReason.Content, file.RemoteSizeNow, file.RemoteLastWriteTimeUtcNow))
            {
                _unrecordedChanges.Remove(file);
                file.ChangeNote = null;
                ScheduleAutoRefetch(file);
            }
        }
    }

    /// <summary>自動の取り直しを止める (この監視の間)。予定は捨てる — 変わったファイルは一覧に残り、手動で取り直せる。</summary>
    /// <returns>始めずに残した件数。</returns>
    private int SuspendAutoRefetch(string reason)
    {
        var count = _autoRefetchPending.Count;
        _autoRefetchPending.Clear();
        _autoRefetchSuspended = true;
        _autoRefetchSuspendReason = reason;
        return count;
    }

    /// <summary>
    /// このファイルの自動の取り直しを始めると、量の歯止め (一定時間の累計・取得済みに対する割合) を超えるなら、その理由。超えなければ null。
    /// </summary>
    private string? AutoRefetchBrake(TrackedFile file, long now)
    {
        var window = ToTicks(AutoRefetchWindow);
        while (_autoRefetchStartTimes.TryPeek(out var at) && now - at >= window)
        {
            _autoRefetchStartTimes.Dequeue();
        }

        // 数えるのは、実際に転送を始めた分と、いま進行中でこれから転送する見込みの分 (まだ数えていないもの)。
        // 進行中のまま取りやめたもの (サーバー側が小さくなった・元に戻った) は、進行中から外れるので、数に残らない。
        var inFlight = 0;
        var inFlightNewNames = 0;
        foreach (var active in _autoRefetchActive)
        {
            if (active.IsAutoRefetch && !active.AutoRefetchCounted && IsPending(active.State))
            {
                inFlight++;
                if (!_autoRefetchCounts.ContainsKey(active.Name))
                {
                    inFlightNewNames++;
                }
            }
        }

        if (_autoRefetchStartTimes.Count + inFlight >= AutoRefetchWindowLimit)
        {
            return $"この {AutoRefetchWindow.TotalMinutes:0} 分間に自動で取り直した (取り直しを進めている) ファイルが、{AutoRefetchWindowLimit} 件を超えます (書き込みの途中を取得したにしては、多すぎます)";
        }

        if (_autoRefetchCounts.Count + inFlightNewNames >= AutoRefetchShareMinimum)
        {
            // 長くたって忘れてよい分を、先に除く。
            var memory = ToTicks(AutoRefetchCountMemory);
            foreach (var (name, last) in _autoRefetchLastAt.ToArray())
            {
                if (now - last >= memory)
                {
                    _autoRefetchCounts.Remove(name);
                    _autoRefetchLastAt.Remove(name);
                }
            }

            // 取り直しの途中のものも、取得済みのうちに数える (取り直すのは、取得済みのファイルだけ)。
            var names = _autoRefetchCounts.Count + inFlightNewNames + (_autoRefetchCounts.ContainsKey(file.Name) ? 0 : 1);
            var completed = _counts[(int)FileState.Completed] + _autoRefetchActive.Count;
            if (names > AutoRefetchShareMinimum && names > completed * AutoRefetchShareLimit)
            {
                return $"自動で取り直したファイルが {names - 1:N0} 件になり、取得済み {completed:N0} 件の {AutoRefetchShareLimit * 10:0} 割を超えます (完成の判定がこのサーバーに合っていないか、サーバー側で多くのファイルが書き換えられています)";
            }
        }

        return null;
    }

    /// <summary>
    /// 自動の取り直しを転送するときに、設定の最小空き容量に上乗せして残す余裕 (新しい画像のための分)。
    /// いつもの大きさ (分からなければ、直近に完成したものの最大) の <see cref="AutoRefetchHeadroomFiles"/> 枚ぶんか、
    /// <see cref="AutoRefetchHeadroomBytes"/> の大きい方。
    /// </summary>
    public long AutoRefetchHeadroom()
    {
        lock (_gate)
        {
            var basis = 0L;
            foreach (var h in _sizesByExtension.Values)
            {
                basis = Math.Max(basis, Math.Max(h.Usual, h.Recent.Count > 0 ? h.Recent.Max() : 0));
            }
            return Math.Max(AutoRefetchHeadroomFiles * Math.Max(0, basis), AutoRefetchHeadroomBytes);
        }
    }

    /// <summary>
    /// 空きが少ないので、自動の取り直しの転送を保留する (取り出したファイルは転送待ちへ戻す)。新しい画像の取得は止めない。
    /// 以後は <see cref="AutoRefetchSpaceRetry"/> おきに 1 件だけ取り出させて、空きが戻ったかを確かめる。
    /// </summary>
    /// <returns>保留を始めたところなら true (既に保留していたなら false)。</returns>
    public bool HoldAutoRefetchesForSpace(TrackedFile file)
    {
        var now = _time.GetTimestamp();
        lock (_gate)
        {
            if (Owns(file))
            {
                Enqueue(file, now);
            }

            var started = !_refetchSpaceHeld;
            _refetchSpaceHeld = true;
            _refetchSpaceRetryAt = now + ToTicks(AutoRefetchSpaceRetry);
            return started;
        }
    }

    /// <summary>空きが戻った。自動の取り直しの保留を解く。</summary>
    /// <returns>保留していたなら true。</returns>
    public bool ReleaseAutoRefetchSpaceHold()
    {
        lock (_gate)
        {
            var held = _refetchSpaceHeld;
            _refetchSpaceHeld = false;
            return held;
        }
    }

    /// <summary>「取得後に変わった」と分かったファイルについて、取得時の内容の見本を持っているか (試験用)。</summary>
    internal bool HoldsSamplesAtChange(string name)
    {
        lock (_gate)
        {
            return _files.TryGetValue(name, out var file) && file.SamplesAtChange is not null;
        }
    }

    /// <summary>
    /// 自動では置き換えず、利用者の確認が要るもの (上限まで取り直しても変わり続ける、サーバー側の版の方が小さい、内容を読めない)。
    /// 画面の知らせ用に、名前と理由を返す。
    /// </summary>
    public IReadOnlyList<(string Name, string Note)> GetRefetchAttention(int max = 20)
    {
        lock (_gate)
        {
            return [.. _changed
                .Where(f => f.ChangeNote is not null)
                .OrderBy(f => f.Name, StringComparer.Ordinal)
                .Take(max)
                .Select(f => (f.Name, f.ChangeNote!))];
        }
    }

    /// <summary>初めて見たファイルを、保存先との関係を調べたうえで受け入れる。</summary>
    private ObserveOutcome Admit(TrackedFile file, in RemoteEntry entry)
    {
        if (_store.ValidateName(file.Name) is { } invalid)
        {
            return Attention(file, "安全なローカル名にできません: " + invalid, isNew: true);
        }

        if (_store.HeldNote(file.Name) is not null)
        {
            // 利用者の確認待ち (前回、入れ替えから手を引いた・入れ替えの途中で終了した)。保存先の中身は確かめず、何も動かさない。
            // 手元の版のまま「取得後に変わった」として要確認に出し、[取り直す] で 1 回だけ試す (自動では取り直さない)。
            var mine = _store.TryGetCompleted(file.Name, out var kept) ? kept : _store.GetLocalVersion(file.Name);
            file.Size = mine.Size;
            file.LastWriteTimeUtc = mine.LastWriteTimeUtc;
            SetState(file, FileState.Completed, isNew: true);
            NoteChangedAfterCompletion(file, entry);
            if (_store.HasHeldCandidate(file.Name))
            {
                // 新しい版は pending にあり、保存先にあるのは古い版。
                _unpublished.Add(file);
            }

            return ObserveOutcome.ChangedAfterCompletion;
        }

        switch (_store.Classify(file.Name, entry.Size, entry.LastWriteTimeUtc))
        {
            case ExistingLocalFile.CompletedByHistory:
                _store.TryGetCompleted(file.Name, out var record);
                file.Size = record.Size;
                file.LastWriteTimeUtc = record.LastWriteTimeUtc;
                SetState(file, FileState.Completed, isNew: true);
                StartLinkWatch(file, _time.GetTimestamp(), fresh: false, _store.GetCompletedUtc(file.Name));
                NoteLatest(file, _store.GetFinalPath(file.Name));

                // 「いつもの大きさ」は、ここ (サーバーの一覧で見つけた順) では覚えない。起動のときに、履歴の取得の順で覚え直してある
                // (一覧の順は取得の順と違いうる。コンストラクタを参照)。
                if (entry.Size != record.Size || entry.LastWriteTimeUtc != record.LastWriteTimeUtc)
                {
                    NoteChangedAfterCompletion(file, entry);
                    return ObserveOutcome.ChangedAfterCompletion;
                }

                if (_store.TakeRecheckOnStart(file.Name) is { } keptSamples)
                {
                    // 前の実行で、取得した後の内容の読み直しが済む前に止まった (かもしれない)。読み直しを、最初からやり直す。
                    // 予定は、再開したいまから数える — 止まっていた時間を「変わっていなかった時間」に数えない。
                    file.CompletedAt = _time.GetTimestamp();
                    StartContentWatch(file, keptSamples, refetched: true);
                }

                if (_store.TryGetUnresolvedChange(file.Name, out var unresolved))
                {
                    // 前の実行で「取得後に変わった」と分かり、まだ解決していない (取り直す前に停止した、取り直しが済んでいない)。
                    // いまのサーバー側の大きさと日時が履歴と同じでも、取得済みには戻さない — 変わったものとして、取り直しの対象にする
                    // (利用者の確認待ちの名前は、自動では取り直さない。ScheduleAutoRefetch)。
                    var contentOnly = unresolved.ContentOnly;
                    NoteChangedAfterCompletion(file, entry, contentOnly ? ChangeReason.Content : ChangeReason.Attributes);
                    if (contentOnly)
                    {
                        _contentChanged++;
                    }

                    return ObserveOutcome.ChangedAfterCompletion;
                }

                return ObserveOutcome.AlreadyCompleted;

            case ExistingLocalFile.VerifyContents:
                file.VerifyExisting = true;
                _verifying.Add(file);
                break;

            case ExistingLocalFile.SameWithoutHistory:
                // 履歴は無いが、名前・サイズ・更新日時が同じ既存ファイルがある。
                // すぐには取得済みにせず、ほかのファイルと同じ完成判定 (安定待ち・サイズの条件) を通してから採用する。
                file.AdoptCandidate = true;
                SetState(file, FileState.Stabilizing, isNew: true);
                return ObserveOutcome.Discovered;

            case ExistingLocalFile.Different:
                return Attention(file, DifferentFileProblem, isNew: true);


            case ExistingLocalFile.CaseCollision:
                return Attention(file, "保存先に、大文字小文字だけが違う名前のファイルがあります。上書きしません。", isNew: true);
        }

        if (_store.ClaimLocalName(file.Name) is { } other)
        {
            file.CollidesWith = other;
            if (!_collisions.TryGetValue(other, out var dependents))
            {
                _collisions[other] = dependents = [];
            }

            dependents.Add(file);
            return Attention(file, $"リモートに大文字小文字だけが違う名前 ({other}) があり、Windows では同じファイルになります。", isNew: true);
        }

        SetState(file, FileState.Stabilizing, isNew: true);
        return ObserveOutcome.Discovered;
    }

    private const string DifferentFileProblem =
        "保存先の同じ名前のファイルがサーバーの画像と同じか確かめられないため、上書きしていません (別の取得元の保存先を指定していないか確認してください)。";

    /// <param name="seen">
    /// この観測を、サーバーで読み始めた時刻 (null なら <paramref name="now"/>)。大きさと日時が前と同じなら、安定待ちを満たしたかを、
    /// この時刻で判定する (先に受けた一覧を後で処理するとき、見た時刻を実際より遅く数えない。RemoteMonitor.ReadAhead.cs)。
    /// この時刻より後に、ほかの確認で変わったと分かって測り直した安定待ちは、この観測では満たさない。
    /// </param>
    private ObserveOutcome ObserveStabilizing(TrackedFile file, in RemoteEntry entry, long now, long? seen = null)
    {
        file.LastObservedAt = now;

        if (entry.Size != file.Size || entry.LastWriteTimeUtc != file.LastWriteTimeUtc)
        {
            _pendingBytes += Math.Max(0, entry.Size) - Math.Max(0, file.Size);
            file.Size = entry.Size;
            file.LastWriteTimeUtc = entry.LastWriteTimeUtc;
            file.SignatureSince = now;
            file.NextCheckAt = now + _stabilityTicks;
            file.WaitRounds = 0;
            SetWaitingForSize(file, false);
            ResetRefetchProbe(file);

            // 小さい版を置くという承認は、承認したときの版にだけ効く。待つうちにサーバー側が変われば、小さければまた保留する。
            file.RefetchAllowSmaller = false;
            return ObserveOutcome.None;
        }

        return JudgeStable(file, seen is { } at && at < now ? at : now);
    }

    /// <summary>変化なしで待つべき時間。自動の取り直しでは、ふつうより長くする。</summary>
    private long RequiredStability(TrackedFile file)
    {
        // 直近の完成ファイルがそろって同じ大きさなのに、これだけ違う。書き込み途中で止まっているのかもしれないので、
        // 変化が無いことをふだんより長く確かめる。
        var required = IsUnusualSize(file.Name, file.Size) ? _stabilityTicks * _options.UnusualSizeStabilityFactor : _stabilityTicks;
        if (file.IsRefetch)
        {
            required = Math.Max(required, Math.Max(_stabilityTicks * 3, ToTicks(_options.AutoRefetchStability)));
        }

        return required;
    }

    private static void ResetRefetchProbe(TrackedFile file)
    {
        file.RefetchBaseline = null;
        file.RefetchContentStable = false;
        file.RefetchProbeFailures = 0;
    }

    /// <summary>
    /// 大きさと更新日時が変わっていない安定待ちのファイルについて、完成とみなせるかを判定する。
    /// </summary>
    /// <remarks>
    /// 自動の取り直しでは、ふつうより厳しくする — 手元にある完成品を、途中の版で置き換えないため:
    /// 待つ時間を長くし (<see cref="RequiredStability"/>)、その始めと終わりにサーバー側の内容の見本を読んで同じであることを確かめ、
    /// しかもサーバー側の版が手元の版より小さければ (途中のファイルは完成品より小さい、という経験則。0 バイトも)、自動では置き換えない。
    /// </remarks>
    private ObserveOutcome JudgeStable(TrackedFile file, long now)
    {
        var required = RequiredStability(file);
        if (now - file.SignatureSince < required)
        {
            file.NextCheckAt = file.SignatureSince + required;
            return ObserveOutcome.None;
        }

        if (file.IsRefetch)
        {
            // 画像でないもの (すべてのファイルを取得するときの付属のファイル) は、空のまま取得していることがある。空のままなら「小さくなった」とはみなさない
            // (空の目印のファイルの日時だけが変わったときに、0 バイトが 0 バイトより小さいとして止まり続けないため)。
            if ((file.Size < file.SizeAtDownload || (file.Size <= 0 && (AppliesSizeRules(file.Name) || file.SizeAtDownload > 0))) && !file.RefetchAllowSmaller)
            {
                // 何も取得していないので、取り直しの回数には数えていない。サーバー側が大きくなったら、また自動の取り直しの対象にする。
                // 利用者が指示した取り直しでも、いったん保留する。理由を見たうえでもう一度指示されたら、小さいことは理由にしない。
                CancelRefetch(
                    file,
                    $"サーバー側のファイル ({file.Size:N0} バイト) が、取得済みの版 ({file.SizeAtDownload:N0} バイト) より小さくなっています。書き込みの途中かもしれないので、"
                        + (file.IsAutoRefetch ? "自動では置き換えません。" : "置き換えていません。それでも置き換えるときは、もう一度、取り直しを指示してください。"),
                    givenUp: false,
                    heldSmaller: true);
                return ObserveOutcome.None;
            }

            if (!file.RefetchContentStable && file.Size > 0)
            {
                // 内容の見本の 2 回目 (走査のたびに読む) を待っている。
                file.NextCheckAt = now + _stabilityTicks;
                return ObserveOutcome.None;
            }
        }

        if (_options.ExpectedFileSize is { } expected && file.Size > expected && AppliesSizeRules(file.Name))
        {
            // 期待サイズより大きいまま止まっている。待っても合うことはないので、設定か形式の見直しを促す。
            SetWaitingForSize(file, false);
            return Attention(file, $"サイズ ({file.Size:N0} バイト) が、設定した期待サイズ ({expected:N0} バイト) より大きいファイルです。期待サイズの設定か、ファイルの形式を確認してください。");
        }

        if (!IsSizeAcceptable(file, now))
        {
            // 変化は止まっているが、完成とみなせる大きさではない (空、または期待サイズに届かない)。
            // 個別の確認は間隔を広げながら続ける (放置された空ファイルに延々と問い合わせないため)。
            SetWaitingForSize(file, true);
            file.WaitRounds = Math.Min(file.WaitRounds + 1, MaxEmptyWaitRounds);
            file.NextCheckAt = now + (_stabilityTicks << file.WaitRounds);
            return ObserveOutcome.None;
        }

        SetWaitingForSize(file, false);

        // この長さの安定待ちで「完成」とみなした、と覚えておく (あとで途中だったと分かったとき、いまの待ちで足りるかを判断する)。
        file.StabilityUsedTicks = _stabilityTicks;

        if (file.AdoptCandidate)
        {
            return AdoptExisting(file);
        }

        if (IsVerification(file) && _store.GetLocalFileSizeNow(file.Name) is var local and not -1 && local != file.Size)
        {
            // 照合する相手 (保存先の既存ファイル) の大きさが、サーバー側と違う — 安定を待つ間にサーバー側が変わった、
            // または利用者が手元のファイルを書き換えた。内容は必ず違うので、全量を取得して見比べるまでもない。上書きせず、要確認にする。
            return Attention(file, DifferentFileProblem);
        }

        Enqueue(file, now);
        return ObserveOutcome.Queued;
    }

    /// <summary>完成判定を通った「履歴の無い既存ファイル」を、もう一度見比べたうえで取得済みにする。</summary>
    private ObserveOutcome AdoptExisting(TrackedFile file)
    {
        file.AdoptCandidate = false;

        // 起動時に覚えた一覧ではなく、今のディスクの状態と見比べる。
        // 安定を待っている間に、リモートが変わったかもしれないし、利用者がローカルのファイルを動かしたかもしれない。
        switch (_store.CheckLocalFileNow(file.Name, file.Size, file.LastWriteTimeUtc))
        {
            case ExistingLocalFile.SameWithoutHistory:
                break;

            case ExistingLocalFile.None:
                // ローカルのファイルは無くなっていた。ふつうのファイルとして取得する。
                if (_store.ClaimLocalName(file.Name) is { } other)
                {
                    return Attention(file, $"保存先に、大文字小文字だけが違う名前のファイル ({other}) があります。上書きしません。");
                }

                Enqueue(file, _time.GetTimestamp());
                return ObserveOutcome.Queued;

            default:
                return Attention(file, DifferentFileProblem);
        }

        _store.Adopt(file.Name, file.Size, file.LastWriteTimeUtc);
        _adopted++;
        SetState(file, FileState.Completed);
        StartLinkWatch(file, _time.GetTimestamp(), fresh: true);
        NoteLatest(file, _store.GetFinalPath(file.Name));
        NoteCompletedSize(file.Name, file.Size);
        return ObserveOutcome.AlreadyCompleted;
    }

    /// <summary>
    /// 同じ拡張子の直近の完成ファイルに繰り返し現れている大きさより小さいか。
    /// 小さいものは、書き込みの途中で止まっている疑いがある (途中のファイルは、完成したものより必ず小さい)。
    /// 拡張子の違うファイル (画像に対する実験情報のテキストなど) は、画像のいつもの大きさとは比べない。
    /// </summary>
    private bool IsUnusualSize(string name, long size) =>
        _options.ExpectedFileSize is null
        && AppliesSizeRules(name)
        && _options.UnusualSizeStabilityFactor > 1
        && _sizesByExtension.TryGetValue(SizeKind(name), out var history)
        && history.Usual > 0
        && size < history.Usual;

    /// <summary>完成したファイルの大きさを、その拡張子の分として覚え、「いつもの大きさ」を更新する。</summary>
    private void NoteCompletedSize(string name, long size)
    {
        if (!AppliesSizeRules(name))
        {
            // すべてのファイルを取得するとき、付属のファイルの大きさは覚えない (画像のいつもの大きさを忘れさせないため。覚えるのは 3 種類まで)。
            return;
        }

        var kind = SizeKind(name);
        if (!_sizesByExtension.TryGetValue(kind, out var history))
        {
            if (_sizesByExtension.Count >= MaxSizeKinds)
            {
                // 4 種類目: いちばん長く完成していない拡張子のものを忘れる。
                var stale = _sizesByExtension.MinBy(p => p.Value.LastNoted).Key;
                _sizesByExtension.Remove(stale);
            }

            _sizesByExtension[kind] = history = new SizeHistory();
        }

        history.LastNoted = ++_sizeNotes;
        history.Recent.Enqueue(size);
        history.Counts[size] = history.Counts.GetValueOrDefault(size) + 1;
        if (history.Recent.Count > RecentSizeWindow)
        {
            var old = history.Recent.Dequeue();
            if (--history.Counts[old] == 0)
            {
                history.Counts.Remove(old);
            }
        }

        // 規定の回数以上現れた大きさのうち、最大のもの。
        // 途中で取り込んでしまった小さいファイルが何件か混ざっていても、基準がそちらへ引きずられない。
        var usual = -1L;
        foreach (var (value, count) in history.Counts)
        {
            if (count >= _options.UsualSizeStreak && value > usual)
            {
                usual = value;
            }
        }

        history.Usual = usual;
    }

    private void SetWaitingForSize(TrackedFile file, bool waiting)
    {
        if (file.WaitingForSize != waiting)
        {
            file.WaitingForSize = waiting;
            _waitingForSize += waiting ? 1 : -1;
        }
    }

    private bool IsSizeAcceptable(TrackedFile file, long now)
    {
        var size = file.Size;
        var rules = AppliesSizeRules(file.Name);
        if (_options.ExpectedFileSize is { } expected && rules)
        {
            return size == expected;
        }

        if (size > 0 || !_options.TreatEmptyAsIncomplete)
        {
            return true;
        }

        // 空のファイル。画像は、書き込み前とみなして待ち続ける。すべてのファイルを取得するときの画像でないもの (目印のファイルなど) は、
        // 空のまま変わらずに EmptyFileGrace (既定 1 分) たてば、空のまま取得する。後で中身が書かれたら、取り直す。
        // (走査の回数では数えない。監視の間隔によって待つ時間が変わらないように。codex2 p1 B3)
        return !rules && now - file.SignatureSince >= ToTicks(_options.EmptyFileGrace);
    }

    /// <summary>空のファイルを個別に確かめ直す間隔を広げる回数の上限 (安定待ち × 2^回数。2 秒なら最大 64 秒おき)。</summary>
    private const int MaxEmptyWaitRounds = 5;

    private void Enqueue(TrackedFile file, long now)
    {
        SetState(file, FileState.Queued);
        file.QueuedAt = now;
        file.QueueToken++;
        if (IsVerification(file))
        {
            // 待った長さを競う公平枠 (_arrival) にも入れない。入れると、長く待った照合が新しい画像より先に選ばれる。
            _verifyQueue.Add(file);
            NoteLowPriorityArrival(file);
        }
        else if (file.IsRefetch)
        {
            // 取り直し (自動も、利用者が指示したものも) は、公平枠には入れない (新しい画像より先に選ばせない)。
            _refetchQueue.Add(file);
            NoteLowPriorityArrival(file);
        }
        else
        {
            _queue.Add(file);
            _arrival.AddLast((file, file.QueueToken));
            if (!file.CountedArrival)
            {
                file.CountedArrival = true;
                _normalArrivals++;
            }

            // 済んだ記録は、ふだんは先頭から捨てている。古い順の取り出しで、先に着いた 1 件 (更新日時が新しい) が待ち続けると、
            // その後ろの済んだ記録を捨てられずに溜まる。溜まりすぎたら、いま待っているものだけに詰め直す。
            if (_arrival.Count > (_queue.Count * 2) + 1024)
            {
                var node = _arrival.First;
                while (node is not null)
                {
                    var following = node.Next;
                    if (!(node.Value.File.State == FileState.Queued && node.Value.File.QueueToken == node.Value.Token))
                    {
                        _arrival.Remove(node);
                    }

                    node = following;
                }
            }
        }

        _workAvailable.Set();
    }

    private void NoteLowPriorityArrival(TrackedFile file)
    {
        _lowArrival.AddLast((file, file.QueueToken));

        // 先頭のものが長く残っている (空きが無くて保留している取り直し、など) と、後ろの済んだ記録を先頭から捨てられない。
        // 溜まりすぎたら、いま待っているものだけに詰め直す。
        if (_lowArrival.Count > ((_refetchQueue.Count + _verifyQueue.Count) * 2) + 256)
        {
            var node = _lowArrival.First;
            while (node is not null)
            {
                var following = node.Next;
                if (!(node.Value.File.State == FileState.Queued && node.Value.File.QueueToken == node.Value.Token))
                {
                    _lowArrival.Remove(node);
                }

                node = following;
            }
        }
    }

    /// <summary>
    /// 急がない転送のうち、転送待ちで最も長く待っているもの (いま取り出せるものに限る)。無ければ null。
    /// </summary>
    /// <param name="refetchReady">取り直しを、いま取り出してよいか (空きが少なくて保留している間は false)。</param>
    /// <param name="held">間を空けているフォルダ (この下のものは、いま取り出さないので飛ばす)。</param>
    private TrackedFile? LongestWaitingLowPriority(bool refetchReady, string[] held)
    {
        while (_lowArrival.First is { } head && !(head.Value.File.State == FileState.Queued && head.Value.File.QueueToken == head.Value.Token))
        {
            _lowArrival.RemoveFirst();
        }

        for (var node = _lowArrival.First; node is not null; node = node.Next)
        {
            var (file, token) = node.Value;
            if (file.State == FileState.Queued && file.QueueToken == token && (IsVerification(file) || refetchReady)
                && (held.Length == 0 || !IsUnderAny(file.Name, held)))
            {
                return file;
            }
        }

        return null;
    }

    private void BackToStabilizing(TrackedFile file, long size, DateTime lastWriteTimeUtc, long now)
    {
        if (file.State == FileState.Queued)
        {
            // 並び順のキー (更新日時) を書き換える前に、行列から外す。
            RemoveFromQueue(file);
            file.QueueToken++;
        }
        else if (file.State == FileState.RetryWait)
        {
            _retrying.Remove(file);
        }

        _pendingBytes += Math.Max(0, size) - Math.Max(0, file.Size);
        file.Size = size;
        file.LastWriteTimeUtc = lastWriteTimeUtc;
        file.SignatureSince = now;
        file.LastObservedAt = now;
        file.NextCheckAt = now + _stabilityTicks;
        file.WaitRounds = 0;
        ResetRefetchProbe(file);

        // 小さい版を置くという承認は、承認したときの版にだけ効く (転送待ち・転送の前後で変わったと分かったら、外す)。
        file.RefetchAllowSmaller = false;
        SetState(file, FileState.Stabilizing);
    }

    private ObserveOutcome Attention(TrackedFile file, string problem, bool isNew = false)
    {
        file.Problem = problem;
        SetState(file, FileState.NeedsAttention, isNew);
        return ObserveOutcome.NeedsAttention;
    }

    private static bool IsPending(FileState state) =>
        state is FileState.Stabilizing or FileState.Queued or FileState.Downloading or FileState.RetryWait;

    private void SetState(TrackedFile file, FileState state, bool isNew = false)
    {
        FileState? from = isNew ? null : file.State;
        SetStateCore(file, state, isNew);
        NoteTransition(file, from, state);
    }

    private void SetStateCore(TrackedFile file, FileState state, bool isNew)
    {
        var wasPending = false;
        if (!isNew)
        {
            EndLowPriorityTransfer(file);
            _counts[(int)file.State]--;
            wasPending = IsPending(file.State);
            if (file.State == FileState.Stabilizing)
            {
                _stabilizing.Remove(file);
            }
        }

        file.State = state;
        if (!IsPending(state))
        {
            _verifying.Remove(file);
        }

        if (state != FileState.Completed)
        {
            // 「未公開」は、取得済みの状態の中の区分。ほかの状態へ移るときは、必ず外す (件数の区分の合計を、追跡の総数と合わせておく)。
            _unpublished.Remove(file);
        }

        _counts[(int)state]++;
        if (state == FileState.Stabilizing)
        {
            _stabilizing.Add(file);
        }

        // 未取得の合計 (件数は状態別の件数から出せるので、ここでは容量と「監視開始後に現れた分」だけを数える)。
        var isPending = IsPending(state);
        if (isPending != wasPending)
        {
            var sign = isPending ? 1 : -1;
            _pendingBytes += sign * Math.Max(0, file.Size);
            if (!file.IsBacklog)
            {
                _pendingLive += sign;
            }
        }
    }

    /// <summary>急がない転送として転送中だったものが、転送中でなくなる (終わった・失敗した・追跡をやめた)。</summary>
    private void EndLowPriorityTransfer(TrackedFile file)
    {
        if (file.LowPriorityTransfer)
        {
            file.LowPriorityTransfer = false;
            _lowPriorityDownloading--;
        }
    }

    /// <summary>
    /// 走査が最後まで正常に終わったときに呼ぶ。この走査で見えなかった未取得のファイルは、
    /// リモートから消えたものとして追跡をやめる (取得済みのローカルファイルには触れない)。
    /// 途中で失敗した走査では呼ばないこと — 見えなかった理由が「消えた」とは限らないため。
    /// </summary>
    /// <returns>追跡をやめた件数。</returns>
    /// <summary>走査が 1 回でも最後まで終わったか (この後に見つけたものは、監視の前から溜まっていた分ではない)。</summary>
    public bool FirstScanCompleted
    {
        get { lock (_gate) { return _firstScanCompleted; } }
    }

    /// <summary>
    /// 同じ監視の中で保存先を作り直したとき、前の取得の状態から「最初の走査が済んだ」を引き継ぐ。作り直した後の最初の走査で見つけたものを、
    /// 監視の前から溜まっていた分 (<see cref="TrackedFile.IsBacklog"/>) と取り違えないため。
    /// </summary>
    public void InheritFirstScanCompleted()
    {
        lock (_gate)
        {
            _firstScanCompleted = true;
        }
    }

    public int CompleteScan(long scanId, IReadOnlyCollection<string>? unknown = null)
    {
        try
        {
            return CompleteScanCore(scanId, unknown);
        }
        finally
        {
            // 走査の区切り。間引いた数も、次の記録を待たずに出す。
            FlushNotes(rollWindow: true);
        }
    }

    private int CompleteScanCore(long scanId, IReadOnlyCollection<string>? unknown)
    {
        lock (_gate)
        {
            _firstScanCompleted = true;
            _lastCompletedScan = scanId;

            // 指定の日時より前と分かっていた名前のうち、この走査で見えなかったもの (消えた) は数えから外す。
            ForgetOldNotSeen(scanId);

            // 指定の日時より前で取得しない名前は、サーバーの一覧にある。「手元だけの名前」には数えない。
            _localOnlyFiles = _store.CountUnrecordedLocalFiles(name => !_files.ContainsKey(name) && !_tooOld.ContainsKey(name) && _nameFilter.IsMatch(name));
            // 名前が消えたリンクの再試行予定は、完全な走査の後で破棄する。
            foreach (var name in _unresolvedLinks.Where(p => p.Value.Scan != scanId).Select(p => p.Key).ToArray())
            {
                _unresolvedLinks.Remove(name);
            }

            _unverifiedCompletedLinks = 0;
            var seen = 0;
            List<TrackedFile>? gone = null;
            foreach (var file in _files.Values)
            {
                if (file.LastSeenScan == scanId)
                {
                    seen++;
                    if (file.IsLink && file.State == FileState.Completed && file.LinkFailures > 0)
                    {
                        _unverifiedCompletedLinks++;
                    }
                }
                else if (file.State is FileState.Stabilizing or FileState.Queued or FileState.RetryWait or FileState.NeedsAttention)
                {
                    (gone ??= []).Add(file);
                }
            }

            // 種別が分からずまだ追跡を始めていない名前も、一覧には見えている。指定の日時より前で取得しない名前も、サーバー側の件数には入れる。
            _remoteCount = seen + _tooOld.Count + (unknown?.Count(name => !_files.ContainsKey(name) && !_tooOld.ContainsKey(name)) ?? 0);
            if (gone is null)
            {
                return 0;
            }

            foreach (var file in gone)
            {
                Forget(file);
            }

            return gone.Count;
        }
    }

    /// <param name="file">追跡をやめるもの。</param>
    /// <param name="note">詳しいログに「見えなくなった」と書くか (指定の日時より前になって外すときは、別の記録を書くので false)。</param>
    private void Forget(TrackedFile file, bool note = true)
    {
        if (!_files.TryGetValue(file.Name, out var current) || !ReferenceEquals(current, file))
        {
            // 既に追跡をやめている (二重に数を減らさない)。
            return;
        }

        if (note)
        {
            NoteForget(file);
        }

        NoteFolderActivity(file.Name);
        switch (file.State)
        {
            case FileState.Stabilizing:
                _stabilizing.Remove(file);
                break;
            case FileState.Queued:
                RemoveFromQueue(file);
                file.QueueToken++;
                break;
            case FileState.RetryWait:
                _retrying.Remove(file);
                break;
        }

        SetWaitingForSize(file, false);
        SetIsLink(file, false);
        EndLowPriorityTransfer(file);
        _verifying.Remove(file);
        _unpublished.Remove(file);
        _counts[(int)file.State]--;
        if (IsPending(file.State))
        {
            _pendingBytes -= Math.Max(0, file.Size);
            if (!file.IsBacklog)
            {
                _pendingLive--;
            }
        }

        _files.Remove(file.Name);
        _forgottenAt[file.Name] = TrackedFile.NextChangeSeq();
        _changed.Remove(file);
        _autoRefetchPending.Remove(file);
        _autoRefetchActive.Remove(file);
        SetGivenUp(file, false);

        // 押さえていたローカル名を手放す (あとで大文字小文字だけが違う名前が現れても、衝突と誤解しないように)。
        _store.ReleaseLocalName(file.Name);

        if (file.CollidesWith is { } other && _collisions.TryGetValue(other, out var siblings))
        {
            siblings.Remove(file);
        }

        // この名前と大文字小文字だけが違うために「要確認」になっていたものは、もう衝突していない。
        // 追跡から外し、次の走査で改めて判定させる (大文字小文字だけを変える改名など)。
        // 消えたと分かった経路が走査でも個別確認でも、同じようにここで解く。
        if (_collisions.Remove(file.Name, out var dependents))
        {
            foreach (var dependent in dependents.ToArray())
            {
                if (dependent.State == FileState.NeedsAttention)
                {
                    Forget(dependent);
                }
            }
        }
    }

    // 中を読むと続けて接続が切れるので、間を空けているサブフォルダ (走査の側が知らせる)。この下の名前には、個別の問い合わせをしない。
    private volatile string[] _heldFolders = [];

    /// <summary>
    /// 中を読むと続けて接続が切れるので、間を空けているサブフォルダを受け取る。この下の名前は、個別の完成の確認
    /// (<see cref="TakeDueConfirmations"/>) にも、取得済みのリンクの確かめ直し (<see cref="TakeLinkRechecks"/>) にも、
    /// 取得した後の内容の読み直し (<see cref="TakeContentRechecks"/>) にも、自動の取り直しの見本読み (<see cref="TakeRefetchProbes"/>) にも選ばない
    /// (同じ場所へ問い合わせると、また応答が返らず、接続が切れる)。読めるようになったら、走査の側が外す。
    /// </summary>
    internal void SetHeldFolders(string[] folders) => _heldFolders = folders;

    /// <summary>いま間を空けているサブフォルダ (試験で確かめる)。</summary>
    internal IReadOnlyList<string> HeldFolders => _heldFolders;

    /// <summary>安定待ちのうち、間を空けているフォルダの下の名前の件数 (先を読めないリンクは、別に数えているので除く)。</summary>
    private int CountHeldStabilizing(string[] held)
    {
        if (held.Length == 0)
        {
            return 0;
        }

        var count = 0;
        foreach (var file in _stabilizing)
        {
            if (!_unresolvedLinks.ContainsKey(file.Name) && IsUnderAny(file.Name, held))
            {
                count++;
            }
        }

        return count;
    }

    /// <summary>名前が、どれかのフォルダの下にあるか (フォルダそのものは含まない)。</summary>
    internal static bool IsUnderAny(string name, string[] folders)
    {
        foreach (var folder in folders)
        {
            if (name.Length > folder.Length && name[folder.Length] == '/' && name.StartsWith(folder, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 個別の属性取得で完成を確認すべきファイルを取り出す。
    /// 安定待ちが多い (初回の数万件など) ときは空を返し、次の走査でまとめて確認させる。
    /// </summary>
    public IReadOnlyList<ConfirmationTicket> TakeDueConfirmations()
    {
        var now = _time.GetTimestamp();
        var held = _heldFolders;
        lock (_gate)
        {
            // 先を読めないリンクは、個別には確かめない (走査の側で、間隔を空けて確かめ直す)。件数の判定にも入れない —
            // 入れると、そういうリンクが溜まっただけで、ほかのファイルの個別確認まで止まってしまう。
            // 間を空けているフォルダの下の名前も数えない (選ばないので、数えると、ほかの名前の個別の確認まで止まる。codex2 k5 B)。
            var confirmable = _stabilizing.Count - CountUnresolvedStabilizing(includeWaitingForSize: true) - CountHeldStabilizing(held);
            if (confirmable <= 0 || confirmable > _options.IndividualConfirmLimit)
            {
                return [];
            }

            List<ConfirmationTicket>? due = null;
            foreach (var file in _stabilizing)
            {
                if (file.NextCheckAt <= now && !_unresolvedLinks.ContainsKey(file.Name) && !IsUnderAny(file.Name, held))
                {
                    // 問い合わせ中に重ねて取り出さないよう、次の確認時刻を先へ送っておく。
                    file.NextCheckAt = now + _stabilityTicks;
                    (due ??= []).Add(new ConfirmationTicket(file, file.ObservationSeq));
                }
            }

            return due ?? (IReadOnlyList<ConfirmationTicket>)[];
        }
    }

    /// <summary>
    /// 個別の属性取得の結果を反映する。問い合わせている間にそのファイルの状態が進んでいたら (走査が先に観測した、
    /// 転送が始まった、追跡をやめた)、この結果は古いので捨てる。
    /// </summary>
    /// <param name="ticket"><see cref="TakeDueConfirmations"/> が返した引換券。</param>
    /// <param name="observed">観測内容。通常ファイルとして存在しなければ null。</param>
    public ObserveOutcome ApplyConfirmation(ConfirmationTicket ticket, RemoteEntry? observed)
    {
        try
        {
            lock (_gate)
            {
                _route = "個別の確認";
                try
                {
                    return ApplyConfirmationLocked(ticket, observed);
                }
                finally
                {
                    _route = null;
                }
            }
        }
        finally
        {
            FlushNotes();
        }
    }

    private ObserveOutcome ApplyConfirmationLocked(ConfirmationTicket ticket, RemoteEntry? observed)
    {
        var now = _time.GetTimestamp();
        {
            var file = ticket.File;
            if (!_files.TryGetValue(file.Name, out var current)
                || !ReferenceEquals(current, file)
                || file.State != FileState.Stabilizing
                || file.ObservationSeq != ticket.ObservationSeq)
            {
                return ObserveOutcome.None;
            }

            if (observed is not { } entry)
            {
                // STAT の欠落だけではリンク名の消失を確定できない。次の完全な一覧で判断する。
                if (file.IsLink)
                {
                    LinkResolutionFailed(file.Name, file.LastSeenScan);
                    return ObserveOutcome.None;
                }

                Forget(file);
                return ObserveOutcome.None;
            }

            file.ObservationSeq++;
            if (LeaveIfOld(file, entry, file.LastSeenScan, now))
            {
                return ObserveOutcome.None;
            }

            return ObserveStabilizing(file, entry, now);
        }
    }

    /// <summary>次の走査を早めてでも確認したい安定待ち (完成とみなせる大きさのもの) が、個別確認の上限を超えているか。</summary>
    public bool HasBulkConfirmationsPending()
    {
        lock (_gate)
        {
            // 先を読めないリンクは、走査を早めても確かめられない (間隔を空けている) ので数えない。
            return _stabilizing.Count - _waitingForSize - CountUnresolvedStabilizing(includeWaitingForSize: false)
                > _options.IndividualConfirmLimit;
        }
    }

    /// <summary>
    /// 安定待ちのうち、リンクの先を読めずに確かめ直しの間隔を空けているものの件数。
    /// </summary>
    /// <param name="includeWaitingForSize">false なら、大きさの条件を待っているもの (別に数えている) を除く。</param>
    private int CountUnresolvedStabilizing(bool includeWaitingForSize)
    {
        if (_unresolvedLinks.Count == 0 || _stabilizing.Count == 0)
        {
            return 0;
        }

        // 少ない方をなめる (先を読めないリンクの大半は、追跡を始める前の名前で、安定待ちには居ない)。
        var count = 0;
        if (_unresolvedLinks.Count <= _stabilizing.Count)
        {
            foreach (var name in _unresolvedLinks.Keys)
            {
                if (_files.TryGetValue(name, out var file) && file.State == FileState.Stabilizing && (includeWaitingForSize || !file.WaitingForSize))
                {
                    count++;
                }
            }
        }
        else
        {
            foreach (var file in _stabilizing)
            {
                if ((includeWaitingForSize || !file.WaitingForSize) && _unresolvedLinks.ContainsKey(file.Name))
                {
                    count++;
                }
            }
        }

        return count;
    }

    /// <summary>
    /// 転送しようとしたら、リモートから消えていた。追跡をやめる。
    /// 転送を受け持っているワーカーだけが呼ぶ (転送中でなければ何もしない)。
    /// </summary>
    public void MarkGone(TrackedFile file)
    {
        try
        {
            MarkGoneCore(file);
        }
        finally
        {
            FlushNotes();
        }
    }

    private void MarkGoneCore(TrackedFile file)
    {
        lock (_gate)
        {
            if (Owns(file))
            {
                Forget(file);
            }
        }
    }

    /// <summary>このファイルが今も追跡中で、転送中の状態にあるか (= 呼び出したワーカーが受け持っているか)。</summary>
    private bool Owns(TrackedFile file) =>
        file.State == FileState.Downloading && _files.TryGetValue(file.Name, out var current) && ReferenceEquals(current, file);

    /// <summary>転送するファイルを 1 つ取り出し、転送中にする。</summary>
    /// <param name="file">取り出したファイル。</param>
    /// <param name="queueDwell">転送待ちに入ってから取り出されるまでの時間。</param>
    /// <param name="sinceObserved">最後に観測してからの時間 (転送の直前に確かめ直すかどうかの判断に使う)。</param>
    public bool TryDequeue(out TrackedFile file, out TimeSpan queueDwell, out TimeSpan sinceObserved)
    {
        try
        {
            return TryDequeueCore(out file, out queueDwell, out sinceObserved);
        }
        finally
        {
            FlushNotes();
        }
    }

    private bool TryDequeueCore(out TrackedFile file, out TimeSpan queueDwell, out TimeSpan sinceObserved)
    {
        var now = _time.GetTimestamp();
        lock (_gate)
        {
            PromoteDueRetries(now);

            if (_queue.Count == 0)
            {
                _arrival.Clear();
            }

            // 間を空けているフォルダ (読むと続けて接続が切れた) の下のファイルは、転送しない。応答が返らずに時間切れになると、
            // 接続を張り直すので、ほかの Run の転送まで巻き添えで打ち切られ、次の接続でも同じファイルを先に取り出して、繰り返す
            // (内容の読み直し・見本読みと同じ。点検の指摘)。どの行列でも、先にその下を候補から外し、残りに、いつもの順番と順番を譲る枠を当てる
            // (先頭や枠が、その下のファイルで塞がらないように。codex2 m5 B)。全部がその下なら取り出さない (フォルダを読めるようになってから転送する)。
            var held = _heldFolders;
            var hasNormal = _queue.Count > 0 && (held.Length == 0 || FirstNotHeld(_queue, ascending: true, held) is not null);

            // 空きが少なくて保留している間は、自動の取り直しを取り出さない (ときどき 1 件だけ取り出させて、空きが戻ったかを確かめる)。
            var refetchReady = _refetchQueue.Count > 0 && (!_refetchSpaceHeld || now >= _refetchSpaceRetryAt)
                && (held.Length == 0 || FirstNotHeld(_refetchQueue, ascending: true, held) is not null);
            var verifyReady = _verifyQueue.Count > 0 && (held.Length == 0 || FirstNotHeld(_verifyQueue, ascending: true, held) is not null);

            // 急がない転送 (自動の取り直し・照合) は、同時に行う数を抑える。上限に達していたら、新しい画像だけを取り出す。
            var lowPriorityOpen = _lowPriorityDownloading < _lowPriorityLimit;
            if (!hasNormal && !(lowPriorityOpen && (refetchReady || verifyReady)))
            {
                file = null!;
                queueDwell = default;
                sinceObserved = default;
                return false;
            }

            // 順番: ふつうの転送待ち (新しい画像) → 取り直し → 照合のための取得。後ろの 2 つは、原則として、前の行列が空のときだけ。
            // ただし、後ろの 2 つが長く待たされていたら (新しい画像が途切れない・取り直しが途切れない)、小さな枠で順番を回す。
            var later = refetchReady ? _refetchQueue : _verifyQueue;
            var overdue = lowPriorityOpen ? LongestWaitingLowPriority(refetchReady, held) : null;
            if (overdue is not null && now - overdue.QueuedAt < ToTicks(LowPriorityWaitLimit))
            {
                overdue = null;
            }

            bool lowPriority;
            if (hasNormal)
            {
                // 新しい画像が残っている。長く待っている急がない転送があれば、LowPriorityTurn 回に 1 回だけ、そちらを取り出す。
                lowPriority = overdue is not null && ++_normalDequeues % LowPriorityTurn == 0;
                file = lowPriority ? overdue! : Pick(held);
            }
            else
            {
                // 新しい画像は無い。取り直しが続いていても、長く待っている照合があれば、VerificationTurn 回に 1 回は、そちらを取り出す。
                lowPriority = true;
                file = overdue is not null && IsVerification(overdue) && refetchReady && ++_lowPriorityDequeues % VerificationTurn == 0 ? overdue
                    : FirstOf(later, _options.TransferOrder == TransferOrder.OldestFirst, held)!;
            }

            if (lowPriority && file.IsRefetch && _refetchSpaceHeld)
            {
                // 空きが戻ったかを確かめるのは 1 件だけ。ほかの転送が続けて取り出さないよう、次に確かめる時刻を先へ送る。
                _refetchSpaceRetryAt = now + ToTicks(AutoRefetchSpaceRetry);
            }

            RemoveFromQueue(file);
            file.QueueToken++;
            SetState(file, FileState.Downloading);
            if (lowPriority)
            {
                file.LowPriorityTransfer = true;
                _lowPriorityDownloading++;
            }

            queueDwell = _time.GetElapsedTime(file.QueuedAt, now);
            sinceObserved = _time.GetElapsedTime(file.LastObservedAt, now);
            return true;
        }
    }

    /// <summary>行列のうち、転送の順序 (<paramref name="ascending"/> なら古い方から) で最初のもの。間を空けているフォルダの下は飛ばす。無ければ null。</summary>
    private static TrackedFile? FirstOf(SortedSet<TrackedFile> queue, bool ascending, string[] held) =>
        queue.Count == 0 ? null
        : held.Length == 0 ? (ascending ? queue.Min : queue.Max)
        : FirstNotHeld(queue, ascending, held);

    /// <summary>行列のうち、間を空けているフォルダの下でない最初のもの (<paramref name="ascending"/> なら古い方から)。</summary>
    private static TrackedFile? FirstNotHeld(SortedSet<TrackedFile> queue, bool ascending, string[] held)
    {
        foreach (var file in ascending ? queue : queue.Reverse())
        {
            if (!IsUnderAny(file.Name, held))
            {
                return file;
            }
        }

        return null;
    }

    /// <summary>保存先の既存ファイルとの照合のために取得するものか (取り直しは、利用者が指示したものなので含めない)。</summary>
    private static bool IsVerification(TrackedFile file) => file.VerifyExisting && !file.IsRefetch;

    private void RemoveFromQueue(TrackedFile file)
    {
        if (!_queue.Remove(file) && !_refetchQueue.Remove(file))
        {
            _verifyQueue.Remove(file);
        }
    }

    private TrackedFile Pick(string[] held)
    {
        if (_options.TransferOrder == TransferOrder.OldestFirst)
        {
            return FirstOf(_queue, ascending: true, held)!;
        }

        if (++_dequeueCounter % FairShare == 0 && LongestWaiting(liveOnly: false, held) is { } waiting)
        {
            // 公平枠: 転送できるようになってから最も長く待っているもの。
            // (更新日時の最も古いものではない — 古い日時のファイルが後から次々に現れても、先に待っていたものを救える。)
            return waiting;
        }

        return FirstOf(_queue, ascending: false, held)!;
    }

    /// <summary>
    /// 転送待ちの中で、最も長く待っているもの (<paramref name="held"/> の下は飛ばす)。行列から外れた古い記録は、先頭から捨てながら探す。
    /// </summary>
    private TrackedFile? LongestWaiting(bool liveOnly, string[]? held = null)
    {
        while (_arrival.First is { } head && !(head.Value.File.State == FileState.Queued && head.Value.File.QueueToken == head.Value.Token))
        {
            _arrival.RemoveFirst();
        }

        for (var node = _arrival.First; node is not null; node = node.Next)
        {
            var (file, token) = node.Value;
            if (file.State == FileState.Queued && file.QueueToken == token && (!liveOnly || !file.IsBacklog)
                && (held is not { Length: > 0 } || !IsUnderAny(file.Name, held)))
            {
                return file;
            }
        }

        return null;
    }

    private void PromoteDueRetries(long now)
    {
        if (_retrying.Count == 0 || now < _earliestRetryAt)
        {
            // 時刻の来たものは無い (覚えている「最も早い時刻」は、外したときには直さないので、実際より早いことはあっても、遅いことは無い)。
            return;
        }

        List<TrackedFile>? due = null;
        var earliest = long.MaxValue;
        foreach (var file in _retrying)
        {
            if (file.RetryAt <= now)
            {
                (due ??= []).Add(file);
            }
            else
            {
                earliest = Math.Min(earliest, file.RetryAt);
            }
        }

        _earliestRetryAt = earliest;
        if (due is null)
        {
            return;
        }

        // 再試行の時刻の早い順に、転送待ちへ戻す。
        due.Sort(static (a, b) => a.RetryAt.CompareTo(b.RetryAt));
        foreach (var file in due)
        {
            _retrying.Remove(file);
            Enqueue(file, now);
        }
    }

    /// <summary>再試行待ちに入れる (<see cref="TrackedFile.RetryAt"/> を決めた後で呼ぶ)。</summary>
    private void AddRetry(TrackedFile file)
    {
        _retrying.Add(file);
        _earliestRetryAt = Math.Min(_earliestRetryAt, file.RetryAt);
    }

    /// <summary>転送待ちが入るまで待つ。再試行の時刻を拾うため、<paramref name="timeout"/> で必ず戻る。</summary>
    public Task WaitForWorkAsync(TimeSpan timeout, CancellationToken cancellationToken) =>
        _workAvailable.WaitAsync(timeout, _time, cancellationToken);

    /// <summary>転送に成功し、完成名で確定した。</summary>
    /// <returns>発見から確定までの時間。</returns>
    /// <param name="file">転送を終えたファイル。</param>
    /// <param name="localPath">確定したローカルのパス。</param>
    /// <param name="samples">
    /// 転送したときの内容の見本 (あとで、リモートの内容が変わっていないかを確かめるのに使う)。null なら読み直さない。
    /// </param>
    public TimeSpan MarkCompleted(TrackedFile file, string localPath, ContentSample[]? samples = null)
    {
        try
        {
            return MarkCompletedCore(file, localPath, samples);
        }
        finally
        {
            FlushNotes();
        }
    }

    private TimeSpan MarkCompletedCore(TrackedFile file, string localPath, ContentSample[]? samples)
    {
        var now = _time.GetTimestamp();
        lock (_gate)
        {
            if (Owns(file))
            {
                var refetched = file.IsRefetch;
                if (refetched && file.IsAutoRefetch)
                {
                    _autoRefetchCompleted++;
                }

                _autoRefetchActive.Remove(file);

                file.Problem = null;
                file.IsRefetch = false;
                file.IsAutoRefetch = false;
                SetState(file, FileState.Completed);
                file.ActiveAt = now;
                StartLinkWatch(file, now, fresh: true);
                StartContentWatch(file, samples, refetched);
                NoteLatest(file, localPath);
                NoteCompletedSize(file.Name, file.Size);
            }

            return _time.GetElapsedTime(file.FirstSeenAt, now);
        }
    }

    /// <summary>
    /// 取り直しで、入れ替えから手を引いた (新しい版は pending、完成名は古い版のまま。<see cref="LocalFileStore.CommitRefetched"/>)。
    /// 手元の版 (古い版) のまま「取得後に変わった」に戻し、理由を添えて利用者の確認に回す。自動では取り直さない ([取り直す] で、もう 1 回だけ試す)。
    /// </summary>
    /// <param name="file">取り直したファイル。</param>
    /// <param name="note">要確認に出す理由。</param>
    /// <param name="keptNewVersion">新しい版を pending に残せたか (残せずに手を引いたときは、「古い版のまま (新しい版は取得済み)」に数えない)。</param>
    public void MarkRefetchWithdrawn(TrackedFile file, string note, bool keptNewVersion = true)
    {
        try
        {
            lock (_gate)
            {
                if (Owns(file))
                {
                    if (file.IsAutoRefetch)
                    {
                        _autoRefetchCompleted++;
                    }

                    CancelRefetch(file, note, givenUp: false, heldSmaller: false, report: false);
                    if (keptNewVersion)
                    {
                        // 新しい版は pending にあり、保存先にあるのは古い版。
                        _unpublished.Add(file);
                    }
                }
            }
        }
        finally
        {
            FlushNotes();
        }
    }
    private void NoteLatest(TrackedFile file, string localPath)
    {
        // 保存先にある版で取得済みと確定した (取り直して置き直した、など) ので、保存先に見つからなかった名前としては扱わない。
        _latestMissing.Remove(file.Name);
        if (_latestStale)
        {
            // 選び直しを待っている。この画像も、選び直すときの候補に入る。
            return;
        }

        if (!IsLatestKind(file.Name))
        {
            // すべてのファイルを取得している。画像でないもの (付属のテキストやログ) は、最新画像にしない。
            return;
        }

        // 順位が上 (画像は、後から書かれたテキストより先) か、同じ順位で更新日時が新しければ、最新にする (LatestImageChoice)。
        var rank = LatestImageChoice.Rank(file.Name);
        if (rank < _latestRank || (rank == _latestRank && file.LastWriteTimeUtc >= _latestModified))
        {
            _latestRank = rank;
            _latestModified = file.LastWriteTimeUtc;
            _latest = (file.Name, localPath, _time.GetUtcNow().UtcDateTime);
        }
    }

    /// <summary>
    /// 転送の前後でリモートのファイルが変わっていた (まだ書き込み中だった)。安定待ちからやり直す。
    /// 書き込みが続いているだけなので、失敗の回数には数えない。
    /// </summary>
    /// <param name="file">対象のファイル。</param>
    /// <param name="observed">転送後に観測した内容。分からなければ null。</param>
    public void MarkChanged(TrackedFile file, RemoteEntry? observed)
    {
        try
        {
            MarkChangedCore(file, observed);
        }
        finally
        {
            FlushNotes();
        }
    }

    private void MarkChangedCore(TrackedFile file, RemoteEntry? observed)
    {
        var now = _time.GetTimestamp();
        lock (_gate)
        {
            if (Owns(file))
            {
                if (observed is { } entry && LeaveIfOld(file, entry, file.LastSeenScan, now, transferring: true))
                {
                    // 転送の直前・直後に取り直した属性で、更新日時が指定の日時より前になっていた (サーバー側で日時が戻った)。
                    // 新しいファイルとして見つけたときと同じく、取得の対象から外す。
                    return;
                }

                // 観測が無いときは、次の観測で必ず「変わった」と判定されるよう、ありえない値を入れておく。
                BackToStabilizing(file, observed?.Size ?? -1, observed?.LastWriteTimeUtc ?? DateTime.MinValue, now);
            }
        }
    }

    /// <summary>接続断・停止・キャンセルで転送が中断された。失敗の回数には数えず、転送待ちへ戻す。</summary>
    public void ReturnToQueue(TrackedFile file)
    {
        try
        {
            ReturnToQueueCore(file);
        }
        finally
        {
            FlushNotes();
        }
    }

    private void ReturnToQueueCore(TrackedFile file)
    {
        var now = _time.GetTimestamp();
        lock (_gate)
        {
            if (Owns(file))
            {
                Enqueue(file, now);
            }
        }
    }

    /// <summary>一時的な失敗。間隔を広げながら再試行し、上限に達したら要確認にする。</summary>
    /// <returns>要確認になったら true。</returns>
    public bool MarkFailed(TrackedFile file, string problem)
    {
        try
        {
            return MarkFailedCore(file, problem);
        }
        finally
        {
            FlushNotes();
        }
    }

    private bool MarkFailedCore(TrackedFile file, string problem)
    {
        var now = _time.GetTimestamp();
        lock (_gate)
        {
            if (!Owns(file))
            {
                return false;
            }

            file.Attempts++;
            file.Problem = problem;
            if (file.Attempts >= _options.MaxAttemptsPerFile)
            {
                SetState(file, FileState.NeedsAttention);
                return true;
            }

            file.RetryAt = now + ToTicks(TimeSpan.FromSeconds(Math.Min(60, 1 << file.Attempts)));
            SetState(file, FileState.RetryWait);
            AddRetry(file);
            return false;
        }
    }

    /// <summary>
    /// 保存先の側の、待てば解ける事情 (照合する既存ファイルを他のプログラムが使用中) で確定できなかった。
    /// 失敗の回数には数えず (何回続いても要確認にしない)、時間を置いてやり直す。
    /// </summary>
    /// <remarks>
    /// やり直しのたびに全量を取り直すことになるので、間隔は 1 分から倍々に広げ、10 分で頭打ちにする
    /// (使用中が長引いても、1 ファイルあたり毎時 6 回までしか取り直さない)。
    /// </remarks>
    /// <returns>次にやり直すまでの時間。</returns>
    public TimeSpan RetryWhenLocalFileIsFree(TrackedFile file, string problem)
    {
        try
        {
            return RetryWhenLocalFileIsFreeCore(file, problem);
        }
        finally
        {
            FlushNotes();
        }
    }

    private TimeSpan RetryWhenLocalFileIsFreeCore(TrackedFile file, string problem)
    {
        var now = _time.GetTimestamp();
        lock (_gate)
        {
            if (!Owns(file))
            {
                return TimeSpan.Zero;
            }

            var delay = TimeSpan.FromMinutes(Math.Min(10, 1 << Math.Min(file.BusyRounds, 4)));
            file.BusyRounds++;
            file.Problem = problem;
            file.RetryAt = now + ToTicks(delay);
            SetState(file, FileState.RetryWait);
            AddRetry(file);
            return delay;
        }
    }

    /// <summary>自動では進められない失敗 (保存名の衝突など)。</summary>
    public void MarkNeedsAttention(TrackedFile file, string problem)
    {
        try
        {
            MarkNeedsAttentionCore(file, problem);
        }
        finally
        {
            FlushNotes();
        }
    }

    private void MarkNeedsAttentionCore(TrackedFile file, string problem)
    {
        lock (_gate)
        {
            if (Owns(file))
            {
                Attention(file, problem);
            }
        }
    }

    /// <summary>照合して採用した知らせを、まとめて 1 行にする間隔。</summary>
    internal static readonly TimeSpan AdoptionSummaryInterval = TimeSpan.FromSeconds(5);

    private int _adoptedSinceSummary;
    private long _adoptedSince;

    /// <summary>
    /// 記録の無い既存ファイルを、内容を照合して採用した (1 件)。知らせは 1 件ずつ出さず、まとめる
    /// (WinSCP から切り替えた保存先では、1 万枚が続けて採用される。1 枚 1 行では、ログが埋まり、大事な知らせが流れる)。
    /// </summary>
    /// <returns>まとめの知らせを出す頃合いなら、その内容。まだなら null。</returns>
    public AdoptionSummary? NoteExistingAdopted()
    {
        lock (_gate)
        {
            if (_adoptedSinceSummary++ == 0)
            {
                _adoptedSince = _time.GetTimestamp();
            }

            return TakeAdoptionSummaryLocked();
        }
    }

    /// <summary>
    /// まだ知らせていない採用があり、知らせる頃合い (照合待ちが無くなった、または前の知らせから数秒たった) なら、その内容を返す。
    /// 走査のたびに呼ぶ (最後に照合したものが採用にならなかったときも、残りの分を知らせるため)。
    /// </summary>
    public AdoptionSummary? TakeAdoptionSummary()
    {
        lock (_gate)
        {
            return TakeAdoptionSummaryLocked();
        }
    }

    private AdoptionSummary? TakeAdoptionSummaryLocked()
    {
        if (_adoptedSinceSummary == 0
            || (_verifying.Count > 0 && _time.GetElapsedTime(_adoptedSince) < AdoptionSummaryInterval))
        {
            return null;
        }

        var summary = new AdoptionSummary(_adoptedSinceSummary, _verifying.Count);
        _adoptedSinceSummary = 0;
        return summary;
    }

    public TrackerCounts GetCounts()
    {
        lock (_gate)
        {
            return new TrackerCounts(
                _counts[(int)FileState.Stabilizing],
                _counts[(int)FileState.Queued],
                _counts[(int)FileState.Downloading],
                _counts[(int)FileState.RetryWait],
                _counts[(int)FileState.Completed] - _unpublished.Count, // 未公開 (新しい版が pending で待っている) は、取得済みに数えない
                _counts[(int)FileState.NeedsAttention],
                _adopted,
                _changedAfterCompletion,
                _remoteCount,
                _waitingForSize,
                _pendingLive,
                _pendingBytes)
            {
                ContentChangedAfterCompletion = _contentChanged,
                ContentChangesDetected = _contentChangesDetected,
                AutoRefetchStarted = _autoRefetchStarted,
                AutoRefetchCompleted = _autoRefetchCompleted,
                AutoRefetchGivenUp = _autoRefetchGivenUp,
                AutoRefetchWaiting = _autoRefetchPending.Count,
                AutoRefetchActive = _autoRefetchActive.Count == 0 ? 0 : _autoRefetchActive.Count(f => f.IsAutoRefetch && IsPending(f.State)),
                AutoRefetchSuspended = _autoRefetchSuspended,
                AutoRefetchSuspendReason = _autoRefetchSuspended ? _autoRefetchSuspendReason : null,
                AutoRefetchHeldForSpace = _refetchSpaceHeld ? _refetchQueue.Count : 0,
                VerificationPending = _verifying.Count,
                LocalOnlyFiles = _localOnlyFiles,
                ChangeRecordFailures = _unrecordedChanges.Count + _unrecordedSames.Count,
                Unpublished = _unpublished.Count,
                Tracked = _files.Count,
                OlderThanSince = _tooOld.Count,
            };
        }
    }

    /// <summary>
    /// 転送待ちの中で最も長く待っているものの待ち時間。
    /// </summary>
    /// <param name="liveOnly">
    /// true なら、監視を始めた後に現れたファイルだけを見る
    /// (「いま生成されている画像に転送が追いついているか」の判断には、溜まっていた過去の分の待ち時間を混ぜない)。
    /// </param>
    public TimeSpan LongestQueueWait(bool liveOnly)
    {
        var now = _time.GetTimestamp();
        lock (_gate)
        {
            return LongestWaiting(liveOnly) is { } file ? _time.GetElapsedTime(file.QueuedAt, now) : TimeSpan.Zero;
        }
    }

    // 新しい画像の転送待ちに入った件数の累計 (同じ画像の再試行は数えない)。
    private long _normalArrivals;

    /// <summary>
    /// 転送待ちの見立て (<see cref="TransferBacklogJudge"/>) に使う、いまの値: 新しい画像の転送待ちの件数 (照合のための取得・取り直しを除く)、
    /// そこへ入った件数の累計、監視を始めた後に見つけた画像の転送待ちの最長。
    /// </summary>
    internal (int Queued, long Arrived, TimeSpan LongestNewWait) GetTransferSample()
    {
        var now = _time.GetTimestamp();
        lock (_gate)
        {
            var wait = LongestWaiting(liveOnly: true) is { } file ? _time.GetElapsedTime(file.QueuedAt, now) : TimeSpan.Zero;
            return (_queue.Count, _normalArrivals, wait);
        }
    }

    /// <summary>要確認のファイルの一覧 (画面表示用)。</summary>
    public IReadOnlyList<(string Name, string Problem)> GetAttentionList(int max = 200)
    {
        lock (_gate)
        {
            var list = new List<(string, string)>();
            foreach (var file in _files.Values)
            {
                if (file.State == FileState.NeedsAttention)
                {
                    list.Add((file.Name, file.Problem ?? string.Empty));
                    if (list.Count >= max)
                    {
                        break;
                    }
                }
            }

            return list;
        }
    }

    /// <summary>
    /// まだ取得していない名前 (件数の区分の「未取得」と同じもの) を、サーバー側の更新日時の新しい順に、最大 <paramref name="max"/> 件返す。
    /// このアプリをやめて、ほかの道具 (WinSCP など) で手で取得するときに、先に救う画像を知るための一覧。
    /// </summary>
    /// <remarks>
    /// 追跡している名前を 1 回なめて、新しい方から <paramref name="max"/> 件だけを残す (全体を並べ替えない)。
    /// サーバーにも保存先にも問い合わせない。5 万件を追跡していても、1 回が 1 ミリ秒の程度。
    /// </remarks>
    public NotFetchedList GetNotFetched(int max = 200)
    {
        var limit = Math.Max(0, max);
        lock (_gate)
        {
            // いちばん古いものを先頭に置く小さい山。max 件を超えたら、先頭 (残した中で、いちばん古いもの) を捨てる。
            var newest = new PriorityQueue<TrackedFile, (DateTime Modified, string Name)>(NotFetchedOrder.Instance);
            var total = 0;
            foreach (var file in _files.Values)
            {
                if (!IsPending(file.State) || _verifying.Contains(file))
                {
                    continue;
                }

                total++;
                if (limit == 0)
                {
                    continue;
                }

                var key = (file.LastWriteTimeUtc, file.Name);
                if (newest.Count < limit)
                {
                    newest.Enqueue(file, key);
                }
                else if (newest.TryPeek(out _, out var oldest) && NotFetchedOrder.Instance.Compare(key, oldest) > 0)
                {
                    newest.EnqueueDequeue(file, key);
                }
            }

            var files = new NotFetchedFile[newest.Count];
            for (var i = files.Length - 1; i >= 0; i--)
            {
                var file = newest.Dequeue();
                files[i] = new NotFetchedFile(file.Name, file.Size, file.LastWriteTimeUtc, file.State, file.IsRefetch);
            }

            return new NotFetchedList(files, total);
        }
    }

    /// <summary>未取得の一覧の並び: 更新日時、同じなら名前 (小さい方が古い)。</summary>
    private sealed class NotFetchedOrder : IComparer<(DateTime Modified, string Name)>
    {
        public static readonly NotFetchedOrder Instance = new();

        public int Compare((DateTime Modified, string Name) x, (DateTime Modified, string Name) y)
        {
            var byTime = x.Modified.CompareTo(y.Modified);
            return byTime != 0 ? byTime : string.CompareOrdinal(x.Name, y.Name);
        }
    }

    /// <summary>取得した後でリモートのサイズまたは更新日時が変わっていたファイルの一覧 (画面表示用、最大 200 件)。</summary>
    public IReadOnlyList<ChangedAfterCompletion> GetChangedAfterCompletion()
    {
        lock (_gate)
        {
            return [.. _changed
                .OrderBy(f => f.Name, StringComparer.Ordinal)
                .Take(ChangedListLimit)
                .Select(f => new ChangedAfterCompletion(f.Name, f.SizeAtDownload, f.LastWriteTimeUtcAtDownload, f.RemoteSizeNow, f.RemoteLastWriteTimeUtcNow)
                {
                    Reason = f.ChangeReason,
                    AutoRefetchGivenUp = f.AutoRefetchGivenUp,
                    AutoRefetchWaiting = _autoRefetchPending.Contains(f),
                    Note = f.ChangeNote,
                    Withdrawn = _unpublished.Contains(f),
                })];
        }
    }

    /// <summary>転送待ちの並び順: 更新日時、同じなら名前。</summary>
    private sealed class QueueOrder : IComparer<TrackedFile>
    {
        public static readonly QueueOrder Instance = new();

        public int Compare(TrackedFile? x, TrackedFile? y)
        {
            if (ReferenceEquals(x, y))
            {
                return 0;
            }

            var byTime = x!.LastWriteTimeUtc.CompareTo(y!.LastWriteTimeUtc);
            return byTime != 0 ? byTime : string.CompareOrdinal(x.Name, y.Name);
        }
    }
}

/// <summary>「仕事が入った」ことを待つ側へ知らせる、非同期の合図。</summary>
internal sealed class AsyncSignal
{
    private readonly object _gate = new();
    private TaskCompletionSource? _waiter;
    private bool _signaled;

    public void Set()
    {
        TaskCompletionSource? waiter;
        lock (_gate)
        {
            waiter = _waiter;
            _waiter = null;
            if (waiter is null)
            {
                _signaled = true;
            }
        }

        waiter?.TrySetResult();
    }

    public async Task WaitAsync(TimeSpan timeout, TimeProvider time, CancellationToken cancellationToken)
    {
        Task task;
        lock (_gate)
        {
            if (_signaled)
            {
                _signaled = false;
                return;
            }

            task = (_waiter ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        }

        try
        {
            await task.WaitAsync(timeout, time, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // 時間切れは正常 (再試行の時刻を拾うために定期的に戻る)。
        }
    }
}
