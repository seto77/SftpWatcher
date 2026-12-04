using System.Text;
using SftpWatcher.Core;

namespace SftpWatcher.WinForms;

/// <summary>小窓に出す状態の種類。印 (● ◷ ！ ■) と色を決める。色だけに頼らず、印と言葉でも区別できるようにしている。</summary>
public enum StatusKind
{
    /// <summary>■ 止まっている (利用者が止めた・まだ始めていない)。</summary>
    Stopped,

    /// <summary>◷ 待っている (接続中・再接続待ち・フォルダの作成待ち・停止処理中)。そのうち自分で進む。</summary>
    Waiting,

    /// <summary>● 監視中 (一覧を最後まで読めていて、取得が進んでいる)。</summary>
    Watching,

    /// <summary>！ 利用者の対応が要る (監視が止まった・容量不足・フォルダを読めない・転送が追いつかない)。</summary>
    Attention,
}

/// <summary>知らせ 1 件。</summary>
/// <param name="Text">利用者に見せる文。</param>
/// <param name="Warning">対応や注意が要るものか (false は、知っておけばよいだけのもの。色を変えて出す)。</param>
public sealed record AppNotice(string Text, bool Warning);

/// <summary>小窓の表示を作る材料のうち、<see cref="WatcherStatus"/> に無いもの。</summary>
public sealed record StatusContext
{
    /// <summary>表示する取得元のサーバー (監視中は実際のもの、止まっているときは設定か前回の Run のもの)。</summary>
    public string Host { get; init; } = string.Empty;

    /// <summary>接続先の全体 (user@host:port)。詳細に出す。</summary>
    public string Identity { get; init; } = string.Empty;

    public string RemoteDirectory { get; init; } = string.Empty;

    /// <summary>実際の保存先。</summary>
    public string LocalDirectory { get; init; } = string.Empty;

    /// <summary>取得元と保存先が、前回の Run の記録から来たものか (「前回」と明記する)。</summary>
    public bool IsPrevious { get; init; }

    /// <summary>監視の指定 (知らせの文に、期待サイズの有無と同時転送数を使う)。始めていなければ null。</summary>
    public WatchOptions? Options { get; init; }

    /// <summary>監視を始めた時刻 (詳細に出す)。</summary>
    public DateTime? StartedUtc { get; init; }

    /// <summary>止まっているときの一言 (「利用者が停止」「前回は中断」など)。無ければ null。</summary>
    public string? StoppedReason { get; init; }

    /// <summary>前回の Run の記録にある、最後の正常走査の時刻 (この起動でまだ監視していないときに出す)。</summary>
    public DateTime? PreviousScanUtc { get; init; }

    /// <summary>前回の Run の記録にある、最後の新着保存の時刻。</summary>
    public DateTime? PreviousSaveUtc { get; init; }

    /// <summary>画面の側から足す知らせ (設定や記録を保存できない、前回の Run の案内、など)。</summary>
    public IReadOnlyList<AppNotice> AppNotices { get; init; } = [];

    /// <summary>終了を予約しているか (停止処理が終わったらアプリを終える)。</summary>
    public bool ExitAfterStop { get; init; }

    /// <summary>
    /// ログインの入力待ち (<see cref="WatcherState.AuthenticationRequired"/>) に入った時刻。入力待ちでなければ null。
    /// 夜中に入って朝まで誰も気付かないことがあるので、いつから取得が止まっているのかを、必ず出す。
    /// </summary>
    public DateTime? LoginWaitSinceUtc { get; init; }

    /// <summary>サーバーが、ログインの途中で出した案内 (最後に届いたもの)。無ければ null。</summary>
    public ServerNotice? ServerNotice { get; init; }

    /// <summary>
    /// 利用者が [取り直す] を押して、まだ結果が出ていない件数 (取り直しは、押してから置き換わるまで 30 秒以上かかる。
    /// その間、「押したのに何も起きない」と見えないように、確認中であることを出す)。
    /// </summary>
    public int ManualRefetchPending { get; init; }

    /// <summary>[取り直す] を押した時刻 (<see cref="ManualRefetchPending"/> が 0 より大きいとき)。</summary>
    public DateTime? ManualRefetchSinceUtc { get; init; }

    /// <summary>保存先が、別の取得元の画像の保存先だったので始めなかったとき、その持ち主の取得元。そうでなければ null。</summary>
    public string? DestinationOwnedBy { get; init; }

    /// <summary>保存先の由来を確かめられなかったので始めなかったとき、その理由。そうでなければ null。</summary>
    public string? DestinationUnknownReason { get; init; }

    /// <summary>保存先が、再開する Run の保存先ではない (保存先 ID が違う) ので始めなかったとき、その理由。そうでなければ null。</summary>
    public string? DestinationNotSameReason { get; init; }

    /// <summary>訂正の一覧 (取得後にサーバー側で更新されて、入れ替えた画像) の件数。</summary>
    public int Corrections { get; init; }

    // ---- ここから下は、Core から値が来るのを待っている受け口 (来たら、MainForm.BuildContext で 1 行ずつつなぐ)。

    /// <summary>保存先に書けずに待っている理由 (待っていなければ null)。Core の値を待っている。</summary>
    public string? DestinationUnwritable { get; init; }

    /// <summary>通信が進んでいない段階 (一覧・転送など) と、その長さ。進んでいれば null。Core の値を待っている。</summary>
    public (string Phase, TimeSpan For)? TransferStalled { get; init; }

    /// <summary>回線が遅いので、転送を 1 件に控えているか。Core の値を待っている。</summary>
    public bool SingleTransferOnly { get; init; }

    /// <summary>
    /// まだ取得していない画像の名前 (切り戻しの情報に出す)。[詳細・ログ] を開いたとき・[WinSCP に戻すための情報をコピー] を押したときにだけ読む
    /// (画面の更新のたびには読まない)。まだ読んでいなければ null。
    /// </summary>
    public NotFetchedSnapshot? NotFetched { get; init; }
}

/// <summary>まだ取得していない画像の名前を、ある時点で読んだもの。</summary>
/// <param name="List">読めた一覧 (新しい順)。時間内に読めなかったときは null。</param>
/// <param name="TakenUtc">読んだ時刻。</param>
public sealed record NotFetchedSnapshot(NotFetchedList? List, DateTime TakenUtc)
{
    /// <summary>切り戻しの情報に、名前を出す件数。</summary>
    public const int Shown = 20;
}

/// <summary>小窓に出す内容 (文字はすべて組み立て済み。長いパスや名前を幅に合わせて省略するのは、画面の側)。</summary>
public sealed record StatusView
{
    public StatusKind Kind { get; init; }

    /// <summary>状態の印 (● ◷ ！ ■)。</summary>
    public string Mark { get; init; } = "■";

    /// <summary>状態の一言 (「監視中」「再接続待ち」「要対応　容量不足で転送待ち (走査は継続)」など)。</summary>
    public string Headline { get; init; } = string.Empty;

    /// <summary>Run の名前 (取得元のフォルダの最後の名前)。分からなければ空。</summary>
    public string RunName { get; init; } = string.Empty;

    /// <summary>
    /// 取得元のフォルダのパスにある、課題番号らしい名前 (例: 2026A8001)。同じ番号の Run を取り違えないよう、Run の名前に添えて出す。
    /// それらしいものが無ければ空。
    /// </summary>
    public string ProposalName { get; init; } = string.Empty;

    /// <summary>窓のタイトル (タスクバーにも出る)。例: 「● 監視中 123456 — SftpWatcher」。</summary>
    public string Title { get; init; } = "SftpWatcher";

    public string SourceCaption { get; init; } = "取得元";

    public string DestCaption { get; init; } = "保存先";

    /// <summary>「正常走査 6秒前」など。</summary>
    public string ScanClock { get; init; } = string.Empty;

    /// <summary>「新着保存 18秒前」「新着保存 まだ」など。</summary>
    public string SaveClock { get; init; } = string.Empty;

    /// <summary>最新の画像の名前 (無ければ「-」)。</summary>
    public string Latest { get; init; } = "-";

    /// <summary>
    /// 最新の画像を開けない理由 (取り直しの途中・差し替え待ちで、途中の版を開かせないために最新画像を出していないとき)。
    /// 開ける・まだ 1 枚も無いときは null。
    /// </summary>
    public string? LatestNote { get; init; }

    /// <summary>「取得済 12,485　待機 2」。</summary>
    public string Counts { get; init; } = string.Empty;

    /// <summary>「要確認 0」「要確認 2 (+変化 1)」。</summary>
    public string Attention { get; init; } = "要確認 0";

    /// <summary>要確認と、取得後に変わったファイルの合計 (0 より大きければ目立たせる)。</summary>
    public int AttentionCount { get; init; }

    /// <summary>知らせの全部。重要なものが先。</summary>
    public IReadOnlyList<string> Notices { get; init; } = [];

    /// <summary>知らせを 1 行にまとめたもの (最も重要な 1 件。安定待ちを自動で延ばしている間は、それを必ず添える)。無ければ空。</summary>
    public string NoticeLine { get; init; } = string.Empty;

    /// <summary><see cref="NoticeLine"/> が、対応や注意の要る知らせか (false なら、知っておけばよいだけのもの)。</summary>
    public bool NoticeWarning { get; init; }

    /// <summary><see cref="NoticeLine"/> に出し切れなかった知らせの数。</summary>
    public int MoreNotices { get; init; }

    /// <summary>[詳細・ログ] に出す、詳しい内容 (複数行)。</summary>
    public string Details { get; init; } = string.Empty;

    /// <summary>
    /// 知らせが無く、順調に取得できているときの一言 (「置いておいて大丈夫」と分かるように)。それ以外のときは空。
    /// </summary>
    public string CalmLine { get; init; } = string.Empty;

    /// <summary>監視が動いているか (止まった・エラーで止まった、以外)。</summary>
    public bool Running { get; init; }

    /// <summary>停止処理の途中か ([今すぐ中断…] を出す)。</summary>
    public bool Stopping { get; init; }

    /// <summary>ログインの入力待ちか ([入力して再開] を出す)。</summary>
    public bool NeedsLogin { get; init; }
}

/// <summary>状態ごとの、小窓に出す文 (見出し・何が起きたか・どうすればよいか)。</summary>
/// <param name="Shown">小窓の見出し (印の後ろに出る)。</param>
/// <param name="What">何が起きたか (1 行)。件数や時刻など、その場で決まる部分は、画面の側が足す。</param>
/// <param name="Action">どうすればよいか (1 行。押すボタンがあるときは、その名前を [ ] で書く)。</param>
public sealed record StatusHelpEntry(string Shown, string What, string Action);

/// <summary>
/// 状態ごとの「何が起きたか」と「どうすればよいか」を、1 か所にまとめたもの。小窓の知らせと、説明書の「困ったとき」が、同じ文を使う。
/// </summary>
/// <remarks>
/// 使うのは、説明書を読まずに 1 人で使う初心者。対応が要る状態 (！) には、必ず「どうすればよいか」を対で出し、
/// 対処が思い当たらない状態を作らない。専門の言葉 (走査、一覧取得など) は、ここには書かない。
/// </remarks>
public static class StatusHelp
{
    /// <summary>
    /// 知らせと知らせの間 (半角の空白 2 つ)。同じ場面で 2 つ以上の知らせを 1 行に出すときに挟む (作者の方針 2026-11-27:
    /// 1 つの知らせは一文、知らせと知らせの間は空白 2 つ)。
    /// </summary>
    public const string Gap = "  ";

