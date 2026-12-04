using SftpWatcher.Core.Sftp;

namespace SftpWatcher.Core;

/// <summary>監視全体の状態 (SPEC 5 章)。</summary>
public enum WatcherState
{
    /// <summary>まだ開始していない、または停止した。</summary>
    Stopped,

    /// <summary>接続中。</summary>
    Connecting,

    /// <summary>監視中。</summary>
    Watching,

    /// <summary>通信が切れ、再接続の時刻を待っている。</summary>
    ReconnectWait,

    /// <summary>停止の指示を受け、進行中の転送の終わりを待っている。</summary>
    Stopping,

    /// <summary>自動では回復できない失敗 (認証、ホスト鍵、保存先) で止まった。</summary>
    Error,

    /// <summary>
    /// 接続するのに人の入力 (ワンタイムコードなど) が要るので、接続を試みずに待っている。監視そのものは生きている
    /// (取得済みのファイルと履歴はそのまま)。<see cref="WatcherController.ResumeAuthentication"/> で、その場から再開する。
    /// </summary>
    AuthenticationRequired,

    /// <summary>
    /// 保存先に書けないので、待機している (外付けのドライブが外れた、共有が切れた)。転送・採用・差し替え・掃除は止めてあり、
    /// 接続も張っていない。一定の間隔で保存先を確かめ、監視を始めたときと同じ保存先が戻ったら、保存先の準備からやり直して続ける。
    /// 別の媒体や空のフォルダでは再開しない (新しいフォルダも作らない)。利用者の操作は要らない (元の媒体を戻すだけ)。
    /// </summary>
    DestinationUnavailable,
}

/// <summary>確定したファイル 1 件の記録 (通知・計測用)。</summary>
/// <param name="Name">ファイル名。</param>
/// <param name="LocalPath">確定したローカルのパス。</param>
/// <param name="Size">バイト数。</param>
/// <param name="SinceDiscovery">最初に見つけてから確定するまでの時間。</param>
/// <param name="QueueDwell">転送待ちに入ってから転送が始まるまでの時間。</param>
/// <param name="TransferTime">転送 (検証と確定を含む) にかかった時間。</param>
/// <param name="IsBacklog">監視を始める前から溜まっていたファイルか。</param>
public sealed record CompletedFile(string Name, string LocalPath, long Size, TimeSpan SinceDiscovery, TimeSpan QueueDwell, TimeSpan TransferTime, bool IsBacklog)
{
    /// <summary>
    /// 取り直し (以前に取得した同じ名前のファイルが、サーバー側で後から変わっていた) なら true。
    /// 受け取る側は、同じ名前の画像を既に読んでいたら、読み直すこと。
    /// </summary>
    public bool IsRefetch { get; init; }

    /// <summary>取り直しのうち、アプリが自動で行ったものなら true (利用者の指示によるものは false)。</summary>
    public bool IsAutoRefetch { get; init; }

    /// <summary>取り直しで、古い方を退避した先 (退避して置き換えたとき)。</summary>
    public string? PreviousVersionPath { get; init; }
}

/// <summary>画面に出す、ある時点の状況。</summary>
public sealed record WatcherStatus
{
    public WatcherState State { get; init; }

    /// <summary>状態の補足 (エラーの理由、再接続までの秒数など)。</summary>
    public string? Detail { get; init; }

    /// <summary>
    /// <see cref="WatcherState.AuthenticationRequired"/> のとき、答えられなかったサーバーの質問文 (分からなければ null)。
    /// </summary>
    public string? AuthenticationQuestion { get; init; }

    /// <summary>いま張っている SFTP 接続の数 (監視と転送を 1 本にまとめているときは 1)。接続していなければ 0。</summary>
    public int ConnectionCount { get; init; }

    public RemoteDirectoryState DirectoryState { get; init; }

    public TrackerCounts Counts { get; init; }

    public bool ScanInProgress { get; init; }

    public int ScanProgress { get; init; }

    public DateTime? LastSuccessfulScan { get; init; }

    public TimeSpan? LastScanDuration { get; init; }

    public TimeSpan? ActualScanInterval { get; init; }

    public bool? PipelinedListing { get; init; }

    public double BytesPerSecond { get; init; }

    public long TotalBytes { get; init; }

    public int FilesDownloaded { get; init; }

    public int Errors { get; init; }

    public bool DiskSpaceLow { get; init; }

    /// <summary><see cref="DiskSpaceLow"/> のときの、保存先の空き (バイト)。足りている・測れなかったときは null。</summary>
    public long? DiskFreeBytes { get; init; }

    /// <summary>保存先に残しておく空き (<see cref="WatchOptions.MinimumFreeSpace"/>)。空きが足りないときの文に添える。</summary>
    public long MinimumFreeSpace { get; init; } = WatchOptions.DefaultMinimumFreeSpace;

    public string? LatestName { get; init; }

    public string? LatestPath { get; init; }

    public DateTime? LatestCompletedUtc { get; init; }

    /// <summary>監視開始後に現れたファイルの、発見からローカル確定までの秒数 (中央値, 95 パーセンタイル, 最大, 件数)。</summary>
    public (double Median, double P95, double Max, int Count) Availability { get; init; }

    /// <summary>直近の走査で、対象の名前に合うのにシンボリックリンクだったために取得しなかった件数。</summary>
    public int SkippedSymlinks { get; init; }

    /// <summary>直近の走査で種別や属性を確認できず保留した対象名の数。</summary>
    public int UnknownEntries { get; init; }

    /// <summary>
    /// 直近の走査で、中を読めなかったサブフォルダの数 (読む権限が無い・読むと続けて接続が切れる、など)。その中のファイルは取得できていない。
    /// </summary>
    public int UnreadableFolders { get; init; }

    /// <summary><see cref="UnreadableFolders"/> のうち 1 つ (取得元からの相対パス)。無ければ null。</summary>
    public string? UnreadableFolderExample { get; init; }

    /// <summary><see cref="UnreadableFolders"/> のうち、名前順で最後の数個の、名前と理由 (「100006: 読む権限がありません …」)。</summary>
    public IReadOnlyList<string> UnreadableFolderReasons { get; init; } = [];

    /// <summary>直近の走査で、対象の名前に合ったシンボリックリンクの件数 (取得の対象にしたもの)。</summary>
    public int Symlinks { get; init; }

    /// <summary>直近の走査で、リンクの先を読めない・通常のファイルではないために取得できなかったリンクの件数。</summary>
    public int UnresolvedSymlinks { get; init; }

    public int UnverifiedCompletedLinks { get; init; }

    /// <summary>転送待ちの中で最も長く待っているものの待ち時間。</summary>
    public TimeSpan LongestQueueWait { get; init; }

    /// <summary>
    /// 監視を始めた後に現れたファイルのうち、転送待ちで最も長く待っているものの待ち時間。
    /// これが伸びていくなら、転送が画像の生成に追いついていない。
    /// </summary>
    public TimeSpan LongestLiveQueueWait { get; init; }

    /// <summary>
    /// 新しい画像の転送待ちの見立て (減っているか、窓 2 つ続けて増えているか)。見張りの周期 (5 秒) で Core が決める。
    /// 画面・ログ・知らせは、待ちの長さだけでなく、これを使う (待ちが長いだけで「追いついていない」「同時転送数を上げて」と言わないため)。
    /// </summary>
    public TransferBacklog Backlog { get; init; } = TransferBacklog.None;

    /// <summary>いまの安定待ち (設定値。取得した後で内容が変わったファイルを見つけて自動で延ばした後は、その値)。</summary>
    public TimeSpan StabilityInterval { get; init; }

    /// <summary>
    /// 安定待ちを自動で延ばしているあいだ、そのことと理由 (延ばしていなければ null)。
    /// 新しい画像の取得がその分遅れるので、画面では、ほかの知らせがあっても常に出す。
    /// </summary>
    public string? StabilityNote { get; init; }

    /// <summary>アプリが自動で行っている、そのほかの調整 (何を、なぜ)。無ければ空。</summary>
    public IReadOnlyList<string> Adjustments { get; init; } = [];

    /// <summary>
    /// 一覧取得の計測から見たサーバーの判定 (1 行の文)。例: 「サーバーの判定: 通常 (1 万件の一覧 0.4 秒、1 応答 100 件、往復 5 ms、リンク 0 件)」。
    /// まだ走査が終わっていない、または計測が無ければ null。
    /// </summary>
    public string? ServerProfile { get; init; }

    /// <summary>
    /// 一覧の取得に時間がかかるサーバーで、新しい画像を早く見つける仕組みの状態 (いまの使い方と理由、名前だけの一覧を試した結果)。
    /// 監視していなければ null。
    /// </summary>
    public FastDiscoveryStatus? FastDiscovery { get; init; }

    /// <summary>
    /// 取得した後の内容の読み直しにかかった時間 (直近の 1 回ぶん / この監視の中での最大)。走査時間には含めていない。
    /// </summary>
    public TimeSpan? LastContentRecheckDuration { get; init; }

    public TimeSpan MaxContentRecheckDuration { get; init; }

    /// <summary>
    /// 取得した後の内容の読み直しのうち、予定の時刻 (取得の 10 秒後・60 秒後) を過ぎたのに、まだ確かめていない件数。
    /// サーバーの応答が遅いと、走査のたびに確かめられる数が限られ、ここに溜まる。0 なら、追いついている。
    /// </summary>
    public int ContentRecheckBacklog { get; init; }

    /// <summary><see cref="ContentRecheckBacklog"/> の中で、予定の時刻を最も長く過ぎているものの遅れ (無ければ 0)。</summary>
    public TimeSpan ContentRecheckOldestDelay { get; init; }

    /// <summary>
    /// 直近の走査の後の補助の確認 (内容の読み直し、取り直しのための内容の見本) で、時間の予算 (走査の間隔の半分か 10 秒の小さい方) を
    /// 使い切ったために、次の機会へ回した件数。新しい画像の発見を遅らせないための制限で、0 でない状態が続くなら、サーバーの応答が遅い。
    /// </summary>
    public int AuxiliaryChecksDeferred { get; init; }

    /// <summary>
    /// 取得後に「サーバー側が変わった」と分かり、まだ解決していない (新しい版を完成名に置いていない・全量が同じと確かめていない) ものの件数。
    /// 履歴に残してあるので、停止・再開をまたいで数え続ける。「サーバー側で更新 N」の表示に使う。
    /// </summary>
    public int UnresolvedChanges { get; init; }

    /// <summary>
    /// サーバー側が変わったことを取得の履歴に書けず、取り直しを保留しているものの件数 (保存先の空き・権限の問題)。0 でなければ、要対応。
    /// </summary>
    public int ChangeRecordFailures { get; init; }

    /// <summary>
    /// 完成名を差し替えた (取り直した新しい版に置き換えた) のに、訂正の一覧 (<c>.sftpwatcher\corrections.tsv</c>) に書けていない件数。
    /// 0 でなければ要対応: 解析の側に「この名前は読み直しが要る」が伝わっていない (ほかのプログラムが一覧を開いている、保存先に書けない)。
    /// 走査のたびに書き直し、書ければ 0 に戻る。止まるまでに書けなくても、次の起動で書く。
    /// </summary>
    public int CorrectionsUnwritten { get; init; }

    /// <summary>
    /// 接続先の書き方が、この保存先を前に使ったときと違い、ホスト鍵の一致で同じ取得元と判定した実行なら、前の書き方 (「ホスト:ポート」)。
    /// そうでなければ null。このとき、取得済みの画像がサーバー側で変わっても、自動では取り直さない (要確認に残す。新しい名前は通常どおり取得)。
    /// </summary>
    public string? SourceAliasBefore { get; init; }

    /// <summary><see cref="SourceAliasBefore"/> と組の、今回の書き方 (「ホスト:ポート」)。</summary>
    public string? SourceAliasNow { get; init; }

    /// <summary><see cref="LastSuccessfulScan"/> と同じ時刻の UTC 版 (経過時間の計算と、記録に使う)。</summary>
    public DateTime? LastSuccessfulScanUtc { get; init; }

    /// <summary>
    /// 監視中に新しく見つけた画像が、最後に手元へ確定した時刻 (UTC)。まだ 1 件も無ければ null。
    /// 監視を始めたときに溜まっていた分・再接続の直後の追い付き分・履歴からの再発見・取り直し・照合しての採用では進まない。
    /// </summary>
    public DateTime? LastNewArrivalSavedUtc { get; init; }

    /// <summary>この監視の中で確定した新着の数 (<see cref="LastNewArrivalSavedUtc"/> を進めた回数)。</summary>
    public int NewArrivalsSaved { get; init; }

    /// <summary>
    /// いまの接続で、一覧を最後まで読めたことがあるか。初回と再接続の直後は false
    /// (画面は、これが true になってから「監視中」と表示する)。
    /// </summary>
    public bool ScanSucceededThisConnection { get; init; }

    /// <summary>
    /// リモートを読めない回が続いて、取得した後の内容の読み直しをあきらめた件数 (この監視での累計)。
    /// その画像は、取得した後で内容が変わっていないかを、確かめられていない。
    /// </summary>
    public int ContentRechecksAbandoned { get; init; }

    /// <summary>
    /// 内容の読み直しが追いつかず、読み直さずに済ませた件数 (生成が速すぎるとき。新しいものを優先して残している。この監視での累計)。
    /// </summary>
    public int ContentRechecksDropped { get; init; }

    /// <summary>取得した後でサーバー側が変わったファイルを、自動で取り直した件数 (取り直しを終えたもの。この監視での累計)。</summary>
    public int AutoRefetched { get; init; }

    /// <summary>取り直し (自動と手動) で、古い方を <c>.sftpwatcher\replaced</c> へ退避して置き換えた件数。</summary>
    public int RefetchReplaced { get; init; }

    /// <summary>
    /// 取り直した新しい版を pending に置いたまま、利用者の確認を待っている件数 (入れ替えから手を引いた: ほかのソフトが開いていた、
    /// 内容が履歴と違った、置き換えに失敗した)。保存先にあるのは古い版。理由は <see cref="RefetchAttention"/> に出る。
    /// </summary>
    public int RefetchHeldForUser { get; init; }

    /// <summary>上限の回数まで自動で取り直しても変わり続け、自動の取り直しをやめた件数 (「取得後に変わったもの」に残っている)。</summary>
    public int AutoRefetchGivenUp { get; init; }

    /// <summary>自動の取り直しが進行中、または順番・間隔を待っている件数。</summary>
    public int AutoRefetchInProgress { get; init; }

    /// <summary>取り直しが多すぎると判定して、自動の取り直しを止めているか (この監視の間)。手動の取り直しはできる。</summary>
    public bool AutoRefetchSuspended { get; init; }

    /// <summary>
    /// 自動の取り直しを止めている理由 (止めていなければ null)。一度に多数が変わった、一定時間の累計が多い、取得済みに対する割合が高い、のどれか。
    /// </summary>
    public string? AutoRefetchSuspendReason { get; init; }

    /// <summary>
    /// 保存先の空きが少ないために、転送を保留している自動の取り直しの件数 (新しい画像のための余裕を残している)。
    /// 新しい画像の取得は続いている。空きが戻れば、自動で再開する。
    /// </summary>
    public int AutoRefetchHeldForSpace { get; init; }

    /// <summary>
    /// 退避した古い版 (<c>.sftpwatcher\replaced</c>) の件数。このアプリは自動では消さないので、増え続ける
    /// (起動のときに数え、その後は退避するたびに足す)。
    /// </summary>
    public int ReplacedFiles { get; init; }

    /// <summary>退避した古い版の、合計の大きさ (バイト)。</summary>
    public long ReplacedBytes { get; init; }

    /// <summary>
    /// 見張りの記録: 進行中の処理のうち、いちばん長く進んでいないもの (段階・接続・対象・進んでいない時間)。
    /// 進行中の処理が無い (対象が無い、走査の休み、認証の入力待ち、容量待ち、保存先の待機など、正常な待ち) なら null。
    /// </summary>
    public ActivitySnapshot? LongestIdle { get; init; }

    /// <summary>
    /// 通信の処理 (接続・一覧・属性・受信・接続の後始末) が、設計値 (120 秒) を超えて進んでいないときの知らせ
    /// (「通信が進んでいません: 「一覧の取得」が 130 秒進んでいません (監視用、/data/run1)。…」)。そうでなければ null。
    /// 表示と記録だけで、アプリはこれを理由に打ち切りや再接続をしない。新しい画像が来ないだけでは、出ない。
    /// 遅くてもバイトが増えている転送、項目が届き続けている長い一覧、保存先の側の遅さでも、出ない。
    /// </summary>
    public string? StallNote { get; init; }

    /// <summary><see cref="StallNote"/> の対象 (段階・接続・対象・進んでいない時間)。知らせが無ければ null。</summary>
    public ActivitySnapshot? Stalled { get; init; }

    /// <summary>
    /// 保存先の側の処理 (書き込み・ディスクへの書き出し・改名と記録・一覧の項目の処理は 5 分、保存先の準備は 10 分) が
    /// 進んでいないときの知らせ (「保存先の処理が進んでいません: …」)。通信の知らせ (<see cref="StallNote"/>) とは別に出す。
    /// </summary>
    public string? LocalStallNote { get; init; }

    /// <summary>
    /// 件数などの集計が、いまの値ではなく前回の写しである (保存先や取得の状態を読む処理が、短い待ち時間のうちに戻らなかった。
    /// 保存先が固まっていると起こる)。見張りの記録 (<see cref="LongestIdle"/>・<see cref="StallNote"/>) は、このときも今の値。
    /// </summary>
    public bool CountsAreStale { get; init; }

    /// <summary>受信が進んでいるのに転送が時間切れになり、1 件も取得できなかった接続が、続けて何回あったか (取得できたら 0 に戻る)。</summary>
    public int RepeatedTransferTimeouts { get; init; }

    /// <summary><see cref="RepeatedTransferTimeouts"/> が 2 回以上のときの知らせ (「転送が…時間切れを繰り返していて、1 件も取得できていません」)。</summary>
    public string? RepeatedTransferTimeoutNote { get; init; }

    /// <summary>
    /// 終わるのを待っている処理が残っているときの知らせ (何の終わりを、何秒待っているか)。残っていなければ null。
    /// 例: 「打ち切った処理の終わりを待っています: 走査、転送 1 (転送用 1) (35 秒)。…」「接続を閉じています: 監視用 (12 秒)。…」。
    /// これが出ている間は、次の接続を始めず、状態も「停止」にならない (止めた処理が実際に終わるまで、止まったと表示しない)。
    /// 停止・強制中断の直後と、接続が使えなくなった直後に、短い時間だけ出るのは正常。長く続くときは、応答の無い接続や
    /// 固まった保存先で、取り消しが効いていない。
    /// </summary>
    public string? UnfinishedNote { get; init; }

    /// <summary>
    /// いま、監視と転送を 1 本の接続で行っているか (設定で選んだとき、または「自動」で、利用者が質問に答えた・サーバーの案内の後で
    /// 承認を待ったと思われる接続のとき)。実際の接続の本数は <see cref="ConnectionCount"/>。接続していなければ false。
    /// </summary>
    public bool SharedConnection { get; init; }

    /// <summary>
    /// いまの実効の、同時に転送する数 (転送用の接続をまたいだ合計)。設定どおりなら、接続あたりの数 × 接続の本数。
    /// 監視と転送を 1 本の接続で行っているとき、遅い回線で自動的に控えたときは、設定より小さい。
    /// </summary>
    public int EffectiveTransferConcurrency { get; init; }

    /// <summary>転送用の接続の応答待ち (遅い回線で自動的に延ばしたときは、設定より長い)。</summary>
    public TimeSpan TransferOperationTimeout { get; init; }

    /// <summary>
    /// 遅い回線で、同時に転送する数を抑えた・転送の応答待ちを延ばしたときの、内容と理由 (1 行の文)。調整していなければ null。
    /// 同じ文が <see cref="Adjustments"/> にも入る。
    /// </summary>
    public string? TransferThrottleNote { get; init; }

    /// <summary>
    /// 自動の取り直しについて、画面に出す 1 行の文 (何件取り直したか、古い方をどうしたか、やめたものがあるか)。
    /// 知らせることが無ければ null。
    /// </summary>
    public string? RefetchNote { get; init; }

    /// <summary>
    /// サーバー側が変わったが、自動では置き換えなかったもの (利用者の確認が要る)。「名前: 理由」の形で、多いときは先頭の 20 件。
    /// 理由は、上限の回数まで取り直しても変わり続ける、サーバー側の版の方が小さい、サーバー側の内容を読めない、など。
    /// </summary>
    public IReadOnlyList<string> RefetchAttention { get; init; } = [];

    /// <summary>
    /// <see cref="RefetchAttention"/> のうち、保存先の側だけにある知らせ (追跡の側に理由が無い名前: 読めない途中の跡、退避した版の確かめ、
    /// 追跡していない確認待ち) の件数。画面は、自動の取り直しを止めているときも、これを要確認に数える。
    /// </summary>
    public int RefetchStoreOnlyAttention { get; init; }

    /// <summary>追跡の側の理由 (自動では置き換えなかったもの) の件数。<see cref="RefetchAttention"/> の表示の上限で切る前の数。</summary>
    public int RefetchTrackedAttention { get; init; }
}

/// <summary>
/// 監視のライフサイクルをまとめる: 接続、走査と転送の起動、切断時の再接続、停止。
/// </summary>
/// <remarks>
/// 監視用に 1 本、転送用に <see cref="WatchOptions.TransferConnections"/> 本の SFTP 接続を張る。
/// どれかが切れたら全部を畳み、間隔を広げながら (2, 4, 8, ... 最大 60 秒) 張り直す。張り直した後は全件を走査し直すので、
/// 切れている間に現れたファイルも取りこぼさない。認証の失敗とホスト鍵の不一致は、繰り返しても直らないので自動では再試行しない。
/// <para>
/// 利用者が質問 (ワンタイムコード等) に答えて入った接続では、監視と転送を 1 本の接続で行う (<see cref="ConnectionSharing"/>)。
/// 2 本目を張ると、もう一度コードを求められるため。1 本でも、切れたら全部を畳んで張り直すのは同じ。
/// </para>
/// <para>
/// 無人の再接続で人の入力が要る質問が来たら、再試行を繰り返さず <see cref="WatcherState.AuthenticationRequired"/> で待つ。
/// </para>
/// </remarks>
public sealed class WatcherController : IAsyncDisposable
{
    private static readonly int[] BackoffSeconds = [2, 4, 8, 16, 32, 60];

    /// <summary>
    /// 認証の途中で接続が切られる・応答が途絶えることが、この回数続いたときの扱いを変える境目。
    /// この監視でまだ一度も認証が通っていなければ、止める (誤った資格情報を出し続けてアカウントをロックさせないため)。
    /// 一度でも通っていれば、止めずに、間隔を大きく空けて (<see cref="AuthenticationDropBackoffMinutes"/>) 続ける。
    /// </summary>
    internal const int MaxAuthenticationDrops = 3;

    /// <summary>
    /// 認証が通った実績のある監視で、認証の途中の切断・無応答が続いたときの、次に試すまでの待ち時間 (分)。最後の値で頭打ち。
    /// </summary>
    /// <remarks>
    /// 数日の無人運転を、サーバーや回線の一時的な不調で止めたままにしないため、止めずに続ける。ただし、間隔は大きく空ける:
    /// 資格情報を出す回数を抑えるためと、OpenSSH 9.8 以降の PerSourcePenalties (認証を終えずに切れた接続ごとに罰点が付き、
    /// 積もると最長 10 分ほど接続を断られる) に、短い間隔の再接続で罰点を積み増さないため。
    /// </remarks>
    internal static readonly int[] AuthenticationDropBackoffMinutes = [1, 5, 15];

    /// <summary>利用者が入力した答えで認証できないことが、この回数続いたら、入力を促すのをやめて止まる。</summary>
    internal const int MaxRejectedAnswers = 2;

    /// <summary>
    /// 監視と転送を 1 本の接続で行うときの、同時に転送する数の上限。
    /// </summary>
    /// <remarks>
    /// 1 本の接続では、一覧や属性の応答が、転送中のデータの後ろに並ぶ。SSH.NET は 1 件のダウンロードにつき最大 100 個
    /// (約 3.2 MB) の読み出しを先行して要求するので、同時に N 件を転送していると、応答は最大で約 N × 3.2 MB の後ろになる。
    /// 応答待ち (既定 60 秒) の間にそれだけ運べない回線では、一覧取得が時間切れになって接続全体を畳み、転送もやり直しになる。
    /// 実測 (帯域を 1.6 Mbit/s に絞った中継、8 MB のファイル): 同時 4 件では一覧取得の時間切れを繰り返して 200 秒で 0 件、
    /// 同時 2 件と 1 件では時間切れなしで帯域いっぱい (170 秒で 3〜4 件) に取得できた。
    /// 1 本にまとめるのは、人が質問に答えて入った接続 (畳むと、また人の入力が要る) なので、畳まないことを優先して 2 件に抑える。
    /// 速い回線では、同時 4 件より転送が遅くなることがある (その場合は、接続を分ける設定にすれば上限は掛からない)。
    /// </remarks>
    public const int MaxSingleConnectionTransfers = 2;

    /// <summary>転送を同時にいくつ動かすか。</summary>
    internal static int TransferWorkers(WatchOptions options, bool single, int transferConnections) =>
        single ? Math.Min(options.TransferConcurrency, MaxSingleConnectionTransfers) : options.TransferConcurrency * transferConnections;

    /// <summary>
    /// 利用者の操作 (開始・再開) の後、この時間のうちに行う接続では、質問画面を開いてよい。
    /// 過ぎた後の接続は無人とみなし、人の入力が要る質問が来たら待ちの状態に入る。
    /// </summary>
    internal static readonly TimeSpan AttendedWindow = TimeSpan.FromMinutes(5);

    /// <summary>保存先に書けなくなって待機している間、保存先を確かめる間隔。</summary>
    internal static readonly TimeSpan DestinationCheckInterval = TimeSpan.FromSeconds(10);

    /// <summary>
    /// 接続が使えなくなって打ち切った後、残りの処理がこの時間で終わらなければ、状態を「監視中」から変えて、待っていることを出す。
    /// </summary>
    internal static readonly TimeSpan UnfinishedGrace = TimeSpan.FromSeconds(3);

    /// <summary>保存先を確かめる処理が、この時間で戻らなければ、「戻らない」と表示して次の周期まで待つ (新しい確かめは積まない)。</summary>
    internal static readonly TimeSpan DestinationCheckGrace = TimeSpan.FromSeconds(3);

    /// <summary>保存先を確かめる手段 (試験で差し替える)。</summary>
    internal IDestinationProbe DestinationProbe { get; init; } = Core.DestinationProbe.Instance;

    /// <summary>試験用: 集計を読む直前に呼ぶ (保存先のロックが戻らない状況を作る)。</summary>
    internal Action? BeforeStatusRead { get; init; }

    /// <summary>試験用: 保存先が戻った後のやり直しで、古い保存先を閉じる直前に呼ぶ (閉じる処理が戻らない状況を作る)。</summary>
    internal Action<LocalFileStore>? BeforeRestartDispose { get; init; }

    /// <summary>試験用: 保存先の空き容量を尋ねる手段 (null なら OS に尋ねる)。</summary>
    internal Func<long>? AvailableSpace { get; init; }

    private readonly WatchOptions _options;

    // すべてのファイルを取得するか (名前の決まりが「*」)。そのときは「新着保存」の時刻を、画像の拡張子のファイルでだけ進める。
    private readonly bool _allFiles;

    /// <summary>監視の対象の名前の条件 (取得するファイルの名前・取得しないファイルの名前)。保存先の記録から出す知らせを、対象の名前に絞る。</summary>
    private readonly FileNameFilter _nameFilter;
    private readonly ISftpSessionFactory _factory;
    private readonly IWatcherLog _log;
    private readonly TimeProvider _time;
    private readonly WatcherMetrics _metrics;
    private readonly CancellationTokenSource _stop = new();
    private readonly CancellationTokenSource _abort = new();
    private readonly object _gate = new();

    private readonly bool _ownsAuthenticationMemory;
    private readonly TransferThrottle _throttle;
    private readonly ActivityWatch _watch;
    private int _effectiveTransfers;
    private bool _sharedConnection;
    private string? _destinationId;
    private LocalFileStore? _verifiedStore;

    // この監視 (実行) の ID。保存先の実行中の印に書き、同じ監視の中で保存先を作り直したときに見分ける。
    private readonly string _runId = Guid.NewGuid().ToString("N");

    // 保存先に書けなくなった時刻 (保存先の時計 = DateTime.UtcNow)。作り直した保存先の、再開の後の読み直しの範囲に使う。
    private DateTime? _destinationLostUtc;

    // 作り直しの準備の間だけ: 信頼してよい実行中の印の ID と、前の保存先を使うのをやめた時刻。
    private (string? TrustedRun, DateTime? StoppedUtc)? _restart;
    private readonly object _viewGate = new();
    private StatusView _view = StatusView.Empty;
    private Thread? _viewThread;
    private long _viewRequested;
    private long _viewCompleted;
    private string? _stallKey;
    private string? _localStallKey;
    private volatile bool _viewLive;
    private Waiting? _waiting;
    private ITimer? _watchTimer;
    private ConnectionSettings _connection;
    private LocalFileStore? _store;
    private FileStateTracker? _tracker;
    private RemoteMonitor? _monitor;
    private Task? _run;
    private WatcherState _state = WatcherState.Stopped;
    private string? _detail;
    private string? _authenticationQuestion;
    private TaskCompletionSource? _resume;
    private DateTimeOffset _attendedUntil = DateTimeOffset.MinValue;
    private int _authenticationDrops;
    private bool _everAuthenticated;
    private bool _lastConnectionNeededHuman;
    private string? _lastHumanQuestion;
    private int _rejectedAnswers;
    private int _connectionCount;
    private int _connectAttempts;