    /// <summary>知らせを、<see cref="Gap"/> を挟んで 1 行につなぐ (空のものは飛ばす)。</summary>
    public static string Join(params string?[] parts) => string.Join(Gap, parts.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p!.Trim()));

    /// <summary>何が起きたかと、どうすればよいかを、1 行につなぐ。</summary>
    public static string Line(this StatusHelpEntry entry) => Join(entry.What, entry.Action);

    /// <summary>スリープ・ホスト鍵の知らせの末尾 (知らせの行を押すと消える)。</summary>
    public const string DismissHint = "読み終えたら、この知らせを押して消してください。";

    public static readonly StatusHelpEntry LoginRequired = new(
        "要対応　ログイン操作が必要です",
        "新しい画像の取得は止まっていますので、[入力して再開] を押して画面の案内に従ってください。",
        string.Empty);

    public static readonly StatusHelpEntry LoginFailed = new(
        "要対応　監視は止まっています",
        "ログインできなかったので、監視は止まっています。",
        "直してから [この Run を再開] を押してください。");

    public static readonly StatusHelpEntry Stopped = new(
        "要対応　監視は止まっています",
        "監視は止まっていますので、理由は知らせの行を見てください。",
        "原因を確認してから [この Run を再開] を押してください。");

    public static readonly StatusHelpEntry DestinationOwned = new(
        "要対応　この保存先は使えません",
        "この保存先には、別の取得元の画像が入っている (または、由来を確かめられない) ので、始めていません。混ざらないようにするためです。",
        "[この Run を再開] を押すと、新しいフォルダで始めるか、保存先を選び直すかを選べます。");

    public static readonly StatusHelpEntry DestinationNotSame = new(
        "要対応　前回の Run の保存先ではありません",
        "この保存先は、前回の Run を保存した媒体やフォルダではないので、始めていません。",
        "元の媒体を戻してから [この Run を再開] を押してください。");

    public static readonly StatusHelpEntry DestinationInUse = new(
        "要対応　保存先を、別の SftpWatcher が使っています",
        "別の SftpWatcher が、この保存先を使っています。",
        "もう 1 つの SftpWatcher の窓を探して、そちらを使うか、そちらを止めてから [この Run を再開] を押してください。");

    public static readonly StatusHelpEntry DiskFull = new(
        "要対応　保存先の空きが足りません",
        "保存先の空き不足で取得を待っていますので、[保存先を開く] で空きを作ってください (保存後も 512 MB の空きが必要です)。",
        string.Empty);

    public static readonly StatusHelpEntry AccessDenied = new(
        "要対応　読み取り権限がありません",
        "サーバー側のフォルダを読む権限がありません。",
        "[停止…] で止めてから、[設定] の「取得元と保存先」で、フォルダを選び直してください。");

    public static readonly StatusHelpEntry Behind = new(
        "要対応　転送待ちが増えています",
        TransferAdvice.RisingText + "。",
        "[詳細・ログ] で回線と保存先を確認し、続く場合は説明書の「転送待ちが増え続けるとき」を見てください。");

    /// <summary>転送待ちが増えている間に、1 枚も保存できていないときの知らせ。</summary>
    public const string NothingSaved = "直近 2 分間、新しい画像を 1 枚も保存できていません。";

    public static readonly StatusHelpEntry CatchingUp = new(
        "古い画像から取得中",
        "直近 1 分で n 枚を保存し、転送待ちは n 枚に減りました (新着の最長待ち n 分)。",
        TransferAdvice.OldestFirstNote);

    public static readonly StatusHelpEntry CatchingUpNewest = new(
        "溜まった画像を取得中",
        "直近 1 分で n 枚を保存し、転送待ちは n 枚に減りました (新着の最長待ち n 分)。",
        string.Empty);

    public static readonly StatusHelpEntry QueueWaiting = new(
        "画像の転送待ち",
        "直近 1 分で n 枚を保存しました (転送待ち n 枚、新着の最長待ち n 分)。",
        "「取得済」が増えない場合は、[詳細・ログ] で回線と保存先を確認してください。");

    public static readonly StatusHelpEntry Reconnecting = new(
        "再接続待ち",
        "自動で再接続を試みますので、施設の LAN または VPN につながっているか確認してください。",
        string.Empty);

    public static readonly StatusHelpEntry FolderMissing = new(
        "待機　取得元フォルダが見つかりません",
        "サーバー側のフォルダが、まだありません。",
        "取得元フォルダが見つかれば自動で取得を始めます (指定を直すときは [停止…] の後に [設定])。");

    public static readonly StatusHelpEntry ListFailed = new(
        "待機　サーバーのフォルダを読めません (再試行中)",
        "サーバー側のフォルダの中身を読めなかったので、自動で再試行しています。",
        "しばらく続くときは、[詳細・ログ] で理由を確認してください。");

    /// <summary>
    /// 取得元の下のフォルダのうち、中を読めないものがある (読む権限が無い・読むと続けて接続が切れる、など)。見出しの n は個数。
    /// 画面では「n 個」の後ろに、フォルダの名前の例を括弧で添える。
    /// </summary>
    public static readonly StatusHelpEntry FoldersUnreadable = new(
        "待機　読めないフォルダ n 個",
        "サーバー側のフォルダ n 個の中を読めないため、その中のファイルを取得できていません。",
        "読めるようになれば自動で取得します。続くときは、[詳細・ログ] でフォルダの名前と理由 (読む権限が無い、フォルダが多すぎる、など) を見てください。");

    public static readonly StatusHelpEntry NothingYet = new(
        "待機　対象のファイルがまだありません",
        "対象のファイルが、まだ 1 件もありません。",
        "実験の前なら、このまま待てます。画像ができているのに出ないときは、[設定] の「取得元と保存先」で、フォルダとファイル名の条件を確かめてください。");

    /// <summary>
    /// 対象の名前のファイルはあるが、どれも「指定した日時以降のファイルだけ取得する」の日時より前のとき (見出しは <see cref="NothingYet"/> のまま、
    /// 知らせの行で、日時の指定のためだと分かるようにする)。画面では「指定の日時」の後ろに、その日時を括弧で添える。
    /// </summary>
    public static readonly StatusHelpEntry OlderThanSince = new(
        "(知らせの行) 指定の日時より前のファイル n 件は取得していません",
        "指定の日時より前のファイル n 件は取得していません。",
        "日時を変えるときは、[停止…] の後に [設定] の「取得元と保存先」で直してください。");

    /// <summary><see cref="OlderThanSince"/> の、何が起きたかの文 (日時と件数を入れたもの)。</summary>
    public static string OlderThanSinceWhat(DateTime sinceUtc, int count) =>
        $"指定の日時 ({ModifiedSince.Text(sinceUtc)}) より前のファイル {count:N0} 件は取得していません。";

    public static readonly StatusHelpEntry NeedsAttention = new(
        "要確認　画像 n 件 (監視中)",
        "自動で取得できなかった画像か、取得後に確認が必要な画像がありますので、「要確認」を押して理由を見てください。",
        string.Empty);

    public static readonly StatusHelpEntry Watching = new(
        "監視中",
        "新着が無い間も「サーバー確認」の時刻が新しければ、正常に監視中です。",
        string.Empty);

    public static readonly StatusHelpEntry Connecting = new(
        "接続中",
        "サーバーに接続中ですので、そのままお待ちください。",
        "入力画面が出たら質問に答え、スマートフォンで承認を求められたら承認してください。");

    public static readonly StatusHelpEntry Stopping = new(
        "停止処理中",
        "転送の途中の画像を、最後まで保存してから止まります。",
        "そのまま待ってください。急ぐときは [今すぐ中断…] (転送の途中の画像は、次に始めたときに取り直します)。");

    public static readonly StatusHelpEntry LinksExcluded = new(
        "待機　リンク n 件は設定で対象外",
        "名前の合うシンボリックリンクはありますが、設定で取得しないことにしているので、対象外です。",
        "[停止…] で止めてから、[設定] の「取得元と保存先」で「シンボリックリンクも取得する」を有効にしてください。");

    public static readonly StatusHelpEntry LinksUnreadable = new(
        "待機　n 件のリンク先を読めません",
        "名前の合うシンボリックリンクはありますが、リンクの先を読めないので、取得できません (リンク切れなど)。",
        "サーバー側のフォルダが正しいかを確かめてください (施設に確認が要ることがあります)。");

    public static readonly StatusHelpEntry Unverified = new(
        "(知らせの行) 確かめられていない画像 n 件",
        "取得後に変わったかどうかを確認できていない画像の数は、「未確認」を見てください。",
        "解析結果を確定する前に、[詳細・ログ] で画像名と理由を見て、サーバー上の原本と照合してください。");

    public static readonly StatusHelpEntry Verifying = new(
        "(2 行目) 照合待ち n",
        "保存先にある画像は、サーバーと一致を確かめたものから「取得済」に数えます。",
        "新しい画像の取得を優先しますので、操作は不要です。");

    public static readonly StatusHelpEntry ServerUpdated = new(
        "(知らせの行) サーバー側で更新された画像 n 件を自動で取り直しています",
        "サーバー側で更新された画像 n 件を自動で取り直していますので、操作は不要です。",
        "置き換えに確認が必要な画像は、「要確認」を見てください。");

    public static readonly StatusHelpEntry ReplaceHeld = new(
        "要確認　古い版のまま n 枚 (監視中)",
        "新しい版は取得済みですが、保存先はまだ古い版です。",
        "「要確認」で理由を見てから、[取り直す] を押してください。");

    public static readonly StatusHelpEntry Corrected = new(
        "(知らせの行) 入れ替えた画像 n 枚",
        "取得後にサーバー側で更新された画像を新しい版に入れ替え、古い版は退避フォルダに保存しました。",
        "古い版で解析した場合は、[詳細・ログ] の [訂正の一覧を開く] で対象を見て、解析をやり直してください。");

    public static readonly StatusHelpEntry ChangeRecordFailed = new(
        "要対応　履歴に記録できません",
        "取得後の変化を保存先の履歴に記録できないので、取り直しを保留しています",
        "[保存先を開く] で保存先のドライブの空きと書き込めるかを確認してください (記録できるようになると、自動で再開します)。");

    public static readonly StatusHelpEntry DestinationUnwritable = new(
        "要対応　保存先に書き込めません",
        "保存先に書き込めないので、取得を待っています",
        Join("元の保存先に書き込めるようになると、自動で取得を再開します。", "つながったかは [保存先を開く] で見てください。"));

    public static readonly StatusHelpEntry RepeatedTimeout = new(
        "要対応　転送の時間切れが続いています",
        "サーバーの応答待ちで転送の時間切れが続き、1 枚も取得できていないので、回線が遅い可能性があります。",
        "[詳細・ログ] を見て、続く場合は説明書の「WinSCP に戻す」の手順で切り替えてください。");

    public static readonly StatusHelpEntry LocalStalled = new(
        "要対応　保存先の処理が進んでいません",
        "保存先への書き込みが、しばらく進んでいません。",
        "アプリは待ち続けますので、保存先のドライブ (ネットワークのドライブならその接続) を確認し、止まっている処理を [詳細・ログ] で見てください。");

    public static readonly StatusHelpEntry ScanStopped = new(
        "要対応　最後のサーバー確認から n 分",
        "サーバーのフォルダが 10 分以上確認できず、この間の新しい画像を見つけていない可能性があります。",
        "[詳細・ログ] でネットワークと保存先を確認し、続く場合は説明書の「WinSCP に戻す」の手順で切り替えてください。");

    public static readonly StatusHelpEntry ScanStale = new(
        "待機　最後のサーバー確認から n 分",
        "サーバーのフォルダがしばらく確認できず、新しい画像の発見が遅れている可能性があります。",
        "監視は続いていますが、最後の確認から 10 分以上たつと「要対応」になります。");

    public static readonly StatusHelpEntry Unfinished = new(
        "(知らせの行) 止めた処理の終わりを待っています",
        "前の処理が終わるまで、次の接続も「停止中」への切り替えもしません。",
        "長く続く場合は、保存先のドライブと回線を確認し、待っている処理を [詳細・ログ] で見てください。");

    public static readonly StatusHelpEntry CountsStale = new(
        "(2 行目) (少し前の値)",
        "件数を時間内に確認できず前回の値になっていますが、しばらくして消えれば問題ありません。",
        "続く場合は、保存先のドライブや共有フォルダにアクセスできるか確認してください。");

    public static readonly StatusHelpEntry Stalled = new(
        "待機　通信が進んでいません",
        "サーバーとの通信がしばらく進んでいません。",
        "施設の LAN または VPN を確認し、続く場合は [詳細・ログ] を見てください。");

    public static readonly StatusHelpEntry SingleTransfer = new(
        "(知らせの行) 同時転送を 1 件に抑えています",
        "転送の時間切れが続いたため同時転送を 1 件に抑えていますが、取得が安定すると再接続のときに段階的に戻すので、操作は不要です。",
        string.Empty);

    public static readonly StatusHelpEntry BehindSlowLine = new(
        "(知らせの行) 同時転送を抑えている間に、転送待ちが増えているとき",
        "転送の時間切れが続いたため同時転送を 1 件に抑えており、設定を上げても増えません。",
        "続く場合は、施設の LAN から接続するか、説明書の「WinSCP に戻す」を見て切り替えてください。");

    public static readonly StatusHelpEntry BehindShared = new(
        "(知らせの行) 監視と転送で 1 本の接続を使っている間に、転送待ちが増えているとき",
        "監視と転送で 1 本の接続を使っているため、同時に転送できるのは 2 件までです。",
        "続く場合は、[詳細・ログ] で回線と保存先を確認してください。");

    public static readonly StatusHelpEntry FastDiscovery = new(
        "(知らせの行) 新しい画像を名前で先に探しています (自動)",
        "フォルダの確認に時間がかかるため、ファイル名で新しい画像を自動で先に探しています。",
        string.Empty);

    public static readonly StatusHelpEntry SlowListing = new(
        "(知らせの行) サーバーのフォルダの確認に n 秒かかっています",
        "サーバーのフォルダの確認に n 秒かかっているため、新しい画像の発見が遅れることがあります。",
        "遅れが問題になる場合は、[詳細・ログ] の [ログをまとめる] で作った ZIP を担当者に送ってください。");

    public static readonly StatusHelpEntry PreviousAbnormal = new(
        "(ログ) 前回の実行は、正常に終了していません",
        "前回は、強制終了・電源断などで終わっています。取得の履歴と保存先の画像を照合し、確認が必要な画像を照合待ちにしています。",
        "大きさと日時が履歴と合う画像は、そのまま「取得済」に数えますので、操作は不要です。");

    public static readonly StatusHelpEntry Slept = new(
        "(知らせの行) PC がスリープしていました",
        "PC は HH:mm から HH:mm までスリープしていて、その間は画像を取得していません。",
        Join(SleptResume, DismissHint));

    /// <summary>スリープの後の知らせの 2 つ目 (いつ取得するか、何を見ればよいか)。</summary>
    public const string SleptResume = "サーバーに残っている対象の画像は、監視の再開後に取得しますので、「サーバー確認」の時刻が新しくなったか見てください。";

    public static readonly StatusHelpEntry Interrupted = new(
        "停止中　前回は中断",
        "前回の Run は、停止の操作をしないまま終わっています (PC の再起動、Windows の更新など)。",
        "[この Run を再開] で、続きから取得します。");

    /// <summary>この保存先を前に使ったときと、サーバーのホスト鍵 (身元の確認) が変わっているときの一言。</summary>
    public const string HostKeyChanged = "この保存先を前に使ったときと、サーバーの身元の確認 (ホスト鍵) が変わっています。施設がサーバーを更新したと聞いていなければ、施設に確認してください (取得は続けています)。";

    /// <summary>「監視中は PC をスリープさせない」を外しているときの一言。</summary>
    public const string SleepAllowed = "この PC がスリープすると、取得は止まります ([設定] の「表示」で「監視中は PC をスリープさせない」を外しています)。";

    /// <summary>知らせが無く、順調に取得できているときの一言。</summary>
    public static readonly string Calm = Watching.Line();

    /// <summary>説明書の「困ったとき」の表の区分 (優先順位の順) と、その中の状態 (小窓に出る順)。</summary>
    public static IReadOnlyList<(string Group, IReadOnlyList<StatusHelpEntry> Entries)> Groups =>
    [
        ("1. 人が来るまで、取得が進まない",
            [LoginRequired, LoginFailed, Stopped, DestinationOwned, DestinationNotSame, DestinationInUse, DestinationUnwritable, DiskFull, AccessDenied, ChangeRecordFailed, RepeatedTimeout, LocalStalled, ScanStopped, Interrupted]),
        ("2. 見えている画像に、訂正・確認が要る",
            [ReplaceHeld, NeedsAttention, Unverified, Corrected, Behind, BehindSlowLine, BehindShared]),
        ("3. 自動で待っている・復旧している",
            [Connecting, Reconnecting, ScanStale, Stalled, CatchingUp, CatchingUpNewest, QueueWaiting, FolderMissing, ListFailed, FoldersUnreadable, NothingYet, OlderThanSince, LinksExcluded, LinksUnreadable, Stopping, Unfinished, Slept, SingleTransfer, SlowListing, CountsStale, PreviousAbnormal]),
        ("4. 順調",
            [Watching, Verifying, ServerUpdated, FastDiscovery]),
    ];

    /// <summary>説明書の「困ったとき」に載せる一覧 (小窓に出る順)。</summary>
    public static IReadOnlyList<StatusHelpEntry> All => [.. Groups.SelectMany(g => g.Entries)];

    /// <summary>説明書の「困ったとき」の表 (Markdown)。説明書へ写すための、開発用。</summary>
    public static string MarkdownTable()
    {
        // 何が起きたかの文は、画面では後ろに理由を足すので「。」で終わらないものがある。表では、文として閉じる。
        static string Cell(string text) => text.Replace("|", "\\|", StringComparison.Ordinal);
        static string Sentence(string text) => text.EndsWith('。') ? text : text + "。";
        var text = new StringBuilder();
        text.AppendLine("| 区分 | 小窓の表示 | 何が起きたか | どうすればよいか |");
        text.AppendLine("|---|---|---|---|");
        foreach (var (group, entries) in Groups)
        {
            foreach (var entry in entries)
            {
                text.AppendLine($"| {Cell(group)} | {Cell(entry.Shown.Replace('　', ' '))} | {Cell(Sentence(entry.What))} | {Cell(entry.Action)} |");
            }
        }

        return text.ToString();
    }
}

/// <summary>
/// 監視の状況から、小窓に出す内容を組み立てる。画面を持たない純粋な関数なので、状態ごとの文言と知らせの順序を、
/// 画面を出さずに試験できる。
/// </summary>
public static class StatusPresenter
{
    /// <summary>状態の印。</summary>
    public static string MarkOf(StatusKind kind) => kind switch
    {
        StatusKind.Watching => "●",
        StatusKind.Waiting => "◷",
        StatusKind.Attention => "！",
        _ => "■",
    };

    public static StatusView Build(WatcherStatus? status, StatusContext context, DateTime nowUtc)
    {
        var s = status;
        var running = s is not null && s.State is not (WatcherState.Stopped or WatcherState.Error);
        var (kind, headline) = Headline(s, context, nowUtc);
        var notices = Notices(s, context, nowUtc);

        // 安定待ちを自動で延ばしているあいだは、ほかの知らせがあっても必ず併せて出す (新しい画像の取得が、その分遅れているため)。
        var stability = s?.StabilityNote;
        var line = notices.Count > 0 ? notices[0].Text : string.Empty;
        if (stability is not null)
        {
            line = StatusHelp.Join(line, stability + "。");
        }

        var all = notices.Select(n => n.Text).ToList();
        if (stability is not null)
        {
            all.Add(stability + "。");
        }

        var run = context.RemoteDirectory.Trim().Length == 0 ? string.Empty : StatusText.RunName(context.RemoteDirectory);
        var mark = MarkOf(kind);
        var titleWord = headline.Split('　')[0];
        var (scan, save) = Clocks(s, context, running, nowUtc);
        var c = s?.Counts ?? default;
        var images = s is null ? default : CountsOf(s, context);

        // 最新の画像がサーバー側で変わって取り直している間 (差し替え待ちを含む) は、Core が「最新画像」を返さない
        // (途中の版を開かせないため)。そのときは「-」ではなく、理由を出す。
        var latestHidden = s is { LatestName: null } && c.Completed > 0
            && c.ChangedAfterCompletion + s.RefetchHeldForUser + s.AutoRefetchInProgress > 0;

        var view = new StatusView
        {
            Kind = kind,
            Mark = mark,
            Headline = headline,
            RunName = run,
            ProposalName = StatusText.ProposalName(context.RemoteDirectory),
            Title = $"{mark} {titleWord}{(run.Length > 0 ? " " + run : string.Empty)} — SftpWatcher",
            SourceCaption = context.IsPrevious ? "前回の取得元" : "取得元",
            DestCaption = context.IsPrevious ? "前回の保存先" : "保存先",
            ScanClock = scan,
            SaveClock = save,
            Latest = latestHidden ? "(取り直しの途中のため、いまは開けません)" : s?.LatestName ?? "-",
            LatestNote = latestHidden
                ? "最新画像は取り直し中か差し替え待ちのため、終わるまで [最新画像を開く] は使えません。"
                : null,
            Counts = s is null ? "取得済 -・未取得 -" : CountsLine(s, context),
            Attention = AttentionText(images),
            AttentionCount = images.NotFine,
            Notices = all,
            NoticeLine = line,
            NoticeWarning = notices.Count > 0 && notices[0].Warning,
            CalmLine = kind == StatusKind.Watching && line.Length == 0 && headline == StatusHelp.Watching.Shown ? StatusHelp.Calm : string.Empty,
            MoreNotices = Math.Max(0, notices.Count - 1),
            Running = running,
            Stopping = s?.State == WatcherState.Stopping,
            NeedsLogin = s?.State == WatcherState.AuthenticationRequired,
        };
        return view with { Details = Details(s, context, view) };
    }