    public WatcherController(WatchOptions options, ISftpSessionFactory factory, IWatcherLog? log = null, TimeProvider? time = null)
    {
        _options = options;
        _nameFilter = FileNameFilter.For(options);
        _allFiles = _nameFilter.MatchesAll;

        // 利用者が質問画面で答えたパスワードの質問を、この監視の間だけ覚える (無人の再接続のため)。
        _ownsAuthenticationMemory = options.Connection.AuthenticationMemory is null;
        _connection = _ownsAuthenticationMemory
            ? options.Connection with { AuthenticationMemory = new AuthenticationMemory() }
            : options.Connection;
        _factory = factory;
        _log = log ?? NullLog.Instance;
        _time = time ?? TimeProvider.System;
        _metrics = new WatcherMetrics(_time);
        _watch = new ActivityWatch(_time);

        // 認証の途中でサーバーが出した案内 (「スマートフォンで承認してください」など) を、状態の補足にも出す
        // (画面が案内の受け口を持たなくても、何を待っているのかが分かるように)。もとの受け口にも、そのまま渡す。
        var notices = _connection.AuthenticationNoticeHandler;
        _connection = _connection with
        {
            AuthenticationNoticeHandler = notice =>
            {
                NoteAuthenticationNotice(notice);
                notices?.Invoke(notice);
            },
        };
        _throttle = new TransferThrottle(options.TransferConcurrency * options.TransferConnections, options.Connection.OperationTimeout, _time);
        _effectiveTransfers = options.TransferConcurrency * options.TransferConnections;
    }

    /// <summary>ファイルを 1 つ確定するたびに呼ばれる。転送のスレッドから呼ばれる。</summary>
    public event Action<CompletedFile>? FileCompleted;

    /// <summary>状態が変わるたびに呼ばれる。画面のスレッドではないスレッドから呼ばれる。</summary>
    public event Action<WatcherState, string?>? StateChanged;

    public WatcherMetrics Metrics => _metrics;

    public WatchOptions Options => _options;

    public WatcherState State
    {
        get
        {
            lock (_gate)
            {
                return _state;
            }
        }
    }

    /// <summary>監視が終わる (停止、または回復できない失敗) と完了する。</summary>
    public Task Completion => _run ?? Task.CompletedTask;

    /// <summary>設定の誤りを調べる。問題が無ければ空。</summary>
    public static IReadOnlyList<string> Validate(WatchOptions options)
    {
        var problems = new List<string>();
        if (string.IsNullOrWhiteSpace(options.Connection.Host))
        {
            problems.Add("サーバー名を入力してください。");
        }

        if (options.Connection.Port is < 1 or > 65535)
        {
            problems.Add("ポート番号が正しくありません。");
        }

        if (string.IsNullOrWhiteSpace(options.Connection.UserName))
        {
            problems.Add("ユーザー名を入力してください。");
        }

        // パスワードも鍵も無くても、質問に答える手段があれば接続を試せる (ワンタイムコードだけで入るサーバー)。
        if (string.IsNullOrEmpty(options.Connection.Password) && string.IsNullOrWhiteSpace(options.Connection.PrivateKeyPath)
            && options.Connection.InteractivePromptHandler is null)
        {
            problems.Add("パスワードまたは秘密鍵を指定してください。");
        }

        if (string.IsNullOrWhiteSpace(options.RemoteDirectory) || !options.RemoteDirectory.StartsWith('/'))
        {
            problems.Add("リモートのディレクトリは / で始まる絶対パスで指定してください。");
        }

        if (string.IsNullOrWhiteSpace(options.LocalDirectory))
        {
            problems.Add("保存先のフォルダを指定してください。");
        }
        else if (!Path.IsPathFullyQualified(options.LocalDirectory))
        {
            problems.Add("保存先のフォルダは絶対パスで指定してください。");
        }

        if (options.ScanInterval < TimeSpan.FromSeconds(1))
        {
            problems.Add("監視間隔は 1 秒以上にしてください。");
        }

        if (options.StabilityInterval < TimeSpan.Zero)
        {
            problems.Add("完成判定の待ち時間が正しくありません。");
        }

        if (options.TransferConcurrency is < 1 or > 64 || options.TransferConnections is < 1 or > 8)
        {
            problems.Add("転送の並列度が正しくありません。");
        }

        if (options.ExpectedFileSize is <= 0)
        {
            problems.Add("期待サイズは 1 バイト以上で指定してください。");
        }

        return problems;
    }

    /// <summary>監視を始める。すぐに戻り、接続以降は裏で進む。</summary>
    public void Start()
    {
        string? note;
        lock (_gate)
        {
            if (_run is not null)
            {
                throw new InvalidOperationException("この監視は既に開始されています。やり直すときは新しい WatcherController を作ってください。");
            }

            // 呼び出しから戻った時点で「動いている」状態に見えるようにする
            // (裏の処理が走り出す前に状態を読まれて、止まっていると誤解されないように)。
            note = SetStateLocked(WatcherState.Connecting, "準備しています");
            _diagnosticRun = DiagnosticContext.Run;
            _run = Task.Run(RunAsync);
        }

        LogState(note);
    }

    // 監視を始めたときの実行の番号 (停止の指示を、別の流れから受けたときも、同じ実行の行として記録する)。
    private int _diagnosticRun;

    /// <summary>
    /// 監視を止める。
    /// </summary>
    /// <param name="force">
    /// false (標準): 新しい走査と転送を止め、進行中の転送が終わるのを待つ。未開始の転送待ちは捨てる。
    /// true (強制): 進行中の転送も打ち切る。途中までの一時ファイルは完成扱いにしない。
    /// </param>
    public async Task StopAsync(bool force = false)
    {
        // 画面の操作など、実行の外から呼ばれても、詳しいログでは監視の実行の番号で追えるようにする
        // (async のメソッドの中で変えるので、呼び出し側には漏れない)。
        if (DiagnosticContext.Run == 0 && _diagnosticRun > 0)
        {
            _ = DiagnosticContext.EnterRun(_diagnosticRun);
        }

        Task? run;
        string? note = null;
        WatcherState before;
        lock (_gate)
        {
            run = _run;
            before = _state;
            if (run is null || run.IsCompleted)
            {
                return;
            }

            if (_state is not (WatcherState.Error or WatcherState.Stopped))
            {
                note = SetStateLocked(WatcherState.Stopping, force ? "転送を打ち切っています" : "進行中の転送の完了を待っています");
            }
        }

        _log.DetailInfo($"停止の指示を受けました (強制: {DiagnosticText.YesNo(force)}、そのときの状態 {before})。");
        LogState(note);
        var stopping = _time.GetTimestamp();
        _stop.Cancel();
        if (force)
        {
            // 打ち切りの合図の前に、公開の入口を閉じる。取り消しを見ない転送が、強制中断の後で画像を完成名にしてしまうのを防ぐ
            // (既に入口を通った 1 件は、最後まで書き終える)。入場済みが 0 になるのを待つのは、実行ループの終わり (保存先を閉じる前)。
            _store?.ClosePublishing();
            _abort.Cancel();
        }

        // 実行ループが終わる (= 走査・転送・接続の後始末・保存先の後始末が、すべて実際に終わる) まで戻らない。
        // 終わるまで、状態は「停止中」のままで、何を待っているかは WatcherStatus.UnfinishedNote に出る。
        await run.ConfigureAwait(false);
        _log.DetailInfo($"停止の指示から、すべての処理が終わるまで {DiagnosticText.Seconds(_time.GetElapsedTime(stopping))}。");
    }

    /// <summary>終わるのを待っている処理 (何を、いつから。残りは、状態を読むたびに数え直す)。</summary>
    private sealed record Waiting(Func<string> What, long Since, Func<IReadOnlyList<string>> Remaining)
    {
        public string? Describe(TimeProvider time)
        {
            var remaining = Remaining();
            return remaining.Count == 0
                ? null
                : $"{What()}: {string.Join("、", remaining)} ({time.GetElapsedTime(Since).TotalSeconds:F0} 秒)。終わるまで、次の接続は始めず、「停止」の表示にもなりません。";
        }
    }

    private void SetWaiting(Func<string> what, Func<IReadOnlyList<string>> remaining)
    {
        var waiting = new Waiting(what, _time.GetTimestamp(), remaining);
        lock (_gate)
        {
            _waiting = waiting;
        }

        var list = string.Join("、", remaining());
        _waitingShown = list;
        _log.Debug($"終わりを待ちます: {what()}: {(list.Length == 0 ? "(残りなし)" : list)}");
    }

    private void ClearWaiting()
    {
        Waiting? waiting;
        lock (_gate)
        {
            waiting = _waiting;
            _waiting = null;
        }

        _waitingShown = null;
        if (waiting is not null)
        {
            _log.Debug($"待ち終わりました ({DiagnosticText.Seconds(_time.GetElapsedTime(waiting.Since))}): {waiting.What()}");
        }
    }

    // 詳しいログに最後に書いた「終わりを待っている処理」の一覧 (見張りの周期で、変わったら書く)。
    private volatile string? _waitingShown;

    /// <summary>見張りの周期: 終わりを待っている処理の一覧が変わっていたら、詳しいログに書く。</summary>
    private void NoteWaitingProgress()
    {
        Waiting? waiting;
        lock (_gate)
        {
            waiting = _waiting;
        }

        if (waiting is null)
        {
            return;
        }

        var list = string.Join("、", waiting.Remaining());
        if (list != _waitingShown)
        {
            _waitingShown = list;
            _log.DetailInfo($"終わりを待っている処理が変わりました ({DiagnosticText.Seconds(_time.GetElapsedTime(waiting.Since))} 経過): {waiting.What()}: {(list.Length == 0 ? "(残りなし)" : list)}");
        }
    }

    /// <summary>
    /// <see cref="WatcherState.AuthenticationRequired"/> で待っているときに、利用者が入力できるようになったので接続をやり直す。
    /// 次の接続では質問画面を開く。
    /// </summary>
    /// <returns>待っていて、再開できたら true。待っていなければ何もせず false。</returns>
    public bool ResumeAuthentication()
    {
        lock (_gate)
        {
            if (_state != WatcherState.AuthenticationRequired || _resume is null)
            {
                return false;
            }

            MarkAttendedLocked();
            return _resume.TrySetResult();
        }
    }

    private void MarkAttendedLocked() => _attendedUntil = _time.GetUtcNow() + AttendedWindow;

    /// <summary>接続の途中で、サーバーが答えの要らない案内を出した。バナーでなければ、「接続中」の補足に出す。</summary>
    private void NoteAuthenticationNotice(AuthenticationNotice notice)
    {
        if (notice.IsBanner)
        {
            return;
        }

        string? note = null;
        lock (_gate)
        {
            if (_state == WatcherState.Connecting)
            {
                note = SetStateLocked(
                    WatcherState.Connecting,
                    $"サーバーからの案内: 「{LoginPrompts.Sanitize(notice.Text, 120)}」— サーバーの応答を待っています (スマートフォンでの承認などの操作が必要な場合があります)");
            }
        }

        LogState(note);
    }