    /// <summary>
    /// 追跡している画像の、件数の内訳。画面に出す件数 (見出し・2 行目・「要確認」・切り戻しの情報) は、すべてここから取る
    /// (同じ画像を 2 回数えないための引き算を、1 か所にまとめる)。
    /// </summary>
    /// <remarks>
    /// 追跡している名前は、取得済み・差し替え待ち・未取得・照合待ち・要確認の 5 つのうち、1 つだけに入る (合計が総数)。
    /// 「サーバー側で更新」は 6 つ目の区分ではなく、取得済み (取り直しの前)・未取得 (取り直し中)・差し替え待ちにまたがる印なので、
    /// 2 行目には足さない。5 つの区分は、Core の値 (<see cref="TrackerCounts.Completed"/>・<see cref="TrackerCounts.Unpublished"/>・
    /// <see cref="TrackerCounts.NotFetched"/>・<see cref="TrackerCounts.VerificationPending"/>・<see cref="TrackerCounts.NeedsAttention"/>)
    /// をそのまま使う (画面の側で引き算をしない)。
    /// </remarks>
    /// <param name="Completed">取得済み: 保存先にある版が、取得済みの版。</param>
    /// <param name="Unpublished">差し替え待ち: 新しい版を取得したが、保存先にあるのは、まだ古い版。</param>
    /// <param name="NotFetched">未取得 (照合待ちを除く)。</param>
    /// <param name="Verifying">照合待ち: 保存先に前からあった画像を、サーバーのものと見比べるのを待っている。</param>
    /// <param name="Failed">要確認: 自動では取得できなかったもの。</param>
    /// <param name="NotReplaced">取得済みのうち、サーバー側で更新されたが、自動では置き換えないもの (人の指示を待っている)。</param>
    /// <param name="Unverified">取得済みのうち、取得した後で変わっていないかを確かめられていないもの。</param>
    public readonly record struct ImageCounts(int Completed, int Unpublished, int NotFetched, int Verifying, int Failed, int NotReplaced, int Unverified)
    {
        /// <summary>追跡している画像の総数。</summary>
        public int Total => Completed + Unpublished + NotFetched + Verifying + Failed;

        /// <summary>人の確認が要るもの (取得できなかった + 自動では置き換えない)。「要確認」に出す数。</summary>
        public int NeedsReview => Failed + NotReplaced;

        /// <summary>緑の「監視中」にしない理由になる数 (古い版のまま + 確認が要る + 確かめられていない)。</summary>
        public int NotFine => Unpublished + NeedsReview + Unverified;
    }

    /// <summary>監視の状況から、件数の内訳を作る。</summary>
    public static ImageCounts CountsOf(WatcherStatus s, StatusContext context)
    {
        var c = s.Counts;

        // 自動の取り直しが働いている間は、放っておけば取り直されるものは数えない。自動ではやめたものだけ。
        // 止まっている (設定で止めた・多すぎて止めた) ときは、変わったままのもの全部が、指示を待っている。
        // どちらのときも、入れ替えについて確かめてほしいこと (保存先の側だけにある知らせ: 読めない途中の跡、など) は足す。
        // 入れ替えから手を引いたもの (新しい版は取得済み) は、差し替え待ちの方に入っているので、ここには足さない
        // (Core では「変わったまま」にも入っているので、引く)。
        // 保存先の側だけの件数は、一覧の表示の上限 (20 件) で切る前の数 (一覧の行数で切らない)。
        var storeOnly = Math.Max(0, s.RefetchStoreOnlyAttention);
        var notReplaced = storeOnly + Math.Max(0, AutoRefetchActive(s, context.Options)
            ? Math.Max(s.AutoRefetchGivenUp, Math.Max(s.RefetchTrackedAttention, s.RefetchAttention.Count - storeOnly) - s.RefetchHeldForUser)
            : c.ChangedAfterCompletion - s.RefetchHeldForUser);
        // 差し替え待ちは、入れ替えから手を引いて利用者の確認を待っているもの (Core の区分)。
        return new ImageCounts(
            c.Completed,
            c.Unpublished,
            c.NotFetched,
            c.VerificationPending,
            c.NeedsAttention,
            Math.Max(0, notReplaced),
            UnverifiedCount(s));
    }

    /// <summary>
    /// 2 行目: 画像の状態を、件数で。5 つの区分のうち、取得済と未取得はいつも、照合待ちと差し替え待ちは、あるときだけ出す
    /// (要確認は、右の「要確認」に出る)。
    /// </summary>
    internal static string CountsLine(WatcherStatus s, StatusContext context)
    {
        var n = CountsOf(s, context);
        var text = $"取得済 {n.Completed:N0}・未取得 {n.NotFetched:N0}";
        if (n.Verifying > 0)
        {
            text += $"・照合待ち {n.Verifying:N0}";
        }

        if (n.Unpublished > 0)
        {
            text += $"・差し替え待ち {n.Unpublished:N0}";
        }

        // 集計が時間内に読めず、前回の値を出している (保存先が固まっていると起こる)。いまの値のように見せない。
        if (s.CountsAreStale)
        {
            text += " (少し前の値)";
        }

        return text;
    }

    /// <summary>右の「要確認」の文: 緑にしない理由の内訳を、見出しと同じ言葉で (無ければ「要確認 0」)。</summary>
    internal static string AttentionText(ImageCounts n)
    {
        var parts = new List<string>();
        if (n.Unpublished > 0)
        {
            parts.Add($"古い版 {n.Unpublished:N0}");
        }

        if (n.NeedsReview > 0 || parts.Count == 0 && n.Unverified == 0)
        {
            parts.Add($"要確認 {n.NeedsReview:N0}");
        }

        if (n.Unverified > 0)
        {
            parts.Add($"未確認 {n.Unverified:N0}");
        }

        return string.Join("・", parts);
    }

    // ---------------------------------------------------------------- 取得後に変わった画像 (自動の取り直し)

    /// <summary>自動の取り直しが働いているか (設定で止めておらず、「多すぎる」で止まってもいない)。</summary>
    internal static bool AutoRefetchActive(WatcherStatus s, WatchOptions? options) =>
        (options?.AutoRefetchChanged ?? true) && !s.AutoRefetchSuspended;

    /// <summary>
    /// 一覧は最後まで読めているのに、取得したもの・取得を待っているもの・取得できなかったものが、1 件も無いか。
    /// </summary>
    internal static bool NothingToFetch(WatcherStatus s)
    {
        var c = s.Counts;
        return s.State == WatcherState.Watching
            && s.DirectoryState == RemoteDirectoryState.Ok
            && s.ScanSucceededThisConnection
            && c.Completed + c.Pending + c.NeedsAttention + c.ChangedAfterCompletion == 0;
    }

    // ---------------------------------------------------------------- 状態の一言

    /// <summary>最後の正常な走査から、この時間を超えたら「要対応」にする (待っていても戻らないことが多い)。</summary>
    internal static readonly TimeSpan ScanStoppedAfter = TimeSpan.FromMinutes(10);

    /// <summary>
    /// 最後の正常な走査からの経過が、これを超えたら緑の「監視中」にしない: 監視の間隔 × 3 + 直前の走査時間 (最低 60 秒)。
    /// </summary>
    internal static TimeSpan ScanStaleAfter(WatcherStatus s, StatusContext context)
    {
        var interval = context.Options?.ScanInterval ?? TimeSpan.FromSeconds(5);
        var limit = interval * 3 + (s.LastScanDuration ?? TimeSpan.Zero);
        return limit < TimeSpan.FromSeconds(60) ? TimeSpan.FromSeconds(60) : limit;
    }

    /// <summary>
    /// 監視中なのに、最後の正常な走査から長く経っているときの経過 (どの経路で止まっても効く歯止め)。
    /// 監視中でない (接続中・再接続待ちなど)・まだ 1 度も走査できていないときは null (別の表示がある)。
    /// </summary>
    internal static TimeSpan? ScanStale(WatcherStatus s, StatusContext context, DateTime nowUtc)
    {
        if (s.State != WatcherState.Watching || s.LastSuccessfulScanUtc is not { } last)
        {
            return null;
        }

        var elapsed = nowUtc - last;
        return elapsed >= ScanStaleAfter(s, context) ? elapsed : null;
    }

    /// <summary>見出しに入れる、止まっている分数 (切り捨て。最低 1)。</summary>
    private static int Minutes(TimeSpan elapsed) => Math.Max(1, (int)elapsed.TotalMinutes);

    private static (StatusKind Kind, string Text) Headline(WatcherStatus? s, StatusContext context, DateTime nowUtc)
    {
        if (s is null || s.State == WatcherState.Stopped)
        {
            return (StatusKind.Stopped, context.StoppedReason is { Length: > 0 } reason ? $"停止中　{reason}" : "停止中");
        }

        switch (s.State)
        {
            case WatcherState.Error:
                return (StatusKind.Attention,
                    context.DestinationOwnedBy is not null || context.DestinationUnknownReason is not null ? StatusHelp.DestinationOwned.Shown
                    : context.DestinationNotSameReason is not null ? StatusHelp.DestinationNotSame.Shown
                    : s.Detail is { } inUse && inUse.Contains("別の SftpWatcher が使用中", StringComparison.Ordinal) ? StatusHelp.DestinationInUse.Shown
                    : "要対応　監視は止まっています");
            case WatcherState.Stopping:
                var waiting = s.Counts.Downloading > 0 ? $"　転送 {s.Counts.Downloading:N0} 件の完了待ち" : string.Empty;
                return (StatusKind.Waiting, (context.ExitAfterStop ? "終了処理中" : StatusHelp.Stopping.Shown) + waiting);
            case WatcherState.Connecting or WatcherState.ReconnectWait when s.RepeatedTransferTimeoutNote is not null:
                // 転送の時間切れのたびに、接続を張り直している。「接続中」「再接続待ち」と交互に出して、ふつうの再接続に見せない。
                return (StatusKind.Attention, StatusHelp.RepeatedTimeout.Shown);
            case WatcherState.Connecting:
                return (StatusKind.Waiting, StatusHelp.Connecting.Shown);
            case WatcherState.ReconnectWait:
                return (StatusKind.Waiting, StatusHelp.Reconnecting.Shown);
            case WatcherState.AuthenticationRequired:
                // 待っていても進まない (人が入力するまで、接続を試みない)。「待機」ではなく、対応が要るものとして出す。
                return (StatusKind.Attention, StatusHelp.LoginRequired.Shown);
            case WatcherState.DestinationUnavailable:
                // 保存先に書けないので、取得を止めて待っている。元のドライブが戻れば自動で続けるが、人が戻すまでは進まない。
                return (StatusKind.Attention, StatusHelp.DestinationUnwritable.Shown);
        }

        // ここから下は「監視中」(接続できている)。走査が成功していても、画像が手元に届かない状態を「監視中」だけで済ませない。
        if (s.DiskSpaceLow)
        {
            return (StatusKind.Attention, StatusHelp.DiskFull.Shown);
        }

        switch (s.DirectoryState)
        {
            case RemoteDirectoryState.AccessDenied:
                return (StatusKind.Attention, StatusHelp.AccessDenied.Shown);
            case RemoteDirectoryState.Missing:
                // Run が始まる前のフォルダを先に指定しておく使い方がある (現れるまで、何時間でも待ってよい)。
                return (StatusKind.Waiting, StatusHelp.FolderMissing.Shown);
        }

        if (s.RepeatedTransferTimeoutNote is not null)
        {
            // 優先順位 1: 時間切れのたびに張り直すので、「再接続後の確認中」に隠れないよう、その判定より先に見る。
            return (StatusKind.Attention, StatusHelp.RepeatedTimeout.Shown);
        }

        if (s.LocalStallNote is not null)
        {
            // 優先順位 1: 保存先が固まると、件数も時刻も前の値のままになり、順調に見えてしまう。
            return (StatusKind.Attention, StatusHelp.LocalStalled.Shown);
        }

        // 優先順位 1: どの経路で止まっても効く歯止め。サーバーの確認が 10 分以上進んでいなければ、要対応にする。
        var stale = ScanStale(s, context, nowUtc);
        if (stale >= ScanStoppedAfter)
        {
            return (StatusKind.Attention, StatusHelp.ScanStopped.Shown.Replace("n 分", $"{Minutes(stale.Value):N0} 分", StringComparison.Ordinal));
        }

        if (s.DirectoryState == RemoteDirectoryState.Failed)
        {
            return (StatusKind.Waiting, StatusHelp.ListFailed.Shown);
        }

        if (!s.ScanSucceededThisConnection)
        {
            // 初回と再接続の直後は、一覧を最後まで読めてから「監視中」にする。
            var progress = s.ScanInProgress && s.ScanProgress > 0 ? $" ({s.ScanProgress:N0} 件…)" : string.Empty;
            return (StatusKind.Waiting, (s.LastSuccessfulScanUtc is null ? "初回の確認中" : "再接続後の確認中") + progress);
        }

        if (NothingToFetch(s))
        {
            // 一覧は最後まで読めているが、取得できるものが 1 件も無い。取得先やファイル名の条件を間違えていても、ここへ来る。
            // Run が始まる前のフォルダを先に指定しておく使い方があるので「要対応」にはしないが、緑の「監視中」のままにもしない。
            // 原因が分かっているときは、それと件数を先に言う (名前の合うものはあるのに、リンクなので取得していない)。
            return (StatusKind.Waiting,
                s.UnreadableFolders > 0 ? UnreadableHeadline(s)
                : s.SkippedSymlinks > 0 ? $"待機　リンク {s.SkippedSymlinks:N0} 件は設定で対象外"
                : s.UnresolvedSymlinks > 0 ? $"待機　{s.UnresolvedSymlinks:N0} 件のリンク先を読めません"
                : "待機　対象のファイルがまだありません");
        }

        if (context.DestinationUnwritable is not null)
        {
            return (StatusKind.Attention, StatusHelp.DestinationUnwritable.Shown);
        }

        if (s.ChangeRecordFailures > 0)
        {
            return (StatusKind.Attention, StatusHelp.ChangeRecordFailed.Shown);
        }

        // 優先順位 2: 見えている画像に、訂正・確認が要る。取得そのものは続いているが、緑の「監視中」のままにはしない。
        // 保存先にあるのが古い版のままの画像 (差し替え待ち) を、いちばん先に言う (その画像を、いま解析に使われるおそれがある)。
        var images = CountsOf(s, context);
        if (images.Unpublished > 0)
        {
            return (StatusKind.Attention, $"要確認　古い版のまま {images.Unpublished:N0} 枚 (監視中)");
        }

        if (images.NotFine > 0)
        {
            // 見出しは短く、件数は合わせて 1 つ (内訳は、右の「要確認」と知らせの行に、同じ数で出る)。長いと、小窓の幅で切れる。
            return (StatusKind.Attention, $"要確認　画像 {images.NotFine:N0} 件 (監視中)");
        }

        // 通信やサーバーの確認が進んでいない (具体的な障害) を、「転送待ちが増えています」より先に見せる
        // (止まっている間は転送待ちが増えるのは当然で、増えていることを先に言うと、原因の方を見落とす)。サーバーの確認が遅れているときは、緑にしない。
        if (stale is { } late)
        {
            return (StatusKind.Waiting, StatusHelp.ScanStale.Shown.Replace("n 分", $"{Minutes(late):N0} 分", StringComparison.Ordinal));
        }

        if (context.TransferStalled is not null)
        {
            return (StatusKind.Waiting, StatusHelp.Stalled.Shown);
        }

        // 転送待ちが、窓 2 つ続けて増えている (Core の見立て)。待ちが長いだけ・減っているときは、ここに来ない。
        // 原因の分かっている知らせ (保存先・履歴・古い版のまま・要確認・通信の停滞) を先に見せる。
        if (s.Backlog.State == TransferBacklogState.FallingBehind)
        {
            return (StatusKind.Attention, StatusHelp.Behind.Shown);
        }

        // 優先順位 3: 自動で待っている。

        // 中を読めないサブフォルダがある。その中のファイルは取得できていないので、緑の「監視中」にしない (codex2 m1。ログの警告は 1 回だけ)。
        // 読めるようになれば、自動で取得する。
        if (s.UnreadableFolders > 0)
        {
            return (StatusKind.Waiting, UnreadableHeadline(s));
        }

        // 溜まった分を取っている間、新しい画像は待つ (古いものを優先する順序では、とくに)。取得は進んでいるので、赤にしない。
        switch (s.Backlog.State)
        {
            case TransferBacklogState.CatchingUp:
                return (StatusKind.Waiting, OldestFirst(context) ? StatusHelp.CatchingUp.Shown : StatusHelp.CatchingUpNewest.Shown);
            case TransferBacklogState.Waiting:
                return (StatusKind.Waiting, StatusHelp.QueueWaiting.Shown);
        }

        return (StatusKind.Watching, StatusHelp.Watching.Shown);
    }

    /// <summary>中を読めないサブフォルダがあるときの見出し (個数を入れる)。</summary>
    private static string UnreadableHeadline(WatcherStatus s) =>
        StatusHelp.FoldersUnreadable.Shown.Replace("n 個", $"{s.UnreadableFolders:N0} 個", StringComparison.Ordinal);

    /// <summary>中を読めないサブフォルダの知らせ (数・名前の例・すること。<paramref name="more"/> は末尾に足す文)。</summary>
    private static AppNotice UnreadableNotice(WatcherStatus s, string? more = null) =>
        new(StatusHelp.Join(StatusHelp.FoldersUnreadable.What.Replace("n 個", UnreadableWhich(s), StringComparison.Ordinal), StatusHelp.FoldersUnreadable.Action, more), Warning: true);

    /// <summary>
    /// 中を読めないサブフォルダの数と名前の例 (「1 個 (100006) 」「1,234 個 (100006 など) 」「2 個」)。
    /// 後に「の」が続く形 (括弧の後は空白 1 つ: 「1 個 (100006) の中を」)。
    /// </summary>
    private static string UnreadableWhich(WatcherStatus s) =>
        s.UnreadableFolderExample is not { } example ? $"{s.UnreadableFolders:N0} 個"
            : s.UnreadableFolders == 1 ? $"1 個 ({example}) "
            : $"{s.UnreadableFolders:N0} 個 ({example} など) ";

    /// <summary>転送の順序が「古いものを優先」か (設定が分からなければ、既定の古いもの優先とみなす)。</summary>
    private static bool OldestFirst(StatusContext context) => (context.Options?.TransferOrder ?? TransferOrder.OldestFirst) == TransferOrder.OldestFirst;

    /// <summary>転送待ちの見立て (Core) を、知らせの 1 件にする。待ちが無ければ null。</summary>
    internal static AppNotice? BacklogNotice(WatcherStatus s, StatusContext context)
    {
        var b = s.Backlog;
        if (b.State == TransferBacklogState.None)
        {
            return null;
        }

        // 事実だけ (保存した枚数・転送待ちの枚数・新着の最長待ち)。「追い付く」「生成が速すぎる」「同時転送数を ○ に」とは言わない
        // (Q・N・P からは決められない。r3-out.md A3)。古いものを優先する順序のときだけ、その順序と、見てほしい所を添える。
        // 知らせと知らせの間は空白 2 つ (StatusHelp.Join)。
        var older = OldestFirst(context) ? TransferAdvice.OldestFirstNote : string.Empty;
        switch (b.State)
        {
            case TransferBacklogState.CatchingUp:
                // 「減りました」と言えるのは、件数も 1 分前より少ないとき (Core の判定)。
                return new AppNotice(StatusHelp.Join(BacklogFacts(b, decreased: true), older), Warning: false);

            case TransferBacklogState.Waiting:
                return new AppNotice(StatusHelp.Join(BacklogFacts(b), older, StatusHelp.QueueWaiting.Action), Warning: false);

            case TransferBacklogState.FallingBehind:
            {
                var advice = b.Advice switch
                {
                    TransferAdviceKind.Throttled => StatusHelp.BehindSlowLine.Line(),
                    TransferAdviceKind.SharedConnection => StatusHelp.BehindShared.Line(),
                    TransferAdviceKind.NothingSaved => StatusHelp.Join(StatusHelp.NothingSaved, StatusHelp.Behind.Action),
                    _ => StatusHelp.Behind.Action,
                };
                // 入ったときは窓 2 つとも増えている (StatusHelp.Behind の文)。保っている間に前の窓が外れたら、「直近 1 分間は」とだけ言う (r4-out.md A3)。
                return new AppNotice(StatusHelp.Join(TransferAdvice.RisingSentence(b) + "。", BacklogFacts(b), advice), Warning: true);
            }

            default:
                return null;
        }
    }

    /// <summary>
    /// 「直近 1 分で ○ 枚を保存しました (転送待ち ○ 枚、新着の最長待ち ○ 分)。」(接続の直後で 1 分ぶんの観測が無いときは、観測できた秒数で言う。
    /// 5 秒に満たなければ、保存の枚数は言わない)。<paramref name="decreased"/> のときは「… 枚を保存し、転送待ちは ○ 枚に減りました (新着の最長待ち ○ 分)。」。
    /// </summary>
    internal static string BacklogFacts(TransferBacklog b, bool decreased = false)
    {
        var wait = StatusText.FormatDuration(b.LongestNewWait);
        var span = b.Observed >= TransferBacklogJudge.Window ? "直近 1 分"
            : b.Observed >= TimeSpan.FromSeconds(5) ? $"直近 {b.Observed.TotalSeconds:0} 秒"
            : null;
        if (decreased)
        {
            return span is null
                ? $"転送待ちは {b.Queued:N0} 枚に減りました (新着の最長待ち {wait})。"
                : $"{span}で {b.SavedLastMinute:N0} 枚を保存し、転送待ちは {b.Queued:N0} 枚に減りました (新着の最長待ち {wait})。";
        }

        return span is null
            ? $"転送待ちは {b.Queued:N0} 枚です (新着の最長待ち {wait})。"
            : $"{span}で {b.SavedLastMinute:N0} 枚を保存しました (転送待ち {b.Queued:N0} 枚、新着の最長待ち {wait})。";
    }

    /// <summary>取得した後で変わっていないかを、確かめられていない画像の数 (リンクの先を確かめ直せない + 内容を読み直せずあきらめた)。</summary>
    internal static int UnverifiedCount(WatcherStatus s) => s.UnverifiedCompletedLinks + s.ContentRechecksAbandoned;

    // ---------------------------------------------------------------- 2 つの時計

    private static (string Scan, string Save) Clocks(WatcherStatus? s, StatusContext context, bool running, DateTime nowUtc)
    {
        var nowLocal = nowUtc.ToLocalTime();
        if (s is null)
        {
            if (!context.IsPrevious)
            {
                return ("サーバー確認 -", "新着保存 -");
            }

            // 前回の Run の記録。時刻は、記録を書いた時点のもの (電源断などで、最後の数十秒ぶんは入っていないことがある)。
            return (
                context.PreviousScanUtc is { } scan ? $"前回のサーバー確認 {StatusText.FormatClockTime(scan.ToLocalTime(), nowLocal)} (記録時点)" : "前回のサーバー確認 なし",
                context.PreviousSaveUtc is { } save ? $"前回の新着保存 {StatusText.FormatClockTime(save.ToLocalTime(), nowLocal)}" : "前回の新着保存 なし");
        }

        if (!running)
        {
            // 止まった後は、経過ではなく時刻で見せる (「○秒前」が進み続けると、まだ動いているように見えるため)。
            return (
                s.LastSuccessfulScanUtc is { } scan ? $"最後のサーバー確認 {StatusText.FormatClockTime(scan.ToLocalTime(), nowLocal)}" : "サーバー確認 なし",
                s.LastNewArrivalSavedUtc is { } save ? $"最後の新着保存 {StatusText.FormatClockTime(save.ToLocalTime(), nowLocal)}" : "新着保存 なし");
        }

        var scanText = s.LastSuccessfulScanUtc is { } lastScan
            ? "サーバー確認 " + StatusText.FormatElapsed(nowUtc - lastScan)
            : s.ScanInProgress ? $"初回の確認中 ({s.ScanProgress:N0} 件…)" : "サーバー確認 まだ";
        var saveText = s.LastNewArrivalSavedUtc is { } lastSave
            ? "新着保存 " + StatusText.FormatElapsed(nowUtc - lastSave)
            : "新着保存 まだ";
        return (scanText, saveText);
    }

    // ---------------------------------------------------------------- 知らせ