    /// <summary>人の入力が要るので、再開の指示 (または停止) を待つ。接続は張らず、ファイルにも履歴にも触れない。</summary>
    /// <returns>再開の指示が来たら true、停止なら false。</returns>
    private async Task<bool> WaitForAuthenticationInputAsync(SftpInteractionRequiredException reason, CancellationToken stopToken)
    {
        TaskCompletionSource resume;
        string? note;
        lock (_gate)
        {
            resume = _resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _authenticationQuestion = reason.Question;
            _attendedUntil = DateTimeOffset.MinValue;
            note = SetStateLocked(WatcherState.AuthenticationRequired, reason.Message);
        }

        LogState(note);
        var since = _time.GetTimestamp();
        try
        {
            await resume.Task.WaitAsync(stopToken).ConfigureAwait(false);
            _log.DetailInfo($"認証の入力の待ちを、利用者の再開の指示で終えます ({DiagnosticText.Seconds(_time.GetElapsedTime(since))} 待ちました。理由の種類 {reason.Reason})。");
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        finally
        {
            lock (_gate)
            {
                _resume = null;
                _authenticationQuestion = null;
            }
        }
    }

    private async Task RunAsync()
    {
        var stopToken = _stop.Token;
        var fatal = false;

        // 見張りは、保存先の準備と接続の前から動かす (準備や最初の接続で固まっても、何を待っているかが分かるように)。
        _viewLive = true;
        _watchTimer = _time.CreateTimer(_ => WatchTick(), null, WatchInterval, WatchInterval);
        try
        {
            // 開始のときに保存先を準備できなければ、待機には入らず、エラーで止める (従来どおり)。
            // 開始の指示を出した人がその場にいるので、すぐに知らせる方が安全 (ドライブ文字の打ち間違いのような設定の誤りを、
            // 「待機中」のまま気付かれずに放置しないため)。監視中に外れた場合だけ、戻るのを待つ。
            if (!PrepareLocalWatched(out var prepareProblem))
            {
                _log.Error(prepareProblem);
                SetState(WatcherState.Error, prepareProblem);
                fatal = true;
                return;
            }

            // 監視を始めたときの保存先の目印 (持ち主の記録 owner.json の保存先 ID)。外れた保存先が戻ったとき、同じものかを確かめるのに使う。
            // 取れなかったら null のまま — 戻ったときに、同じとはみなさない側に倒す。
            _destinationId = _store!.DestinationId;
            _verifiedStore = _store;

            // 開始の指示は利用者が出した。しばらくの間は、質問画面を開いてよい。
            lock (_gate)
            {
                MarkAttendedLocked();
            }

            var attempt = 0;
            while (!stopToken.IsCancellationRequested)
            {
                SetState(WatcherState.Connecting, $"{_options.Connection.Host} へ接続しています");
                _monitor!.BeginConnectionAttempt();
                _metrics.ConnectionAttemptStarted();
                try
                {
                    if (_store is { PublishingClosed: true } && !stopToken.IsCancellationRequested)
                    {
                        // 保存先に届かないと判定して、公開を閉じた (StillReachable)。ほかの失敗 (通信断) の方が先に上がってきて、
                        // 保存先の待機を通らずにここへ戻った。閉じた保存先は使い終えたものとして、保存先の待機 (同じ保存先かの照合と、
                        // 保存先の準備からのやり直し) へ回す。
                        throw new LocalDestinationUnavailableException("保存先に届かないと分かったので、保存先が戻るのを待ちます。");
                    }

                    await RunConnectedAsync(stopToken, attempt).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stopToken.IsCancellationRequested || _abort.IsCancellationRequested)
                {
                    break;
                }
                catch (SftpInteractionRequiredException ex)
                {
                    _log.DebugException($"接続をやめた理由 (人の入力が要る。種類 {ex.Reason})", ex);
                    if (stopToken.IsCancellationRequested)
                    {
                        break;
                    }

                    if (ex.Reason == InteractionRequiredReason.AnswerRejected && ++_rejectedAnswers >= MaxRejectedAnswers)
                    {
                        // 入力し直しても通らない。失敗を重ねてアカウントをロックさせないよう、ここで止める。
                        var message = $"入力した内容での認証に {_rejectedAnswers} 回続けて失敗したので、監視を止めました。ユーザー名・パスワード・コードを確かめてから、監視を始め直してください。";
                        _log.Error(message);
                        SetState(WatcherState.Error, message);
                        fatal = true;
                        return;
                    }

                    // 再試行を繰り返しても、人が入力しなければ通らない。接続を試みずに待つ。
                    _log.Warn($"{ex.Message} 入力できるときに再開してください (それまで接続は試みません。取得済みのファイルと履歴はそのままです)。");
                    if (!await WaitForAuthenticationInputAsync(ex, stopToken).ConfigureAwait(false))
                    {
                        break;
                    }

                    _log.Info("認証の入力を受けて、接続をやり直します。");
                    attempt = 0;
                }
                catch (LocalDestinationUnavailableException ex)
                {
                    _log.DebugException("接続を畳んだ理由 (保存先に書けない)", ex);
                    if (stopToken.IsCancellationRequested)
                    {
                        break;
                    }

                    // 保存先の全体に書けない。画像ごとの失敗には数えず、接続を畳んだまま、保存先が戻るのを待つ。
                    // 戻ったら (同じ保存先だと確かめてから)、古い保存先の利用を終え、保存先の準備からやり直して、リモートを走査し直す。
                    var reason = ex.Message;
                    _destinationLostUtc = DateTime.UtcNow;

                    // 古い保存先の公開は、ここで閉じる (戻るのを待つ間に [取り直す] が届いても、同じ保存先だと確かめる前に、ファイルを動かさない)。
                    // 古い保存先は、戻っても使い直さない (RestartLocal が、保存先の準備からやり直す)。
                    _store?.ClosePublishing();
                    _log.Error($"{reason} 転送を止めて、保存先が戻るのを待ちます ({DestinationCheckInterval.TotalSeconds:F0} 秒ごとに確かめます。画像ごとの失敗には数えません)。");
                    var resumed = false;
                    while (await WaitForDestinationAsync(reason, stopToken).ConfigureAwait(false))
                    {
                        if (RestartLocal(out reason))
                        {
                            resumed = true;
                            break;
                        }

                        _log.Warn($"保存先の準備をやり直せませんでした ({reason})。待機を続けます。");
                    }

                    if (!resumed)
                    {
                        break;
                    }

                    _log.Info("保存先が戻りました。保存先の準備からやり直し、リモートを走査し直します。");
                    attempt = 0;
                }
                catch (Exception ex) when (ex is SftpAuthenticationException or SftpHostKeyException or SftpConfigurationException)
                {
                    // 繰り返しても直らないので、自動では再試行しない。
                    _log.DebugException("監視を止めた理由 (再試行しても直らない失敗)", ex);
                    _log.Error(ex.Message);
                    SetState(WatcherState.Error, ex.Message);
                    fatal = true;
                    return;
                }
                catch (Exception ex)
                {
                    _log.DebugException($"再接続の原因 ({DiagnosticText.Kind(ex)})", ex);
                    if (stopToken.IsCancellationRequested)
                    {
                        break;
                    }

                    TimeSpan? longWait = null;
                    if (ex is SftpConnectionLostException { DuringAuthentication: true } && ++_authenticationDrops >= MaxAuthenticationDrops)
                    {
                        if (!_everAuthenticated)
                        {
                            // この監視では、まだ一度も認証が通っていない。回線の不調でも起こるが、認証の失敗を理由にサーバーが
                            // 黙って切っている場合もある。資格情報を出し続けてアカウントをロックさせないよう、ここで止める。
                            var message = $"認証の途中で、サーバーとの接続が {_authenticationDrops} 回続けて途絶えました ({ex.Message})。"
                                + "アカウントのロックを避けるため、自動の再試行を止めました。ユーザー名とパスワード (または鍵) を確かめてから、監視を始め直してください。";
                            _log.Error(message);
                            SetState(WatcherState.Error, message);
                            fatal = true;
                            return;
                        }

                        // この監視で一度は通った資格情報。サーバーや回線の一時的な不調とみて、止めずに続ける。
                        // ただし、間隔は大きく空ける (明確な認証の失敗 = 答えの拒否は、別の経路ですぐに止まる)。
                        var step = Math.Min(_authenticationDrops - MaxAuthenticationDrops, AuthenticationDropBackoffMinutes.Length - 1);
                        longWait = TimeSpan.FromMinutes(AuthenticationDropBackoffMinutes[step]);
                    }

                    if (_monitor is { HadSuccessfulScan: true })
                    {
                        // 一度は正常に動いていた接続が切れた。待ち時間を最初からやり直す。
                        attempt = 0;
                    }

                    var wait = longWait ?? TimeSpan.FromSeconds(BackoffSeconds[Math.Min(attempt, BackoffSeconds.Length - 1)]);
                    _log.DetailInfo($"再接続までの待ち: {DiagnosticText.Seconds(wait)} (続けて失敗 {attempt + 1} 回目、"
                        + $"{(longWait is not null ? $"認証の途中で途絶えた回数 {_authenticationDrops} 回のため長く空ける" : "待ちの段 " + BackoffSeconds[Math.Min(attempt, BackoffSeconds.Length - 1)] + " 秒")}、"
                        + $"この接続で一度でも走査できた: {DiagnosticText.YesNo(_monitor is { HadSuccessfulScan: true })}、この監視で認証が通ったことがある: {DiagnosticText.YesNo(_everAuthenticated)})");
                    attempt++;
                    var reason = ex is SftpWatcherException or System.Net.Sockets.SocketException or TimeoutException
                        ? ex.Message
                        : $"{ex.GetType().Name}: {ex.Message}";
                    if (longWait is not null)
                    {
                        var text = $"認証の途中で接続が途絶えています ({_authenticationDrops} 回続けて)。{wait.TotalMinutes:F0} 分後にもう一度試します";
                        _log.Warn($"{text} ({reason})。この監視で一度は認証が通っているので、止めずに、間隔を空けて続けます。");
                        SetState(WatcherState.ReconnectWait, $"{text} ({reason})");
                    }
                    else
                    {
                        _log.Warn($"接続が使えなくなりました ({reason})。{wait.TotalSeconds:F0} 秒後に再接続します。");
                        SetState(WatcherState.ReconnectWait, $"{wait.TotalSeconds:F0} 秒後に再接続します ({reason})");
                    }

                    try
                    {
                        await Task.Delay(wait, _time, stopToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            // ここへ来るのは想定外の不具合。黙って止まらないよう記録する。
            _log.Error($"監視が予期しないエラーで止まりました: {ex}");
            SetState(WatcherState.Error, ex.Message);
            fatal = true;
        }
        finally
        {
            // 監視が終わったら、覚えた答え (利用者が質問画面で打った値など) を残さない。
            // 呼び出し側から渡された入れ物では、保存の対象になる質問文の一覧 (答えを含まない) は残す。
            if (_ownsAuthenticationMemory)
            {
                _connection.AuthenticationMemory?.Clear();
            }
            else
            {
                _connection.AuthenticationMemory?.ForgetAnswers();
            }

            // 公開の入口を閉じ、入場済み (完成名へ書いている途中) が 0 になるのを待ってから、保存先を閉じる (排他を手放す)。
            // 通常は、ここへ来る前にすべての転送の終了を待っているので、すぐ終わる。終わらない (保存先の書き込みが固まっている)
            // 間は、排他を手放さず「停止処理中」のままにする — 古い書き手が残ったまま、次の実行に同じ保存先を渡さないため。
            DrainPublishing(_store);
            SetWaiting(() => "保存先の後始末をしています", () => ["履歴と排他の後始末"]);
            try
            {
                using var closing = _watch.Begin(ActivityStage.ClosingLocal, "保存先", "履歴と排他を閉じる");
                _store?.Dispose();
            }
            catch (Exception ex)
            {
                // 後始末の失敗で、停止したことの通知まで止めてしまわない。
                _log.Warn($"保存先の後始末で例外: {ex.Message}");
            }

            ClearWaiting();

            // ここまで来れば、取得の状態や保存先のロックを持つ処理は残っていない。集計は、その場で読める。
            _watchTimer?.Dispose();
            _viewLive = false;
            lock (_viewGate)
            {
                Monitor.PulseAll(_viewGate);
            }

            if (!fatal)
            {
                var counts = _tracker?.GetCounts();
                _log.Info(counts is { } c
                    ? $"監視を停止しました。取得済み {c.Completed:N0} 件、未取得 {c.Pending:N0} 件、要確認 {c.NeedsAttention:N0} 件。"
                    : "監視を停止しました。");
                SetState(WatcherState.Stopped, null);
            }
        }
    }

    /// <summary>
    /// 直近の開始で、保存先を「別の取得元のもの」(<see cref="DestinationOwnedByOtherException"/>) または「由来を確かめられない」
    /// (<see cref="DestinationOriginUnknownException"/>)、「再開する Run の保存先ではない」(<see cref="DestinationNotSameException"/>)
    /// として使わなかったなら、その内容。そうでなければ null。
    /// このとき、保存先の中身は何も動かしていない。
    /// </summary>
    public DestinationRejectedException? DestinationRejection { get; private set; }

    /// <summary>
    /// この監視の保存先 ID (監視を始めたときに準備できた保存先の <c>owner.json</c> の ID)。準備が済むまでは null。
    /// 画面の側は、これを Run の記録に残し、次に再開するときに <see cref="WatchOptions.ExpectedDestinationId"/> として渡す。
    /// </summary>
    public string? DestinationId => Volatile.Read(ref _destinationId);

    /// <summary>
    /// 保存先が戻るのを待つ。一定の間隔で、1 度に 1 件だけ確かめる (確かめる処理が固まっても、次を積み重ねない)。
    /// </summary>
    /// <returns>監視を始めたときと同じ保存先が戻り、書けることを確かめられたら true。停止なら false。</returns>
    private async Task<bool> WaitForDestinationAsync(string reason, CancellationToken stopToken)
    {
        // 確かめには、最後に準備できた保存先 (持ち主の判定を済ませたもの) を使う。やり直しの準備に失敗した後の、準備の済んでいない
        // 保存先では、別の書き方で同じ取得元と判定した持ち主の識別子を覚えていない。
        var store = _verifiedStore ?? _store!;
        var directory = store.Directory;
        var expected = _destinationId;
        var shown = $"保存先に書けません (待機中): {reason}";
        SetState(WatcherState.DestinationUnavailable, shown);
        var waitingSince = _time.GetTimestamp();
        var checks = 0;
        _log.DetailInfo($"保存先が戻るのを待ちます: {directory} (監視を始めたときの保存先 ID {expected ?? "(不明。戻っても同じとはみなさない)"}、{DestinationCheckInterval.TotalSeconds:0} 秒ごとに確かめる)");

        Task<DestinationCheck>? check = null;
        {
            while (true)
            {
                checks++;
                try
                {
                    await Task.Delay(DestinationCheckInterval, _time, stopToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return false;
                }

                // 前の確かめがまだ戻っていなければ (NAS が固まっている、など)、新しい確かめは始めない。
                // 前の Run (停止した監視) が始めた確かめが、同じ保存先でまだ戻っていないときも、始めない。
                check ??= StartDestinationCheck(directory, () => DestinationProbe.Check(store, expected));

                // 確かめは、ふつうはすぐに戻る。少しだけ待ち、それでも戻らなければ「戻らない」と表示して、次の周期でまた見る。
                try
                {
                    await Task.WhenAny(check ?? Task.CompletedTask, Task.Delay(DestinationCheckGrace, stopToken)).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return false;
                }

                string next;
                if (check is null || !check.IsCompleted)
                {
                    next = $"保存先に書けません (待機中): 保存先 {directory} を確かめる処理が戻りません。";
                }
                else
                {
                    DestinationCheck result;
                    try
                    {
                        result = await check.ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        result = DestinationCheck.NotReachable with { Problem = ex.Message };
                    }

                    check = null;
                    if (result.Same)
                    {
                        _log.DetailInfo($"保存先が戻ったことを確かめました: 同じ保存先 (ID 一致)、書き込める。待った時間 {DiagnosticText.Seconds(_time.GetElapsedTime(waitingSince))}、確かめた回数 {checks} 回。");
                        return true;
                    }

                    next = result switch
                    {
                        { Unreachable: true } => $"保存先に書けません (待機中): {directory} に届きません (ドライブが外れているか、共有が切れています)。戻れば、自動で続けます。",
                        { NotWritable: true } => $"保存先に書けません (待機中): {directory} に書き込めません ({result.Problem})。",
                        _ => $"保存先に書けません (待機中): {directory} は、監視を始めたときの保存先ではありません ({result.Problem})。元の媒体を戻してください (ここには何も書きません)。",
                    };
                }

                if (next != shown)
                {
                    shown = next;
                    _log.Warn(shown);
                    SetState(WatcherState.DestinationUnavailable, shown);
                }
            }
        }
    }

    // 保存先ごとの、まだ戻っていない確かめ (保存先のフォルダの絶対パス → その確かめ)。監視 (Run) をまたいで持つ (2026-11-27、codex2 r6 B)。
    // 以前は、確かめを待つ監視の中だけで追っていたので、固まった NAS の確かめが戻らないまま停止すると追跡が終わり、次の監視が
    // 同じ保存先に別の確かめを始められた。停止・再開を繰り返すたびに、戻らない確かめ (とそのスレッド) が積み重なりうる。
    private static readonly object s_destinationChecksGate = new();
    private static readonly Dictionary<string, Task> s_destinationChecks = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 保存先を確かめる処理を始める。同じ保存先で、前に始めた確かめ (この監視のものでも、前の監視のものでも) がまだ戻っていなければ、
    /// 始めずに null を返す (呼び出し側は「戻らない」と表示して、次の周期でまた試す)。
    /// </summary>
    private static Task<DestinationCheck>? StartDestinationCheck(string directory, Func<DestinationCheck> check)
    {
        lock (s_destinationChecksGate)
        {
            if (s_destinationChecks.TryGetValue(directory, out var running) && !running.IsCompleted)
            {
                return null;
            }

            var task = Task.Run(check);
            s_destinationChecks[directory] = task;
            _ = task.ContinueWith(
                finished =>
                {
                    lock (s_destinationChecksGate)
                    {
                        if (s_destinationChecks.TryGetValue(directory, out var current) && ReferenceEquals(current, finished))
                        {
                            s_destinationChecks.Remove(directory);
                        }
                    }
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            return task;
        }
    }

    /// <summary>試験用: 保存先について、まだ戻っていない確かめがあるか (監視をまたいで追っているもの)。</summary>
    internal static bool HasUnfinishedDestinationCheck(string directory)
    {
        lock (s_destinationChecksGate)
        {
            return s_destinationChecks.TryGetValue(directory, out var running) && !running.IsCompleted;
        }
    }

    /// <summary>
    /// 保存先の全体に届かないと判定したら、その場で、その保存先の公開を閉じる (待機に入るまでの後始末の間にも、[取り直す] などでファイルを動かさない。
    /// 保存先が戻っても、この保存先は使い直さない。RestartLocal が準備からやり直す)。
    /// </summary>
    /// <returns><paramref name="reachable"/> をそのまま返す。</returns>
    private static bool StillReachable(LocalFileStore store, bool reachable)
    {
        if (!reachable)
        {
            store.ClosePublishing();
        }

        return reachable;
    }

    /// <summary>
    /// 保存先が戻った後のやり直し: 古い保存先の利用を終え、保存先の準備 (排他・履歴の読み込み・前回の続きの片付け) からやり直す。
    /// </summary>
    private bool RestartLocal(out string problem)
    {
        // ここへ来るのは、接続を畳み終えた後 (走査も転送も、すべて終わっている)。念のため古い保存先の公開の入口を閉じ、
        // 入場済みが残っていれば、古い保存先を閉じずに待機を続ける (古い書き手と新しい書き手を、同じ保存先で重ねない)。
        if (_store is { } old)
        {
            old.ClosePublishing();
            if (!old.WaitForPublishingToDrain(RestartDrainTimeout))
            {
                problem = $"前の保存先への書き込み {old.PublishingInProgress} 件が、まだ終わっていません";
                return false;
            }
        }

        try
        {
            // 外れていた媒体の上のハンドルを閉じる処理は、戻らないことがある (NAS・共有)。見張りに出す。
            using var closing = _watch.Begin(ActivityStage.ClosingLocal, "保存先", "前の保存先を閉じる");
            if (_store is { } closingStore) { BeforeRestartDispose?.Invoke(closingStore); }
            _store?.Dispose();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
            // 外れていた媒体の上のハンドルは、閉じるときにエラーになることがある。新しく開き直すので構わない。
        }

        // 同じ監視の中での作り直し。前の保存先が、必要な記録を書けないものを残さずに使い終えたなら、残った実行中の印
        // (媒体が外れていて「正常に閉じた」を書けなかったもの) を信頼させる — 「前回の実行は正常に終わっていない」として、
        // 直近の取得を照合待ちに戻したりしない。前の取得の状態の「最初の走査が済んだ」も引き継ぐ。
        var previousTracker = _tracker;
        _restart = (_store?.AllRecordsWritten == true ? _runId : null, _destinationLostUtc);
        try
        {
            if (!PrepareLocalWatched(out problem))
            {
                return false;
            }
        }
        finally
        {
            _restart = null;
        }

        if (previousTracker?.FirstScanCompleted == true)
        {
            _tracker!.InheritFirstScanCompleted();
        }

        // 確かめてから準備するまでの間に、媒体が差し替わっていないか (準備で読んだ保存先 ID が、監視を始めたときと同じか)。
        if (_destinationId is null || !string.Equals(_store!.DestinationId, _destinationId, StringComparison.Ordinal))
        {
            try
            {
                _store?.Dispose();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
            {
            }

            problem = "準備した保存先の ID が、監視を始めたときと違います (別の媒体と思われます)";
            _log.DetailWarn($"保存先の ID の照合: 監視を始めたとき {_destinationId ?? "(不明)"}、いま準備したもの {_store?.DestinationId ?? "(不明)"} — 同じ保存先とはみなしません。");
            return false;
        }

        _verifiedStore = _store;
        return true;
    }

    /// <summary>保存先が戻った後のやり直しで、古い保存先の公開の途中のものを待つ上限。</summary>
    private static readonly TimeSpan RestartDrainTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// 公開の入口を閉じ、入場済みが 0 になるまで待つ。上限は設けない (書き込みが固まっている保存先を、古い書き手が残ったまま
    /// 次の実行に渡さないため)。待っている間は、何を待っているかを状態に出し、30 秒ごとにログに残す。
    /// </summary>
    private void DrainPublishing(LocalFileStore? store)
    {
        if (store is null)
        {
            return;
        }

        store.ClosePublishing();
        if (store.WaitForPublishingToDrain(TimeSpan.FromSeconds(2)))
        {
            return;
        }

        SetWaiting(() => "保存先への書き込みの完了を待っています", () => store.PublishingInProgress > 0 ? [$"完成名へ書いている途中の画像 {store.PublishingInProgress} 件"] : []);
        while (!store.WaitForPublishingToDrain(TimeSpan.FromSeconds(30)))
        {
            _log.Warn($"保存先 {store.Directory} への書き込み {store.PublishingInProgress} 件が終わらないので、排他を手放さずに待っています (保存先の媒体が応答していない恐れがあります)。");
        }

        ClearWaiting();
    }

    private bool PrepareLocalWatched(out string problem)
    {
        using var activity = _watch.Begin(ActivityStage.PreparingLocal, "保存先", _options.LocalDirectory);
        return PrepareLocal(out problem);
    }

    /// <summary>保存先の空き容量 (詳しいログ用。尋ねられなければ「不明」)。</summary>
    private string SpaceText(string directory)
    {
        try
        {
            var free = AvailableSpace?.Invoke() ?? LocalFileStore.GetAvailableFreeSpace(directory);
            return free >= 0 ? $"{free / (1024.0 * 1024 * 1024):0.0} GB" : "不明";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return "不明";
        }
    }

    private bool PrepareLocal(out string problem)
    {
        problem = string.Empty;
        try
        {
            var source = _options.Source
                ?? new DestinationSource(_options.Connection.UserName, _options.Connection.Host, _options.Connection.Port, _options.RemoteDirectory.TrimEnd('/'));
            _store = new LocalFileStore(_options.LocalDirectory, source.Identity, AvailableSpace)
            {
                RunId = _runId,

                // 照合する保存先 ID: 監視中の媒体の復帰なら、監視を始めたときに確かめたもの。開始のときは、再開する Run のもの (新しい Run なら無い)。
                // 途中で終わった置き換えの復旧や掃除より前に照合される。
                ExpectedDestinationId = _destinationId ?? _options.ExpectedDestinationId,
                TrustedRunMarker = _restart?.TrustedRun,
                PredecessorStoppedUtc = _restart?.StoppedUtc,
                Source = source,

                // 登録済みのホスト鍵の指紋 (接続の前から分かる期待値)。ホスト名・ポートの書き方が違っても、同じサーバーと分かる。
                HostKeyFingerprints = _options.Connection.TrustedHostKeyFingerprints,
                Log = _log,
            };
            DestinationRejection = null;
            var preparing = _time.GetTimestamp();
            _store.Initialize();
            _log.DetailInfo($"保存先の準備: {DiagnosticText.Seconds(_time.GetElapsedTime(preparing))} ({_store.PreparationSummary ?? "内訳なし"})。"
                + $"保存先 ID {_store.DestinationId ?? "(不明)"}、前回の実行は正常に終わっていない: {DiagnosticText.YesNo(_store.PreviousRunUnclean)}、"
                + $"同じ監視の中での作り直し: {DiagnosticText.YesNo(_store.RestartedWithinRun)}、取得済み {DiagnosticText.Count(_store.CompletedCount)} 件、"
                + $"履歴にあるがローカルに無い {DiagnosticText.Count(_store.HistoryEntriesWithoutLocalFile)} 件、取得の後で手元が変わった {DiagnosticText.Count(_store.LocallyModified)} 件、"
                + $"別の取得元との照合候補 {DiagnosticText.Count(_store.ForeignCandidateCount)} 件、起動時の知らせ {_store.RecoveryNotes.Count} 件、空き {SpaceText(_store.Directory)}。"
                + $"持ち主の判定: {_store.OwnerJudgement ?? "(不明)"}。");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // 別の取得元の保存先・由来を確かめられない保存先なら、画面の側が「新しいフォルダで始める」を出せるよう、種類を残す。
            DestinationRejection = ex as DestinationRejectedException;
            problem = $"保存先 {_options.LocalDirectory} を使えません: {ex.Message}";
            _log.DebugException($"保存先の準備に失敗 ({DiagnosticText.Kind(ex)})", ex);
            return false;
        }

        var store = _store;
        _tracker = new FileStateTracker(_options, _store, _time) { Log = _log };
        _monitor = new RemoteMonitor(_options, _tracker, _metrics, _log, _time, _store)
        {
            DestinationReachable = () => StillReachable(store, DestinationProbe.IsReachable(store.Directory, store.StateDirectory)),
            Watch = _watch,
        };

        _log.Info($"監視を開始します: {_options.Connection.Identity}:{_options.RemoteDirectory} → {_store.Directory} (対象 {FileNameFilter.Describe(_options)}"
            + (_tracker.ModifiedSinceUtc is { } since ? $"、更新日時が {ModifiedSince.Text(since)} 以降のものだけ" : string.Empty)
            + $"、間隔 {_options.ScanInterval.TotalSeconds:F0} 秒)");
        if (_store.CompletedCount > 0 || _store.HistoryEntriesWithoutLocalFile > 0)
        {
            _log.Info($"履歴と保存先を照合しました: 取得済み {_store.CompletedCount:N0} 件、履歴にあるがローカルに無い (再取得の候補) {_store.HistoryEntriesWithoutLocalFile:N0} 件。");
        }

        if (_store.OwnerNote is { } ownerNote)
        {
            _log.Info(ownerNote);
        }

        foreach (var note in _store.RecoveryNotes)
        {
            // 前回の実行が、取り直しの置き換えの途中で終わっていた。何をどう片付けたかを残す。
            _log.Warn(note);
        }

        if (_store.LocallyModified > 0)
        {
            _log.Warn($"保存先のファイル {_store.LocallyModified:N0} 件は、取得した後で内容が変わっています。取得済みとは扱わず、リモートと見比べます (上書きはしません)。");
        }

        if (_store.SkippedContentCheck)
        {
            _log.Warn("保存先のファイルの更新日時が、取得時の記録と多数食い違っています (日時を保てない保存先のようです)。内容の照合は省き、サイズの一致で取得済みとして扱います。");
        }

        if (_store.ForeignCandidateCount > 0)
        {
            _log.Warn($"別の取得元との照合候補は最大 {_store.ForeignCandidateCount:N0} 件（{_store.ForeignCandidateBytes:N0} バイト）です。名前・サイズ・日時が合う対象は全量を一時取得し、既存ファイルと SHA-256 を比較します。内容が違えば要確認にして既存ファイルを残します。");
        }

        if (_store.OtherSources.Count > 0)
        {
            // 別の取得元と同じ保存先を使うと、同じ名前のファイルがぶつかる。取り違えに気付けるよう知らせる。
            _log.Warn($"この保存先は、別の取得元でも使われています: {string.Join(" / ", _store.OtherSources)}。取得元ごとに保存先を分けることを勧めます。");
        }

        return true;
    }

    /// <summary>接続を張り、走査と転送を動かす。どれかが失敗するか、停止の指示が来るまで戻らない。</summary>
    /// <param name="stopToken">停止の指示。</param>
    /// <param name="failedBefore">この接続の前に、続けて失敗した回数 (詳しいログ用)。</param>
    private async Task RunConnectedAsync(CancellationToken stopToken, int failedBefore)
    {
        var connectionId = DiagnosticContext.BeginConnection(); // 詳しいログの「接続の番号」(この接続の中で始める処理に引き継がれる)
        var connectedAt = _time.GetTimestamp();
        var sessions = new List<WatchedSession>();

        // 遅い回線で控えていた調整を、1 段戻すために張り直すところか (失敗ではない。進行中の転送は打ち切らずに終わりを待つ)。
        var relaxing = false;
        try
        {
            // 利用者の操作 (開始・再開) の直後だけ、質問画面を開く。それ以外 (無人の再接続) で人の入力が要る質問が来たら、
            // セッションが SftpInteractionRequiredException を投げ、呼び出し側が待ちの状態に入る。
            bool attended;
            lock (_gate)
            {
                attended = _time.GetUtcNow() <= _attendedUntil;
            }

            var number = Interlocked.Increment(ref _connectAttempts);
            _log.DetailInfo($"接続を試みます: この監視で {number} 回目 (接続の番号 c{connectionId}、続けて失敗 {failedBefore} 回の後)、"
                + $"利用者がその場にいる扱い: {DiagnosticText.YesNo(attended)}、前の接続で人の入力が要った: {DiagnosticText.YesNo(_lastConnectionNeededHuman)}、"
                + $"認証の途中で途絶えた回数 {_authenticationDrops}、入力を拒まれた回数 {_rejectedAnswers}、接続先 {_options.Connection.Identity}");

            if (!attended && _lastConnectionNeededHuman)
            {
                // 前の接続は、利用者が質問 (ワンタイムコードなど) に答えて入った。無人では同じ質問に答えられないので、
                // 接続を試みずに入力待ちへ入る。試みると、パスワードだけ送って対話を放棄する接続を作ることになり、
                // サーバーには「認証を終えずに切れた接続」として残る (OpenSSH 9.8 以降では、積もると接続を断られる)。
                var asked = _lastHumanQuestion is null ? string.Empty : $"「{_lastHumanQuestion}」";
                throw new SftpInteractionRequiredException(
                    $"認証の入力が必要です。前の接続では、サーバーの質問{asked}に利用者が答えていました。同じ入力が要る見込みなので、接続は試みていません。",
                    InteractionRequiredReason.Unattended,
                    _lastHumanQuestion);
            }

            // 接続は、見張りの印を付ける包みを通して使う (どの接続の、どの段階が、いつから進んでいないかを記録する)。
            var listing = WatchedSession.Create(_factory, _connection with { Attended = attended, Log = _log }, _watch, "監視用", _log);
            sessions.Add(listing);
            await listing.ConnectAsync(stopToken).ConfigureAwait(false);

            // 接続で確かめたホスト鍵を、保存先の持ち主の記録に残す (次に、別の書き方で同じサーバーへつないでも、同じ取得元と分かるように)。
            _store?.RecordHostKey(listing.HostKey?.DisplaySha256);
            if (listing.HostKey is { } accepted && _connection.TrustedHostKeyFingerprints.Count == 0)
            {
                // 最初の接続で利用者が承認した鍵を、この監視が続く間は固定する。
                // 転送用の接続や再接続で同じ確認を繰り返さず、別の鍵が出てきたら (確認には回さず) 必ず拒否する。
                _connection = _connection with
                {
                    TrustedHostKeyFingerprints = [accepted.DisplaySha256],
                    UnknownHostKeyHandler = null,
                };
            }

            // 利用者が質問 (ワンタイムコード等) に答えて入った接続では、転送もこの接続で行う。
            // 2 本目を張ると、もう一度入力を求めることになる (同じコードの使い回しを拒むサーバーでは、次のコードを待つことにもなる)。
            var single = _options.ConnectionSharing switch
            {
                ConnectionSharing.Single => true,
                ConnectionSharing.Separate => false,

                // 自動: 利用者が質問に答えて入った接続と、サーバーの案内の後で承認を待ったと思われる接続では、1 本にまとめる
                // (もう 1 本張ると、もう一度コードや承認を求めることになる)。
                _ => listing.UsedInteractiveInput || listing.HumanActionLikely,
            };

            // 遅い回線で転送が時間切れを繰り返したときは、同時に転送する数を合計 1 件に抑え (転送用の接続も 1 本)、
            // それでも続くなら転送用の接続の応答待ちだけを延ばす (TransferThrottle)。調整は、接続を張り直す境目で効かせる。
            var throttled = _throttle.SingleTransfer;
            var transferConnections = throttled ? 1 : _options.TransferConnections;
            var transferTimeout = _throttle.TransferOperationTimeout;
            var why = _options.ConnectionSharing switch
            {
                ConnectionSharing.Single => "設定で 1 本にまとめる",
                ConnectionSharing.Separate => "設定で分ける",
                _ => $"自動: 質問に答えて入った {DiagnosticText.YesNo(listing.UsedInteractiveInput)}、案内の後で承認を待ったらしい {DiagnosticText.YesNo(listing.HumanActionLikely)}",
            };
            _log.DetailInfo(single
                ? $"接続の分け方: 監視と転送を 1 本の接続で行う ({why})。"
                : $"接続の分け方: 監視用 1 本 + 転送用 {transferConnections} 本 ({why}。転送の控え: 合計 1 件に抑える {DiagnosticText.YesNo(throttled)}、転送用の応答待ち {transferTimeout.TotalSeconds:0} 秒)。");
            var transfers = new List<ISftpSession>();
            if (single)
            {
                listing.Connection = "監視・転送用";
                transfers.Add(listing);
            }
            else
            {
                for (var i = 0; i < transferConnections; i++)
                {
                    var transfer = WatchedSession.Create(
                        _factory, _connection with { Attended = attended, OperationTimeout = transferTimeout, Log = _log }, _watch, $"転送用 {i + 1}", _log);
                    sessions.Add(transfer);
                    await transfer.ConnectAsync(stopToken).ConfigureAwait(false);
                    transfers.Add(transfer);
                }
            }

            // 認証まで通った。連続の失敗の数え直しと、「利用者がその場にいる」扱いの終わり。
            lock (_gate)
            {
                _authenticationDrops = 0;
                _rejectedAnswers = 0;
                _everAuthenticated = true;
                _lastConnectionNeededHuman = sessions.Any(s => s.UsedInteractiveInput);
                _lastHumanQuestion = sessions.Select(s => s.Inner).OfType<SshNetSftpSession>().Select(s => s.LastInteractiveQuestion).FirstOrDefault(q => q is not null);
                _attendedUntil = DateTimeOffset.MinValue;
                _connectionCount = sessions.Count;
                _sharedConnection = single;
            }

            var detail = (listing.Inner as SshNetSftpSession)?.NegotiatedSummary;
            var sharing = single
                ? (_options.ConnectionSharing == ConnectionSharing.Single ? "、監視と転送を同じ接続で行います" : "、監視と転送を同じ接続で行います — 質問への入力が 1 回で済むように")
                : string.Empty;
            _log.Info($"接続しました (接続数 {sessions.Count}{sharing}){(detail is null ? string.Empty : ": " + detail)}");
            SetState(WatcherState.Watching, null);

            // 「同じ接続の別の処理が失敗したら、進行中の転送も打ち切る」ための合図。強制停止とも連動させる。
            using var generation = CancellationTokenSource.CreateLinkedTokenSource(_abort.Token);

            // 「新しい転送を始めない」の合図 (停止の指示と、控えを戻すための張り直し)。進行中の転送は最後まで行う。
            using var drain = CancellationTokenSource.CreateLinkedTokenSource(stopToken);
            using var scanStop = CancellationTokenSource.CreateLinkedTokenSource(drain.Token, generation.Token);

            var tasks = new List<Task> { _monitor!.RunAsync(listing, scanStop.Token) };
            var destination = _store!;
            var worker = new DownloadWorker(
                _options, _tracker!, _store!, _metrics, _log, _time, _monitor.PathOf, _monitor.GetCurrentAttributesAsync, OnFileCompleted, _watch,
                // 手元の入出力の失敗が、画像 1 枚の問題か、保存先の全体に届かないのかを見分ける。
                ex => !StillReachable(destination, !Core.DestinationProbe.IsDeviceLevelFailure(ex) && DestinationProbe.IsReachable(destination.Directory, destination.StateDirectory)));
            var workers = throttled ? 1 : TransferWorkers(_options, single, transfers.Count);
            if (!throttled && single && workers < _options.TransferConcurrency)
            {
                _log.Info($"監視と転送を同じ接続で行うので、同時に転送する数を {_options.TransferConcurrency} から {workers} に抑えます (一覧取得の応答が、転送中のデータの後ろで待たされすぎないように)。");
            }

            lock (_gate)
            {
                _effectiveTransfers = workers;
            }

            // 急がない転送の同時の上限も、保存した設定値ではなく、この接続で実際に転送する数から決める (1 本は新しい画像のために空ける)。
            _tracker!.SetTransferWorkers(workers);

            _log.DetailInfo($"走査と転送を始めます: 同時に転送する数 {workers} (設定 {_options.TransferConcurrency} × 接続 {transfers.Count} 本"
                + $"{(throttled ? "、控えて 1 件" : string.Empty)})、一覧の先行発行 (設定) {_options.ListPipelineDepth}、間隔 {_options.ScanInterval.TotalSeconds:0.#} 秒、"
                + $"安定待ち {_options.StabilityInterval.TotalSeconds:0.#} 秒、接続まで {DiagnosticText.Seconds(_time.GetElapsedTime(connectedAt))}");

            for (var i = 0; i < workers; i++)
            {
                var index = i % transfers.Count;
                var session = transfers[index];
                var label = single ? "監視・転送用" : $"転送用 {index + 1}";
                tasks.Add(Task.Run(() => worker.RunAsync(session, drain.Token, generation.Token, label), CancellationToken.None));
            }

            // 最初に終わったものが「失敗」なら残りも止める。停止の指示なら、進行中の転送が終わるのを待つ。
            // 控えている間は、戻す時刻が来たかも見る (来たら、新しい転送を始めずに、進行中の転送の終わりを待って張り直す)。
            Task first;
            var relaxDue = false;
            using (var relaxEnd = CancellationTokenSource.CreateLinkedTokenSource(drain.Token))
            {
                // 利用者が質問に答えて入った接続 (承認を待ったと思われる接続) は、張り直すと、また人の入力が要る。戻すための張り直しはしない
                // (次に、ほかの理由で張り直したときに、戻した調整で始める)。
                var mayReconnect = !sessions.Any(s => s.UsedInteractiveInput || s.HumanActionLikely);
                var relaxWatch = mayReconnect ? WatchForRelaxAsync(relaxEnd.Token) : WaitCancelledAsync(relaxEnd.Token);
                first = await Task.WhenAny([.. tasks, relaxWatch]).ConfigureAwait(false);
                relaxDue = first == relaxWatch && relaxWatch.Result;
                relaxEnd.Cancel(); // 見るのは、ここまで (この接続の残りは、下で終わりを待つだけ)
            }

            var firstIndex = tasks.IndexOf(first);
            var firstName = firstIndex switch
            {
                < 0 => relaxDue ? "控えを戻す時刻が来た" : "停止の指示",
                0 => "走査",
                _ => $"転送 {firstIndex}",
            };
            _log.DetailInfo($"接続の処理が区切りを迎えました: 最初に終わったもの {firstName} ({(first.IsFaulted ? "失敗: " + DiagnosticText.Kind(first.Exception!.GetBaseException()) : first.IsCanceled ? "取り消し" : "正常に終了")})、"
                + $"接続してから {DiagnosticText.Seconds(_time.GetElapsedTime(connectedAt))}、停止の指示 {DiagnosticText.YesNo(stopToken.IsCancellationRequested)}。残りの処理の終わりを待ちます。");

            if (relaxDue && !stopToken.IsCancellationRequested && _throttle.Relax() is { } relaxed)
            {
                relaxing = true;
                _log.Info(relaxed);
                drain.Cancel();
            }

            // ここから先の WhenAll には期限が無い (止めた処理が、実際に終わるまで待つ。終わらないうちに次の接続を始めると、
            // 古い処理と新しい処理が同じ保存先を同時に使う)。何の終わりを待っているかを、状態に出す。
            var monitor = _monitor;
            var names = new List<string>();
            for (var i = 1; i < tasks.Count; i++)
            {
                names.Add($"転送 {i} ({(single ? "監視・転送用" : $"転送用 {((i - 1) % transfers.Count) + 1}")})");
            }

            var waited = tasks.ToArray();
            SetWaiting(
                () => generation.IsCancellationRequested ? "打ち切った処理の終わりを待っています" : "進行中の転送の完了を待っています",
                () =>
                {
                    var remaining = new List<string>();
                    if (!waited[0].IsCompleted)
                    {
                        var parts = monitor.UnfinishedParts;
                        remaining.AddRange(parts.Count > 0 ? parts : ["走査"]);
                    }

                    for (var i = 1; i < waited.Length; i++)
                    {
                        if (!waited[i].IsCompleted)
                        {
                            remaining.Add(names[i - 1]);
                        }
                    }

                    return remaining;
                });

            Activity? ending = null;
            if ((!stopToken.IsCancellationRequested && !relaxing) || first.IsFaulted)
            {
                generation.Cancel();
                if (!stopToken.IsCancellationRequested)
                {
                    // 接続が使えなくなった。残りの処理と接続の後始末を待つ間に、「一覧を読めた」を根拠に監視中と表示させない。
                    _metrics.ConnectionLost();
                }

                // 打ち切った。残りは、すぐに終わるはず。終わるまでは次の接続を始めないので、ここで固まれば見張りに出るようにする
                // (通常の停止で転送の完了を待つ間は、進行中の転送そのものが記録されているので、ここでは印を付けない)。
                ending = _watch.Begin(ActivityStage.Closing, "全体", "打ち切った走査と転送の終了待ち");
            }

            try
            {
                var all = Task.WhenAll(tasks);
                if (!stopToken.IsCancellationRequested && !relaxing)
                {
                    // 接続が使えなくなって打ち切った。残りがすぐに終わらなければ、「監視中」のままにせず、待っていることを状態に出す。
                    await Task.WhenAny(all, Task.Delay(UnfinishedGrace, _time, stopToken)).ConfigureAwait(false);
                    if (!all.IsCompleted && !stopToken.IsCancellationRequested)
                    {
                        // 待っている理由も添える: SSH.NET は、応答の無い要求を応答待ちの期限まで待ち、転送では後始末の CLOSE もさらに同じ期限まで待つ
                        // (DEVELOPMENT.md 1.13。見切る仕組みは試したが、取り消した)。ここで確かめたのは「処理が残っている」ことまでなので、
                        // サーバーの応答待ちだけと決めつけず、保存先への書き込みなどの後始末も含めて言う (r4-out.md A1・A2)。
                        const string Text = "接続を打ち切りました。前の接続の処理が終わるのを待っています。"
                            + "サーバーの応答や転送の後始末を待つため、数分かかることがあります (終わるまで、次の接続は始めません)";
                        _log.Warn($"{Text}。");
                        SetState(WatcherState.ReconnectWait, Text);
                    }
                }

                await all.ConfigureAwait(false);
            }
            catch (Exception)
            {
                // 個々の結果は下で見る。
            }
            finally
            {
                ending?.Dispose();
            }

            // 遅い回線の判定: 受信が進んでいたのに転送が時間切れになり、この接続では 1 件も公開できなかったか。
            // 監視と転送が同じ接続のときは、応答待ちを延ばさない (一覧の期限まで変わってしまうので)。
            if (_throttle.NoteGeneration(worker.TimeoutsWithProgress > 0, worker.Published, worker.LastTimeoutStage, canExtendTimeout: !single) is { } adjusted)
            {
                _log.Warn(adjusted);
            }

            // 接続断などの本当の失敗があればそれを優先して返す (キャンセルはその巻き添えにすぎない)。
            // 保存先に書けない失敗が混ざっていれば、それを最優先にする (張り直しても直らない。保存先を待つ)。
            var failures = tasks.Where(t => t.IsFaulted).Select(t => t.Exception!.GetBaseException()).Where(e => e is not OperationCanceledException).ToList();
            var failure = failures.FirstOrDefault(e => e is LocalDestinationUnavailableException) ?? failures.FirstOrDefault();
            _log.DetailInfo($"接続の処理がすべて終わりました: 接続してから {DiagnosticText.Seconds(_time.GetElapsedTime(connectedAt))}、この接続で確定 {worker.Published} 件、"
                + $"受信が進んでいたのに時間切れ {worker.TimeoutsWithProgress} 件{(worker.LastTimeoutStage is { } stage ? $" (段階 {stage})" : string.Empty)}、"
                + $"失敗した処理 {failures.Count} 件{(failure is null ? string.Empty : $" (返す失敗: {DiagnosticText.Kind(failure)})")}、転送の控え: {_throttle.Describe()}。");
            if (failure is not null && !stopToken.IsCancellationRequested)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
            }

            stopToken.ThrowIfCancellationRequested();
        }
        finally
        {
            lock (_gate)
            {
                _connectionCount = 0;
                _sharedConnection = false;
            }

            if (!stopToken.IsCancellationRequested && sessions.Count > 0)
            {
                // 失敗で抜けてきた (停止の指示ではない)。閉じる処理には期限が無いので、閉じる「前に」状態を変える
                // (閉じる処理が戻らない間、「監視中」のまま残さない)。次の状態 (再接続待ち・保存先の待機・エラー) は、呼び出し側が決める。
                _metrics.ConnectionLost();
                SetState(WatcherState.ReconnectWait, relaxing
                    ? "転送の控えを 1 段戻すため、接続を張り直します。前の接続を閉じています"
                    : "接続を打ち切りました。前の接続を閉じています (閉じ終わるまで、次の接続は始めません)");
            }

            // 接続を閉じる処理にも期限が無い (SSH.NET の Dispose は同期で、応答の無い接続では戻らないことがある)。
            // 1 本ずつ閉じ、どの接続を閉じている途中かを状態に出す。
            foreach (var session in sessions)
            {
                var closing = session;
                var done = false;
                SetWaiting(() => "接続を閉じています", () => Volatile.Read(ref done) ? [] : [closing.Connection]);
                try
                {
                    await session.DisposeAsync().ConfigureAwait(false);
                }
                finally
                {
                    Volatile.Write(ref done, true);
                }
            }

            ClearWaiting();
        }
    }

    /// <summary>控えを戻す時刻が来たかを見る間隔。</summary>
    internal static readonly TimeSpan RelaxCheckInterval = TimeSpan.FromSeconds(30);

    /// <summary>
    /// 遅い回線で控えた調整を戻す時刻が来るまで待つ (<see cref="TransferThrottle.RelaxDue"/>)。来たら true、取り消されたら false。
    /// 控えていなければ、取り消されるまで何もしない。
    /// </summary>
    private async Task<bool> WatchForRelaxAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (true)
            {
                await Task.Delay(RelaxCheckInterval, _time, cancellationToken).ConfigureAwait(false);
                if (_throttle.RelaxDue)
                {
                    return true;
                }
            }
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private static async Task<bool> WaitCancelledAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }

        return false;
    }

    private void OnFileCompleted(CompletedFile file)
    {
        _throttle.NotePublished();

        // 「新着保存」の時刻を進めるのは、監視中に新しく見つけた画像を、通常の転送で確定したときだけ。
        // 監視を始めたときに溜まっていた分 (IsBacklog) と、取り直し (IsRefetch: 自動・手動のどちらも) では進めない。
        // 同じ画像の 2 回の通知を、新着として二重に数えることも無い
        // (履歴からの再発見と、別の取得元との照合での採用は、そもそもこの通知が来ない)。
        // すべてのファイルを取得するときは、画像の拡張子のファイルでだけ進める (付属のログやテキストが増えるだけで、
        // 画像が届いているように見せないため)。
        if (!file.IsBacklog && !file.IsRefetch && (!_allFiles || LatestImageChoice.Rank(file.Name) == 0))
        {
            _metrics.NewFileSaved(file.SinceDiscovery);
        }

        try
        {
            FileCompleted?.Invoke(file);
        }
        catch (Exception ex)
        {
            // 購読側 (画面) の不具合で転送を止めない。
            _log.Warn($"完了通知の処理で例外: {ex.Message}");
        }
    }

    private void SetState(WatcherState state, string? detail)
    {
        string? note;
        lock (_gate)
        {
            note = SetStateLocked(state, detail);
        }

        LogState(note);
    }

    /// <summary>状態の移り変わりを、詳しいログに書く (<see cref="SetStateLocked"/> が返した材料を、ロックの外で)。</summary>
    private void LogState(string? note)
    {
        if (note is not null)
        {
            _log.DetailInfo(note);
        }
    }

    /// <returns>状態か補足が変わったときは、詳しいログに書く 1 行 (呼び出し側が、ロックの外で <see cref="LogState"/> に渡す)。</returns>
    private string? SetStateLocked(WatcherState state, string? detail)
    {
        // 停止の指示を受けた後は、「接続中」などへ戻さない。
        if (_state == WatcherState.Stopping && state is not (WatcherState.Stopped or WatcherState.Error))
        {
            return null;
        }

        var previous = _state;
        var changed = previous != state || !string.Equals(_detail, detail, StringComparison.Ordinal);
        _state = state;
        _detail = detail;
        var handler = StateChanged;
        if (handler is not null)
        {
            // ロックの外で呼ぶ (購読側が GetStatus を呼んでも詰まらないように)。
            _ = Task.Run(() => handler(state, detail));
        }

        return changed ? $"状態: {previous} → {state}{(detail is null ? string.Empty : " (" + detail + ")")}" : null;
    }

    public WatcherStatus GetStatus()
    {
        WatcherState state;
        string? detail;
        string? question;
        int connections;
        int effectiveTransfers;
        bool shared;
        Waiting? waiting;
        lock (_gate)
        {
            waiting = _waiting;
            shared = _sharedConnection;
            state = _state;
            detail = _detail;
            question = state == WatcherState.AuthenticationRequired ? _authenticationQuestion : null;
            connections = _connectionCount;
            effectiveTransfers = _throttle.SingleTransfer ? 1 : _effectiveTransfers;
        }

        var throttleNote = _throttle.Note;

        // 取得の状態・保存先・走査の集計は、専用のスレッドで読む。それらは、履歴の書き込みなどが持つロックを使うので、
        // 保存先が固まると戻らないことがある。ここ (画面のスレッドのこともある) は、短い時間だけ待ち、戻らなければ
        // 前回の写しを返す。見張りの記録 (下の Stall) は、ロックなしで読めるので、保存先が固まっていても出せる。
        var view = ReadView(out var stale);
        var metrics = _metrics.Snapshot();
        var arrival = _metrics.ArrivalSnapshot();
        var counts = view.Counts;
        var stall = DescribeStall(_watch.Snapshot());
        return new WatcherStatus
        {
            State = state,
            Detail = detail,
            AuthenticationQuestion = question,
            ConnectionCount = connections,
            SharedConnection = shared,
            DirectoryState = view.DirectoryState,
            Counts = counts,
            ScanInProgress = metrics.ScanInProgress,
            ScanProgress = metrics.ScanProgress,
            LastSuccessfulScan = metrics.LastSuccessfulScan,
            LastScanDuration = metrics.LastScanDuration,
            ActualScanInterval = metrics.ActualScanInterval,
            PipelinedListing = metrics.PipelinedListing,
            BytesPerSecond = _metrics.SampleSpeed(),
            TotalBytes = metrics.TotalBytes,
            FilesDownloaded = metrics.FilesDownloaded,
            Errors = metrics.Errors,
            DiskSpaceLow = metrics.DiskSpaceLow,
            DiskFreeBytes = metrics.DiskSpaceLow && _metrics.DiskFreeWhenLow >= 0 ? _metrics.DiskFreeWhenLow : null,
            MinimumFreeSpace = _options.MinimumFreeSpace,
            LatestName = view.LatestName,
            LatestPath = view.LatestPath,
            LatestCompletedUtc = view.LatestCompletedUtc,
            Availability = _metrics.AvailableStats(),
            SkippedSymlinks = view.SkippedSymlinks,
            UnknownEntries = view.UnknownEntries,
            UnreadableFolders = view.UnreadableFolders,
            UnreadableFolderExample = view.UnreadableFolderExample,
            UnreadableFolderReasons = view.UnreadableFolderReasons,
            Symlinks = view.Symlinks,
            UnresolvedSymlinks = view.UnresolvedSymlinks,
            UnverifiedCompletedLinks = view.UnverifiedCompletedLinks,
            LongestQueueWait = view.LongestQueueWait,
            LongestLiveQueueWait = view.LongestLiveQueueWait,
            Backlog = state == WatcherState.Watching && arrival.ScanSucceededThisConnection ? _backlogNow : TransferBacklog.None,
            StabilityInterval = view.StabilityInterval ?? _options.StabilityInterval,
            StabilityNote = view.StabilityNote,
            Adjustments = throttleNote is null ? view.Adjustments : [.. view.Adjustments, throttleNote],
            EffectiveTransferConcurrency = effectiveTransfers,
            TransferOperationTimeout = _throttle.TransferOperationTimeout,
            TransferThrottleNote = throttleNote,
            ServerProfile = view.ServerProfile,
            FastDiscovery = view.FastDiscovery,
            LastContentRecheckDuration = view.LastContentRecheckDuration,
            MaxContentRecheckDuration = view.MaxContentRecheckDuration,
            ContentRecheckBacklog = view.ContentRecheckBacklog,
            ContentRecheckOldestDelay = view.ContentRecheckOldestDelay,
            AuxiliaryChecksDeferred = view.AuxiliaryChecksDeferred,
            UnresolvedChanges = view.UnresolvedChanges,
            ChangeRecordFailures = counts.ChangeRecordFailures,
            CorrectionsUnwritten = view.CorrectionsUnwritten,
            SourceAliasBefore = _store?.AliasWriting?.Before,
            SourceAliasNow = _store?.AliasWriting?.Now,
            LastSuccessfulScanUtc = arrival.LastSuccessfulScanUtc,
            LastNewArrivalSavedUtc = arrival.LastNewArrivalSavedUtc,
            NewArrivalsSaved = arrival.NewArrivalsSaved,
            ScanSucceededThisConnection = arrival.ScanSucceededThisConnection,
            ContentRechecksAbandoned = view.ContentRechecksAbandoned,
            ContentRechecksDropped = view.ContentRechecksDropped,
            AutoRefetched = _metrics.AutoRefetched,
            RefetchReplaced = _metrics.RefetchReplaced,
            RefetchHeldForUser = counts.Unpublished,
            AutoRefetchGivenUp = counts.AutoRefetchGivenUp,
            AutoRefetchInProgress = counts.AutoRefetchActive + counts.AutoRefetchWaiting,
            AutoRefetchSuspended = counts.AutoRefetchSuspended,
            AutoRefetchSuspendReason = counts.AutoRefetchSuspendReason,
            AutoRefetchHeldForSpace = counts.AutoRefetchHeldForSpace,
            ReplacedFiles = view.ReplacedCount,
            ReplacedBytes = view.ReplacedBytes,
            RefetchNote = DescribeRefetch(_metrics.AutoRefetched, _metrics.RefetchReplaced, counts.Unpublished, counts),
            RefetchAttention = view.RefetchAttention,
            RefetchStoreOnlyAttention = view.RefetchStoreOnlyAttention,
            RefetchTrackedAttention = view.RefetchTrackedAttention,
            UnfinishedNote = waiting?.Describe(_time),
            LongestIdle = stall.Longest,
            StallNote = stall.Note,
            Stalled = stall.Stalled,
            LocalStallNote = stall.LocalNote,
            CountsAreStale = stale,
            RepeatedTransferTimeouts = _throttle.ConsecutiveTimeouts,
            RepeatedTransferTimeoutNote = _throttle.ConsecutiveTimeouts >= TransferThrottle.StrikesPerStep
                ? $"転送が、サーバーの応答待ちの時間切れを {_throttle.ConsecutiveTimeouts} 回続けて繰り返していて、その間 1 件も取得できていません (受信は進んでいます。回線が遅いと思われます)。"
                : null,
        };
    }

    // ---------------------------------------------------------------- 見張り (表示と記録だけ。打ち切りや再接続はしない)

    /// <summary>通信の段階が、この時間進まなければ「通信が進んでいません」と表示・記録する (表示の初期値。打ち切りはしない)。</summary>
    internal static readonly TimeSpan StallWarningAfter = TimeSpan.FromSeconds(120);

    /// <summary>保存先の準備 (履歴の読み込みと照合) は、件数が多いと正常でも長くかかるので、知らせるまでの時間を長くする。</summary>
    internal static readonly TimeSpan PreparingWarningAfter = TimeSpan.FromMinutes(10);

    /// <summary>見張りが記録を確かめる間隔。</summary>
    internal static readonly TimeSpan WatchInterval = TimeSpan.FromSeconds(5);

    /// <summary>状態の集計 (ロックを使う部分) を、呼び出した側が待つ時間。これを過ぎたら、前回の写しを返す。</summary>
    internal static readonly TimeSpan StatusWait = TimeSpan.FromMilliseconds(250);

    /// <summary>保存先の側の処理は、遅い保存先では正常でも時間がかかるので、知らせるまでの時間を長くする。</summary>
    internal static readonly TimeSpan LocalWarningAfter = TimeSpan.FromMinutes(5);

    internal static bool IsLocalStage(ActivityStage stage) =>
        stage is ActivityStage.PreparingLocal or ActivityStage.LocalWrite or ActivityStage.Flush or ActivityStage.Publish or ActivityStage.ListingLocal
            or ActivityStage.LocalCheck or ActivityStage.CorrectionRetry or ActivityStage.ClosingLocal;

    /// <summary>その段階が、どれだけ進まなければ知らせるか。</summary>
    internal static TimeSpan WarningAfter(ActivityStage stage) =>
        stage == ActivityStage.PreparingLocal ? PreparingWarningAfter
        : IsLocalStage(stage) ? LocalWarningAfter
        : StallWarningAfter;

    /// <summary>
    /// 進行中の処理の一覧から、知らせることを作る。通信の側と保存先の側を別々に見る
    /// (それぞれ、設計値を超えたもののうち、いちばん長く進んでいないもの)。
    /// </summary>
    internal static (ActivitySnapshot? Longest, ActivitySnapshot? Stalled, string? Note, string? LocalNote) DescribeStall(IReadOnlyList<ActivitySnapshot> active)
    {
        ActivitySnapshot? longest = null;
        ActivitySnapshot? remote = null;
        ActivitySnapshot? local = null;
        foreach (var item in active)
        {
            if (longest is null || item.SinceProgress > longest.SinceProgress)
            {
                longest = item;
            }

            if (item.SinceProgress < WarningAfter(item.Stage))
            {
                continue;
            }

            if (IsLocalStage(item.Stage))
            {
                local = local is null || item.SinceProgress > local.SinceProgress ? item : local;
            }
            else
            {
                remote = remote is null || item.SinceProgress > remote.SinceProgress ? item : remote;
            }
        }

        static string Where(ActivitySnapshot item) =>
            item.Subject is null ? item.Connection : $"{item.Connection}、{LoginPrompts.Sanitize(item.Subject, 100)}";

        var note = remote is null
            ? null
            : $"通信が進んでいません: 「{remote.StageText}」が {remote.SinceProgress.TotalSeconds:F0} 秒進んでいません ({Where(remote)})。回線とサーバーを確かめてください。";
        var localNote = local is null
            ? null
            : $"保存先の処理が進んでいません: 「{local.StageText}」が {local.SinceProgress.TotalSeconds:F0} 秒進んでいません ({Where(local)})。保存先のドライブや共有を確かめてください。";
        return (longest, remote, note, localNote);
    }

    /// <summary>見張りの周期の処理: 進んでいない処理が現れたとき・解消したときに、1 回ずつ記録する。</summary>
    private void WatchTick()
    {
        try
        {
            var active = _watch.Snapshot();
            var (_, _, note, localNote) = DescribeStall(active);
            NoteStall(ref _stallKey, ref _stallSince, note, "通信");
            NoteStall(ref _localStallKey, ref _localStallSince, localNote, "保存先の処理");
            NoteWaitingProgress();
            NoteTransferBacklog();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // タイマーのスレッドで例外を外へ出すと、アプリごと落ちる。見張りは記録するだけなので、失敗しても監視は続ける
            // (記録の受け口が例外を出した、など)。
        }
    }

    private void NoteStall(ref string? shown, ref long since, string? note, string what)
    {
        // 文には秒数が入っていて毎回変わるので、かぎ括弧の中 (どの段階か) と丸括弧から後 (どの接続・対象か) で、同じ知らせかを見る。
        var key = note is null ? null : note[note.IndexOf('「')..note.IndexOf('」')] + note[note.IndexOf('(')..];
        string? previous;
        long began;
        lock (_gate)
        {
            previous = shown;
            shown = key;
            began = since;
            if (key is not null && key != previous)
            {
                since = _time.GetTimestamp();
            }
        }

        if (key is not null && key != previous)
        {
            _log.Warn($"見張り: {note} (見張りは表示と記録だけを行います。打ち切りや再接続は、要求が失敗したときに監視の本体が行います)");
        }
        else if (key is null && previous is not null)
        {
            _log.Info($"見張り: 進んでいなかった{what}が進みました (または終わりました)。");
            _log.Debug($"見張り: 知らせてから解消まで {DiagnosticText.Seconds(_time.GetElapsedTime(began))} (知らせていた内容: {previous})");
        }
    }

    private long _stallSince;
    private long _localStallSince;

    // ---------------------------------------------------------------- 転送待ちの見立て (減っているか、増えているか)

    private TransferBacklogJudge? _backlogJudge;
    private volatile TransferBacklog _backlogNow = TransferBacklog.None;
    private long _backlogOrigin;
    private int _backlogConnection;   // 見立ての窓を始めた接続 (_connectAttempts の値)。接続が変わったら窓を捨てる。

    /// <summary>
    /// 見張りの周期 (5 秒) で、転送待ちの見立てを 1 回進める。画面を開いているかどうかに関わらず、Core で 1 回だけ決める
    /// (画面・ログ・知らせが、同じ見立てを使う)。監視中で、いまの接続で一覧を最後まで読めているときだけ観測し、
    /// それ以外 (接続中・再接続待ち・保存先の待機・空き不足・停止処理中) では観測を捨てる (窓をまたいでつながない)。
    /// 見張りの周期の間に切れて張り直していた (短い再接続) ときも、接続が変わったので捨てる。
    /// 件数を時間内に読めなかった回は、見立てを変えない。
    /// </summary>
    private void NoteTransferBacklog()
    {
        WatcherState state;
        bool shared;
        lock (_gate)
        {
            state = _state;
            shared = _sharedConnection;
        }

        var judge = _backlogJudge ??= new TransferBacklogJudge(_options, _log);

        // 前の周期が終わっていなければ (記録の受け口が遅い、など)、この周期は見送る (見立ては 1 本の流れで進める)。
        if (!Monitor.TryEnter(judge))
        {
            return;
        }

        try
        {
            var connection = Volatile.Read(ref _connectAttempts);
            if (state != WatcherState.Watching || !_metrics.ArrivalSnapshot().ScanSucceededThisConnection || _metrics.Snapshot().DiskSpaceLow)
            {
                judge.Reset();
                _backlogNow = TransferBacklog.None;
                return;
            }

            if (connection != _backlogConnection)
            {
                // 前の観測は、別の接続のもの (短い再接続で、監視中でない状態を見張りの周期が見なかった)。
                judge.Reset();
                _backlogNow = TransferBacklog.None;
                _backlogConnection = connection;
            }

            var view = ReadView(out var stale);
            if (stale || view.Transfer is not { } transfer)
            {
                return;
            }

            if (_backlogOrigin == 0)
            {
                _backlogOrigin = _time.GetTimestamp();
            }

            var sample = new TransferSample(_time.GetElapsedTime(_backlogOrigin), transfer.Queued, transfer.Arrived, _metrics.FilesDownloaded, transfer.LongestNewWait);
            _backlogNow = judge.Observe(sample, shared, _throttle.ConcurrencyReduced);
        }
        finally
        {
            Monitor.Exit(judge);
        }
    }

    /// <summary>取得の状態・保存先・走査から読む値の写し (これらを読むにはロックが要る)。</summary>
    private sealed record StatusView
    {
        public static readonly StatusView Empty = new();

        public RemoteDirectoryState DirectoryState { get; init; } = RemoteDirectoryState.Unknown;

        public TrackerCounts Counts { get; init; }

        public string? LatestName { get; init; }

        public string? LatestPath { get; init; }

        public DateTime? LatestCompletedUtc { get; init; }

        public int SkippedSymlinks { get; init; }

        public int UnknownEntries { get; init; }

        public int UnreadableFolders { get; init; }

        public string? UnreadableFolderExample { get; init; }

        public IReadOnlyList<string> UnreadableFolderReasons { get; init; } = [];

        public int Symlinks { get; init; }

        public int UnresolvedSymlinks { get; init; }

        public int UnverifiedCompletedLinks { get; init; }

        public TimeSpan LongestQueueWait { get; init; }

        public TimeSpan LongestLiveQueueWait { get; init; }

        /// <summary>転送待ちの見立てに使う値 (保存した件数は除く。読めなければ null)。</summary>
        public (int Queued, long Arrived, TimeSpan LongestNewWait)? Transfer { get; init; }

        public TimeSpan? StabilityInterval { get; init; }

        public string? StabilityNote { get; init; }

        public IReadOnlyList<string> Adjustments { get; init; } = [];

        public string? ServerProfile { get; init; }

        public FastDiscoveryStatus? FastDiscovery { get; init; }

        public TimeSpan? LastContentRecheckDuration { get; init; }

        public TimeSpan MaxContentRecheckDuration { get; init; }

        public int ContentRecheckBacklog { get; init; }

        public TimeSpan ContentRecheckOldestDelay { get; init; }

        public int AuxiliaryChecksDeferred { get; init; }

        public int ContentRechecksAbandoned { get; init; }

        public int ContentRechecksDropped { get; init; }


        public int ReplacedCount { get; init; }

        public long ReplacedBytes { get; init; }

        public IReadOnlyList<string> RefetchAttention { get; init; } = [];

        public int RefetchStoreOnlyAttention { get; init; }

        public int RefetchTrackedAttention { get; init; }

        public int UnresolvedChanges { get; init; }

        public int CorrectionsUnwritten { get; init; }
    }

    private StatusView ComputeView()
    {
        BeforeStatusRead?.Invoke();
        var tracker = _tracker;
        var store = _store;
        var monitor = _monitor;
        var latest = tracker?.Latest;
        var backlog = tracker?.GetContentRecheckBacklog();
        return new StatusView
        {
            DirectoryState = monitor?.DirectoryState ?? RemoteDirectoryState.Unknown,
            Counts = tracker?.GetCounts() ?? default,
            LatestName = latest?.Name,
            LatestPath = latest?.Path,
            LatestCompletedUtc = latest?.CompletedUtc,
            SkippedSymlinks = monitor?.SkippedSymlinks ?? 0,
            UnknownEntries = monitor?.UnknownEntries ?? 0,
            UnreadableFolders = monitor?.UnreadableFolders ?? 0,
            UnreadableFolderExample = monitor?.UnreadableFolderExample,
            UnreadableFolderReasons = monitor?.UnreadableFolderReasons ?? [],
            Symlinks = monitor?.Symlinks ?? 0,
            UnresolvedSymlinks = monitor?.UnresolvedSymlinks ?? 0,
            UnverifiedCompletedLinks = tracker?.UnverifiedCompletedLinks ?? 0,
            LongestQueueWait = tracker?.LongestQueueWait(liveOnly: false) ?? TimeSpan.Zero,
            LongestLiveQueueWait = tracker?.LongestQueueWait(liveOnly: true) ?? TimeSpan.Zero,
            Transfer = tracker?.GetTransferSample(),
            StabilityInterval = tracker?.CurrentStabilityInterval,
            StabilityNote = monitor?.StabilityNote,
            Adjustments = monitor?.Adjustments ?? [],
            ServerProfile = monitor?.ServerProfileText,
            FastDiscovery = monitor?.FastDiscoveryStatus,
            LastContentRecheckDuration = monitor?.LastContentRecheckDuration,
            MaxContentRecheckDuration = monitor?.MaxContentRecheckDuration ?? TimeSpan.Zero,
            ContentRecheckBacklog = backlog?.Count ?? 0,
            ContentRecheckOldestDelay = backlog?.OldestDelay ?? TimeSpan.Zero,
            AuxiliaryChecksDeferred = monitor?.AuxiliaryChecksDeferred ?? 0,
            ContentRechecksAbandoned = tracker?.ContentRechecksAbandoned ?? 0,
            ContentRechecksDropped = tracker?.ContentRechecksDropped ?? 0,

            ReplacedCount = store?.ReplacedCount ?? 0,
            ReplacedBytes = store?.ReplacedBytes ?? 0,
            UnresolvedChanges = store?.CountUnresolvedChanges(_nameFilter.IsMatch) ?? 0,
            CorrectionsUnwritten = store?.UnwrittenCorrectionCount ?? 0,
            RefetchAttention = tracker is not null && store is not null ? RefetchAttentionOf(tracker, store, _nameFilter) : [],
            RefetchStoreOnlyAttention = tracker is not null && store is not null ? StoreOnlyAttentionOf(tracker, store, _nameFilter) : 0,
            RefetchTrackedAttention = tracker?.GetRefetchAttention(int.MaxValue).Count ?? 0,
        };
    }

    /// <summary>
    /// 集計の写しを読む。専用のスレッドに読ませ、<see cref="StatusWait"/> だけ待つ。戻らなければ (保存先が固まっている、など)
    /// 前回の写しを返し、<paramref name="stale"/> を true にする。
    /// </summary>
    private StatusView ReadView(out bool stale)
    {
        if (!_viewLive)
        {
            stale = false;
            try
            {
                var now = ComputeView();
                lock (_viewGate)
                {
                    _view = now;
                }

                return now;
            }
            catch (Exception ex) when (ex is ObjectDisposedException or IOException)
            {
                lock (_viewGate)
                {
                    return _view;
                }
            }
        }

        lock (_viewGate)
        {
            var wanted = ++_viewRequested;
            if (_viewThread is null)
            {
                _viewThread = new Thread(ViewLoop) { IsBackground = true, Name = "SftpWatcher status" };
                _viewThread.Start();
            }

            Monitor.PulseAll(_viewGate);
            var deadline = Environment.TickCount64 + (long)StatusWait.TotalMilliseconds;
            while (_viewCompleted < wanted)
            {
                var remaining = deadline - Environment.TickCount64;
                if (remaining <= 0 || !Monitor.Wait(_viewGate, (int)remaining))
                {
                    break;
                }
            }

            stale = _viewCompleted < wanted;
            return _view;
        }
    }

    private void ViewLoop()
    {
        while (true)
        {
            long serving;
            lock (_viewGate)
            {
                while (_viewCompleted >= _viewRequested)
                {
                    // 監視が終わったか、しばらく誰も読みに来なければ、スレッドを終える (次に読まれたときに、また起こす)。
                    if (!_viewLive || (!Monitor.Wait(_viewGate, TimeSpan.FromSeconds(10)) && _viewCompleted >= _viewRequested))
                    {
                        _viewThread = null;
                        return;
                    }
                }

                serving = _viewRequested;
            }

            StatusView view;
            try
            {
                view = ComputeView();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // 保存先を閉じている途中など。前回の写しのまま。
                view = _view;
            }

            lock (_viewGate)
            {
                _view = view;
                _viewCompleted = serving;
                Monitor.PulseAll(_viewGate);
            }
        }
    }

    /// <summary>
    /// 自動では置き換えなかったもの (追跡の側の理由) と、入れ替えについて確かめてほしいもの (保存先の側: 確認待ち・退避した版・読めない跡)。
    /// 名前と文が同じものは 1 回だけ (同じ名前でも、文が違えば両方を出す。保存先の側の理由を落とさない)。
    /// </summary>
    /// <remarks>
    /// 保存先の側の確認待ちは、監視の対象の名前のものだけ (取得しないことにしたファイルの確認待ちは、前の監視で残っていても出さない。
    /// 追跡の側には、対象の名前しか入らない)。
    /// </remarks>
    private static IReadOnlyList<string> RefetchAttentionOf(FileStateTracker tracker, LocalFileStore store, FileNameFilter filter)
    {
        var tracked = tracker.GetRefetchAttention().Select(item => $"{item.Name}: {item.Note}").ToList();
        var seen = new HashSet<string>(tracked, StringComparer.Ordinal);
        return [.. tracked.Concat(store.GetReplaceAttention(isTarget: filter.IsMatch).Select(item => $"{item.Name}: {item.Note}").Where(line => !seen.Contains(line)))];
    }

    /// <summary><see cref="RefetchAttentionOf"/> のうち、保存先の側だけにあるもの (追跡の側に理由の無い名前) の件数。</summary>
    /// <remarks>表示の上限 (20 件) で切る前の、保存先の側の全部から数える。</remarks>
    private static int StoreOnlyAttentionOf(FileStateTracker tracker, LocalFileStore store, FileNameFilter filter)
    {
        var seen = new HashSet<string>(tracker.GetRefetchAttention(int.MaxValue).Select(item => $"{item.Name}: {item.Note}"), StringComparer.Ordinal);
        return store.GetReplaceAttention(int.MaxValue, filter.IsMatch).Count(item => !seen.Contains($"{item.Name}: {item.Note}"));
    }

    /// <summary>自動の取り直しについての 1 行の文 (知らせることが無ければ null)。</summary>
    internal static string? DescribeRefetch(int autoRefetched, int replaced, int heldForUser, TrackerCounts counts)
    {
        var parts = new List<string>();
        if (counts.AutoRefetchSuspended)
        {
            parts.Add("自動の取り直しを止めています: "
                + (counts.AutoRefetchSuspendReason ?? "取り直しが多すぎます")
                + $" (変わったままのファイル {counts.ChangedAfterCompletion:N0} 件は「要確認」の一覧にあり、手動で取り直せます)");
        }

        if (counts.AutoRefetchHeldForSpace > 0)
        {
            parts.Add($"保存先の空き容量が少ないので、取り直し {counts.AutoRefetchHeldForSpace:N0} 件を保留しています (新しい画像の取得は続けています)");
        }

        if (autoRefetched > 0)
        {
            var kept = new List<string>();
            if (replaced > 0)
            {
                kept.Add($"古い方を .sftpwatcher\\replaced へ退避 {replaced:N0} 件");
            }

            parts.Add($"取得した後でサーバー側が変わったファイルを、自動で取り直しました: {autoRefetched:N0} 件"
                + (kept.Count > 0 ? $" ({string.Join("、", kept)})" : string.Empty));
        }

        if (heldForUser > 0)
        {
            parts.Add($"{heldForUser:N0} 件は、保存先のファイルを入れ替えていません (確認が要ります。新しい版は .sftpwatcher\\pending にあります)");
        }

        if (counts.AutoRefetchGivenUp > 0)
        {
            parts.Add($"{counts.AutoRefetchGivenUp:N0} 件は、{FileStateTracker.AutoRefetchLimit} 回取り直しても変わり続けたので、自動の取り直しをやめました");
        }

        return parts.Count > 0 ? string.Join("。", parts) + "。" : null;
    }

    /// <summary>要確認のファイルと理由。</summary>
    public IReadOnlyList<(string Name, string Problem)> GetAttentionList() => _tracker?.GetAttentionList() ?? [];

    /// <summary>
    /// まだ取得していない名前を、サーバー側の更新日時の新しい順に、最大 <paramref name="max"/> 件と、その総数
    /// (切り戻しのときに、ほかの道具で先に救う画像を知るため)。覚えている値だけで答える (サーバーにも保存先にも問い合わせない)。
    /// </summary>
    public NotFetchedList GetNotFetched(int max = 200) => _tracker?.GetNotFetched(max) ?? NotFetchedList.Empty;

    /// <summary>取得した後で、リモートのサイズまたは更新日時が変わっていたファイル。</summary>
    public IReadOnlyList<ChangedAfterCompletion> GetChangedAfterCompletion() => _tracker?.GetChangedAfterCompletion() ?? [];

    /// <summary>
    /// [最新画像を開く] で、最新画像 <paramref name="missingName"/> が保存先に無かった (利用者が動かした・消した)。
    /// 保存先にある取得済みの中から選び直し、そのパスを返す (無ければ null)。保存先のファイルを見るので、画面のスレッドからは呼ばない。
    /// </summary>
    public string? ReselectLatestImage(string missingName) => _tracker?.ReselectLatestPresent(missingName, File.Exists)?.Path;

    /// <summary>
    /// 取得した後でリモートが変わっていたファイルを取り直す (利用者の指示で行う。自動では行わない)。
    /// 新しい内容を取得・検証できてから、古いローカルファイルを <c>.sftpwatcher\replaced\</c> へ退避して置き換える。
    /// </summary>
    /// <returns>取り直しの対象にした件数。</returns>
    public int RefetchChanged(IEnumerable<string> names)
    {
        var count = _tracker?.RequestRefetch(names) ?? 0;
        if (count > 0)
        {
            _log.Info($"取得後にリモートが変わっていた {count:N0} 件を取り直します (古いファイルは消さずに退避します)。");
        }

        return count;
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync(force: true).ConfigureAwait(false);
        _stop.Dispose();
        _abort.Dispose();
    }
}