    /// <summary>利用者が気付くべきこと。重要なものを先に並べる (安定待ちの自動延長は、別に必ず添えるので含めない)。</summary>
    private static List<AppNotice> Notices(WatcherStatus? s, StatusContext context, DateTime nowUtc)
    {
        var notices = new List<AppNotice>();
        if (s is null)
        {
            notices.AddRange(context.AppNotices);
            return notices;
        }

        var c = s.Counts;
        var remote = context.Options?.RemoteDirectory ?? context.RemoteDirectory;
        if (context.ManualRefetchPending > 0 && s.State is not (WatcherState.Stopped or WatcherState.Error))
        {
            // 利用者が、いま指示したこと。押してから置き換わるまで 30 秒以上かかるので、動いていることを先頭に出す。
            var waited = context.ManualRefetchSinceUtc is { } pressed ? $" (指示してから {StatusText.FormatDuration(nowUtc - pressed)})" : string.Empty;
            notices.Add(new AppNotice($"取り直しを指示した {context.ManualRefetchPending:N0} 件は、サーバー側の書き込みが落ち着いてから取得します{waited}。", Warning: false));
        }

        if (s.State == WatcherState.Error)
        {
            // ログインできなかったときは、「パスワードが違う」と決め付けずに、考えられる理由と、次にすることを言う
            // (Core の元の文は、[詳細・ログ] の「状態の補足」に出ている)。
            var connection = context.Options?.Connection;
            var advice = LoginAdvice.ForFailure(s.Detail, !string.IsNullOrEmpty(connection?.Password), !string.IsNullOrWhiteSpace(connection?.PrivateKeyPath));
            notices.Add(Warn(context.DestinationOwnedBy is { } owner
                ? StatusHelp.Join($"この保存先には、別の取得元 ({owner}) の画像が入っているので、始めていません。", StatusHelp.DestinationOwned.Action)
                : context.DestinationUnknownReason is { } unknown
                    ? StatusHelp.Join($"この保存先は、由来を確かめられないので、始めていません ({unknown.TrimEnd('。')})。", StatusHelp.DestinationOwned.Action)
                : context.DestinationNotSameReason is { } notSame
                    ? StatusHelp.Join($"{StatusHelp.DestinationNotSame.What.TrimEnd('。')} ({notSame.TrimEnd('。')})。", StatusHelp.DestinationNotSame.Action)
                : s.Detail is { } inUse && inUse.Contains("別の SftpWatcher が使用中", StringComparison.Ordinal)
                    ? StatusHelp.DestinationInUse.Line()
                : advice is not null
                ? StatusHelp.Join(StatusHelp.LoginFailed.What, advice, StatusHelp.LoginFailed.Action)
                : StatusHelp.Join($"監視は止まっています{(string.IsNullOrWhiteSpace(s.Detail) ? string.Empty : $" ({s.Detail!.TrimEnd('。')})")}。", StatusHelp.Stopped.Action)));
        }

        var unpublishedNow = CountsOf(s, context).Unpublished;
        if (unpublishedNow > 0 && s.State is not (WatcherState.Stopped or WatcherState.Error))
        {
            // 古い版のままの画像 (入れ替えを 1 回試して、手を引いたもの)。自動では試し直さないので、理由を見てもらう。
            notices.Add(Warn(StatusHelp.Join($"新しい版は取得済みですが、保存先の {unpublishedNow:N0} 枚はまだ古い版です。", StatusHelp.ReplaceHeld.Action)));
        }

        if (context.DestinationUnwritable is { } unwritable && s.State is not (WatcherState.Stopped or WatcherState.Error))
        {
            // することを先に言う (小窓の知らせは 2 行で切れる。Core の理由は長く、パスを含むので後ろへ)。
            notices.Add(Warn(StatusHelp.Join(StatusHelp.DestinationUnwritable.What + "。", StatusHelp.DestinationUnwritable.Action, $"理由: {unwritable.TrimEnd('。')}。")));
        }

        if (s.RepeatedTransferTimeoutNote is not null && s.State is not (WatcherState.Stopped or WatcherState.Error))
        {
            // Core の文 (段階と回数) は [詳細・ログ] に出す。ここは、何が起きたかと、どうすればよいかだけ。
            var what = s.RepeatedTransferTimeouts > 0
                ? StatusHelp.RepeatedTimeout.What.Replace("時間切れが続き", $"時間切れが {s.RepeatedTransferTimeouts:N0} 回続き", StringComparison.Ordinal)
                : StatusHelp.RepeatedTimeout.What;
            notices.Add(Warn(StatusHelp.Join(what, StatusHelp.RepeatedTimeout.Action)));
        }

        if (s.LocalStallNote is { } localStall && s.State is not (WatcherState.Stopped or WatcherState.Error))
        {
            var lasted = SecondsIn(localStall, "秒進んでいません") is { } seconds ? $" ({StatusText.FormatDuration(seconds)})" : string.Empty;
            notices.Add(Warn(StatusHelp.Join($"{StatusHelp.LocalStalled.What.TrimEnd('。')}{lasted}。", StatusHelp.LocalStalled.Action)));
        }

        if (ScanStale(s, context, nowUtc) is { } stale && s.LastSuccessfulScanUtc is { } lastScan)
        {
            var entry = stale >= ScanStoppedAfter ? StatusHelp.ScanStopped : StatusHelp.ScanStale;
            var at = StatusText.FormatClockTime(lastScan.ToLocalTime(), nowUtc.ToLocalTime());
            // 「確認できず」の後に、止まっている長さと最後に確認した時刻を添える。
            var what = entry.What.Replace("確認できず、", $"確認できず ({StatusText.FormatDuration(stale)}。最後の確認は {at})、", StringComparison.Ordinal);
            notices.Add(Warn(StatusHelp.Join(what, entry.Action)));
        }

        if (s.UnfinishedNote is { } unfinished && s.State is not (WatcherState.Stopped or WatcherState.Error))
        {
            // 止めた処理の終わりを待っている。停止処理中は、いちばん先に出す (「止まらない」と見えないように、何を待っているかを言う)。
            var waitedFor = SecondsIn(unfinished, "秒)") is { } seconds ? $" ({StatusText.FormatDuration(seconds)}待っています)" : string.Empty;
            var line = new AppNotice(StatusHelp.Join($"{StatusHelp.Unfinished.What.TrimEnd('。')}{waitedFor}。", StatusHelp.Unfinished.Action), Warning: false);
            if (s.State == WatcherState.Stopping)
            {
                notices.Insert(0, line);
            }
            else
            {
                notices.Add(line);
            }
        }

        if (s.ChangeRecordFailures > 0)
        {
            notices.Add(Warn(StatusHelp.Join($"{StatusHelp.ChangeRecordFailed.What} ({s.ChangeRecordFailures:N0} 件)。", StatusHelp.ChangeRecordFailed.Action)));
        }

        if (context.TransferStalled is { } stalled && s.State is not (WatcherState.Stopped or WatcherState.Error))
        {
            notices.Add(Warn(StatusHelp.Join($"{stalled.Phase}が {StatusText.FormatDuration(stalled.For)}進んでいません。", StatusHelp.Stalled.Action)));
        }

        if (s.State == WatcherState.AuthenticationRequired)
        {
            // いつから取得が止まっているかを、必ず出す (夜中に再接続でコードが要ると、朝まで止まったままになる)。
            var since = context.LoginWaitSinceUtc is { } from
                ? $"{StatusText.FormatClockTime(from.ToLocalTime(), nowUtc.ToLocalTime())} から入力待ちです ({StatusText.FormatDuration(nowUtc - from)})。"
                : "ログインの入力待ちです。";
            var question = s.AuthenticationQuestion is { Length: > 0 } asked ? $"サーバーの質問は「{ServerText.OneLine(asked, 60)}」です。" : string.Empty;
            notices.Add(Warn(StatusHelp.Join(since, StatusHelp.LoginRequired.Line(), question)));
        }

        if (ServerNoticeLine(s, context, nowUtc) is { } serverNotice)
        {
            notices.Add(serverNotice);
        }

        if (s.DiskSpaceLow)
        {
            // いまの空きと、残しておく空き (アプリの決まり。画像を置いた後もこれだけは残す) を添える。空きが多く見えるのに
            // 「足りない」と出る (大きな画像の手前、残す空きを大きくしてある、など) ときに、何が足りないのかが分かるように。
            var what = StatusHelp.DiskFull.What.Replace("512 MB", StatusText.FormatBytes(s.MinimumFreeSpace), StringComparison.Ordinal);
            var free = s.DiskFreeBytes is { } bytes ? $"いまの空きは {StatusText.FormatBytes(bytes)} です。" : string.Empty;
            notices.Add(Warn(StatusHelp.Join(what, free, StatusHelp.DiskFull.Action)));
        }

        if (s.State == WatcherState.ReconnectWait)
        {
            notices.Add(Warn(StatusHelp.Join(string.IsNullOrWhiteSpace(s.Detail) ? "接続が切れています。" : $"接続が切れています ({s.Detail.TrimEnd('。')})。", StatusHelp.Reconnecting.Line())));
        }

        if (s.State is WatcherState.Watching or WatcherState.ReconnectWait)
        {
            switch (s.DirectoryState)
            {
                case RemoteDirectoryState.Missing:
                    notices.Add(Warn(StatusHelp.Join($"サーバー側のフォルダがまだありません: {remote}", StatusHelp.FolderMissing.Action)));
                    break;
                case RemoteDirectoryState.AccessDenied:
                    notices.Add(Warn(StatusHelp.Join($"サーバー側のフォルダを読む権限がありません: {remote}", StatusHelp.AccessDenied.Action)));
                    break;
                case RemoteDirectoryState.Failed:
                    notices.Add(Warn(StatusHelp.ListFailed.Line()));
                    break;
            }

            if (NothingToFetch(s))
            {
                // 取得先やファイル名の条件を間違えていないかを、対象が現れるまで出し続ける。
                var filter = new FileNameFilter(context.Options?.FilePattern ?? SettingsRules.DefaultPattern, context.Options?.ExcludePattern);
                var pattern = filter.Description;
                var all = filter.TakesEverything;
                var noOthers = all ? "ほかに、ファイルはありません。" : $"ほかに、対象 [{pattern}] のファイルはありません。";

                // 中を読めないフォルダがあれば、見出しと同じに、それを先頭に言う (「まだ 1 件もありません」・リンクの知らせより先に。codex2 m2・m3 B)。
                // その中にファイルがあるかもしれないので、ほかの知らせでは「ほかに、ファイルはありません」と言わない。
                var unreadable = s.UnreadableFolders > 0;
                var others = unreadable ? null : noOthers;
                var reason = s.SkippedSymlinks > 0
                    ? new AppNotice(StatusHelp.Join($"名前の合うシンボリックリンク {s.SkippedSymlinks:N0} 件は、設定で取得しないことにしているので、対象外です。", "取得するには、[設定] の「取得元と保存先」で「シンボリックリンクも取得する」を有効にしてください。", others), Warning: true)
                    : c.OlderThanSince > 0 && context.Options?.ModifiedSinceUtc is { } since
                        // 名前の合うファイルはあるが、どれも「指定した日時以降だけ取得する」の日時より前。見出しは「まだありません」のまま、理由をここで言う。
                        ? new AppNotice(StatusHelp.Join(StatusHelp.OlderThanSinceWhat(since, c.OlderThanSince), StatusHelp.OlderThanSince.Action), Warning: false)
                    : s.UnresolvedSymlinks > 0
                        ? new AppNotice(StatusHelp.Join($"名前の合うシンボリックリンク {s.UnresolvedSymlinks:N0} 件は、リンクの先を読めないので取得できません (リンク切れなど)。", others), Warning: true)
                        : null;
                if (unreadable)
                {
                    notices.Add(UnreadableNotice(s, reason is null ? noOthers : null));
                }

                if (reason is not null)
                {
                    notices.Add(reason);
                }
                else if (!unreadable)
                {
                    notices.Add(new AppNotice(StatusHelp.Join(StatusHelp.NothingYet.What, all ? StatusHelp.NothingYet.Action : $"{StatusHelp.NothingYet.Action} (いまの条件: [{pattern}])"), Warning: false));
                }
            }

            // 監視開始後に現れた画像が、転送待ちで 1 分を超えて待っている。追い付き中か、増え続けているかは、Core の見立てで言い分ける
            // (待ちの長さだけで「追いついていない」と言わない。古いものを優先する順序では、溜まった分を取る間、新しい画像は待つ)。
            // 見出しと同じ順に並べる: 転送待ちが増え続けている → 中を読めないフォルダ → 溜まった分の取得 (codex2 m2 B)。
            var backlog = BacklogNotice(s, context);
            if (backlog is not null && s.Backlog.State == TransferBacklogState.FallingBehind)
            {
                notices.Add(backlog);
                backlog = null;
            }

            if (s.UnreadableFolders > 0 && !NothingToFetch(s))
            {
                notices.Add(UnreadableNotice(s));
            }

            if (backlog is not null)
            {
                notices.Add(backlog);
            }

            if (c.WaitingForSize > 0)
            {
                notices.Add(Warn(context.Options?.ExpectedFileSize is not null
                    ? $"{c.WaitingForSize:N0} 件が期待サイズに達していません (書き込み中か、期待サイズの設定が違います)。"
                    : $"{c.WaitingForSize:N0} 件が空 (0 バイト) のままです。"));
            }
        }
        else if (s.State is WatcherState.Stopped or WatcherState.Error && s.UnreadableFolders > 0)
        {
            // 止めた後も、最後の確認で中を読めなかったフォルダを言う (黄色の見出しが消えても、片付ける前の窓で見えるように)。
            // 止めている間は取得しないので、「読めるようになれば自動で取得します」とは言わない。
            notices.Add(Warn($"最後の確認で、サーバー側のフォルダ {UnreadableWhich(s)}の中を読めませんでした。その中のファイルは、取得していません。"));
        }

        notices.AddRange(context.AppNotices);

        if (s.UnknownEntries > 0)
        {
            notices.Add(Warn($"対象のうち {s.UnknownEntries:N0} 件は種別または属性を確認できず、取得を保留しています。"));
        }

        if (s.SkippedSymlinks > 0 && !NothingToFetch(s))
        {
            notices.Add(Warn(StatusHelp.Join($"対象の名前に合うシンボリックリンクが {s.SkippedSymlinks:N0} 件ありますが、取得していません。", "取得するには、[設定] の「取得元と保存先」で「シンボリックリンクも取得する」を有効にしてください。")));
        }

        if (c.NeedsAttention > 0)
        {
            notices.Add(Warn($"自動で取得できなかった画像が {c.NeedsAttention:N0} 件ありますので、「要確認」を押して理由を見てください。"));
        }

        // ---- 取得した後でサーバー側が変わった画像。人の確認が要るものは、注意の色で知らせる。
        var autoRefetch = AutoRefetchActive(s, context.Options);
        var content = c.ContentChangedAfterCompletion > 0 ? " (大きさと更新日時は同じまま内容だけが変わったものを含みます)" : string.Empty;
        if (s.AutoRefetchSuspended)
        {
            // 一度に多数が変わった、など。サーバー側の日時の付け替えなどを疑って、自動では取り直さずに人の判断を待っている。
            notices.Add(Warn(StatusHelp.Join($"取得後に変わった画像が多すぎるので、自動の取り直しを止めています ({(s.AutoRefetchSuspendReason ?? "取り直しが多すぎます").TrimEnd('。')})。",
                $"変わったままの {c.ChangedAfterCompletion:N0} 件{content}は、「要確認」を押すと一覧が出て、手動で取り直せます。")));
        }
        else if (!autoRefetch && c.ChangedAfterCompletion > 0)
        {
            notices.Add(Warn(StatusHelp.Join($"取得した後に、サーバー側で変わった画像が {c.ChangedAfterCompletion:N0} 件あります{content}。",
                "自動の取り直しは設定で止めてあるので、再取得はしていません。", "「要確認」を押すと一覧が出て、手動で取り直せます。")));
        }

        if (autoRefetch)
        {
            // 自動ではやめたもの (利用者の確認を待つ新しい版は、「古い版のまま」の方で知らせている)。
            var unresolved = CountsOf(s, context).NotReplaced;
            if (unresolved > 0)
            {
                notices.Add(Warn(StatusHelp.Join($"取得後にサーバー側で変わった画像のうち {unresolved:N0} 件は、自動では置き換えていません (確認が要ります)。", "理由は「要確認」を押して見てください。")));
            }
        }

        if (s.AutoRefetchHeldForSpace > 0)
        {
            notices.Add(Warn(StatusHelp.Join($"保存先の空きが少ないので、取り直し {s.AutoRefetchHeldForSpace:N0} 件を保留しています (自動のものと、指示したもの)。", "空きを作ると再開します (新しい画像の取得は続けています)。")));
        }

        if (s.UnresolvedSymlinks > 0 && !NothingToFetch(s))
        {
            notices.Add(Warn($"対象の名前に合うシンボリックリンクのうち {s.UnresolvedSymlinks:N0} 件は、リンクの先を読めないため取得していません (リンク切れなど)。"));
        }

        // ---- 取得済みの画像を、取得した後も確かめられているか。確かめられないものがあるときは、ログだけでなく、ここにも出す。
        if (s.UnverifiedCompletedLinks > 0 || s.ContentRechecksAbandoned > 0)
        {
            var parts = new List<string>();
            if (s.UnverifiedCompletedLinks > 0)
            {
                parts.Add($"リンクの先を確かめ直せないもの {s.UnverifiedCompletedLinks:N0} 件");
            }

            if (s.ContentRechecksAbandoned > 0)
            {
                parts.Add($"サーバー側の内容を読み直せなかったもの {s.ContentRechecksAbandoned:N0} 件");
            }

            // 件数は右の「未確認」に、内訳は [詳細・ログ] に出る。ここは、どこを見て何をすればよいか。内訳は括弧で添える。
            notices.Add(Warn(StatusHelp.Join(StatusHelp.Unverified.What.TrimEnd('。') + $" ({string.Join("、", parts)})。", StatusHelp.Unverified.Action)));
        }

        // サーバーの応答が遅く、取得した後の内容の確かめ直しが、予定の時刻 (取得の 10 秒後・60 秒後) に間に合っていない。
        if (s.ContentRecheckBacklog > 0 && s.ContentRecheckOldestDelay >= TimeSpan.FromMinutes(2))
        {
            notices.Add(new AppNotice(
                $"取得後の再確認が遅れている画像が {s.ContentRecheckBacklog:N0} 件あります (最長 {StatusText.FormatDuration(s.ContentRecheckOldestDelay)})。",
                Warning: s.ContentRecheckOldestDelay >= TimeSpan.FromMinutes(10)));
        }

        // 一覧が遅いサーバーで、新しい画像を早く見つける仕組み。早く見つける手段が使えないときは、新しい画像がその分遅れるので、注意の色で。
        var fast = FastDiscoveryActive(s);
        if (fast is { Mode: FastDiscoveryMode.SlowWithoutShortcut } slowListing)
        {
            var took = ListingTime(slowListing, s) is { } seconds ? ListingTimeText(seconds) : "時間が";
            notices.Add(Warn(StatusHelp.Join(StatusHelp.SlowListing.What.Replace("n 秒", took, StringComparison.Ordinal), StatusHelp.SlowListing.Action)));
        }

        if (fast is null && s.ServerProfile is { } slowProfile && slowProfile.Contains("原因は判定できませんが、一覧の取得に時間がかかっています", StringComparison.Ordinal))
        {
            notices.Add(new AppNotice(StatusHelp.Join("サーバー側のフォルダの一覧の取得に、時間がかかっています (原因は判定できていません)。", "[詳細・ログ] の「サーバーの判定」を見てください。"), Warning: false));
        }

        if (s.ContentRechecksDropped > 0)
        {
            notices.Add(new AppNotice($"画像の生成が速く、取得した後の内容の確かめ直しが追いついていません ({s.ContentRechecksDropped:N0} 件を省きました。新しい画像を優先しています)。", Warning: false));
        }

        // ---- 自動の取り直しが、うまく進んでいる間の知らせ。放っておいてよいので、注意の色にはしない。

        if (autoRefetch && s.AutoRefetchInProgress > 0)
        {
            notices.Add(new AppNotice(StatusHelp.ServerUpdated.What.Replace("n 件", $"{s.AutoRefetchInProgress:N0} 件", StringComparison.Ordinal), Warning: false));
        }

        if (s.AutoRefetched > 0)
        {
            notices.Add(new AppNotice($"取得後にサーバー側で変わった画像を、自動で取り直しました: {s.AutoRefetched:N0} 件 (古い方は消さずに退避してあります)。", Warning: false));
        }

        // ---- 画像の状態についての、知っておけばよい知らせ (2〜3 行目)。
        if (c.VerificationPending > 0)
        {
            notices.Add(new AppNotice(StatusHelp.Join($"{StatusHelp.Verifying.What.TrimEnd('。')} (照合待ち {c.VerificationPending:N0} 件)。", StatusHelp.Verifying.Action), Warning: false));
        }

        if (context.Corrections > 0)
        {
            notices.Add(new AppNotice(StatusHelp.Join(
                StatusHelp.Corrected.What.Replace("更新された画像を", $"更新された画像 {context.Corrections:N0} 枚を", StringComparison.Ordinal), StatusHelp.Corrected.Action), Warning: false));
        }

        if (context.SingleTransferOnly)
        {
            notices.Add(new AppNotice(StatusHelp.SingleTransfer.Line(), Warning: false));
        }

        // 名前で先に探している (正常な自動の調整。色は付けない)。Core の文 (数字と理由) は [詳細・ログ] に出すので、ここは平易な 1 文だけ。
        if (fast is { Mode: FastDiscoveryMode.Prediction or FastDiscoveryMode.NameListing })
        {
            notices.Add(new AppNotice(StatusHelp.FastDiscovery.Line(), Warning: false));
        }

        // アプリが自動で行っている調整 (何を、なぜ)。転送を 1 件に控えていることは、上の知らせで言っているので、重ねない。
        // 早く見つける仕組みの文 (専門の言葉と数字が入る) も、上の平易な 1 文で言っているので、重ねない。
        var adjustments = s.Adjustments
            .Where(a => !(context.SingleTransferOnly && s.TransferThrottleNote is { } throttle && string.Equals(a, throttle, StringComparison.Ordinal)))
            .Where(a => !(s.FastDiscovery?.Text is { } fastText && string.Equals(a.TrimEnd('。'), fastText.TrimEnd('。'), StringComparison.Ordinal)))
            .ToList();
        if (adjustments.Count > 0)
        {
            notices.Add(new AppNotice("自動の調整: " + string.Join(" / ", adjustments.Select(a => a.TrimEnd('。'))) + "。", Warning: false));
        }

        return notices;

        static AppNotice Warn(string text) => new(text, Warning: true);
    }

    /// <summary>
    /// 通信の段階を、小窓に出す言葉にする (Core の段階の名前は、[詳細・ログ] に出す。小窓には、何をしているところかだけ)。
    /// </summary>
    public static string PlainStage(ActivityStage stage) => stage switch
    {
        ActivityStage.Connecting => "サーバーへの接続",
        ActivityStage.Listing => "サーバーのフォルダの確認",
        ActivityStage.Attributes or ActivityStage.TransferAttributes or ActivityStage.ContentRecheck => "サーバーの画像の確認",
        ActivityStage.Receiving => "画像の受信",
        ActivityStage.Closing => "接続の後片付け",
        _ => "保存先への書き込み",
    };

    /// <summary>
    /// 小窓の知らせに出す、早く見つける仕組みの状態 (監視中で、使い方が「使っていない」以外のとき)。出さないときは null。
    /// </summary>
    private static FastDiscoveryStatus? FastDiscoveryActive(WatcherStatus s) =>
        s.State == WatcherState.Watching && s.FastDiscovery is { Mode: not FastDiscoveryMode.Off } fast ? fast : null;

    /// <summary>一覧にかかっている時間 (Core の文の「一覧に n 秒かかっています」。読めなければ、直近の一覧の時間)。</summary>
    internal static TimeSpan? ListingTime(FastDiscoveryStatus fast, WatcherStatus s)
    {
        var match = System.Text.RegularExpressions.Regex.Match(fast.Text ?? string.Empty, @"一覧に ([0-9]+(?:\.[0-9]+)?) 秒かかって");
        return match.Success && double.TryParse(match.Groups[1].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var seconds)
            ? TimeSpan.FromSeconds(seconds)
            : s.LastScanDuration;
    }

    /// <summary>「12 秒」「2 分」(1 分までは秒を丸めて。最低 1 秒)。</summary>
    internal static string ListingTimeText(TimeSpan took) =>
        took < TimeSpan.FromSeconds(59.5) ? $"{Math.Max(1, (int)Math.Round(took.TotalSeconds, MidpointRounding.AwayFromZero))} 秒" : StatusText.FormatDuration(took);

    /// <summary>Core の文の中の「n 秒」を取り出す (「… 300 秒進んでいません」「… (35 秒)。」)。無ければ null。</summary>
    private static TimeSpan? SecondsIn(string text, string suffix)
    {
        var match = System.Text.RegularExpressions.Regex.Match(text, @"(\d+) " + System.Text.RegularExpressions.Regex.Escape(suffix));
        return match.Success && int.TryParse(match.Groups[1].Value, out var seconds) ? TimeSpan.FromSeconds(seconds) : null;
    }

    /// <summary>PC がスリープしていたことの知らせ (いつからいつまで。その間は取得していないこと。いまは再開していること)。</summary>
    public static string SleepNotice(DateTime startedUtc, DateTime resumedUtc)
    {
        var now = resumedUtc.ToLocalTime();
        var from = StatusText.FormatClockTime(startedUtc.ToLocalTime(), now);
        var to = now.ToString("HH:mm:ss");
        return StatusHelp.Join($"PC は {from} から {to} までスリープしていて、その間は画像を取得していません。", StatusHelp.SleptResume);
    }

    /// <summary>
    /// サーバーの案内のうち、小窓の知らせの行に出すもの。接続の途中に届いた案内 (「スマートフォンで承認してください」など) と、
    /// パスワードの期限の知らせ。ログイン前の表示 (利用の注意など) は、[詳細・ログ] にだけ出す。
    /// </summary>
    private static AppNotice? ServerNoticeLine(WatcherStatus s, StatusContext context, DateTime nowUtc)
    {
        if (context.ServerNotice is not { IsBanner: false } notice || s.State is WatcherState.Stopped)
        {
            return null;
        }

        // パスワードの期限の知らせは、ログインできた後も出しておく (気付かずに期限が切れると、ある日ログインできなくなる)。
        var expiry = MentionsExpiry(notice.Text);
        var connecting = s.State is WatcherState.Connecting or WatcherState.ReconnectWait or WatcherState.AuthenticationRequired or WatcherState.Error;
        if (!connecting && !expiry)
        {
            return null;
        }

        var time = StatusText.FormatClockTime(notice.ReceivedUtc.ToLocalTime(), nowUtc.ToLocalTime());
        return new AppNotice($"サーバーからの案内 ({time}): {ServerText.OneLine(notice.Text, 200)}", Warning: expiry);
    }

    private static bool MentionsExpiry(string text) =>
        text.Contains("expir", StringComparison.OrdinalIgnoreCase)
        || text.Contains("期限", StringComparison.Ordinal)
        || text.Contains("失効", StringComparison.Ordinal);

    // ---------------------------------------------------------------- 詳細

    private static string Details(WatcherStatus? s, StatusContext context, StatusView view)
    {
        var text = new StringBuilder();
        var previous = context.IsPrevious ? "前回の" : string.Empty;
        text.AppendLine($"{previous}取得元: {(context.RemoteDirectory.Length == 0 ? "(未設定)" : $"{context.RemoteDirectory}  ({context.Identity})")}");
        text.AppendLine($"{previous}保存先: {(context.LocalDirectory.Length == 0 ? "(未設定)" : context.LocalDirectory)}");
        if (context.Options is { } options)
        {
            text.AppendLine($"取得するファイル: {FileNameFilter.Describe(options)}"
                + (options.ModifiedSinceUtc is { } since ? $" (更新日時が {ModifiedSince.Text(since)} 以降のものだけ)" : string.Empty)
                + $" / 監視間隔 {options.ScanInterval.TotalSeconds:F0} 秒 / シンボリックリンク: {(options.FollowSymlinks ? "取得する" : "取得しない")}{(options.FollowFolderSymlinks ? " (フォルダへのリンクの中も取得する)" : string.Empty)}");
        }

        if (context.StartedUtc is { } started)
        {
            text.AppendLine($"{previous}開始: {Stamp(started)}");
        }

        var scanUtc = s?.LastSuccessfulScanUtc ?? context.PreviousScanUtc;
        var saveUtc = s?.LastNewArrivalSavedUtc ?? context.PreviousSaveUtc;
        var recorded = s is null && context.IsPrevious ? " (記録時点)" : string.Empty;
        text.AppendLine($"最後の正常走査: {(scanUtc is { } scan ? Stamp(scan) + recorded : "なし")}");
        text.AppendLine($"最後の新着保存: {(saveUtc is { } save ? Stamp(save) : "なし")}");

        if (s is not null)
        {
            var c = s.Counts;

            // 走査の途中の件数は確定値ではないので、前回の正常な走査の件数とは分けて見せる。
            var remoteCount = s.LastSuccessfulScan is null
                ? (s.ScanInProgress ? $"(走査中 {s.ScanProgress:N0} …)" : "-")
                : $"{c.RemoteCountAtLastScan:N0}";
            var scanTime = s.LastScanDuration is { } duration
                ? $"{duration.TotalSeconds:F2} 秒" + (s.ActualScanInterval is { } interval ? $" (間隔 {interval.TotalSeconds:F0} 秒)" : string.Empty)
                : "-";
            var listing = s.PipelinedListing switch { true => " / 方式: 高速 (問い合わせの先行発行)", false => " / 方式: 逐次", _ => string.Empty };
            text.AppendLine($"サーバー側の件数: {remoteCount}"
                + (context.Options?.ModifiedSinceUtc is not null && s.LastSuccessfulScan is not null ? $" (指定の日時より前で対象外 {c.OlderThanSince:N0} 件)" : string.Empty));
            text.AppendLine($"一覧取得: {scanTime}{listing}");
            text.AppendLine($"取得済み: {c.Completed:N0} 件");
            text.AppendLine($"待機: {c.Pending:N0} 件{(c.Pending > 0 ? $" ({StatusText.FormatBytes(c.PendingBytes)})" : string.Empty)}"
                            + $" — 完成の確認待ち {c.Stabilizing:N0}・転送待ち {c.Queued:N0}・転送中 {c.Downloading:N0}・再試行待ち {c.RetryWait:N0} (うち監視開始後に現れたもの {c.PendingLive:N0})");
            if (s.Backlog.State != TransferBacklogState.None)
            {
                var b = s.Backlog;
                var judged = b.State switch
                {
                    TransferBacklogState.CatchingUp => "減っている",
                    TransferBacklogState.FallingBehind => b.RisingInBothWindows ? "この 2 分、保存した数より加わった数が多い" : "直近の 1 分も、保存した数より加わった数が多い",
                    _ => "増減ははっきりしない",
                };
                var before = b.QueuedMinuteAgo is { } q0 ? $" (1 分前 {q0:N0} 件)" : string.Empty;
                var span = b.Observed >= TransferBacklogJudge.Window ? "直近 1 分" : $"直近 {b.Observed.TotalSeconds:0} 秒";
                text.AppendLine($"新しい画像の転送待ち: {judged} — 最長の待ち {StatusText.FormatDuration(b.LongestNewWait)}、転送待ち {b.Queued:N0} 件{before}、"
                    + $"{span}に転送待ちに加わった {b.ArrivedLastMinute:N0} 件・保存できた {b.SavedLastMinute:N0} 件");
            }

            text.AppendLine($"要確認: {c.NeedsAttention:N0} 件 / 取得後に変化したまま: {c.ChangedAfterCompletion:N0} 件 / エラー: {s.Errors:N0} 回");
            text.AppendLine($"照合待ち: {c.VerificationPending:N0} 件 (保存先に前からあった画像。取得済みには数えていません) / サーバーに無い手元だけの名前: {c.LocalOnlyFiles:N0} 件"
                + $" / サーバー側で更新されて未反映: {s.UnresolvedChanges:N0} 件 / 履歴に書けず保留: {s.ChangeRecordFailures:N0} 件 / 入れ替えた画像 (訂正の一覧): {context.Corrections:N0} 枚");
            var images = CountsOf(s, context);
            if (c.Tracked > 0 && c.Tracked != images.Total)
            {
                // 5 つの区分は、どの名前も 1 つだけに入る決まり。合わなければ、数え方の誤り (件数をそのまま信じないよう、ここに出す)。
                text.AppendLine($"件数の確かめ: 内訳の合計 ({images.Total:N0} 件) が、追跡している総数 ({c.Tracked:N0} 件) と合いません。件数の表示に誤りがあるかもしれません");
            }

            if (s.UnreadableFolders > 0)
            {
                // 知らせの「[詳細・ログ] でフォルダの名前と理由を見てください」の行き先。ログの警告は 1 回だけで、取得の行に押されて欄から消えうるので、
                // ここに、最後の走査の時点の名前と理由を出す (名前順で最後のものから)。
                var shown = s.UnreadableFolderReasons.Count;
                text.AppendLine($"中を読めないサーバー側のフォルダ: {s.UnreadableFolders:N0} 個{(shown > 0 && shown < s.UnreadableFolders ? $" (名前順で最後の {shown} 個の理由)" : string.Empty)}");
                foreach (var reason in s.UnreadableFolderReasons)
                {
                    text.AppendLine("  ・" + reason);
                }
            }

            text.AppendLine($"転送速度: {s.BytesPerSecond / (1024 * 1024):F1} MB/s / この監視で転送した数: {s.FilesDownloaded:N0} (うち新着 {s.NewArrivalsSaved:N0})");
            text.AppendLine($"安定待ち: {s.StabilityInterval.TotalSeconds:F1} 秒");

            // 取得済みの画像を、取得した後も確かめられているか (「走査できている」「新着を保存できている」とは別のこと)。
            var unverified = new List<string>();
            if (s.UnverifiedCompletedLinks > 0)
            {
                unverified.Add($"リンクの先を確かめ直せない {s.UnverifiedCompletedLinks:N0} 件");
            }

            if (s.ContentRechecksAbandoned > 0)
            {
                unverified.Add($"内容を読み直せずあきらめた {s.ContentRechecksAbandoned:N0} 件");
            }

            if (s.ContentRechecksDropped > 0)
            {
                unverified.Add($"追いつかず読み直しを省いた {s.ContentRechecksDropped:N0} 件");
            }

            text.AppendLine("保存済みの内容の確かめ: " + (unverified.Count == 0 ? "できています" : "確かめられていないものがあります — " + string.Join(" / ", unverified)));
            text.AppendLine("内容の確かめ直しの遅れ: "
                + (s.ContentRecheckBacklog > 0
                    ? $"予定を過ぎて未確認 {s.ContentRecheckBacklog:N0} 件 (最も遅れているもの {StatusText.FormatDuration(s.ContentRecheckOldestDelay)})"
                    : "なし")
                + (s.AuxiliaryChecksDeferred > 0 ? $" / 直近の走査で後回しにした確認 {s.AuxiliaryChecksDeferred:N0} 件 (新しい画像の発見を遅らせないため)" : string.Empty));

            // 取得後に変わった画像の取り直し。
            var mode = s.AutoRefetchSuspended
                ? $"止めています ({(s.AutoRefetchSuspendReason ?? "取り直しが多すぎます").TrimEnd('。')}。手動の取り直しはできます)"
                : (context.Options?.AutoRefetchChanged ?? true) ? "有効" : "設定で止めてあります (変わったら知らせるだけ)";
            text.AppendLine($"自動の取り直し: {mode}");
            if (s.AutoRefetched + s.RefetchReplaced + s.AutoRefetchInProgress + s.RefetchHeldForUser + s.AutoRefetchGivenUp + s.AutoRefetchHeldForSpace > 0)
            {
                text.AppendLine($"取り直し: 自動で取り直した {s.AutoRefetched:N0} 件 / 古い方を退避して置き換えた {s.RefetchReplaced:N0} 件 / 進行中・順番待ち {s.AutoRefetchInProgress:N0} 件"
                                + $" / 入れ替えから手を引いた (確認待ち) {s.RefetchHeldForUser:N0} 件 / 自動ではやめた {s.AutoRefetchGivenUp:N0} 件 / 空きが少なく保留 {s.AutoRefetchHeldForSpace:N0} 件 (指示したものを含む)");
            }

            if (s.ReplacedFiles > 0)
            {
                var folder = context.LocalDirectory.Length == 0 ? @".sftpwatcher\replaced" : Path.Combine(context.LocalDirectory, LocalFileStore.StateDirectoryName, "replaced");
                text.AppendLine($"退避した古い版: {s.ReplacedFiles:N0} 件・{StatusText.FormatBytes(s.ReplacedBytes)} (自動では消しません。不要なら {folder} を片付けてください)");
            }

            if (s.RefetchNote is { Length: > 0 } refetchNote)
            {
                text.AppendLine($"取り直しの状況: {refetchNote}");
            }

            if (s.RefetchAttention.Count > 0)
            {
                text.AppendLine("自動では置き換えなかったもの (確認が要ります):");
                foreach (var item in s.RefetchAttention)
                {
                    text.AppendLine("  ・" + item);
                }
            }

            if (s.State != WatcherState.Stopped)
            {
                // 設定 (自動 / 分ける / 1 本にまとめる) と、実際に張っている本数の両方を出す。
                var sharing = context.Options?.ConnectionSharing switch
                {
                    ConnectionSharing.Separate => " (設定: 分ける)",
                    ConnectionSharing.Single => " (設定: 1 本にまとめる)",
                    ConnectionSharing.Auto => " (設定: 自動)",
                    _ => string.Empty,
                };
                text.AppendLine($"接続: {(s.ConnectionCount > 0 ? $"{s.ConnectionCount:N0} 本" : "なし")}{sharing}"
                    + (s.SharedConnection ? " / 監視と転送を 1 本の接続で行っています" : string.Empty)
                    + (context.LoginWaitSinceUtc is { } waitingSince ? $" / ログインの入力待ち: {Stamp(waitingSince)} から" : string.Empty));

                // 実際に同時に転送している数と、転送の応答待ち (遅い回線で自動的に控えた・延ばしたときは、設定と違う)。
                var configured = context.Options is { } o ? o.TransferConcurrency * Math.Max(1, o.TransferConnections) : 0;
                if (s.EffectiveTransferConcurrency > 0 || s.TransferOperationTimeout > TimeSpan.Zero)
                {
                    var effective = s.EffectiveTransferConcurrency > 0
                        ? $"同時に転送する数: {s.EffectiveTransferConcurrency:N0} 件{(configured > 0 && configured != s.EffectiveTransferConcurrency ? $" (設定では {configured:N0} 件)" : string.Empty)}"
                        : "同時に転送する数: -";
                    var timeout = s.TransferOperationTimeout > TimeSpan.Zero
                        ? $" / 転送の応答待ち: {s.TransferOperationTimeout.TotalSeconds:F0} 秒{(context.Options is { } p && p.Connection.OperationTimeout != s.TransferOperationTimeout ? $" (設定では {p.Connection.OperationTimeout.TotalSeconds:F0} 秒)" : string.Empty)}"
                        : string.Empty;
                    text.AppendLine(effective + timeout);
                }

                if (s.TransferThrottleNote is { Length: > 0 } throttle)
                {
                    text.AppendLine($"転送の控え: {throttle}");
                }

                if (s.RepeatedTransferTimeoutNote is { Length: > 0 } repeated)
                {
                    text.AppendLine($"転送の時間切れ: {repeated}");
                }
            }

            // 見張りの記録 (進んでいない処理・終わりを待っている処理)。Core の文をそのまま出す (段階と接続の名前が入っている)。
            if (s.UnfinishedNote is { Length: > 0 } unfinished)
            {
                text.AppendLine($"終わりを待っている処理: {unfinished}");
            }

            if (s.StallNote is { Length: > 0 } stall)
            {
                text.AppendLine(stall);
            }

            if (s.LocalStallNote is { Length: > 0 } localStall)
            {
                text.AppendLine(localStall);
            }

            if (s.CountsAreStale)
            {
                text.AppendLine("件数: 少し前の値です (状態の集計が時間内に読めませんでした。保存先の処理が止まっていると起こります)");
            }

            if (!string.IsNullOrWhiteSpace(s.Detail))
            {
                text.AppendLine($"状態の補足: {s.Detail}");
            }

            if (s.ServerProfile is { Length: > 0 } profile)
            {
                text.AppendLine(profile);
            }

            // 一覧が遅いサーバーで、新しい画像を早く見つける仕組み (Core の文を、そのまま出す)。
            if (s.FastDiscovery is { } fast)
            {
                var way = fast.Mode switch
                {
                    FastDiscoveryMode.Prediction => "名前の予測",
                    FastDiscoveryMode.NameListing => "名前だけの一覧 (サーバーのコマンド)",
                    FastDiscoveryMode.SlowWithoutShortcut => "一覧が遅いが、早く見つける手段を使えていない",
                    _ => "使っていない",
                };
                var setting = context.Options is { } o
                    ? $" (設定: 名前の予測 {(o.PredictNamesWhenListingSlow ? "使う" : "使わない")}・名前だけの一覧 {(o.NameOnlyListingWhenSlow ? "使う" : "使わない")})"
                    : string.Empty;
                text.AppendLine($"早く見つける仕組み: {way}{setting}{(fast.Text is { Length: > 0 } fastText ? " — " + fastText : string.Empty)}");
                if (fast.NameListingProbe is { Length: > 0 } probe)
                {
                    text.AppendLine($"名前だけの一覧を試した結果: {probe}");
                }
            }
        }

        if (context.ServerNotice is { } server)
        {
            // サーバーが決めた文なので、無害な 1 行にして出す (全文は、ログにも残してある)。
            text.AppendLine($"{(server.IsBanner ? "サーバーの表示 (ログイン前の案内)" : "サーバーからの案内")} [{Stamp(server.ReceivedUtc)}]: {ServerText.OneLine(server.Text, 400)}");
        }

        text.AppendLine();
        text.AppendLine(Handover(s, context, DateTime.UtcNow));
        if (view.Notices.Count > 0)
        {
            text.AppendLine("知らせ:");
            foreach (var notice in view.Notices)
            {
                text.AppendLine("  ・" + notice);
            }
        }

        return text.ToString().TrimEnd();

        string Stamp(DateTime utc) => utc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
    }

    // ---------------------------------------------------------------- 切り戻しに使う情報

    /// <summary>
    /// このアプリをやめて、WinSCP などで手で取得するときに要る情報を、1 か所にまとめる ([詳細・ログ] に出し、ボタンでまとめて写せる)。
    /// </summary>
    /// <remarks>
    /// 通信や保存先が止まっていても出せるよう、直近に覚えている値だけで組み立てる (ここでは、サーバーにも保存先にも問い合わせない)。
    /// パスワード・コード・質問への答えは、入れない。
    /// </remarks>
    public static string Handover(WatcherStatus? s, StatusContext context, DateTime nowUtc)
    {
        var text = new StringBuilder();
        string Stamp(DateTime? utc) => utc is { } t ? t.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") : "なし";
        var local = context.LocalDirectory;
        string In(string name) => local.Length == 0 ? "(保存先が未設定)" : Path.Combine(local, LocalFileStore.StateDirectoryName, name);
        var state = s?.State switch
        {
            null => "監視していません",
            WatcherState.Stopped => "停止完了",
            WatcherState.Stopping => "停止処理中 (転送の途中の画像を保存しています。終わるまで、ほかの道具で同じ保存先に書かないでください)",
            WatcherState.Error => "エラーで停止",
            WatcherState.AuthenticationRequired => "ログインの入力待ち (取得は止まっています)",
            WatcherState.ReconnectWait => "再接続待ち",
            WatcherState.Connecting => "接続中",
            WatcherState.DestinationUnavailable => "保存先に書けないので待機中 (取得は止まっています)",
            _ => "監視中",
        };
        text.AppendLine($"―― WinSCP に戻すための情報 ({nowUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss} 時点) ――");
        text.AppendLine($"取得元: {context.Identity}  {(context.RemoteDirectory.Length == 0 ? "(未設定)" : context.RemoteDirectory)}");
        text.AppendLine($"ファイルが入るフォルダ: {(local.Length == 0 ? "(未設定)" : local)}");
        text.AppendLine($"状態: {state}");
        text.AppendLine($"最後のサーバー確認: {Stamp(s?.LastSuccessfulScanUtc ?? context.PreviousScanUtc)} / 最後の新着の保存: {Stamp(s?.LastNewArrivalSavedUtc ?? context.PreviousSaveUtc)}");
        if (s is not null)
        {
            var n = CountsOf(s, context);
            text.AppendLine($"取得済 {n.Completed:N0} 件 / まだ取得していない {n.NotFetched:N0} 件 / 照合待ち {n.Verifying:N0} 件"
                + $" / 差し替え待ち {n.Unpublished:N0} 件 / 要確認 {n.Failed:N0} 件 (合計 {n.Total:N0} 件) / うち、サーバー側で更新されて未反映 {s.UnresolvedChanges:N0} 件");
            if (s.UnreadableFolders > 0)
            {
                // 中を読めないフォルダの中の画像は、一覧に載らないので、上の件数のどれにも入らない。
                text.AppendLine($"中を読めないサーバー側のフォルダ: {UnreadableWhich(s).TrimEnd()} (最後の確認の時点。その中の画像は、上の件数に入っていません。サーバー側のフォルダと、保存先を見比べてください)");
            }

            AppendNotFetched(text, context.NotFetched);
        }

        text.AppendLine($"訂正の一覧 (入れ替えた画像 {context.Corrections:N0} 枚): {In(LocalFileStore.CorrectionsFileName)}");
        text.AppendLine($"差し替え待ちの新しい版: {In("pending")} / 古い版の退避先: {In("replaced")}");
        text.Append("(パスワード・コードは、含みません)");
        return text.ToString();
    }

    /// <summary>切り戻しの情報に、まだ取得していない画像の名前を足す (新しい順に先頭の 20 件と、総数)。</summary>
    private static void AppendNotFetched(StringBuilder text, NotFetchedSnapshot? snapshot)
    {
        if (snapshot is null)
        {
            text.AppendLine("まだ取得していない画像の名前: [WinSCP に戻すための情報をコピー] を押すと、名前の一覧も写します");
            return;
        }

        var at = snapshot.TakenUtc.ToLocalTime().ToString("HH:mm:ss");
        if (snapshot.List is not { } list)
        {
            text.AppendLine($"まだ取得していない画像の名前: 時間内に読めませんでした ({at})。保存先の処理が止まっているかもしれません。サーバー側のフォルダと、保存先を見比べてください");
            return;
        }

        if (list.Total == 0)
        {
            text.AppendLine($"まだ取得していない画像: なし ({at} 時点)");
            return;
        }

        var shown = list.Files.Take(NotFetchedSnapshot.Shown).ToList();
        text.AppendLine(list.Total > shown.Count
            ? $"まだ取得していない画像: {list.Total:N0} 件 (新しい順に先頭の {shown.Count} 件。{at} 時点)"
            : $"まだ取得していない画像: {list.Total:N0} 件 (新しい順。{at} 時点)");
        foreach (var file in shown)
        {
            var refetch = file.IsRefetch ? "  (取り直し中。保存先には古い版)" : string.Empty;
            text.AppendLine($"  {file.Name}  {StatusText.FormatBytes(file.Size)}  {file.LastWriteTimeUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}{refetch}");
        }

        if (list.Total > shown.Count)
        {
            text.AppendLine($"  … ほか {list.Total - shown.Count:N0} 件 (残りは、サーバー側のフォルダと、保存先を見比べてください)");
        }
    }

    // ---------------------------------------------------------------- 停止・終了の確認

    /// <summary>停止・終了の確認の画面に出す内容。</summary>
    /// <param name="Heading">見出し (どの Run を止めるのか)。</param>
    /// <param name="Text">要点。最初の 3 行で判断できるようにする (止めるとどうなるか / 何が残るか / どう再開するか)。</param>
    /// <param name="Footnote">細かい説明 (下に小さく出す)。</param>
    /// <param name="StopButton">止めるボタンの文言 (何を待ってから止まるのかを書く)。</param>
    public sealed record StopConfirmation(string Heading, string Text, string Footnote, string StopButton);

    /// <summary>
    /// 停止 (または終了) の確認を組み立てる。何を取り終えてから止まり、何が残るかを、件数で先に示す。
    /// </summary>
    /// <remarks>
    /// 止めるボタンは、この Run の画像を全部取り切ってから止まる、という意味ではない。待つのは、いま転送している画像だけ。
    /// 学生がそう読み違えて止め、サーバー側のファイルが片付けられた後で足りないことに気付く、ということが無いように、
    /// 残るものを最初に出す。長い説明は読まれないので、要点は 3 行までにし、細かいことは下に小さく置く。
    /// </remarks>
    /// <param name="status">いまの状況。</param>
    /// <param name="context">取得元 (Run の名前を見出しに出す)。</param>
    /// <param name="exit">アプリの終了 (×) の確認か。</param>
    public static StopConfirmation BuildStopConfirmation(WatcherStatus? status, StatusContext context, bool exit)
    {
        var run = context.RemoteDirectory.Trim().Length == 0 ? string.Empty : $"{StatusText.EllipsizeMiddle(StatusText.RunName(context.RemoteDirectory), 24)} の";
        var heading = exit ? $"{run}監視中です。終了しますか?" : $"{run}監視を止めますか?";
        var c = status?.Counts ?? default;
        var waiting = Math.Max(0, c.Pending - c.Downloading);
        var swapping = status?.RefetchHeldForUser ?? 0;

        // 2 行目: いま転送しているものと、取得しないまま残るもの。
        var left = new List<string>();
        if (waiting > 0)
        {
            left.Add($"未取得 {waiting:N0} 枚");
        }

        // 差し替え待ち (入れ替えから手を引いたもの) は、Core では「変わったまま」にも入っているので、取り直し待ちからは引く。
        var refetchWaiting = Math.Max(0, c.ChangedAfterCompletion - swapping);
        if (refetchWaiting > 0)
        {
            left.Add($"取り直し待ち {refetchWaiting:N0} 枚");
        }

        if (swapping > 0)
        {
            left.Add($"差し替え待ち {swapping:N0} 枚");
        }

        if (c.NeedsAttention > 0)
        {
            left.Add($"取得できなかったもの {c.NeedsAttention:N0} 枚");
        }

        // 最初の一覧を読み終えていない間は、サーバー側に何枚あるかを、まだ知らない。「残りは無い」とは言わない。
        // 中を読めないサブフォルダの中の画像も、一覧に載らないので、上の件数に入らない。そのときも「残りは無い」とは言わず、フォルダを言う
        // (片付ける前の手順で [停止…] を押したときに、小窓の黄色の見出しと食い違わないように)。
        var listingUnknown = status is not null && status.LastSuccessfulScanUtc is null;
        var unreadable = status is { UnreadableFolders: > 0 } u
            ? $"中を読めないフォルダ {UnreadableWhich(u)}の画像{(left.Count > 0 ? "も" : "は")}、取得できていません (枚数は分かりません)。"
            : null;
        var second = (c.Downloading > 0 ? $"転送中の {c.Downloading:N0} 枚を保存してから止まります。" : "転送中の画像はありません (すぐに止まります)。")
            + (left.Count > 0 ? $"{string.Join("、", left)}が、取得しないまま残ります。{unreadable}"
                : listingUnknown ? "サーバー側の一覧をまだ読み終えていないので、残る画像の数は分かりません。"
                : unreadable ?? "取得しないまま残る画像は、ありません。");

        var text = new StringBuilder();
        text.Append(exit ? "終了すると、新しい画像を取得しなくなります。" : "止めると、新しい画像を取得しなくなります。");
        text.Append("\r\n").Append(second);
        text.Append("\r\n").Append(exit
            ? "次に起動して [この Run を再開] を押すと、続きから取得します。それまでにサーバーから消えた画像は、取れません。"
            : "[この Run を再開] で、続きから取得できます。それまでにサーバーから消えた画像は、取れません。");
        if (exit)
        {
            text.Append("\r\n\r\n小窓を片付けたいだけなら、終了せずに [最小化] してください (タスクバーに入り、監視は続きます)。");
        }

        var footnote = new StringBuilder();
        footnote.Append("待つのは、いま転送している画像だけです (サーバーにある画像を、全部取り切ってから止まるのではありません)。");
        if (waiting > 0)
        {
            footnote.Append($"\r\n未取得の内訳: 書き込みの完了待ち {c.Stabilizing:N0}・転送待ち {c.Queued:N0}・再試行待ち {c.RetryWait:N0}。");
        }

        if (swapping > 0)
        {
            footnote.Append("\r\n差し替え待ちの画像は、保存先にあるのが古い版のままです。");
        }

        footnote.Append("\r\n直近に取得した画像の、取得後の内容の確かめ直し (10 秒後・60 秒後) も、止めた時点で打ち切ります。");

        var button = c.Downloading > 0
            ? $"転送中の {c.Downloading:N0} 枚を保存して{(exit ? "終了" : "停止")}"
            : exit ? "監視を止めて終了" : "監視を停止";
        return new StopConfirmation(heading, text.ToString(), footnote.ToString(), button);
    }

    // ---------------------------------------------------------------- 「要確認」の一覧

    /// <summary>「要確認」を押したときに出す内容。</summary>
    /// <param name="Heading">見出し。</param>
    /// <param name="Text">説明 (何が起きていて、アプリが何をするか・利用者が何をできるか)。</param>
    /// <param name="List">ファイルごとの一覧。</param>
    /// <param name="RefetchButton">「取り直す」のボタンの文言。取り直せるものが無い・監視していないときは null。</param>
    public sealed record AttentionList(string Heading, string Text, string List, string? RefetchButton)
    {
        /// <summary>
        /// 「取り直す」を押したときに取り直すファイル。一覧に表示しているものと同じ (表示していないものまで、まとめて取り直さない)。
        /// </summary>
        public IReadOnlyList<string> RefetchNames { get; init; } = [];

        /// <summary>「取り直す」を押した後に、もう一度確かめるときの文 (件数と、古い版の扱い)。</summary>
        public string RefetchConfirm { get; init; } = string.Empty;
    }

    /// <summary>
    /// 「要確認」の一覧を組み立てる。見出しの数は、小窓の右の「要確認」と同じ区分の値 (<see cref="CountsOf"/>) から取る。
    /// 一覧は、行の種類ごとに見出しを分けて数える: 古い版 (入れ替えから手を引いたもの) / 要確認 (取得できなかった・自動では置き換えなかった・
    /// 入れ替えについて確かめてほしいこと) / 未確認 (取得した後で確かめられていない) / サーバー側で更新 (自動で取り直すもの。小窓の「要確認」には数えない)。
    /// </summary>
    /// <returns>出すものが無ければ null。</returns>
    public static AttentionList? BuildAttentionList(
        IReadOnlyList<(string Name, string Problem)> failed,
        IReadOnlyList<ChangedAfterCompletion> changed,
        WatcherStatus? status,
        WatchOptions? options,
        bool watching,
        int refetchPending = 0)
    {
        const int limit = 30;
        var suspended = status?.AutoRefetchSuspended ?? false;
        var enabled = options?.AutoRefetchChanged ?? true;
        var auto = enabled && !suspended && watching;

        // 見出しの数は、小窓の右の「要確認」と同じ区分の値から取る (一覧の行の数を数え直さない)。
        var n = status is null ? default : CountsOf(status, new StatusContext { Options = options });

        // 入れ替えから手を引いたもの (新しい版は pending、保存先は古い版)。「取得後に変わった」の一覧にもあり、「取り直す」で 1 回だけ試せる。
        var withdrawn = changed.Where(c => c.Withdrawn).ToList();

        // 入れ替えについて確かめてほしいこと (「取得後に変わった」の一覧には無いもの: 入れ替えの直前に保存された版を退避した、読めない途中の跡、など)。
        // 「取得後に変わった」の一覧の行と同じ文 (名前と理由) のものだけを除く。同じ名前でも文が違えば (追跡の側に理由が無い、など)、残す。
        var held = (status?.RefetchAttention ?? [])
            .Where(item => !changed.Any(c => c.Note is { Length: > 0 } note && string.Equals(item, $"{c.Name}: {note}", StringComparison.Ordinal)))
            .ToList();

        // 取得後に変わったもの (手を引いたものを除く): 人の確認が要るもの (自動ではやめた・理由があって置き換えなかった・自動の取り直しが止まっている) と、
        // 放っておけば自動で取り直されるもの (小窓の「要確認」には数えない) に分ける。
        bool NeedsReview(ChangedAfterCompletion c) => !enabled || suspended || c.AutoRefetchGivenUp || c.Note is { Length: > 0 };
        var review = changed.Where(c => !c.Withdrawn && NeedsReview(c)).ToList();
        var automatic = changed.Where(c => !c.Withdrawn && !NeedsReview(c)).ToList();
        var unverifiedLinks = status?.UnverifiedCompletedLinks ?? 0;
        var unverifiedContent = status?.ContentRechecksAbandoned ?? 0;
        if (failed.Count == 0 && changed.Count == 0 && held.Count == 0 && refetchPending == 0 && n.NotFine == 0)
        {
            return null;
        }

        // サーバー側の方が小さい版は、利用者が指示しても 1 回目は保留される (書き込みの途中かもしれないため)。
        // 保留の理由が出ているものは、もう一度指示すると、小さい版のまま置き換える。
        bool HeldSmaller(ChangedAfterCompletion c) => c.Note is { } why && why.Contains("もう一度、取り直しを指示", StringComparison.Ordinal);
        var shownWithdrawn = withdrawn.Take(limit).ToList();
        var shownReview = review.Take(limit).ToList();
        var shownAutomatic = automatic.Take(limit).ToList();
        var shownChanged = shownWithdrawn.Concat(shownReview).Concat(shownAutomatic).ToList();
        var heldSmaller = shownChanged.Count(HeldSmaller);
        var smallerFirst = shownChanged.Count(c => !HeldSmaller(c) && c.SizeNow < c.SizeAtDownload);

        var list = new StringBuilder();

        // ---- 1. 古い版のまま (入れ替えから手を引いたもの)。いま解析に使われるおそれがあるので、先に出す。
        if (n.Unpublished > 0 || withdrawn.Count > 0)
        {
            Section($"古い版 {Math.Max(n.Unpublished, withdrawn.Count):N0} 枚: 新しい版は取得済みですが、保存先にあるのは古い版です");
            AppendChanged(shownWithdrawn);
            if (withdrawn.Count > limit)
            {
                list.Append($"\r\n… ほか {withdrawn.Count - limit} 件");
            }
        }

        // ---- 2. 要確認 (人の確認が要る): 自動では取得できなかったもの + 自動では置き換えなかったもの + 入れ替えについて確かめてほしいこと。
        if (n.NeedsReview > 0 || failed.Count > 0 || review.Count > 0 || held.Count > 0)
        {
            var parts = new List<string>();
            if (failed.Count > 0)
            {
                parts.Add($"取得できなかったもの {failed.Count:N0} 件");
            }

            if (review.Count > 0)
            {
                parts.Add($"取得した後でサーバー側が変わり、自動では置き換えていないもの {review.Count:N0} 件");
            }

            if (held.Count > 0)
            {
                parts.Add($"入れ替えについて確かめてほしいもの {held.Count:N0} 件");
            }

            Section($"要確認 {Math.Max(n.NeedsReview, failed.Count + review.Count + held.Count):N0} 件{(parts.Count > 0 ? $" ({string.Join("・", parts)})" : string.Empty)}");
            if (failed.Count > 0)
            {
                list.Append(string.Join("\r\n\r\n", failed.Take(limit).Select(item => $"{item.Name}\r\n    {item.Problem}")));
                if (failed.Count > limit)
                {
                    list.Append($"\r\n\r\n… ほか {failed.Count - limit} 件");
                }
            }

            if (review.Count > 0)
            {
                if (failed.Count > 0)
                {
                    list.Append("\r\n\r\n");
                }

                var state = suspended ? "変わったものが多すぎるので、自動の取り直しを止めています。再取得はしていません"
                    : !enabled ? "自動の取り直しは設定で止めてあるので、再取得はしていません"
                    : "理由があって、自動では置き換えていません";
                list.Append($"取得した後で、サーバー側のサイズ・更新日時または内容が変わったファイル ({review.Count} 件。{state}):\r\n");
                AppendChanged(shownReview);
                if (review.Count > limit)
                {
                    list.Append($"\r\n… ほか {review.Count - limit} 件");
                }
            }

            if (held.Count > 0)
            {
                if (failed.Count + review.Count > 0)
                {
                    list.Append("\r\n\r\n");
                }

                list.Append("入れ替えについて確かめてほしいもの:\r\n");
                list.Append(string.Join("\r\n", held));
            }
        }

        // ---- 3. 未確認: 取得した後で変わっていないかを、確かめられていないもの (名前の一覧は無い。件数と理由だけ)。
        if (n.Unverified > 0)
        {
            var parts = new List<string>();
            if (unverifiedLinks > 0)
            {
                parts.Add($"リンクの先を確かめ直せないもの {unverifiedLinks:N0} 件");
            }

            if (unverifiedContent > 0)
            {
                parts.Add($"サーバー側の内容を読み直せなかったもの {unverifiedContent:N0} 件");
            }

            Section($"未確認 {n.Unverified:N0} 件: 取得した後で変わっていないかを、確かめられていない画像 ({string.Join("・", parts)})");
            list.Append("変わったとは扱っていません。どの画像かは、[詳細・ログ] のログに出ています。確定の解析の前に、その画像をサーバー側の原本と見比べてください。");
        }

        // ---- 4. サーバー側で更新 (自動で取り直し中・監視を始めれば取り直すもの)。小窓の「要確認」には数えない。
        if (automatic.Count > 0)
        {
            var state = auto ? "書き込みが終わったことを確かめてから、自動で取り直します。操作は要りません"
                : "監視が止まっているので、再取得はしていません。監視を始めると、自動で取り直します";
            Section($"サーバー側で更新 {automatic.Count:N0} 件: 取得した後で、サーバー側のサイズ・更新日時または内容が変わったファイル ({state}。「要確認」の数には入れていません)");
            AppendChanged(shownAutomatic);
            if (automatic.Count > limit)
            {
                list.Append($"\r\n… ほか {automatic.Count - limit} 件");
            }
        }

        // 見出し: 小窓の右の「要確認」と同じ言葉・同じ数 (古い版・要確認・未確認)。
        var counted = new List<string>();
        if (n.Unpublished > 0)
        {
            counted.Add($"古い版 {n.Unpublished:N0} 枚");
        }

        if (n.NeedsReview > 0)
        {
            counted.Add($"要確認 {n.NeedsReview:N0} 件");
        }

        if (n.Unverified > 0)
        {
            counted.Add($"未確認 {n.Unverified:N0} 件");
        }

        var heading = counted.Count > 0 ? string.Join("・", counted)
            : automatic.Count > 0 ? $"サーバー側で更新された画像 {automatic.Count:N0} 件を、{(auto ? "自動で取り直しています (操作は要りません)" : "監視を始めると、自動で取り直します")}"
            : refetchPending > 0 ? $"取り直しを指示した {refetchPending} 件を、確認中です"
            : withdrawn.Count > 0 ? $"古い版 {withdrawn.Count:N0} 枚"
            : failed.Count + review.Count + held.Count > 0 ? $"要確認 {failed.Count + review.Count + held.Count:N0} 件"
            : "要確認 0";

        var paragraphs = new List<string>();
        if (refetchPending > 0)
        {
            paragraphs.Add($"取り直しを指示した {refetchPending} 件は、確認中です (この一覧には出ません)。サーバー側の書き込みが落ち着いたことを確かめてから (30 秒ほど)、取得して置き換えます。"
                + "置き換えなかったものは、理由を添えて、この一覧に戻ります。");
        }

        if (failed.Count > 0)
        {
            paragraphs.Add("取得できなかったファイルは、原因を取り除いてから、監視をいったん停止して開始し直すと、もう一度取得を試みます。");
        }

        if (changed.Count > 0)
        {
            const string kept = "古いファイルは消さずに、保存先の .sftpwatcher\\replaced フォルダへ退避します。";
            paragraphs.Add("取得した後で、サーバー側で内容が変わったファイルです (書き込みの途中を取得した、サーバー側で画像を作り直した、など)。手元の画像は、取得した時点の内容のままです。\r\n"
                + (auto
                    ? "書き込みが落ち着いたことを確かめてから、自動で取り直して置き換えます (" + kept.TrimEnd('。') + ")。「→」で理由が添えてあるものは、自動では置き換えていません。\r\n「取り直す」を押すと、自動の順番を待たずに取り直しを始めます (押してからも、書き込みが落ち着いたことを 30 秒ほど確かめます)。"
                    : "「取り直す」を押すと、書き込みが落ち着いたことを確かめてから (1 枚 30 秒ほど)、新しい内容を取得して置き換えます。" + kept));
            if (heldSmaller > 0)
            {
                paragraphs.Add($"「もう一度、取り直しを指示してください」と出ている {heldSmaller} 件は、サーバー側の方が小さいので、置き換えずに保留しました (書き込みの途中かもしれないため)。"
                    + "サーバー側が正しいと分かっているときは、もう一度「取り直す」を押すと、小さい版のまま置き換えます。");
            }
        }

        if (withdrawn.Count > 0)
        {
            paragraphs.Add("古い版のものは、入れ替えを 1 回試して手を引いたものです。自動では試し直しません。"
                + "「→」の理由を見て直してから「取り直す」を押すと、もう 1 回だけ試します (新しい版は、消さずに取ってあります)。");
        }

        if (held.Count > 0)
        {
            paragraphs.Add("入れ替えについて確かめてほしいものは、書かれている場所のファイルを見てください (このアプリは、どのファイルも消していません)。");
        }

        // 「取り直す」の対象は、一覧に表示しているものだけ。表示は先頭の 30 件までなので、それより多いときは、残りは次の回にする。
        var names = shownChanged.Select(c => c.Name).ToList();
        var rest = changed.Count - names.Count;
        var button = changed.Count == 0 || !watching ? null
            : heldSmaller == names.Count ? $"保留した {names.Count} 件を、もう一度取り直す"
            : rest > 0 ? $"表示している {names.Count} 件を取り直す"
            : $"変わった {names.Count} 件を取り直す";
        return new AttentionList(heading, string.Join("\r\n\r\n", paragraphs), list.ToString().TrimEnd(), button)
        {
            RefetchNames = names,
            RefetchConfirm = $"表示中の {names.Count} 枚を、書き込みが落ち着いたことを確かめてから取り直します (1 枚 30 秒ほど。すぐには置き換わりません)。"
                + (rest > 0 ? $"残り {rest} 枚は今回の対象外です (取り直しが済んでから、もう一度「要確認」を開いてください)。" : string.Empty)
                + "\r\n\r\n新しい内容を取得して確かめてから、保存先の画像と置き換えます。古い版は消さずに、保存先の .sftpwatcher\\replaced フォルダへ退避します "
                + "(1 枚につき、画像 1 枚ぶんの空きを使います)。進み具合は小窓の知らせの行を見てください。"
                + (smallerFirst > 0
                    ? $"\r\n\r\nサーバー側の方が小さい {smallerFirst} 枚は、書き込みの途中かもしれないので、今回は置き換えずに保留します (理由は「要確認」を見てください)。"
                        + "それでも置き換えるときは、保留の後で、もう一度「取り直す」を押してください。"
                    : string.Empty)
                + (heldSmaller > 0
                    ? $"\r\n\r\n前に「サーバー側の方が小さい」と保留した {heldSmaller} 枚は、今回の指示で、小さい版のまま置き換えます。"
                    : string.Empty),
        };

        void AppendChanged(IReadOnlyList<ChangedAfterCompletion> items) => list.Append(string.Join("\r\n", items.Select(c =>
        {
            var reverted = c.SizeNow == c.SizeAtDownload && c.LastWriteTimeUtcNow == c.LastWriteTimeUtcAtDownload;
            var what = c.Reason == ChangeReason.Content
                ? $"{c.Name}\r\n    サーバー側で内容が変わりました (大きさ {c.SizeAtDownload:N0} バイトと更新日時は、取得時のまま)"
                : reverted
                    ? $"{c.Name}\r\n    大きさと更新日時は、取得時 ({c.SizeAtDownload:N0} バイト・{c.LastWriteTimeUtcAtDownload.ToLocalTime():yyyy-MM-dd HH:mm:ss}) と同じに戻っています。内容が同じかを確かめるまで、ここに残します"
                    : $"{c.Name}\r\n    取得時 {c.SizeAtDownload:N0} バイト・{c.LastWriteTimeUtcAtDownload.ToLocalTime():yyyy-MM-dd HH:mm:ss} → 現在 {c.SizeNow:N0} バイト・{c.LastWriteTimeUtcNow.ToLocalTime():yyyy-MM-dd HH:mm:ss}";
            var note = c.Note is { Length: > 0 } reason ? reason
                : c.AutoRefetchGivenUp ? "取り直しても変わり続けるので、自動の取り直しをやめました (手動では取り直せます)。"
                : !auto ? null
                : c.AutoRefetchWaiting ? "自動の取り直しの順番を待っています (前の取り直しから間隔を空けています)。"
                : "自動で取り直します。";
            return note is null ? what : $"{what}\r\n    → {note}";
        })));

        void Section(string title)
        {
            if (list.Length > 0)
            {
                list.Append("\r\n\r\n");
            }

            list.Append($"―― {title} ――\r\n\r\n");
        }
    }
}
