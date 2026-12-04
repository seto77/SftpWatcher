using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using SftpWatcher.Core;
using SftpWatcher.Core.Sftp;

namespace SftpWatcher.WinForms;

/// <summary>
/// 小窓。ふだんは監視の状況だけを出しておく小さな窓で、設定は別の画面 (<see cref="SettingsForm"/>) で行う。
/// </summary>
/// <remarks>
/// 表示は 3 段階: 最小表示 (状態・Run・2 つの時計・件数だけ)、通常表示 (取得元と保存先、操作のボタンを加える)、
/// 通常表示 + [詳細・ログ] (詳しい数字とログ)。どの表示でも、異常があればその理由を出す。
/// ネットワークの処理はすべて <see cref="WatcherController"/> が裏のスレッドで行い、この画面はタイマーで状況を読みに行くだけなので、
/// 監視中も操作を受け付ける。表示する文字は <see cref="StatusPresenter"/> が組み立てる (画面を出さずに試験できるように)。
/// </remarks>
public partial class MainForm : Form
{
    private const int MaxLogLines = 3000;

    // 表示の大きさ (表示の拡大率 100 % での値)。
    private const int CompactClientWidth = 360;
    private const int NormalClientWidth = 500;
    // 詳細の高さ。[ログをまとめる] と版の行 (32) を足したので、ログの欄が前 (既定 380・最小 260 のとき) と同じ高さになるよう、その分を足してある。
    // 既定の 412 で、窓全体は 100 % で 608 + 枠。150 % でも 1920×1080 の画面 (作業領域 1,000 余り) に収まる。
    internal const int DefaultDetailsHeight = 412;
    internal const int MinimumDetailsHeight = 292;
    internal const int LogBarHeight = 32;

    // 監視中に、最後の正常走査と新着保存の時刻を記録へ書く間隔 (書くのは、値が変わっていたときだけ)。
    private const int RecordIntervalMs = 30_000;

    // 記録を書けなかったときに、書き直してみる間隔 (書けない間は、小窓に知らせを出し続ける)。
    private const int RecordRetryIntervalMs = 5_000;

    // 設定ファイルの読み書きは _store だけが行う。画面が使うのは確定済みの設定 (Settings) で、
    // 編集は設定画面が写しに対して行い、[保存] のときだけ確定する。
    private readonly SettingsStore _store;
    private readonly SettingsLoadResult _loaded;

    // パスワードと秘密鍵のパスフレーズ。保存せず、起動している間だけ覚えておく
    // (パスワードは、利用者が保存を選んだときだけ設定ファイルに暗号化して入っている)。
    private readonly SessionSecrets _secrets = new();
    private readonly ISftpSessionFactory _factory;
    private readonly Core.EventLog _uiLog = new();
    private readonly RotatingFileLog _fileLog;
    private readonly IWatcherLog _log;

    // 詳しいログ (プロセスに 1 つ。無ければ null) と、監視中に 1 分ごとの様子を書く仕組み。
    private readonly DiagnosticLog? _detail;
    private readonly DiagnosticHeartbeat? _heartbeat;
    private readonly string _logDirectory;
    private bool _bundling;
    private int _diagnosticRun;   // 詳しいログの、直近に始めた監視の実行の番号 (まだ始めていなければ 0)
    private readonly PendingLog _pendingLog = new(MaxLogLines, PicksNotice);   // ログの欄へまだ足していない行 (欄に残せる行数まで)
    private readonly ConnectionUi _ui;

    // サーバーの質問 (ワンタイムコードなど) を尋ねる窓口と、質問への答えを覚えておく入れ物。設定画面 (接続テスト) と同じものを使う。
    private readonly LoginPrompter _prompter;
    private readonly AuthenticationMemories _memories;
    private readonly Dictionary<Control, string> _tips = [];
    private readonly TaskbarOverlay _overlay = new();
    private readonly Dictionary<Control, ((string Full, int Width, Font Font) Key, string Text)> _fitted = [];

    // 前回の Run の記録 (設定とは別の、この PC・このユーザー・この設定ファイルごとのファイル)。
    private readonly RunRecordStore _records;
    private readonly RunRecordLoad _recordLoaded;
    private RunInfo? _previous;          // 起動時に読んだ、前回の Run。この起動で監視を始めたら (または設定で別の対象に変えたら) null にする
    private string? _runId;              // この起動で記録している Run の番号
    private bool _firstScanRecorded;
    private bool _endRecorded;
    private long _nextRecordAt;
    private long _nextRecordRetryAt;
    private string? _recordProblemLogged;
    private bool _unreadableRecordConfirmed;

    private WatcherController? _controller;

    // この起動で実際に開始した Run の、設定の写し (_controller と組)。小窓の表示・監視中の設定の閲覧・[監視を再開] は、
    // 保存してある設定ではなく、これを使う (保存してある設定が、動かした Run と違っていることがあるため)。
    private AppSettings? _activeSource;
    private DateTime? _startedUtc;
    private StatusView _view = new();
    private StatusContext _context = new();

    // 受信の速さの記録 (通常表示のグラフ)。監視している間だけ、画面の更新のたびに足す。新しい監視を始めたら消す。
    private readonly SpeedHistory _speed = new();
    private double? _speedNow;     // いまの受信の速さ (監視していないときは null)

    // 画面の状態。
    private bool _compact;
    private bool _detailsOpen;
    private bool _compactNotice;
    private bool _preferCompact;   // 監視を始めたら最小表示にするか (利用者が最後に選んだ大きさ)
    private int _normalWidth = NormalClientWidth;
    private int _compactWidth = CompactClientWidth;
    private int _detailsHeight = DefaultDetailsHeight;
    private bool _applyingLayout;

    // 操作の状態。
    private bool _busy;            // 開始の準備の途中 (認証の入力・ホスト鍵の照合)
    private bool _stopRequested;   // 利用者が停止を選んだ (停止処理の途中か、止まった後)
    private bool _stopInProgress;  // 停止の操作が、まだ終わっていない (監視が止まった後の、記録と表示の後始末を含む)
    private bool _exitAfterStop;   // 停止処理が終わったら、アプリを終える
    private bool _finalClose;      // 終了してよい (確認は済んでいる)
    private bool _closing;         // 閉じる処理に入った
    private bool _closeWhenIdle;
    private long _abortAllowedAt;  // これより前の [今すぐ中断…] は受け付けない (停止の操作の続きで、誤って押されるのを防ぐ)

    // 利用者が [取り直す] を押して、まだ結果が出ていないファイル (押してから置き換わるまで 30 秒以上かかるので、確認中であることを出す)。
    private readonly HashSet<string> _manualRefetch = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _refetchFinished = new();
    private DateTime? _manualRefetchSinceUtc;

    // 監視している間、Windows が自動でスリープしないようにする。それでもスリープしたとき (ふたを閉じた、など) は、その時刻を出す。
    private SleepGuard _sleepGuard = new();
    private DateTime? _sleepStartedUtc;   // スリープに入った時刻 (戻るまで)
    private AppNotice? _sleepNotice;      // スリープしていたことの知らせ (利用者が確かめるまで出す)

    // 保存先を使えなかったとき (別の取得元のもの・由来を確かめられない) の扱い。
    private bool _startIsResume;                      // 直近の開始が、前回の Run (または止めた Run) の再開か
    private string? _startExpectedDestinationId;      // 始めようとしている開始で照合する保存先 ID (再開のとき。新しい Run なら null)
    private bool _destinationIdRecorded;              // この Run の保存先 ID を、記録に入れたか
    private WatcherController? _rejectionHandledFor;  // 保存先を使えなかったことを、もう尋ねた監視

    // ログインの入力待ち (監視は生きているが、人が入力するまで接続を試みない状態)。
    private DateTime? _loginWaitSinceUtc;  // 入力待ちに入った時刻 (いつから取得が止まっているかを出す)
    private long _resumeRequestedAt;       // [入力して再開] を押した時刻 (連打で 2 回再開しないため)。押していなければ 0

    // 画面を閉じるときに、進行中の接続操作 (鍵の確認) を打ち切るための合図。
    private readonly CancellationTokenSource _lifetime = new();

    // 開発用 (画面の撮影): 偽の状況を流し込んで、状態ごとの見た目を確かめる。
    private WatcherStatus? _demoStatus;
    private WatchOptions? _demoOptions;
    private bool _demo;
    private string? _demoStoppedReason;
    private IReadOnlyList<ChangedAfterCompletion> _demoChanged = [];
    private ServerNotice? _demoServerNotice;

    public MainForm()
        : this(new SshNetSftpSessionFactory(), new SettingsStore(), null, AppSettings.LogDirectory, DiagnosticLog.Shared)
    {
    }

    /// <summary>
    /// 接続の作り方と、設定・記録・ログの置き場所を外から渡す (試験で、偽のサーバーと一時フォルダを使うため)。
    /// </summary>
    /// <param name="detail">詳しいログ (持ち主は呼び出し側。この画面は閉じない)。無ければ、詳しいログは書かない。</param>
    internal MainForm(ISftpSessionFactory factory, SettingsStore store, RunRecordStore? records, string logDirectory, DiagnosticLog? detail = null)
    {
        InitializeComponent();
        _factory = factory;
        _store = store;
        _logDirectory = logDirectory;
        _detail = detail;
        _heartbeat = detail is null ? null : new DiagnosticHeartbeat(detail);
        _fileLog = new RotatingFileLog(logDirectory);
        _loaded = _store.Load();
        _secrets.RestoreFrom(_store.Current);
        _records = records ?? new RunRecordStore(RunRecordStore.DefaultPath(_store.Path));
        _recordLoaded = _records.Load();
        _previous = _recordLoaded.Record.LastRun;
        _log = detail is null ? new CompositeLog(_uiLog, _fileLog) : new CompositeLog(_uiLog, _fileLog, detail);
        _uiLog.Written += _pendingLog.Add;
        _ui = new ConnectionUi(_factory, _log, _lifetime.Token);

        // 画面の部品を作った後なので、ここで取れるのは画面のスレッドへ処理を回すためのもの。
        var uiContext = SynchronizationContext.Current;
        _prompter = new LoginPrompter(uiContext, _log) { Owner = PromptOwner };
        _memories = new AuthenticationMemories(_store, uiContext, _log);
        AskPassword = AskPasswordDialog;
        AskOpenParent = AskOpenParentDialog;

        // スリープの抑止は、どの経路で終わっても必ず解除する (窓を閉じずに破棄されたときも)。
        Disposed += (_, _) =>
        {
            Microsoft.Win32.SystemEvents.PowerModeChanged -= OnPowerModeChanged;
            _sleepGuard.Release();
        };
        Microsoft.Win32.SystemEvents.PowerModeChanged += OnPowerModeChanged;
        lblNotice.Click += (_, _) => DismissSleepNotice();
        lblCNotice.Click += (_, _) => DismissSleepNotice();
        AskRunChoice = AskRunChoiceDialog;
        AskStartInNewDestination = AskStartInNewDestinationDialog;
        AskDestinationRejected = AskDestinationRejectedDialog;
        AskStartWithoutRecord = AskStartWithoutRecordDialog;
        AskResumeWithoutDestinationId = AskResumeWithoutDestinationIdDialog;
        AskExistingImages = AskExistingImagesDialog;
        ShowProblem = message => MessageBox.Show(this, message, "設定を確認してください", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        ShowDestinationUnreadable = message => MessageBox.Show(this, message, "保存先を確かめられません", MessageBoxButtons.OK, MessageBoxIcon.Warning);

        toolTip.AutoPopDelay = 20000;
        toolTip.SetToolTip(btnStart, "表示している取得元と保存先で、監視を始めます。サーバー側のフォルダを調べ、新しい画像をこの PC へ取得し続けます。\r\n前に取得した画像は取り直さず、続きから取得します。");
        toolTip.SetToolTip(btnStop, "監視を止めます (確認の画面に、取得しないまま残る画像の数が出ます)。転送中の画像は、最後まで取ってから止まります。");
        toolTip.SetToolTip(btnAbort, "転送中の画像を待たずに、今すぐ止めます (確認の画面が出ます)。\r\n打ち切った画像は完成扱いにせず、次に開始したときに取り直します。");
        const string loginTip = "サーバーへのログインをやり直します。押すと、サーバーの質問 (ワンタイムコードなど) に答える画面が出ます。\r\n入力するまで、新しい画像は取得できません。取得済みの画像は、そのままです。";
        toolTip.SetToolTip(btnLogin, loginTip);
        toolTip.SetToolTip(btnCLogin, loginTip);
        toolTip.SetToolTip(btnOpenLatest, "取得済みのうち、最も新しい画像を開きます。");
        toolTip.SetToolTip(btnOpenFolder, "上に表示している保存先のフォルダを、エクスプローラーで開きます。\r\nフォルダがまだ無いときは、そのことを知らせます (黙って、上のフォルダを開くことはしません)。");
        toolTip.SetToolTip(btnDetails, "詳しい数字 (取得元と保存先の全文、時刻、待機の内訳、転送速度、知らせの全部) とログを、下に開きます。\r\n閉じていても、ログは記録され続けます。");
        toolTip.SetToolTip(btnSettings, "接続先、取得元と保存先のフォルダ、監視と転送の条件、表示を設定します。\r\n監視中も開いて内容を見られます (変えられるのは「表示」だけ)。");
        toolTip.SetToolTip(btnCompact, "状態・取得元のフォルダ・時刻・件数だけの小さな表示にします。測定ソフトの横に置いておくときに使います。");
        toolTip.SetToolTip(btnExpand, "取得元と保存先、操作のボタンがある通常の表示に戻します。");
        toolTip.SetToolTip(lnkAttention, "自動では取得できなかったファイルと、取得した後でサーバー側が変わったファイルの数です。押すと一覧と理由を表示します。");
        toolTip.SetToolTip(lnkCAttention, "自動では取得できなかったファイルと、取得した後でサーバー側が変わったファイルの数です。押すと一覧と理由を表示します。");
        toolTip.SetToolTip(lnkMoreNotices, "ほかにも知らせがあります。押すと [詳細・ログ] を開いて全部を表示します。");
        toolTip.SetToolTip(lnkCMore, "通常の表示に広げて、[詳細・ログ] で知らせの全文を表示します。");
        toolTip.SetToolTip(lblScan, "サーバー確認: サーバー側のフォルダの一覧を、最後まで読み終えてからの時間です。\r\nこれが伸び続けるときは、サーバーとの通信がうまくいっていません。");
        toolTip.SetToolTip(lblCScan, "サーバー確認: サーバー側のフォルダの一覧を、最後まで読み終えてからの時間です。");
        toolTip.SetToolTip(lblSave, "新着保存: 監視中に新しく見つけた画像が、この PC に保存されてからの時間です。\r\n監視を始めたときに溜まっていた分や、取り直しでは進みません。\r\n測定が休みの間は、正常に監視していても伸びていきます。");
        toolTip.SetToolTip(lblCSave, "新着保存: 監視中に新しく見つけた画像が、この PC に保存されてからの時間です。");
        toolTip.SetToolTip(lblCounts, "取得済: この PC に保存し終えたファイルの数。未取得: 見つけたが、まだ保存し終えていない数。照合待ち・更新は、あるときだけ出ます (内訳は [詳細・ログ])。");
        toolTip.SetToolTip(lblCCounts, "取得済: この PC に保存し終えたファイルの数。未取得: 見つけたが、まだ保存し終えていない数。");
        toolTip.SetToolTip(btnOpenReplaced, OpenReplacedTip);
        toolTip.SetToolTip(lblReplaced, "取り直しで置き換えた画像の、古い方の数と合計の大きさです (監視を始めたときに数え、その後は退避するたびに足しています)。");
        toolTip.SetToolTip(btnCorrections, "取得した後でサーバー側が更新されたので、新しい版に入れ替えた画像の一覧を開きます (いつ・どの画像が・古い版の場所)。\r\nこの一覧にある画像を使った解析は、やり直しが要るかもしれません。");
        toolTip.SetToolTip(btnCopyHandover, "このアプリをやめて、WinSCP などで手で取得するときに要る情報 (取得元と保存先の場所、最後に確かめた時刻、まだ取得していない数、\r\n訂正の一覧の場所など) を、クリップボードへ写します。パスワードやコードは入りません。");
        toolTip.SetToolTip(txtDetails, "いまの状況の詳しい内容です。選択してコピーできます。");
        toolTip.SetToolTip(txtLog, "動作の記録です。同じ内容が、ログのファイルにも保存されています。");
        toolTip.SetToolTip(btnBundleLogs, "困ったときに押してください。ログ・設定 (パスワードなどは除きます)・記録を 1 つの zip にまとめて、デスクトップに置きます。\r\n"
            + "できた zip を、担当の方に送ってください。画像そのものは入りません。監視中でも、止まっていても押せます。");
        toolTip.SetToolTip(lblBundle, "このアプリの版です。問い合わせのときは、この版を伝えてください。");
        speedGraph.History = _speed;
        speedGraph.EmptyText = SpeedEmptyText;
        lblSpeedHelp.Text = SpeedHelp;
        foreach (var (button, range) in SpeedRangeButtons())
        {
            button.Text = SpeedRanges.ButtonText(range);
            button.FlatAppearance.BorderColor = SystemColors.ControlDark;
            button.FlatAppearance.CheckedBackColor = SystemColors.Highlight;
            button.BackColor = SystemColors.Window;
            toolTip.SetToolTip(button, SpeedRanges.ButtonTip(range));
            button.CheckedChanged += SpeedRangeButton_CheckedChanged;
        }

        // 前に選んだ範囲 (窓の位置と同じ記録)。記録が無い・範囲を覚える前の記録なら、既定の 5 分。
        ShowSpeedRange(SpeedRanges.FromMinutes(_recordLoaded.Record.Window?.GraphMinutes ?? 0));
        toolTip.SetToolTip(btnManual, "使い方の説明書 (PDF) を開きます。説明書は、このアプリの中に入っています (別のファイルは要りません)。");
        toolTip.SetToolTip(btnAbout, "このアプリの版と、使っているほかのソフトウェアの使用許諾 (ライセンス) の全文を表示します。");
        lblBundle.Text = $"版 {AppDiagnostics.Build.Short}";
    }

    /// <summary>開発用の撮影のときは、開いてもフォーカスを取らない (ふだんは、ふつうに前面へ出る)。</summary>
    protected override bool ShowWithoutActivation => Screenshot.Active;

    private const string OpenReplacedTip = "取り直しで置き換えたときに退避した、古い版の画像のフォルダ (保存先の .sftpwatcher\\replaced) を開きます。\r\nこのアプリは古い版を自動では消しません。不要になったら、このフォルダの中身を片付けてください。";

    /// <summary>確定済みの設定。</summary>
    private AppSettings Settings => _store.Current;

    // ---------------------------------------------------------------- 利用者への確認 (試験では差し替える)

    /// <summary>小窓に出している Run と、保存してある設定が違うときの、利用者の選択。</summary>
    internal enum RunChoice
    {
        /// <summary>小窓に出している Run (前回の Run、または止めたばかりの Run) を再開する。</summary>
        Shown,

        /// <summary>保存してある設定で、別の Run として始める。</summary>
        Saved,

        Cancel,
    }

    /// <summary>どちらで始めるかを尋ねるときの材料。</summary>
    /// <param name="FromRecord">小窓に出しているのが、前回の起動の記録か (false なら、この起動で監視していた Run)。</param>
    /// <param name="Shown">小窓に出している Run。</param>
    /// <param name="Saved">保存してある設定から決まる Run。</param>
    /// <param name="Differences">違っている項目 (項目, 小窓の Run の値, 保存してある設定の値)。</param>
    /// <param name="LastScanUtc">小窓に出している Run の、最後の正常走査の時刻。</param>
    /// <param name="SinceDifference">
    /// 「指定した日時以降」の違い (小窓の Run の値, 保存してある設定の値)。同じなら null。別の Run とはみなさない項目だが、
    /// 小窓の Run を選ぶとその日時に戻るので、尋ねるときに添える。
    /// </param>
    internal sealed record RunChoiceQuestion(bool FromRecord, RunTarget Shown, RunTarget Saved, IReadOnlyList<(string Label, string This, string Other)> Differences, DateTime? LastScanUtc, (string This, string Other)? SinceDifference = null);

    /// <summary>小窓に出している Run と保存してある設定が違うときに、どちらで始めるかを尋ねる。</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal Func<RunChoiceQuestion, RunChoice> AskRunChoice { get; set; }

    /// <summary>
    /// 前回の保存先が見つからないときに、どうするかを尋ねる (引数: 見つからない保存先、設定から決まる保存先)。
    /// true なら、前の続きではなく、設定の保存先で新しい Run として始める。false なら、やめる (ドライブを戻してから、もう一度)。
    /// </summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal Func<string, string, bool> AskStartInNewDestination { get; set; }

    /// <summary>保存先を使えなかった (別の取得元のもの・由来を確かめられない) ときの、利用者の選択。</summary>
    internal enum DestinationChoice
    {
        /// <summary>新しいフォルダで始める。</summary>
        NewFolder,

        /// <summary>設定を開いて、保存先を選び直す。</summary>
        ChooseAgain,

        /// <summary>前の続きではなく、この保存先で新しい Run として始める (再開する Run の保存先ではなかったとき)。</summary>
        NewRunHere,

        Cancel,
    }

    /// <summary>保存先を使えなかったときに尋ねる材料。</summary>
    /// <param name="Directory">使えなかった保存先。</param>
    /// <param name="OtherSource">その保存先の持ち主の取得元 (別の取得元のものだったとき)。</param>
    /// <param name="Reason">由来を確かめられない理由 (確かめられなかったとき)。</param>
    /// <param name="NewDirectory">代わりに使う新しいフォルダ (空であることを確かめてある)。新しいフォルダを勧めないときは null。</param>
    /// <param name="IsResume">前回の Run の再開か (再開では、新しいフォルダを作らない。前の続きにならないため)。</param>
    /// <param name="NotSameReason">再開する Run の保存先ではなかった理由 (保存先 ID が違う、など)。そうでなければ null。</param>
    internal sealed record DestinationQuestion(string Directory, string? OtherSource, string? Reason, string? NewDirectory, bool IsResume, string? NotSameReason = null);

    /// <summary>前回の Run の記録に保存先 ID が無い (前の版で取得した Run) ときの、利用者の選択。</summary>
    internal enum UnverifiedResumeChoice
    {
        /// <summary>同じ保存先なので、前回の Run を再開する。</summary>
        Resume,

        /// <summary>前の続きではなく、新しい Run として始める。</summary>
        NewRun,

        Cancel,
    }

    /// <summary>前回の Run の記録に保存先 ID が無いときに、前回と同じ保存先かを尋ねる (引数: 保存先)。</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal Func<string, UnverifiedResumeChoice> AskResumeWithoutDestinationId { get; set; }

    /// <summary>初めて使う保存先に、対象の画像が既にあるときに尋ねる材料。</summary>
    /// <param name="Directory">保存先。</param>
    /// <param name="Count">既にある画像の枚数。</param>
    /// <param name="Examples">画像の名前の例 (1〜2 個)。</param>
    /// <param name="NewDirectory">代わりに使う新しいフォルダ (空であることを確かめてある)。見つからなければ null。</param>
    /// <param name="RunName">これから取得する Run の名前。</param>
    internal sealed record ExistingImagesQuestion(string Directory, int Count, IReadOnlyList<string> Examples, string? NewDirectory, string RunName);

    /// <summary>初めて使う保存先に画像が既にあるときの、利用者の選択。</summary>
    internal enum ExistingImagesChoice
    {
        /// <summary>同じ Run を WinSCP などで取得した画像なので、この保存先に続ける。</summary>
        SameRun,

        /// <summary>別の画像なので、新しいフォルダで始める。</summary>
        NewFolder,

        Cancel,
    }

    /// <summary>初めて使う保存先 (このアプリの記録が無い) に、対象の画像が既にあるときに、どうするかを尋ねる。</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal Func<ExistingImagesQuestion, ExistingImagesChoice> AskExistingImages { get; set; }

    /// <summary>初めて使う保存先に、このアプリの記録が無い画像があるかを調べる (引数: 保存先、対象の名前。試験では差し替える)。</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal Func<string, string, UnownedImages> FindUnownedImages { get; set; } = LocalFileStore.FindUnownedImages;

    /// <summary>保存先の中を調べられなかったときに、調べ直すまでの間 (この回数だけ調べ直す。試験では短くする)。</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal IReadOnlyList<TimeSpan> ExistingImagesRetryDelays { get; set; } = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3)];

    /// <summary>保存先の中を調べ直しても調べられなかったので、始めないことを知らせる (引数: 知らせの文)。</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal Action<string> ShowDestinationUnreadable { get; set; }

    /// <summary>保存先を使えなかったときに、どうするかを尋ねる。</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal Func<DestinationQuestion, DestinationChoice> AskDestinationRejected { get; set; }

    /// <summary>前回の記録を読めなかったときに、いまの設定の対象で始めてよいかを尋ねる。</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal Func<RunTarget, bool> AskStartWithoutRecord { get; set; }

    /// <summary>設定の不足などで開始できないことを知らせる。</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal Action<string> ShowProblem { get; set; }

    /// <summary>
    /// 開始の前に、パスワードを尋ねる (パスワードも秘密鍵も指定していないとき。引数は接続先)。
    /// やめたら null。[パスワードなしで接続する] を選んだら空の文字列 (サーバーの質問に答える画面で入力する)。
    /// </summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal Func<string, string?> AskPassword { get; set; }

    /// <summary>サーバーの質問を尋ねる窓口 (試験で、質問の画面を差し替える)。</summary>
    internal LoginPrompter Prompter => _prompter;

    /// <summary>質問への答えを覚えておく入れ物 (試験用)。</summary>
    internal AuthenticationMemories Memories => _memories;

    private string? AskPasswordDialog(string target) => InputDialog.AskOrSkip(
        this,
        "パスワード",
        $"{target} のパスワードを入力してください。\r\n(保存はされません。保存したいときは、[設定] の「接続と認証」で指定します。)\r\n\r\n"
        + "パスワードを使わないサーバー (ワンタイムコードだけ、など) では、左下のボタンで進んでください。",
        secret: true,
        messageLines: 5,
        alternate: "パスワードなしで接続する",
        alternateTip: "パスワードを入力せずに、接続を始めます。サーバーが尋ねてきたら、質問に答える画面が出るので、そこで入力します。\r\nこの選択は、アプリを終了するまで覚えておきます (次に開始するときは、この画面を出しません)。");

    /// <summary>質問の画面の持ち主にする窓: この窓か、その手前に開いている画面 (設定など) のうち、いちばん手前のもの。</summary>
    private Form PromptOwner()
    {
        Form current = this;
        while (current.OwnedForms.LastOrDefault(form => form is { Visible: true, IsDisposed: false } and not AuthenticationPromptDialog) is { } child)
        {
            current = child;
        }

        return current;
    }

    private RunChoice AskRunChoiceDialog(RunChoiceQuestion question)
    {
        // 黙ってどちらかを選ばず、両方を示して選んでもらう。
        var shownName = question.FromRecord ? "前回の Run" : "この Run";
        var lines = string.Join("\r\n", RunChoiceLines(question).Select(d => $"{d.Label}\r\n    {shownName}: {d.This}\r\n    保存してある設定: {d.Other}"));
        var lastScan = question.LastScanUtc is { } scan ? scan.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") + (question.FromRecord ? " (記録時点)" : string.Empty) : "なし";
        // 続きから取得するボタンは、窓の [監視を再開] と同じ言葉にする (2026-12-05 作者の依頼「「このRUNを再開」ではなく、「監視を再開」に」)。
        var resumeShown = new TaskDialogButton($"監視を再開する ({StatusText.EllipsizeMiddle(StatusText.RunName(question.Shown.RemoteDirectory), 20)})");
        var useSettings = new TaskDialogButton($"保存してある設定 ({StatusText.EllipsizeMiddle(StatusText.RunName(question.Saved.RemoteDirectory), 20)}) で開始する");
        var cancel = new TaskDialogButton("やめる");
        var choice = UiLog.Ask(this, new TaskDialogPage
        {
            Caption = "SftpWatcher",
            Heading = $"{shownName} と、保存してある設定が違います",
            Text = $"どちらで監視を始めるかを選んでください。\r\n\r\n{lines}\r\n\r\n{shownName} の最後のサーバー確認: {lastScan}",
            Icon = TaskDialogIcon.Warning,
            Buttons = { resumeShown, useSettings, cancel },
            DefaultButton = cancel,
            AllowCancel = true,
            SizeToContent = true,
        }, _log, "Run と設定が違うとき");
        return choice == resumeShown ? RunChoice.Shown : choice == useSettings ? RunChoice.Saved : RunChoice.Cancel;
    }

    /// <summary>どちらで始めるかを尋ねる画面に並べる項目 (違っている項目と、違っていれば「指定した日時以降」の日時)。</summary>
    internal static IReadOnlyList<(string Label, string This, string Other)> RunChoiceLines(RunChoiceQuestion question) =>
        question.SinceDifference is { } since
            ? [.. question.Differences, (RunTarget.SinceLabel, since.This, since.Other)]
            : question.Differences;

    private bool AskStartInNewDestinationDialog(string missing, string fresh)
    {
        // 再開では、フォルダを作らない (同じドライブ文字に別の媒体が来ていても、「前の続き」に見えてしまうため)。
        // フォルダを消してしまった人のために、新しい Run として始める入口を、別のボタンで置く (既定は「やめる」)。
        var cancel = new TaskDialogButton("やめる (ドライブを戻す)");
        var startNew = new TaskDialogButton("新しい保存先で開始");
        return UiLog.Ask(this, new TaskDialogPage
        {
            Caption = "SftpWatcher",
            Heading = "前回の保存先が見つかりません",
            Text = $"{missing}\r\n\r\n"
                   + "ドライブが外れている、共有フォルダにつながっていない、ということはありませんか。\r\n"
                   + "元のドライブを戻してから、もう一度 [監視を再開] を押してください (前の続きから取得します)。",
            Footnote = new TaskDialogFootnote(
                "フォルダを消してしまったなど、戻せないときは [新しい保存先で開始] を選べます。前の続きではありません: "
                + $"いまの設定の保存先 ({(fresh.Length > 0 ? fresh : "未設定")}) にフォルダを作り、新しい Run として、サーバーに残っている画像を最初から取得します。"),
            Icon = TaskDialogIcon.Warning,
            Buttons = { cancel, startNew },
            DefaultButton = cancel,
            AllowCancel = true,
            SizeToContent = true,
        }, _log, "前回の保存先 (ドライブ) が無いとき") == startNew;
    }

    private DestinationChoice AskDestinationRejectedDialog(DestinationQuestion question)
    {
        if (question.NotSameReason is { } notSame)
        {
            return AskDestinationNotSameDialog(question.Directory, notSame);
        }

        var owned = question.OtherSource is not null;
        var page = new TaskDialogPage
        {
            Caption = "SftpWatcher",
            Heading = owned ? "この保存先には、別の取得元の画像が入っています" : "この保存先は、別の取得の作業物が残っているかもしれません",
            Text = $"保存先: {question.Directory}\r\n"
                   + (owned ? $"入っている画像の取得元: {question.OtherSource}" : $"確かめられなかったこと: {question.Reason}"),
            Icon = TaskDialogIcon.Warning,
            AllowCancel = true,
            SizeToContent = true,
        };
        var cancel = new TaskDialogButton("やめる");
        var choose = new TaskDialogButton("保存先を選び直す");
        TaskDialogButton? fresh = null;
        if (question.NewDirectory is { } directory && !question.IsResume)
        {
            page.Text += $"\r\n\r\n混ざらないように、新しいフォルダに保存します:\r\n{directory}\r\n\r\n元の保存先の中身には、触れません。";
            fresh = new TaskDialogButton("新しいフォルダで始める");
            page.Buttons.Add(fresh);
            page.DefaultButton = fresh;
        }
        else
        {
            page.Text += question.IsResume
                ? "\r\n\r\n前回の Run の続きは、この保存先には取得できません。新しいフォルダは作りません (前の続きにならないため)。\r\n保存先を選び直すと、新しい Run として始められます。"
                : "\r\n\r\n保存先を選び直してください。";
            page.DefaultButton = cancel;
        }

        page.Buttons.Add(choose);
        page.Buttons.Add(cancel);
        var choice = UiLog.Ask(this, page, _log, "保存先の持ち主が違うとき");
        return choice == fresh && fresh is not null ? DestinationChoice.NewFolder
            : choice == choose ? DestinationChoice.ChooseAgain
            : DestinationChoice.Cancel;
    }

    /// <summary>再開する Run の保存先ではなかった (保存先 ID が違う) ときに、どうするかを尋ねる。既定は「やめる」(元の媒体を戻す)。</summary>
    private DestinationChoice AskDestinationNotSameDialog(string directory, string reason)
    {
        var startNew = new TaskDialogButton("新しい Run として始める");
        var choose = new TaskDialogButton("保存先を選び直す");
        var cancel = new TaskDialogButton("やめる");
        var choice = UiLog.Ask(this, new TaskDialogPage
        {
            Caption = "SftpWatcher",
            Heading = "この保存先は、前回の Run の保存先ではありません",
            Text = $"保存先: {directory}\r\n違い: {reason}\r\n\r\n"
                   + "同じ名前の別の媒体か、作り直したフォルダです。元の媒体を戻してから、もう一度 [監視を再開] を押してください。"
                   + "この保存先には、何も書いていません。",
            Footnote = new TaskDialogFootnote("戻せないときは [新しい Run として始める] を選べます。前の続きではなく、この保存先に新しい Run として取得します。"),
            Icon = TaskDialogIcon.Warning,
            Buttons = { startNew, choose, cancel },
            DefaultButton = cancel,
            AllowCancel = true,
            SizeToContent = true,
        }, _log, "前回の Run の保存先ではないとき");
        return choice == startNew ? DestinationChoice.NewRunHere
            : choice == choose ? DestinationChoice.ChooseAgain
            : DestinationChoice.Cancel;
    }

    private UnverifiedResumeChoice AskResumeWithoutDestinationIdDialog(string directory)
    {
        var resume = new TaskDialogButton("再開する");
        var startNew = new TaskDialogButton("新しい Run として始める");
        var cancel = new TaskDialogButton("やめる");
        var choice = UiLog.Ask(this, new TaskDialogPage
        {
            Caption = "SftpWatcher",
            Heading = "前回と同じ保存先か確かめてください",
            Text = $"保存先: {directory}\r\n\r\n"
                   + "前回の Run は前の版で取得したので、保存先を見分ける記録がありません。"
                   + "前回と同じ媒体 (USB・外付けのディスク) なら、[再開する] を押してください。",
            Footnote = new TaskDialogFootnote("別の媒体なら、元の媒体を戻してから再開してください。戻せないときは [新しい Run として始める] を選べます。前の続きではなく、新しい Run として取得します。"),
            Icon = TaskDialogIcon.Warning,
            Buttons = { resume, startNew, cancel },
            DefaultButton = cancel,
            AllowCancel = true,
            SizeToContent = true,
        }, _log, "前回の記録に保存先 ID が無いとき");
        return choice == resume ? UnverifiedResumeChoice.Resume
            : choice == startNew ? UnverifiedResumeChoice.NewRun
            : UnverifiedResumeChoice.Cancel;
    }

    private ExistingImagesChoice AskExistingImagesDialog(ExistingImagesQuestion question)
    {
        var same = new TaskDialogButton("同じ取得元のファイルなので続ける");
        var cancel = new TaskDialogButton("やめる");
        TaskDialogButton? fresh = question.NewDirectory is null ? null : new TaskDialogButton("新しいフォルダで始める");
        var examples = question.Examples.Count > 0 ? $" (例: {string.Join("、", question.Examples)})" : string.Empty;
        var page = new TaskDialogPage
        {
            Caption = "SftpWatcher",
            Heading = "保存先に、もうファイルがあります",
            Text = $"保存先: {question.Directory}\r\nファイル: {question.Count:N0} 個{examples}\r\n\r\n"
                   + $"これから取得するフォルダ ({question.RunName}) のファイルを、WinSCP などで取得したものですか。",
            Footnote = new TaskDialogFootnote(
                "同じ取得元のファイルなら、同じ名前のものはサーバーと中身を照合してから「取得済」に数えます。"
                + (question.NewDirectory is { } directory
                    ? $"別の実験のファイルなら [新しいフォルダで始める] を押してください。{directory} に保存し、元のファイルには触れません。"
                    : "別の実験のファイルなら [やめる] を押して、[設定] で保存先を選び直してください。")),
            Icon = TaskDialogIcon.Warning,
            AllowCancel = true,
            SizeToContent = true,
        };
        page.Buttons.Add(same);
        if (fresh is not null)
        {
            page.Buttons.Add(fresh);
        }

        page.Buttons.Add(cancel);
        page.DefaultButton = fresh ?? cancel;
        var choice = UiLog.Ask(this, page, _log, "初めて使う保存先に画像があるとき");
        return choice == same ? ExistingImagesChoice.SameRun
            : fresh is not null && choice == fresh ? ExistingImagesChoice.NewFolder
            : ExistingImagesChoice.Cancel;
    }

    private bool AskStartWithoutRecordDialog(RunTarget target)
    {
        var start = new TaskDialogButton("この対象で開始する");
        var cancel = new TaskDialogButton("やめる");
        return UiLog.Ask(this, new TaskDialogPage
        {
            Caption = "SftpWatcher",
            Heading = "前回の Run の記録を読めませんでした",
            Text = $"前回どの Run を取得していたかを確かめられません ({_recordLoaded.Problem})\r\n\r\n"
                   + $"いまの設定の対象で始めます。取得元と保存先が正しいか、確かめてください。\r\n\r\n取得元: {target.Identity}\r\n            {target.RemoteDirectory}\r\n保存先: {target.LocalDirectory}",
            Icon = TaskDialogIcon.Warning,
            Buttons = { start, cancel },
            DefaultButton = cancel,
            AllowCancel = true,
            SizeToContent = true,
        }, _log, "前回の記録を読めないとき") == start;
    }

    private static bool IsFinished(WatcherState state) => state is WatcherState.Stopped or WatcherState.Error;

    private WatcherStatus? CurrentStatus() => _demo ? _demoStatus : _controller?.GetStatus();

    private WatchOptions? CurrentOptions => _demo ? _demoOptions : _controller?.Options;

    private bool IsWatching => _demo
        ? _demoStatus is { } demo && !IsFinished(demo.State)
        : _controller is not null && !IsFinished(_controller.State);

    /// <summary>開発用 (画面の撮影): 起動時に設定画面を自動で開かない。</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal bool SuppressStartupDialogs { get; set; }

    // ---------------------------------------------------------------- 起動

    private void MainForm_Load(object? sender, EventArgs e)
    {
        ApplyDisplaySettings();
        RestoreWindow();
        UpdateStatus();
        timer.Start();
        AppendLog(new LogEntry(DateTime.Now, LogLevel.Info, $"SftpWatcher {AppDiagnostics.Build.Short} — ログの保存先: {_logDirectory}"));
        _detail?.AppendToPreamble(DiagnosticReport.StartupKey, AppDiagnostics.Source, AppDiagnostics.ScreenLine(DeviceDpi));
        if (_loaded.Kind == SettingsLoadKind.Broken)
        {
            _log.Warn($"{_loaded.Problem} 元のファイルは残してあります: {_loaded.Path}");
        }

        if (_recordLoaded.Kind == RunRecordLoadKind.Broken)
        {
            _log.Warn($"前回の Run の記録を読めませんでした: {_recordLoaded.Problem} ({_records.Path})");
        }
        else if (_previous is { } previous)
        {
            _log.Info($"前回の Run: {previous.Target.Identity}:{previous.Target.RemoteDirectory} → {previous.Target.LocalDirectory} ({PreviousEnding(previous)})");
        }
    }

    /// <summary>
    /// 前回の窓の位置と表示の大きさを戻す。位置は、外したモニターに隠れないよう、いまある画面の作業領域の中に収める。
    /// 起動した直後は、対象 (取得元と保存先) を確かめられるよう通常表示で開き、監視を始めたら前回選んだ大きさにする。
    /// </summary>
    private void RestoreWindow()
    {
        var saved = _demo ? null : _recordLoaded.Record.Window;
        if (saved is not null)
        {
            _preferCompact = saved.Compact;
            _detailsOpen = saved.DetailsOpen;
            _normalWidth = Math.Clamp(saved.NormalWidth, NormalClientWidth, NormalClientWidth * 3);
            _compactWidth = Math.Clamp(saved.CompactWidth, CompactClientWidth, CompactClientWidth * 3);
            _detailsHeight = RestoredDetailsHeight(saved);
        }

        ApplyLayout();
        if (saved is not null)
        {
            var screens = System.Windows.Forms.Screen.AllScreens.OrderByDescending(screen => screen.Primary).Select(screen => screen.WorkingArea).ToList();
            StartPosition = FormStartPosition.Manual;
            Location = WindowPlacement.Fit(new Rectangle(saved.Left, saved.Top, Width, Height), screens);
        }
    }

    /// <summary>
    /// 記録してある詳細の高さを戻す。[ログをまとめる] の行を足す前の記録なら、その行の分を足す (ログの欄を、前と同じ高さに保つ)。
    /// </summary>
    internal static int RestoredDetailsHeight(WindowInfo saved)
    {
        if (saved.DetailsHeight == 0)
        {
            return DefaultDetailsHeight;
        }

        var height = saved.DetailsLayout < WindowInfo.CurrentDetailsLayout ? saved.DetailsHeight + LogBarHeight : saved.DetailsHeight;
        return Math.Clamp(height, MinimumDetailsHeight, 2000);
    }

    /// <summary>窓の位置と表示の大きさを記録する (移動や大きさの変更が落ち着いたとき・表示を切り替えたとき・終了のとき)。</summary>
    private void SaveWindow()
    {
        if (_demo || !IsHandleCreated)
        {
            return;
        }

        var bounds = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
        _records.SetWindow(new WindowInfo
        {
            Left = bounds.Left,
            Top = bounds.Top,
            Compact = _preferCompact,
            DetailsOpen = _detailsOpen,
            NormalWidth = _normalWidth,
            CompactWidth = _compactWidth,
            DetailsHeight = _detailsHeight,
            DetailsLayout = WindowInfo.CurrentDetailsLayout,
            GraphMinutes = SpeedRanges.Minutes(_speedRange),
        });
    }

    protected override void OnResizeEnd(EventArgs e)
    {
        base.OnResizeEnd(e);
        SaveWindow();
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        if (SuppressStartupDialogs || _loaded.Kind == SettingsLoadKind.Loaded)
        {
            return;
        }

        // 初めての起動 (設定ファイルが無い) は、設定画面を先に出す。設定ファイルが壊れていて読めないときは、
        // 「初回」とは区別して理由を見せてから開く (元のファイルは、保存し直すまでそのまま残っている)。
        if (_loaded.Kind == SettingsLoadKind.Broken)
        {
            MessageBox.Show(
                this,
                $"前回までの設定を読み込めませんでした。\r\n\r\n{_loaded.Problem}\r\n\r\n設定ファイル: {_loaded.Path}\r\n\r\n"
                + "元のファイルは消さずに残してあります。このあとの設定画面で入力し直して [保存] を押すと、元のファイルを別名で残したうえで新しい設定を保存します。",
                "SftpWatcher",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
        }

        OpenSettings(_loaded.Kind == SettingsLoadKind.Broken ? SettingsOpenReason.Unreadable : SettingsOpenReason.FirstRun);
    }

    // ---------------------------------------------------------------- 表示の大きさ (最小 / 通常 / 詳細)

    /// <summary>表示の拡大率に合わせた画素数 (100 % での値を渡す)。</summary>
    private int Px(int logical) => (int)Math.Round(logical * DeviceDpi / 96f * Screenshot.ExtraScale);

    /// <summary>
    /// いまの表示 (最小 / 通常 / 通常 + 詳細) に合わせて、窓の大きさを決める。
    /// 最小表示と通常表示では高さを固定し (中身に合わせた高さ)、詳細を開いているときだけ自由に変えられる。
    /// </summary>
    private void ApplyLayout()
    {
        _applyingLayout = true;
        try
        {
            SuspendLayout();
            MinimumSize = Size.Empty;
            MaximumSize = Size.Empty;
            pnlCompact.Visible = _compact;
            pnlNormal.Visible = !_compact;
            pnlDetails.Visible = !_compact && _detailsOpen;

            Size client;
            if (_compact)
            {
                // 知らせがあるときだけ、理由の 1 行ぶん高くする。
                pnlCompact.Height = _compactNotice ? lblCNotice.Bottom + Px(4) : lblCNotice.Top - Px(2);
                client = new Size(Px(_compactWidth), pnlCompact.Height);
            }
            else if (_detailsOpen)
            {
                // 画面の作業領域に収まらないときは (表示の拡大率が高い・画面が小さい)、詳細の高さを、その画面に収まる分まで詰める
                // (最小の高さより下げない。覚えておく高さは変えない: 大きな画面へ移れば戻る)。
                var details = Px(_detailsHeight);
                var frame = SizeFromClientSize(Size.Empty).Height;
                var fits = System.Windows.Forms.Screen.FromControl(this).WorkingArea.Height - frame - pnlNormal.Height;
                details = Math.Max(Px(MinimumDetailsHeight), Math.Min(details, fits));
                client = new Size(Px(_normalWidth), pnlNormal.Height + details);
            }
            else
            {
                client = new Size(Px(_normalWidth), pnlNormal.Height);
            }

            ClientSize = client;
            var window = SizeFromClientSize(new Size(Px(_compact ? CompactClientWidth : NormalClientWidth), client.Height));
            if (!_compact && _detailsOpen)
            {
                MinimumSize = SizeFromClientSize(new Size(Px(NormalClientWidth), pnlNormal.Height + Px(MinimumDetailsHeight)));
            }
            else
            {
                // 高さは中身で決まるので固定する。幅は、長いパスを読みたいときに広げられる。
                MinimumSize = window;
                MaximumSize = new Size(window.Width * 3, window.Height);
            }

            btnDetails.Text = _detailsOpen ? "詳細を閉じる" : "詳細・ログ";
            ResumeLayout();
        }
        finally
        {
            _applyingLayout = false;
        }

        Render();
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);

        // 表示の拡大率が違う画面へ移った (100 % の外付けモニターと 150 % のノート PC の画面の間、など)。
        // 個別に書体を指定している部品 (状態の行、ログ) は自動では拡大されないので、ここで合わせる。
        // 高さの固定と幅の上限・下限は画素数で決めているので、新しい拡大率で決め直す。
        DpiFonts.Rescale(this, e.DeviceDpiOld, e.DeviceDpiNew);
        if (IsHandleCreated)
        {
            BeginInvoke(() =>
            {
                if (!IsDisposed)
                {
                    ApplyLayout();
                }
            });
        }
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        if (!_applyingLayout && IsHandleCreated && WindowState == FormWindowState.Normal)
        {
            // 利用者が変えた幅と、詳細の高さを覚えておく (表示を切り替えたとき・次に起動したときに戻す)。
            var scale = DeviceDpi / 96f * Screenshot.ExtraScale;
            if (_compact)
            {
                _compactWidth = Math.Max(CompactClientWidth, (int)Math.Round(ClientSize.Width / scale));
            }
            else
            {
                _normalWidth = Math.Max(NormalClientWidth, (int)Math.Round(ClientSize.Width / scale));
                if (_detailsOpen)
                {
                    _detailsHeight = Math.Max(MinimumDetailsHeight, (int)Math.Round((ClientSize.Height - pnlNormal.Height) / scale));
                }
            }

            // 幅が変わると、省略の仕方が変わる。
            Render();
        }
    }

    private void btnCompact_Click(object? sender, EventArgs e)
    {
        _preferCompact = true;
        SetView(compact: true, _detailsOpen, "[小さく]");
    }

    private void btnExpand_Click(object? sender, EventArgs e)
    {
        _preferCompact = false;
        SetView(compact: false, _detailsOpen, "[広げる]");
    }

    private void btnDetails_Click(object? sender, EventArgs e) => SetView(compact: false, !_detailsOpen, _detailsOpen ? "[詳細を閉じる]" : "[詳細・ログ]");

    /// <summary>試験用: [詳細・ログ] を開く・閉じる。</summary>
    internal void ShowDetails(bool open) => SetView(compact: false, open, open ? "[詳細・ログ]" : "[詳細を閉じる]");

    private void lnkMore_LinkClicked(object? sender, LinkLabelLinkClickedEventArgs e) => SetView(compact: false, details: true, sender == lnkCMore ? "[詳しく]" : "「ほかの知らせ」");

    /// <param name="compact">最小表示にするか。</param>
    /// <param name="details">[詳細・ログ] を開くか。</param>
    /// <param name="operation">利用者の操作で切り替えるときは、その操作の名前 (詳しいログに残す)。操作によらないときは null。</param>
    private void SetView(bool compact, bool details, string? operation = null)
    {
        if (operation is not null && (compact, details) != (_compact, _detailsOpen) && !_demo)
        {
            _log.Debug($"利用者の操作: {operation} — 表示を {UiLog.ViewName(_compact, _detailsOpen)} から {UiLog.ViewName(compact, details)} に切り替えます。");
        }

        var opening = details && !compact && !(_detailsOpen && !_compact);
        _compact = compact;
        _detailsOpen = details;
        ApplyLayout();
        if (opening)
        {
            // 開いたときは、最新の記録 (一番下) を見せる (閉じている間に足した分は、末尾へ送られていない)。
            PerformLayout();
            TextBoxScroll.ScrollToEnd(txtLog);
            _logFollowing = true;
        }

        SaveWindow();
    }

    // ---------------------------------------------------------------- 設定

    private void btnSettings_Click(object? sender, EventArgs e) => OpenSettings(SettingsOpenReason.Normal);

    /// <summary>
    /// 設定画面を開く。監視中も開けるが、そのときは「表示」以外を読み取り専用にする。
    /// 画面は確定済みの設定の写しを編集し、[保存] で確定したときだけ、ここへ反映される。
    /// </summary>
    private async void OpenSettings(SettingsOpenReason reason, SettingsProblem? focus = null)
    {
        if (_busy || _closing || _demo)
        {
            return;
        }

        var before = RunTarget.FromSettings(Settings);
        _log.Debug($"設定の画面を開きます (理由 {reason}{(focus is { } field ? "、足りない欄 " + field.Field : string.Empty)}{(IsWatching ? "、監視中なので「表示」だけ変えられる" : string.Empty)})。");
        using (var dialog = CreateSettingsDialog(reason))
        {
            dialog.InitialProblem = focus;
            if (dialog.ShowDialog(this) == DialogResult.OK)
            {
                await OnSettingsSavedAsync(before);
            }
        }

        UpdateStatus();
    }

    /// <summary>設定画面を作る (表示するのは呼び出し側)。</summary>
    internal SettingsForm CreateSettingsDialog(SettingsOpenReason reason = SettingsOpenReason.Normal) =>
        new(_store, _secrets, _factory, _log, IsWatching, reason, IsWatching ? _activeSource : null, _prompter, _memories);

    /// <summary>設定画面で [保存] が確定した後の反映。</summary>
    /// <param name="before">設定画面を開く前の設定から決まる Run。</param>
    internal async Task OnSettingsSavedAsync(RunTarget before)
    {
        ApplyDisplaySettings();
        if (!_store.CurrentIsSaved)
        {
            _log.Warn("設定をファイルに保存できていません。いまの設定は、アプリを終了するまでの間だけ有効です。");
        }

        if (before.SameRunAs(RunTarget.FromSettings(Settings)))
        {
            // 取得する対象も、取得の結果を変える条件も、変えていない (表示や、監視間隔などを変えただけ)。小窓に出している Run は、そのまま。
            return;
        }

        // 利用者が、いま、取得する対象 (または取得の結果を変える条件) を設定し直した。次に始めるのはその設定なので、
        // 「前回の Run」の案内と、止まっている監視の表示 (件数や時刻) は片付けて、新しい設定の対象を見せる。
        _log.Info($"保存した設定は、前の対象と違う Run です ({string.Join(" / ", before.Differences(RunTarget.FromSettings(Settings)).Select(d => $"{d.Label}: {d.This} → {d.Other}"))})。小窓には、新しい設定の対象を出します。");
        _previous = null;
        if (_controller is { } finished && IsFinished(finished.State))
        {
            _controller = null;
            _activeSource = null;
            _startedUtc = null;
            _stopRequested = false;
            await finished.DisposeAsync();
        }
    }

    /// <summary>
    /// 設定してある「画像を開くアプリ」を使えないときの知らせ (使える・指定していないなら空)。
    /// 見つからないだけで監視の開始を拒むことはしない (取得には関係が無い)。[最新画像を開く] を押したときに知らせる。
    /// </summary>
    internal string ViewerProblem()
    {
        var viewer = Settings.ViewerPath.Trim();
        return viewer.Length == 0 || File.Exists(viewer)
            ? string.Empty
            : $"設定してある「画像を開くアプリ」が見つかりません:\r\n{viewer}\r\n\r\n今回は、Windows で関連付けられたアプリで開きます。[設定] の「表示」で、指定し直してください。";
    }

    /// <summary>「表示」の設定を画面に反映する (監視中でも変えられる)。</summary>
    private void ApplyDisplaySettings()
    {
        TopMost = Settings.AlwaysOnTop && !Screenshot.Active;
    }

    private void ShowInputProblem(string message)
    {
        _log.Debug("「設定を確認してください」の画面を出します: " + message.ReplaceLineEndings(" "));
        ShowProblem(message);
    }

    // ---------------------------------------------------------------- 監視開始

    /// <summary>
    /// 監視を始める前の準備: 設定の確認、認証の入力、ホスト鍵の照合。設定ファイルへ書くのは、
    /// 利用者がここで照合したホスト鍵の登録だけ。
    /// </summary>
    /// <param name="source">使う設定 (ふつうは確定済みの設定)。</param>
    /// <returns>監視の指定。利用者がやめた・設定が足りないなら null。</returns>
    private async Task<WatchOptions?> PrepareStartAsync(AppSettings source)
    {
        // 画像を開くアプリが見つからないことは、取得には関係が無いので、開始を止める理由にしない (開くときに知らせる)。
        var problems = new List<SettingsProblem>();
        problems.AddRange(SettingsRules.ValidateForSave(source).Where(p => p.Field != SettingsField.Viewer));
        problems.AddRange(SettingsRules.ValidateForConnection(source));
        problems.AddRange(SettingsRules.ValidateForWatch(source));
        if (problems.Count > 0)
        {
            // 足りないものを知らせ、続けて設定画面を、その欄を開いた状態で出す (どこを直せばよいかを、探させない)。
            _log.Info("設定が足りないので、監視を始められません: " + string.Join(" / ", problems.Select(p => $"{p.Field}: {p.Message}")));
            ShowInputProblem(string.Join("\r\n", problems.Select(p => p.Message)) + "\r\n\r\nこのあと [設定] が開きます。足りない所を入力して、[保存] を押してください。");
            _settingsProblem = problems[0];
            return null;
        }

        // 認証の入力が要るなら、ここで尋ねる (パスワードを保存していない・起動し直した、など)。
        // 何も入力せずに進めることもできる: パスワードを、ログインのときの質問で尋ねてくるサーバー (ワンタイムコードだけのサーバーも) がある。
        // そのときは、サーバーの質問に答える画面で入力する。空で進めたことは、この起動の間だけ覚えて、次からは尋ねない。
        var target = source.CurrentTarget;
        var password = _secrets.PasswordFor(target);
        if (password.Length == 0 && string.IsNullOrWhiteSpace(source.PrivateKeyPath) && !_secrets.StartsWithoutPassword(target))
        {
            _log.Debug($"開始の前に、パスワードを尋ねる画面を出します ({target})。");
            var entered = AskPassword(target);
            if (entered is null)
            {
                _log.Info("パスワードを尋ねる画面で、取り消しが選ばれました。");
                return null;
            }

            if (entered.Length == 0)
            {
                _secrets.RememberNoPassword(target);
                _log.Info("パスワードを指定せずに開始します。サーバーが尋ねてきたら、質問に答える画面が出ます。");
            }
            else
            {
                // 入力があったことだけを書く (値も長さも書かない)。
                _log.Info("パスワードが入力されました (保存はせず、アプリを終了するまで覚えておきます)。");
                _secrets.SetPassword(entered, target);
                password = entered;
            }
        }

        var passphrase = _secrets.Passphrase;
        if (!ConnectionUi.EnsurePassphrase(this, source.PrivateKeyPath, ref passphrase))
        {
            _log.Info("秘密鍵のパスフレーズの入力が取り消されたか、秘密鍵を読めませんでした。");
            return null;
        }

        _secrets.Passphrase = passphrase;

        // サーバーの質問は、質問の画面で尋ねる。答えた内容は、接続先ごとの入れ物に覚える (接続テストと共有。無人の再接続のため)。
        var identity = AuthenticationMemories.IdentityOf(source);
        var connection = SettingsRules.BuildConnection(
            source,
            password,
            passphrase,
            prompt => _closing ? null : _prompter.Ask(prompt, identity),
            notice => _prompter.Notice(notice, identity),
            _memories.For(identity));
        var (ok, accepted) = await _ui.CheckHostKeyAsync(this, connection);
        if (!ok)
        {
            _log.Info("サーバーの身元 (ホスト鍵) を確かめられなかったので、監視を始めません。");
            return null;
        }

        if (accepted is not null)
        {
            // 設定画面の外で照合した鍵は、その鍵だけを確定済みの設定に足して、すぐ保存する。
            if (!_store.TrustHostKey(source.HostKeyId, accepted.DisplaySha256).Ok)
            {
                _log.Warn($"設定ファイル {_store.Path} に保存できませんでした。ホスト鍵の登録は、アプリを終了するまでの間だけ有効です。");
            }

            connection = connection with { TrustedHostKeyFingerprints = [accepted.DisplaySha256] };
        }

        var options = SettingsRules.BuildOptions(source, connection);
        var invalid = WatcherController.Validate(options);
        if (invalid.Count > 0)
        {
            _log.Info("監視の指定に誤りがあるので、始められません: " + string.Join(" / ", invalid));
            ShowInputProblem(string.Join("\r\n", invalid));
            return null;
        }

        return options;
    }

    private async void btnStart_Click(object? sender, EventArgs e) => await StartAsync();

    /// <summary>[監視開始] / [監視を再開] を押したときの処理。</summary>
    internal Task StartAsync() => StartAsync(null);

    /// <param name="forced">使う設定を、呼び出し側が決めているとき (新しいフォルダで始める)。null なら、ここで決める。</param>
    private async Task StartAsync(AppSettings? forced)
    {
        // 連打・停止処理の途中・準備の途中の「開始」は受け付けない (監視が二重に始まらないように)。
        // 停止の操作の後始末 (記録と表示) が終わるまでは、監視が「停止」になっていても受け付けない
        // (止まった直後に押されると、前の停止の後始末が、新しい Run の記録に混ざる)。
        if (_busy || _closing || IsWatching || _stopInProgress)
        {
            _log.Debug($"[{StartButtonText}] を受け付けませんでした (準備の途中 {_busy}、閉じる途中 {_closing}、監視中 {IsWatching}、停止の後始末の途中 {_stopInProgress})。");
            return;
        }

        _log.Info(forced is null
            ? $"利用者の操作: [{StartButtonText}]"
            : $"利用者の選択で、保存先 {SettingsRules.ResolveLocalDirectory(forced)} に新しい Run として始めます。");
        SetBusy(true);
        try
        {
            // どの対象で始めるか (前回の Run か、いまの設定か) を決める。取得を始める前に確かめることがあれば、ここで尋ねる。
            if ((forced ?? await ChooseStartSourceAsync()) is not { } source || _closing || _demo)
            {
                _log.Info("監視は始めませんでした (確認の画面で、やめることを選びました)。");
                return;
            }

            if (forced is not null)
            {
                _startIsResume = false;
                _startExpectedDestinationId = null;
            }

            // 新しい Run を、このアプリの記録が無い保存先で始めるとき、対象の画像が既にあれば、同じ Run の画像かを確かめる
            // (別の実験の画像と混ざらないように)。再開 (保存先 ID を照合する、または利用者が同じ保存先と確かめた) では尋ねない。
            if (_startExpectedDestinationId is null && !_startIsResume)
            {
                if (await CheckExistingImagesAsync(source) is not { } checkedSource || _closing)
                {
                    _log.Info("監視は始めませんでした (保存先に画像があるときの確認で、やめることを選んだか、保存先の中を確かめられませんでした)。");
                    return;
                }

                source = checkedSource;
            }

            // 前の監視が認証の失敗で止まっていたのなら、覚えているパスワードが違っていた。
            // 設定に保存したものでなければ (= その場で入力したものなら) 捨てて、尋ね直す。
            if (_controller is { State: WatcherState.Error } failed
                && failed.GetStatus().Detail is { } detail && detail.Contains("認証", StringComparison.Ordinal)
                && string.IsNullOrWhiteSpace(source.PrivateKeyPath) && source.GetPassword().Length == 0)
            {
                _secrets.SetPassword(string.Empty, source.CurrentTarget);
                _secrets.ForgetNoPassword();
            }

            if (await PrepareStartAsync(source) is not { } prepared || _closing)
            {
                _log.Info("監視は始めませんでした (始める前の準備を、やめたか、続けられませんでした。理由は、すぐ上の記録にあります)。");
                return;
            }

            // 再開なら、続ける Run の保存先 ID を照合させる (違えば、保存先に何も書かずに止まる)。
            var expectedDestinationId = _startExpectedDestinationId;
            var options = prepared with { ExpectedDestinationId = expectedDestinationId };
            _log.Info($"監視を始めます ({(_startIsResume ? "前回の Run (または止めた Run) の続き" : "新しい Run")}): {options.Connection.Identity}:{options.RemoteDirectory} → {options.LocalDirectory}"
                + (expectedDestinationId is { } id ? $" (保存先 ID {id} を照合します)" : string.Empty));

            if (_controller is not null)
            {
                await _controller.DisposeAsync();
            }

            _stopRequested = false;
            _exitAfterStop = false;
            _loginWaitSinceUtc = null;
            _resumeRequestedAt = 0;
            _prompter.ClearNotice();
            _startedUtc = DateTime.UtcNow;
            _controller = new WatcherController(options, _factory, _log);
            _speed.Clear();
            _activeSource = source.Clone();
            _manualRefetch.Clear();
            _manualRefetchSinceUtc = null;
            _sleepNotice = null;
            _hostKeyNotice = null;

            // 取り直しが確定したら、「確認中」の表示から外す (転送のスレッドから呼ばれるので、名前を控えるだけにする)。
            _controller.FileCompleted += file =>
            {
                if (file.IsRefetch)
                {
                    _refetchFinished.Enqueue(file.Name);
                }
            };
            StartWithDiagnostics(_controller, source, options);

            // 開始が受理された。ここで、この Run を「最後に明示的に開始した Run」として記録する (すぐに書く)。
            _previous = null;
            _firstScanRecorded = false;
            _destinationIdRecorded = false;
            _endRecorded = false;
            _nextRecordAt = Environment.TickCount64 + RecordIntervalMs;
            _runId = _records.BeginRun(RunTarget.FromSettings(source), _startedUtc.Value, expectedDestinationId);

            // 起動した直後は対象を確かめるために通常表示で開いている。始めたら、前回選んだ大きさに戻す。
            if (_preferCompact && !_compact)
            {
                SetView(compact: true, _detailsOpen);
            }
        }
        finally
        {
            SetBusy(false);
            if (_settingsProblem is { } problem && !_closing)
            {
                // 設定が足りなくて始められなかった。設定画面を、足りない欄を開いた状態で出す。
                _settingsProblem = null;
                if (IsHandleCreated && !_demo)
                {
                    BeginInvoke(() => OpenSettings(SettingsOpenReason.Normal, problem));
                }
            }
        }
    }

    // 開始のときに足りなかった設定の項目 (設定画面を、この欄を開いた状態で出す)。
    private SettingsProblem? _settingsProblem;

    /// <summary>
    /// 監視を始める。詳しいログには、実行の番号を付けて、監視の開始の見出し (使う指定の全部。秘密はあり/なしだけ) を先に書く。
    /// 番号は、ここから始まる裏の処理 (走査・転送・接続) の行にも付く。保存先の空きは、保存先が固まっていても待たないよう、裏で足す。
    /// </summary>
    private void StartWithDiagnostics(WatcherController controller, AppSettings source, WatchOptions options)
    {
        var run = DiagnosticContext.NewRun();
        _diagnosticRun = run;
        using (DiagnosticContext.EnterRun(run))
        {
            _detail?.WriteBlock(AppDiagnostics.Source, DiagnosticReport.RunStart(run, options, AppDiagnostics.RunExtra(source, _startIsResume, _previous?.RunId)), DiagnosticReport.RunKey);
            controller.Start();
        }

        if (_detail is { } detail)
        {
            var local = options.LocalDirectory;
            _ = Task.Run(() => detail.AppendToPreamble(DiagnosticReport.RunKey, AppDiagnostics.Source, DiagnosticReport.DestinationSpaceLine(run, local)));
        }

        _heartbeat?.Track(run, controller.GetStatus);
    }

    // ---------------------------------------------------------------- スリープ

    /// <summary>スリープの抑止 (試験で、Windows の呼び出しを差し替える)。</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal SleepGuard SleepGuard
    {
        get => _sleepGuard;
        set
        {
            _sleepGuard.Release();
            _sleepGuard = value;
        }
    }

    /// <summary>
    /// 監視しているあいだだけ、自動のスリープを防ぐ (0.5 秒ごとに、画面のスレッドから呼ばれる)。
    /// 入力待ち・再接続待ち・停止処理中も「監視している」に入る (人が戻るまで、または転送が終わるまで、待っているので)。
    /// 止まった・エラーで止まった、のときは解除する。
    /// </summary>
    private void UpdateSleepGuard()
    {
        var prevent = !_demo && !_closing && IsWatching && Settings.PreventSleep;
        if (_sleepGuard.Update(prevent))
        {
            _log.Info(prevent
                ? "監視している間、この PC が自動でスリープしないようにしました (画面が消えるのは妨げません)。"
                : "スリープの抑止を解除しました。");
        }
    }

    private void OnPowerModeChanged(object? sender, Microsoft.Win32.PowerModeChangedEventArgs e)
    {
        // Windows の知らせは、画面のスレッドではないスレッドに届く。
        var now = DateTime.UtcNow;
        try
        {
            if (!IsDisposed && IsHandleCreated)
            {
                BeginInvoke(() => OnPowerMode(e.Mode, now));
            }
        }
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException)
        {
            // 閉じている最中。
        }
    }

    /// <summary>PC がスリープに入った・戻ったときの処理 (時刻を、ログと前回の Run の記録に残し、戻ったら小窓に知らせる)。</summary>
    internal void OnPowerMode(Microsoft.Win32.PowerModes mode, DateTime nowUtc)
    {
        if (_closing || IsDisposed)
        {
            return;
        }

        _log.Debug($"Windows の電源の知らせ: {mode} (監視中 {IsWatching})");
        if (mode == Microsoft.Win32.PowerModes.Suspend)
        {
            _sleepStartedUtc = nowUtc;
            if (IsWatching)
            {
                _log.Warn("PC がスリープに入ります。スリープしている間は、取得できません。");
                if (_runId is { } runId)
                {
                    _records.Annotate(runId, run =>
                    {
                        run.LastSleepStartUtc = nowUtc;
                        run.LastSleepEndUtc = null;
                        return true;
                    });
                }
            }
        }
        else if (mode == Microsoft.Win32.PowerModes.Resume && _sleepStartedUtc is { } started)
        {
            _sleepStartedUtc = null;
            if (!IsWatching)
            {
                _log.Info($"PC がスリープから戻りました (監視はしていません。{StatusText.FormatDuration(nowUtc - started)} のあいだスリープしていました)。");
                return;
            }

            var text = StatusPresenter.SleepNotice(started, nowUtc);
            _log.Warn(text);
            _sleepNotice = new AppNotice(StatusHelp.Join(text, StatusHelp.DismissHint), Warning: true);
            if (_runId is { } runId)
            {
                _records.Annotate(runId, run =>
                {
                    run.LastSleepStartUtc = started;
                    run.LastSleepEndUtc = nowUtc;
                    return true;
                });
            }

            UpdateStatus();
        }
    }

    /// <summary>スリープしていたことの知らせを、利用者が確かめた (知らせの行を押した)。</summary>
    internal void DismissSleepNotice()
    {
        if (_sleepNotice is not null || _hostKeyNotice is not null)
        {
            _log.Debug("利用者の操作: 知らせの行を押して、スリープ・ホスト鍵の知らせを消しました。");
            _sleepNotice = null;
            _hostKeyNotice = null;
            UpdateStatus();
        }
    }

    // この保存先を前に使ったときと、サーバーのホスト鍵が変わっている、という知らせ (Core がログに 1 行出す。利用者が確かめるまで出す)。
    private AppNotice? _hostKeyNotice;

    /// <summary>ログの 1 行を見て、小窓にも出しておくものを拾う。</summary>
    internal void NoteLogEntry(LogEntry entry)
    {
        if (PicksNotice(entry))
        {
            _hostKeyNotice = new AppNotice(StatusHelp.Join(StatusHelp.HostKeyChanged, StatusHelp.DismissHint), Warning: true);
        }
    }

    // 小窓にも出しておく行か (ログの欄へ足す前の行があふれても、これは捨てない)。
    // 「登録されているサーバーのホスト鍵 (…) が、この保存先に記録してある鍵 (…) と違います。」(Core の LocalFileStore.OwnerNote)。
    private static bool PicksNotice(LogEntry entry) => entry.Message.Contains("この保存先に記録してある鍵", StringComparison.Ordinal);

    /// <summary>
    /// 始めた監視が、保存先を使えずに止まっていたら (別の取得元のもの・由来を確かめられない)、どうするかを 1 回だけ尋ねる。
    /// </summary>
    private void CheckDestinationRejection()
    {
        if (_demo || _busy || _closing || _controller is not { State: WatcherState.Error } controller
            || ReferenceEquals(_rejectionHandledFor, controller) || controller.DestinationRejection is not { } rejection)
        {
            return;
        }

        _rejectionHandledFor = controller;
        _ = HandleDestinationRejectionAsync(rejection);
    }

    private async Task HandleDestinationRejectionAsync(DestinationRejectedException rejection)
    {
        // 0.5 秒ごとの更新の中から呼ばれる。確認の画面は、その外で出す。
        await Task.Yield();
        if (_closing || IsDisposed || _activeSource is not { } source)
        {
            return;
        }

        // 新しいフォルダを勧めるのは、新しく始めるときだけ (前回の Run の再開では、前の続きにならないので作らない)。
        // 再開する Run の保存先ではなかったとき (保存先 ID が違う) は、元の媒体を戻してもらう。新しいフォルダは勧めない。
        var notSame = (rejection as DestinationNotSameException)?.Reason;
        var resume = _startIsResume;
        var fresh = resume || notSame is not null ? null : await Task.Run(() => NextFreeDirectory(rejection.DestinationDirectory));
        if (_closing || IsDisposed)
        {
            return;
        }

        var question = new DestinationQuestion(
            rejection.DestinationDirectory,
            (rejection as DestinationOwnedByOtherException)?.OtherSource,
            (rejection as DestinationOriginUnknownException)?.Reason,
            fresh,
            resume,
            notSame);
        var kind = question.OtherSource is { } other ? "別の取得元 " + other + " の保存先"
            : notSame is not null ? "前回の Run の保存先ではない: " + notSame
            : "由来を確かめられない: " + question.Reason;
        _log.Info($"保存先 {question.Directory} を使えなかったので、どうするかを尋ねます ({kind}、新しいフォルダの候補 {question.NewDirectory ?? "なし"}、再開 {(question.IsResume ? "はい" : "いいえ")})。");
        var destinationChoice = AskDestinationRejected(question);
        _log.Info("保存先を使えないときの確認で、" + destinationChoice switch
        {
            DestinationChoice.NewFolder => "新しいフォルダで始めることが選ばれました。",
            DestinationChoice.ChooseAgain => "保存先を選び直すことが選ばれました (設定を開きます)。",
            DestinationChoice.NewRunHere => "この保存先で、新しい Run として始めることが選ばれました (前の続きではありません)。",
            _ => "やめることが選ばれました。",
        });
        switch (destinationChoice)
        {
            case DestinationChoice.NewRunHere when notSame is not null:
                // 同じ保存先・同じ対象のまま、保存先 ID を照合しない新しい Run として始める。
                _log.Warn($"保存先 {rejection.DestinationDirectory} は前回の Run の保存先ではないので、利用者の選択で、新しい Run として始めます (前の続きではありません)。");
                await StartAsync(source.Clone());
                break;

            case DestinationChoice.NewFolder when fresh is not null:
                // 決まった実際のフォルダを、そのまま保存先にする (もう一度フォルダ名を足さない)。小窓・[保存先を開く]・前回の Run の記録は、
                // どれも、この監視に渡した保存先を使うので、同じパスになる。
                var next = source.Clone();
                next.LocalDirectory = fresh;
                next.LocalSubfolder = false;
                _log.Warn($"保存先 {rejection.DestinationDirectory} は使えないので、新しいフォルダ {fresh} に保存します (元の保存先の中身には、触れていません)。");
                await StartAsync(next);
                break;

            case DestinationChoice.ChooseAgain:
                OpenSettings(SettingsOpenReason.Normal, new SettingsProblem(SettingsField.LocalDirectory, string.Empty));
                break;
        }
    }

    /// <summary>
    /// 使えなかった保存先の代わりにする、新しいフォルダ (<c>…_2</c>、あれば <c>…_3</c>、…)。まだ無いか、空のものだけを選ぶ。
    /// 見つからなければ null。
    /// </summary>
    internal static string? NextFreeDirectory(string directory)
    {
        var stem = directory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        for (var n = 2; n < 100; n++)
        {
            var candidate = $"{stem}_{n}";
            try
            {
                if (File.Exists(candidate))
                {
                    continue;
                }

                if (!Directory.Exists(candidate) || !Directory.EnumerateFileSystemEntries(candidate).Any())
                {
                    return candidate;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 読めないフォルダは、空と確かめられないので使わない。
            }
        }

        return null;
    }

    private void btnLogin_Click(object? sender, EventArgs e) => ResumeLogin();

    /// <summary>
    /// [入力して再開]: ログインの入力待ちになっている監視に、接続をやり直させる (次の接続で、サーバーの質問に答える画面が出る)。
    /// 連打しても、再開は 1 回だけ。
    /// </summary>
    /// <returns>再開を指示できたら true。</returns>
    internal bool ResumeLogin()
    {
        if (_closing || _controller is not { } controller || _resumeRequestedAt != 0)
        {
            return false;
        }

        if (!controller.ResumeAuthentication())
        {
            _log.Debug("[入力して再開] が押されましたが、監視がログインの入力待ちではないので、受け付けませんでした。");
            return false;
        }

        _resumeRequestedAt = Environment.TickCount64;
        _log.Info("利用者の操作で、ログインをやり直します (サーバーが尋ねてきたら、質問に答える画面が出ます)。");
        UpdateStatus();
        return true;
    }

    /// <summary>ログインの入力待ちに入った・抜けたことを、表示のために覚える (0.5 秒ごとに呼ばれる)。</summary>
    private void TrackLoginWait(WatcherStatus? status)
    {
        if (_demo)
        {
            return;
        }

        var state = status?.State;
        if (state == WatcherState.AuthenticationRequired)
        {
            if (_loginWaitSinceUtc is null)
            {
                // いつから取得が止まっているかを、アプリを起動し直しても失わないよう、前回の Run の記録にも残す。
                var since = _loginWaitSinceUtc = DateTime.UtcNow;
                RecordLoginWait(since);
            }

            // 再開を指示したのに入力待ちのまま (接続をやり直して、また入力待ちに戻った)。少し置いて、もう一度押せるようにする。
            if (_resumeRequestedAt != 0 && Environment.TickCount64 - _resumeRequestedAt > 3000)
            {
                _resumeRequestedAt = 0;
            }

            return;
        }

        _resumeRequestedAt = 0;
        if (state is not (WatcherState.Connecting or WatcherState.ReconnectWait))
        {
            // 接続できた・止まった。接続をやり直している間は、「いつから取得が止まっているか」を消さない
            // (質問の画面を取り消して入力待ちに戻ったときに、最初の時刻を出し続けるため)。
            if (_loginWaitSinceUtc is not null)
            {
                _loginWaitSinceUtc = null;
                RecordLoginWait(null);
            }
        }
    }

    private void RecordLoginWait(DateTime? sinceUtc)
    {
        if (_runId is { } runId)
        {
            _records.Annotate(runId, run =>
            {
                if (run.LoginWaitSinceUtc == sinceUtc)
                {
                    return false;
                }

                run.LoginWaitSinceUtc = sinceUtc;
                return true;
            });
        }
    }

    /// <summary>
    /// どの対象で監視を始めるかを決める。前回の Run の記録があるときは、その Run を再開する
    /// (保存してある設定が前回の Run と違っていたら、両方を示して選んでもらう。前回の保存先が見つからないときは、始める前に確かめる)。
    /// </summary>
    /// <returns>使う設定。利用者がやめたら null。</returns>
    private async Task<AppSettings?> ChooseStartSourceAsync()
    {
        var settings = Settings;
        _startExpectedDestinationId = null;
        if (_demoStatus is not null)
        {
            return settings;
        }

        if (_controller?.DestinationRejection is null)
        {
            _startIsResume = false;
        }

        // 小窓に出している Run: この起動で実際に開始した Run。無ければ、記録にある前回の Run。
        var fromRecord = _controller is null || _activeSource is null;
        var shown = fromRecord ? _previous?.Target : RunTarget.FromSettings(_activeSource!);
        if (shown is null)
        {
            if (_recordLoaded.Kind == RunRecordLoadKind.Broken && !_unreadableRecordConfirmed)
            {
                // 前回の記録を読めなかった。前回どこから何を取っていたかを示せないので、いまの設定の対象でよいかを確かめてから始める。
                if (!AskStartWithoutRecord(RunTarget.FromSettings(settings)))
                {
                    _log.Info("前回の記録を読めないときの確認で、やめることが選ばれました。");
                    return null;
                }

                _log.Info("前回の記録を読めないときの確認で、いまの設定の対象で始めることが選ばれました。");
                _unreadableRecordConfirmed = true;
            }

            return settings;
        }

        // 保存してある設定が、小窓に出している Run と同じなら、そのまま再開する (監視間隔などは、保存してある設定のものを使う)。
        // 違うなら、黙ってどちらかを選ばず、両方を示して選んでもらう。保存してある設定の Run を始めるのは、利用者がそう選んだときだけ。
        var source = settings;
        var resume = true;
        var saved = RunTarget.FromSettings(settings);
        var differences = shown.Differences(saved);
        if (differences.Count > 0)
        {
            var lastScan = fromRecord ? _previous?.LastScanUtc : _controller?.GetStatus().LastSuccessfulScanUtc;

            // 日時の指定だけの違いでは尋ねない (同じ Run に新しい日時を使う) が、尋ねるときは添える (小窓の Run を選ぶと、その日時に戻るため)。
            var question = new RunChoiceQuestion(fromRecord, shown, saved, differences, lastScan, shown.SinceDifference(saved));
            var choice = AskRunChoice(question);
            _log.Info($"Run と設定が違うときの確認 (違い: {string.Join(" / ", RunChoiceLines(question).Select(d => $"{d.Label} {d.This} ↔ {d.Other}"))}) で、"
                + choice switch
                {
                    RunChoice.Shown => $"[監視を再開する] が選ばれました ({(fromRecord ? "前回の Run" : "この Run")} の続き)。",
                    RunChoice.Saved => "保存してある設定で、新しい Run として始めることが選ばれました。",
                    _ => "やめることが選ばれました。",
                });
            switch (choice)
            {
                case RunChoice.Shown:
                    source = shown.ApplyTo(settings);
                    break;
                case RunChoice.Saved:
                    resume = false;
                    break;
                default:
                    return null;
            }
        }

        // 再開なら、続ける Run の保存先 ID (前に確かめたもの) を照合して始める。同じパスでも、別の USB や作り直したフォルダには続きを書かない。
        var expectedId = resume ? (fromRecord ? _previous?.DestinationId : CurrentRunDestinationId()) : null;
        var neverRan = fromRecord && _previous is { State: RunEndState.Failed, LastScanUtc: null };
        if (resume && fromRecord && !_demo)
        {
            // 前回は在った保存先が、いまは見つからない (ドライブが外れている、など)。再開では、フォルダを作らない:
            // 作ると、別の媒体の上で「前の続き」に見えるものを始めてしまう。元のドライブを戻してもらう。
            // 戻せない人のために、「新しい保存先で開始」(前の続きではない、と明記) を、別の入口として置く。
            // 共有フォルダだと応答に時間がかかることがあるので、画面のスレッドでは調べない。
            var directory = shown.LocalDirectory;
            if (!await Task.Run(() => Directory.Exists(directory)))
            {
                _log.Info($"前回の保存先 {directory} が見つかりません (ドライブが外れている、など)。どうするかを尋ねます。");
                if (!AskStartInNewDestination(directory, SettingsRules.ResolveLocalDirectory(settings)))
                {
                    _log.Info("前回の保存先が無いときの確認で、やめる (ドライブを戻す) ことが選ばれました。");
                    return null;
                }

                _log.Warn($"前回の保存先 {directory} が見つからないので、利用者の選択で、設定の保存先に新しい Run として始めます (前の続きではありません)。");
                _startIsResume = false;
                return settings;
            }

            if (expectedId is null && !neverRan)
            {
                // 前の版が書いた記録には、保存先 ID が無い。同じ媒体かを、この 1 回だけ利用者に確かめる (再開すれば、この後は ID で照合する)。
                _log.Info($"前回の Run の記録に保存先 ID がありません (前の版の記録)。保存先 {directory} が前回と同じかを尋ねます。");
                switch (AskResumeWithoutDestinationId(directory))
                {
                    case UnverifiedResumeChoice.Resume:
                        _log.Info("前回の記録に保存先 ID が無いときの確認で、同じ保存先として再開することが選ばれました。");
                        break;
                    case UnverifiedResumeChoice.NewRun:
                        _log.Warn($"前回の記録に保存先 ID が無いときの確認で、保存先 {directory} に新しい Run として始めることが選ばれました (前の続きではありません)。");
                        _startIsResume = false;
                        return source;
                    default:
                        _log.Info("前回の記録に保存先 ID が無いときの確認で、やめることが選ばれました。");
                        return null;
                }
            }
        }

        // 再開かどうかを覚える (保存先を使えなかったときに、新しいフォルダを勧めるのは、新しく始めるときだけ)。
        // 直前の開始が、保存先を使えずに始まらなかったのなら、そのやり直しは、元の開始と同じ扱いにする。
        // 前回の記録が「1 度もサーバーを確かめないまま、エラーで終わった」ものなら、続きは無いので、新しい開始として扱う。
        if (_controller?.DestinationRejection is null)
        {
            _startIsResume = resume && !neverRan;
        }

        _startExpectedDestinationId = expectedId;
        return source;
    }

    /// <summary>
    /// この窓で監視していた Run の保存先 ID (監視が確かめたもの。まだなら、記録に引き継いであるもの)。無ければ null。
    /// </summary>
    private string? CurrentRunDestinationId()
    {
        if (_controller?.DestinationId is { } prepared)
        {
            return prepared;
        }

        return _runId is { } runId && _records.Snapshot().LastRun is { } run && run.RunId == runId ? run.DestinationId : null;
    }

    /// <summary>
    /// 新しい Run を始める保存先に、このアプリの記録 (持ち主・履歴) が無く、対象の画像が既にあれば、同じ Run の画像かを尋ねる。
    /// </summary>
    /// <returns>使う設定 (そのまま、または新しいフォルダに替えたもの)。やめたら null。</returns>
    private async Task<AppSettings?> CheckExistingImagesAsync(AppSettings source)
    {
        var directory = SettingsRules.ResolveLocalDirectory(source);
        var pattern = SettingsRules.NormalizePattern(source.FilePattern);
        if (directory.Length == 0)
        {
            return source;
        }

        // 共有フォルダだと応答に時間がかかることがあるので、画面のスレッドでは調べない。
        // 中を調べられないときは「0 枚」とせず、間を置いて調べ直す。それでも調べられなければ始めない
        // (調べられないまま始めると、共有の障害が直った時点で、確かめずにこの保存先の持ち主になってしまう。codex2_261126b r7-out.md B)。
        var find = FindUnownedImages;
        var found = await Task.Run(() => find(directory, pattern));
        foreach (var delay in ExistingImagesRetryDelays)
        {
            if (found.Problem is not { } problem || _closing)
            {
                break;
            }

            _log.Info($"保存先 {directory} の中を確かめられませんでした ({problem})。{delay.TotalSeconds:0.#} 秒後に、もう一度確かめます。");
            await Task.Delay(delay);
            found = await Task.Run(() => find(directory, pattern));
        }

        if (_closing)
        {
            return null;
        }

        if (found.Problem is { } unreadable)
        {
            _log.Warn($"保存先 {directory} の中を確かめられないので、監視を始めませんでした ({unreadable})。");
            ShowDestinationUnreadable(found.UnreadableFolder is { } folder
                ? DestinationFolderUnreadableText(folder, StartButtonText)
                : DestinationUnreadableText(directory, StartButtonText));
            return null;
        }

        var (count, examples) = (found.Count, found.Examples);
        if (count == 0)
        {
            return source;
        }

        var fresh = await Task.Run(() => NextFreeDirectory(directory));
        if (_closing)
        {
            return null;
        }

        _log.Info($"保存先 {directory} には、このアプリの記録が無く、対象のファイルが {count:N0} 個あります。同じ取得元のファイルかを尋ねます (新しいフォルダの候補 {fresh ?? "なし"})。");
        var choice = AskExistingImages(new ExistingImagesQuestion(directory, count, examples, fresh, StatusText.RunName(source.RemotePath.Trim())));
        switch (choice)
        {
            case ExistingImagesChoice.SameRun:
                _log.Info("保存先にファイルがあるときの確認で、同じ取得元のファイルとして、この保存先に続けることが選ばれました (同じ名前のものは、サーバーと照合してから取得済みに数えます)。");
                return source;
            case ExistingImagesChoice.NewFolder when fresh is not null:
                _log.Warn($"保存先 {directory} のファイルは別の取得元のものなので、利用者の選択で、新しいフォルダ {fresh} に保存します (元のファイルには、触れていません)。");
                var next = source.Clone();
                next.LocalDirectory = fresh;
                next.LocalSubfolder = false;
                _startIsResume = false;
                return next;
            default:
                _log.Info("保存先に画像があるときの確認で、やめることが選ばれました。");
                return null;
        }
    }

    /// <summary>初めて使う保存先の中を、調べ直しても調べられなかったときの知らせ (<paramref name="button"/> は開始のボタンの名前)。</summary>
    internal static string DestinationUnreadableText(string directory, string button) =>
        $"保存先の中を確かめられないので、監視を始めていません。\r\n{directory}\r\n\r\n"
        + $"ドライブが外れていないか、共有フォルダにつながっているかを確かめてから、もう一度 [{button}] を押してください。";

    /// <summary>保存先は読めたが、中のフォルダを読めない (画像が無いとは言い切れない) ので始めないときの知らせ。</summary>
    internal static string DestinationFolderUnreadableText(string folder, string button) =>
        $"保存先の中に読めないフォルダがあるので、監視を始めていません。\r\n{folder}\r\n\r\n"
        + $"このフォルダを読めるようにするか、空のフォルダを保存先にしてから、もう一度 [{button}] を押してください。";

    private static string PreviousEnding(RunInfo run) => run.State switch
    {
        RunEndState.UserStopped => "利用者が停止",
        RunEndState.UserExited => "利用者が終了",
        RunEndState.Failed => "エラーで停止",
        _ => "中断",
    };

    /// <summary>開発用: 「監視開始」を押したのと同じことをする (<see cref="Screenshot"/> から使う)。</summary>
    internal void StartForDemo() => btnStart.PerformClick();

    private void SetBusy(bool busy)
    {
        _busy = busy;
        UseWaitCursor = busy;
        if (!busy && _closeWhenIdle)
        {
            // 接続操作の途中で閉じる指示が来ていた。片付いたので、ここで閉じる。
            _closeWhenIdle = false;
            BeginInvoke(Close);
            return;
        }

        UpdateStatus();
    }

    // ---------------------------------------------------------------- 停止と終了 (誤操作を防ぐ)

    /// <summary>
    /// [停止…]。必ず確認を出し、既定のボタンは [監視を続ける] (Enter の押しっぱなしや、うっかりの 1 回で止まらないように)。
    /// 止めるときは、転送中の画像を最後まで取ってから止まる。
    /// </summary>
    private async void btnStop_Click(object? sender, EventArgs e)
    {
        if (!IsWatching || _stopRequested || _closing)
        {
            _log.Debug($"[停止…] が押されましたが、受け付けませんでした (監視中 {IsWatching}、停止の指示済み {_stopRequested}、閉じる途中 {_closing})。");
            return;
        }

        // 要点 (止めるとどうなるか / 何が残るか / どう再開するか) を最初の 3 行に、細かい説明は下に小さく出す。
        _log.Debug("利用者の操作: [停止…]");
        var confirmation = StatusPresenter.BuildStopConfirmation(CurrentStatus(), _context, exit: false);
        var keep = new TaskDialogButton("監視を続ける");
        var stop = new TaskDialogButton(confirmation.StopButton);
        var choice = UiLog.Ask(this, new TaskDialogPage
        {
            Caption = "SftpWatcher",
            Heading = confirmation.Heading,
            Text = confirmation.Text,
            Footnote = new TaskDialogFootnote(confirmation.Footnote),
            Icon = TaskDialogIcon.Warning,
            Buttons = { keep, stop },
            DefaultButton = keep,
            AllowCancel = true,
            SizeToContent = true,
        }, _log, "停止の確認");
        if (choice == stop)
        {
            await StopWatchingAsync();
        }
        else
        {
            _log.Info($"停止の確認で、監視を続けることにしました ({UiLog.Chosen(choice)})。");
        }
    }

    /// <summary>転送中の画像を最後まで取ってから止まる (利用者が確認の画面で選んだあとに呼ぶ)。</summary>
    internal async Task StopWatchingAsync()
    {
        if (_controller is not { } controller || IsFinished(controller.State) || _stopRequested)
        {
            return;
        }

        var counts = controller.GetStatus().Counts;
        _log.Info($"利用者の操作で、監視を止めます{(_exitAfterStop ? " (止まったらアプリを終了します)" : string.Empty)}。転送中の画像 {counts.Downloading:N0} 件は、最後まで取ってから止まります (未取得 {counts.NotFetched:N0} 件)。");
        var stopWatch = Stopwatch.StartNew();
        _stopRequested = true;
        _stopInProgress = true;

        // 停止の操作の続き (ダブルクリックの 2 回目や、押しっぱなしの Enter) が [今すぐ中断…] に届かないよう、少しの間は受け付けない。
        _abortAllowedAt = Environment.TickCount64 + 1000;

        // 利用者が止めたことを、転送の終わりを待つ前に記録する (待っている間に電源が落ちても、次に起動したときに「中断」と表示しないように)。
        RecordEnd(_exitAfterStop ? RunEndState.UserExited : RunEndState.UserStopped, null);
        try
        {
            // 停止の指示は、ここで (待つ前に) 監視へ届く。画面をすぐ「停止処理中」に変えてから、終わるのを待つ。
            var stopped = controller.StopAsync(force: false);
            UpdateStatus();
            if (!_compact)
            {
                // [今すぐ中断…] にフォーカスが移らないよう、害の無いボタンへ移しておく。
                btnDetails.Focus();
            }

            await stopped;
        }
        finally
        {
            RecordTimes(controller.GetStatus());
            _log.Info($"監視が止まりました (停止の指示から {stopWatch.Elapsed.TotalSeconds:F1} 秒)。");
            _stopInProgress = false;
            if (!IsDisposed)
            {
                UpdateStatus();
                if (_exitAfterStop)
                {
                    _finalClose = true;
                    Close();
                }
            }
        }
    }

    /// <summary>
    /// [今すぐ中断…]。停止処理の途中にだけ、[停止…] とは別の場所に出る。もう一度確認し、既定のボタンは [完了を待つ]。
    /// </summary>
    private async void btnAbort_Click(object? sender, EventArgs e)
    {
        if (!_view.Stopping || Environment.TickCount64 < _abortAllowedAt)
        {
            _log.Debug("[今すぐ中断…] が押されましたが、受け付けませんでした (停止処理中でない、または停止の操作の直後)。");
            return;
        }

        _log.Debug("利用者の操作: [今すぐ中断…]");
        var downloading = CurrentStatus()?.Counts.Downloading ?? 0;
        var wait = new TaskDialogButton("完了を待つ");
        var abort = new TaskDialogButton("今すぐ中断する");
        var choice = UiLog.Ask(this, new TaskDialogPage
        {
            Caption = "SftpWatcher",
            Heading = "転送中の画像を待たずに、今すぐ止めますか?",
            Text = (downloading > 0 ? $"いま {downloading:N0} 件の画像を転送しています。\r\n" : string.Empty)
                   + "中断すると、転送の途中だった画像は保存されません (完成扱いにはしません)。\r\n"
                   + "次に開始したときに、その画像を先頭から取り直します。",
            Icon = TaskDialogIcon.Warning,
            Buttons = { wait, abort },
            DefaultButton = wait,
            AllowCancel = true,
        }, _log, "今すぐ中断の確認");
        if (choice != abort || _controller is not { } controller)
        {
            _log.Info($"今すぐ中断の確認で、転送の完了を待つことにしました ({UiLog.Chosen(choice)})。");
            return;
        }

        _log.Info($"利用者の操作で、今すぐ中断します (転送の途中の画像 {downloading:N0} 件は保存せず、次に開始したときに取り直します)。");
        btnAbort.Enabled = false;
        try
        {
            await controller.StopAsync(force: true);
        }
        finally
        {
            if (!IsDisposed)
            {
                btnAbort.Enabled = true;
                UpdateStatus();
            }
        }
    }

    private void MainForm_FormClosing(object? sender, FormClosingEventArgs e)
    {
        // Windows の終了・タスク マネージャーからの終了では、確認を出さずに速やかに応じる。
        // ここ (終了の照会) ではまだ監視を止めない: ほかのアプリが Windows の終了を取り消したら、監視を続けるため。
        // 実際に終わるときの後始末は MainForm_FormClosed で行う。
        if (_finalClose || e.CloseReason is CloseReason.WindowsShutDown or CloseReason.TaskManagerClosing or CloseReason.ApplicationExitCall)
        {
            return;
        }

        if (_busy)
        {
            // 鍵の確認や接続の準備の途中。操作を打ち切り、それが片付いてから閉じる
            // (閉じた後の画面に、遅れて結果が届くことがないように)。
            e.Cancel = true;
            _closeWhenIdle = true;
            _lifetime.Cancel();
            return;
        }

        if (!IsWatching)
        {
            return;
        }

        // 監視中の ×・Alt+F4。閉じるのは、止め終わってから (止めている間、画面が固まらないよう、いったん取り消す)。
        e.Cancel = true;
        if (_stopRequested)
        {
            // 停止処理の途中で × が押された。停止が終わったら終了する (急ぐときは [今すぐ中断…])。
            _log.Info("停止処理の途中で、窓の × が押されました。止まったらアプリを終了します。");
            _exitAfterStop = true;
            UpdateStatus();
            return;
        }

        if (_demo && _demoStatus is null)
        {
            return;
        }

        _log.Debug($"監視中に、窓を閉じる操作がありました ({e.CloseReason})。");
        var confirmation = StatusPresenter.BuildStopConfirmation(CurrentStatus(), _context, exit: true);
        var keep = new TaskDialogButton("監視を続ける");
        var exit = new TaskDialogButton(confirmation.StopButton);
        var choice = UiLog.Ask(this, new TaskDialogPage
        {
            Caption = "SftpWatcher",
            Heading = confirmation.Heading,
            Text = confirmation.Text,
            Footnote = new TaskDialogFootnote(confirmation.Footnote),
            Icon = TaskDialogIcon.Warning,
            Buttons = { keep, exit },
            DefaultButton = keep,
            AllowCancel = true,
            SizeToContent = true,
        }, _log, "終了の確認");
        if (choice == exit)
        {
            _exitAfterStop = true;
            _ = StopWatchingAsync();
        }
        else
        {
            _log.Info($"終了の確認で、監視を続けることにしました ({UiLog.Chosen(choice)})。");
        }
    }

    private void MainForm_FormClosed(object? sender, FormClosedEventArgs e)
    {
        _closing = true;
        _sleepGuard.Release();
        timer.Stop();
        _lifetime.Cancel();
        SaveWindow();
        if (_controller is { } current)
        {
            // 最後の時刻を記録に入れる。監視中のまま終わるとき (Windows の終了など) は、状態を「監視中」のまま残す
            // (次に起動したときに、利用者の停止ではなく中断だったと分かるように)。
            RecordTimes(current.GetStatus());
        }

        if (_controller is { } controller && !IsFinished(controller.State))
        {
            // Windows の終了など、確認なしで終わるとき。転送を打ち切って、速やかに終える (待つのは最長 2 秒)。
            // 打ち切った画像は完成扱いにしていないので、次に開始したときに取り直す。
            _log.Warn("監視中にアプリが終了しました (Windows の終了など)。転送の途中だった画像は、次に開始したときに取り直します。");
            try
            {
                controller.StopAsync(force: true).Wait(TimeSpan.FromSeconds(2));
            }
            catch (AggregateException)
            {
            }
        }

        // 記録を書き終えるのを、少しだけ待つ (書き込みは裏のスレッドで進んでいる)。書けていなければ、もう 1 回だけ試す。
        _records.Flush(TimeSpan.FromSeconds(2));
        if (!_records.IsPersisted && !_demo)
        {
            _records.RetryWrite();
            _records.Flush(TimeSpan.FromSeconds(2));
            if (!_records.IsPersisted)
            {
                var problem = _records.WriteProblem ?? "時間内に書き終わりませんでした";
                _log.Error($"前回の Run の記録を保存できないまま終了します ({problem})。次に起動したときに出る「前回の Run」は、古いものかもしれません。記録の場所: {_records.Path}");
                if (e.CloseReason == CloseReason.UserClosing)
                {
                    // 利用者が自分で閉じたときだけ、画面でも知らせる (Windows の終了などでは、引き止めない)。
                    MessageBox.Show(
                        $"前回の Run の記録を保存できませんでした。\r\n\r\n{problem}\r\n\r\n次に起動したときに出る「前回の Run」は、古いものかもしれません。"
                        + "再開するときは、取得元と保存先を確かめてください。\r\n\r\n記録の場所: " + _records.Path,
                        "SftpWatcher",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Warning);
                }
            }
        }

        _heartbeat?.Dispose();
        _fileLog.Dispose();
        _overlay.Dispose();
    }

    // ---------------------------------------------------------------- 前回の Run の記録

    /// <summary>最後の正常走査と新着保存の時刻を、記録へ入れる (値が変わっていたときだけ、裏で書かれる)。</summary>
    private void RecordTimes(WatcherStatus status)
    {
        if (_runId is { } runId)
        {
            _records.UpdateTimes(runId, status.LastSuccessfulScanUtc, status.LastNewArrivalSavedUtc);
        }
    }

    /// <summary>この Run がどう終わったかを記録する (1 回だけ)。</summary>
    private void RecordEnd(RunEndState state, string? detail)
    {
        if (_runId is { } runId && !_endRecorded)
        {
            _endRecorded = true;
            _records.EndRun(runId, state, DateTime.UtcNow, detail);
        }
    }

    /// <summary>
    /// 監視の進み具合を記録へ入れる。書くのは、最初の正常走査のとき、失敗で止まったとき、そのほかは最長 30 秒おき。
    /// </summary>
    private void RecordProgress(WatcherStatus? status)
    {
        if (_demo || status is null || _runId is null)
        {
            return;
        }

        // 監視が保存先を準備して確かめた保存先 ID を、この Run の記録に入れる (次に再開するときに照合する)。
        if (!_destinationIdRecorded && _controller?.DestinationId is { } destinationId)
        {
            _destinationIdRecorded = true;
            _records.SetDestinationId(_runId, destinationId);
        }

        var now = Environment.TickCount64;
        if (status.State == WatcherState.Error && !_endRecorded)
        {
            RecordTimes(status);
            RecordEnd(RunEndState.Failed, status.Detail);
        }
        else if (status.LastSuccessfulScanUtc is not null && !_firstScanRecorded)
        {
            _firstScanRecorded = true;
            RecordTimes(status);
            _nextRecordAt = now + RecordIntervalMs;
        }
        else if (now >= _nextRecordAt && !IsFinished(status.State))
        {
            RecordTimes(status);
            _nextRecordAt = now + RecordIntervalMs;
        }

        // 書けなかったら、ログにも残す (小窓には、書けない間ずっと出す)。
        var problem = _records.WriteProblem;
        if (problem != _recordProblemLogged)
        {
            var hadProblem = _recordProblemLogged is not null;
            _recordProblemLogged = problem;
            if (problem is not null)
            {
                _log.Warn($"前回の Run の記録を保存できません ({problem})。監視は続けます。記録の場所: {_records.Path}");
            }
            else if (hadProblem)
            {
                _log.Info($"前回の Run の記録を、また保存できるようになりました ({_records.Path})。");
            }
        }
    }

    /// <summary>
    /// 書けなかった記録を、間を置いて書き直してみる (原因が一時的なものなら、次の機会を待たずに解消する)。
    /// </summary>
    /// <remarks>
    /// 監視中は、時刻の更新のたびに書き直されるが、止めた後は次の書き込みが来ない。ここで試さないと、
    /// 「利用者が停止」の記録が終了のときまで書けないまま残り、その前に電源が落ちると、次の起動で「中断」と出る。
    /// </remarks>
    private void RetryRecordWrite()
    {
        if (_demo || _records.WriteProblem is null)
        {
            return;
        }

        var now = Environment.TickCount64;
        if (now >= _nextRecordRetryAt)
        {
            _nextRecordRetryAt = now + RecordRetryIntervalMs;
            _records.RetryWrite();
        }
    }

    // ---------------------------------------------------------------- 保存先と最新画像

    private async void btnOpenFolder_Click(object? sender, EventArgs e) => await OpenDestinationAsync();

    /// <summary>
    /// [保存先を開く]: 表示している保存先 (監視中は実際に使っているもの、止まっているときは設定か前回の Run のもの) そのものを開く。
    /// </summary>
    /// <remarks>
    /// そのフォルダが無いときに、黙って上のフォルダを開くことはしない。上のフォルダには別の Run の画像が入っていることがあり、
    /// 開いたものを「この Run の保存先」だと思って、別の Run の画像を解析に渡してしまうため。無いことを知らせ、
    /// 上のフォルダを開くのは、場所を見せたうえで利用者が選んだときだけにする。
    /// フォルダがあるかどうかは、画面のスレッドでは調べない (ネットワークの保存先だと、応答に時間がかかることがある)。
    /// </remarks>
    internal async Task OpenDestinationAsync()
    {
        var directory = _context.LocalDirectory;
        _log.Debug($"利用者の操作: [保存先を開く] ({(directory.Length == 0 ? "保存先が未設定" : directory)})");
        if (directory.Length == 0)
        {
            ShowInputProblem("保存先のフォルダが、まだ設定されていません。[設定] の「取得元と保存先」で指定してください。");
            return;
        }

        if (_openingFolder)
        {
            return;
        }

        _openingFolder = true;
        try
        {
            var (exists, parent) = await Task.Run(() =>
            {
                if (Directory.Exists(directory))
                {
                    return (true, (string?)null);
                }

                // 上のフォルダ (在るもののうち、いちばん近いもの)。
                var up = Path.GetDirectoryName(directory);
                while (up is { Length: > 0 } && !Directory.Exists(up))
                {
                    up = Path.GetDirectoryName(up);
                }

                return (false, string.IsNullOrEmpty(up) ? null : up);
            });
            if (IsDisposed || _closing)
            {
                return;
            }

            if (exists)
            {
                OpenFolder(directory);
            }
            else
            {
                _log.Info($"[保存先を開く]: 保存先のフォルダ {directory} がありません (在る上のフォルダ: {parent ?? "なし"})。");
                if (AskOpenParent(directory, parent) && parent is not null)
                {
                    _log.Info($"利用者の選択で、上のフォルダ {parent} を開きました。");
                    OpenFolder(parent);
                }
            }
        }
        finally
        {
            _openingFolder = false;
        }
    }

    private bool _openingFolder;

    /// <summary>フォルダをエクスプローラーで開く (試験では、開いたフォルダを控えるだけのものに差し替える)。</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal Action<string> OpenFolder { get; set; } =
        directory => Process.Start(new ProcessStartInfo { FileName = "explorer.exe", ArgumentList = { directory }, UseShellExecute = false });

    /// <summary>
    /// 保存先のフォルダが無いことを知らせ、上のフォルダを開くかを尋ねる (引数: 保存先、在る上のフォルダ。無ければ null)。
    /// </summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal Func<string, string?, bool> AskOpenParent { get; set; }

    private bool AskOpenParentDialog(string directory, string? parent)
    {
        var page = new TaskDialogPage
        {
            Caption = "SftpWatcher",
            Heading = "保存先のフォルダは、ありません",
            Text = $"{directory}\r\n\r\n"
                   + "まだ監視を始めていないなら、最初に監視を始めたときに作られます。\r\n"
                   + "前に取得した画像があるはずなら、ドライブが外れていないか、共有フォルダにつながっているかを確かめてください。",
            Icon = TaskDialogIcon.Information,
            AllowCancel = true,
            SizeToContent = true,
        };
        TaskDialogButton? open = null;
        if (parent is not null)
        {
            // 上のフォルダを開くのは、場所を見せたうえで、利用者が選んだときだけ。
            page.Text += $"\r\n\r\n上のフォルダ: {parent}\r\n(上のフォルダには、別の取得元の画像が入っていることがあります。取り違えないでください。)";
            open = new TaskDialogButton("上のフォルダを開く");
            page.Buttons.Add(open);
        }

        page.Buttons.Add(TaskDialogButton.Close);
        page.DefaultButton = TaskDialogButton.Close;
        return UiLog.Ask(this, page, _log, "保存先のフォルダが無いとき") == open && open is not null;
    }

    private async void btnOpenLatest_Click(object? sender, EventArgs e) => await OpenLatestImageAsync();

    /// <summary>[最新画像を開く] の本体 (試験からも呼ぶ)。</summary>
    internal async Task OpenLatestImageAsync()
    {
        // 完成名で確定したファイルだけが「最新」になる。途中のファイルは開かない。
        if (_controller is not { } controller || controller.GetStatus() is not { LatestPath: { } path, LatestName: { } name })
        {
            _log.Debug("利用者の操作: [最新画像を開く] (開ける最新の画像がありません)");
            return;
        }

        if (!File.Exists(path))
        {
            // 利用者が保存先から動かした・消した。保存先にある取得済みの中から選び直して、それを開く。
            // 選び直しは保存先のファイルを見るので、裏で行う (保存先が遅くても、画面を止めない)。
            if (_reselectingLatest)
            {
                return;
            }

            _reselectingLatest = true;
            string? next;
            try
            {
                next = await Task.Run(() => controller.ReselectLatestImage(name) is { } found && File.Exists(found) ? found : null);
            }
            finally
            {
                _reselectingLatest = false;
            }

            if (IsDisposed)
            {
                return;
            }

            if (next is null)
            {
                _log.Info($"最新画像 {name} が保存先に見つからず、ほかに開ける画像もありません。");
                return;
            }

            // サブフォルダの中の画像もあるので、ファイル名だけでなく場所ごと出す (どの Run の画像かが分かるように)。
            _log.Info($"最新画像 {name} が保存先に見つからないので、その次に新しい {next} を開きます。");
            path = next;
            UpdateStatus();
        }

        OpenLatest(path);
    }

    // [最新画像を開く] で、保存先に無かった最新画像の代わりを選び直している (押し直しで重ねない)。
    private bool _reselectingLatest;

    /// <summary>[最新画像を開く] で、アプリやエクスプローラーを起こす (試験では、起こすものを控えるだけのものに差し替える)。</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal Action<ProcessStartInfo> StartProcess { get; set; } = info => Process.Start(info)?.Dispose();

    private void OpenLatest(string path)
    {
        if (ViewerProblem() is { Length: > 0 } viewerProblem)
        {
            _log.Debug($"設定の「画像を開くアプリ」が見つかりません: {Settings.ViewerPath.Trim()}");
            MessageBox.Show(this, viewerProblem, "SftpWatcher", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        try
        {
            if (!string.IsNullOrWhiteSpace(Settings.ViewerPath) && File.Exists(Settings.ViewerPath))
            {
                _log.Debug($"利用者の操作: [最新画像を開く] {path} (設定のアプリ {Settings.ViewerPath} で)");
                StartProcess(new ProcessStartInfo { FileName = Settings.ViewerPath, ArgumentList = { path }, UseShellExecute = false });
                return;
            }

            if (!OpenableExtensions.Contains(Path.GetExtension(path)))
            {
                // 対象を「*」にしていると、実行ファイルやスクリプトも取得されうる。関連付けで開く (= 実行されうる) のは、
                // 画像・データとして知っている形式だけにし、それ以外はエクスプローラーで選択して見せるにとどめる。
                _log.Debug($"利用者の操作: [最新画像を開く] {path} (知らない形式なので、エクスプローラーで選択して見せる)");
                StartProcess(new ProcessStartInfo { FileName = "explorer.exe", Arguments = $"/select,\"{path}\"", UseShellExecute = false });
                return;
            }

            _log.Debug($"利用者の操作: [最新画像を開く] {path} (Windows の関連付けで)");
            StartProcess(new ProcessStartInfo { FileName = path, UseShellExecute = true });
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or FileNotFoundException)
        {
            // このファイルを開くアプリが関連付けられていない。代わりに、エクスプローラーでそのファイルを選択して見せる。
            StartProcess(new ProcessStartInfo { FileName = "explorer.exe", Arguments = $"/select,\"{path}\"", UseShellExecute = false });
            _log.Info($"{Path.GetFileName(path)} を開くアプリが決まっていないため、保存先を開きました。[設定] の「表示」で、画像を開くアプリを指定できます。");
        }
    }

    // 「最新画像を開く」で、Windows の関連付けに任せて開いてよい拡張子 (画像・数値データとして知っているもの)。
    // 最新画像を選ぶときに画像を先にする拡張子と、同じ一覧を使う (Core の LatestImageChoice)。
    private static readonly IReadOnlySet<string> OpenableExtensions = LatestImageChoice.ImageExtensions;

    // ---------------------------------------------------------------- 要確認の一覧と取り直し

    private void lnkAttention_LinkClicked(object? sender, LinkLabelLinkClickedEventArgs e)
    {
        var changed = _demo ? _demoChanged : _controller?.GetChangedAfterCompletion() ?? [];
        var content = StatusPresenter.BuildAttentionList(
            _controller?.GetAttentionList() ?? [],
            changed,
            _demo ? _demoStatus : _controller?.GetStatus(),
            CurrentOptions,
            IsWatching,
            _manualRefetch.Count);
        if (content is null)
        {
            _log.Debug("利用者の操作: 「要確認」 (要確認のファイルはありません)");
            MessageBox.Show(this, "要確認のファイルはありません。", "要確認", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        _log.Debug($"利用者の操作: 「要確認」 ({content.Heading}、取り直せるもの {content.RefetchNames.Count:N0} 件)");

        var page = new TaskDialogPage
        {
            Caption = "要確認",
            Heading = content.Heading,
            Text = content.Text,
            Expander = new TaskDialogExpander(content.List) { Expanded = true, CollapsedButtonText = "一覧を表示", ExpandedButtonText = "一覧を隠す" },
            Icon = TaskDialogIcon.Warning,
            SizeToContent = true,
        };

        // 自動の取り直しが働いていても、手動の「取り直す」は残す (待たずに、いますぐ取り直したいとき。自動ではやめたものにも使える)。
        TaskDialogButton? refetch = null;
        if (content.RefetchButton is { } label)
        {
            refetch = new TaskDialogButton(label);
            page.Buttons.Add(refetch);
        }

        // 入れ替えた画像があれば、その一覧への入口も置く。
        TaskDialogButton? corrections = null;
        if (_context.Corrections > 0)
        {
            corrections = new TaskDialogButton("訂正の一覧を開く");
            page.Buttons.Add(corrections);
        }

        page.Buttons.Add(TaskDialogButton.Close);
        page.DefaultButton = TaskDialogButton.Close;

        var chosen = UiLog.Ask(this, page, _log, "要確認の一覧");
        if (chosen == corrections && corrections is not null)
        {
            OpenCorrections();
            return;
        }

        if (chosen != refetch || refetch is null)
        {
            return;
        }

        // 取り直すのは、一覧に表示していたものだけ。件数と、古い版の扱いを示して、もう一度確かめる。
        var go = new TaskDialogButton($"{content.RefetchNames.Count} 件を取り直す");
        var cancel = new TaskDialogButton("やめる");
        var confirmed = UiLog.Ask(this, new TaskDialogPage
        {
            Caption = "要確認",
            Heading = $"{content.RefetchNames.Count} 件の画像を取り直しますか?",
            Text = content.RefetchConfirm,
            Icon = TaskDialogIcon.Warning,
            Buttons = { go, cancel },
            DefaultButton = cancel,
            AllowCancel = true,
            SizeToContent = true,
        }, _log, "一括の取り直しの確認");
        if (confirmed == go)
        {
            RequestRefetch(content.RefetchNames);
        }
        else
        {
            _log.Info($"一括の取り直しの確認で、取り直さないことにしました ({content.RefetchNames.Count:N0} 件。{UiLog.Chosen(confirmed)})。");
        }
    }

    /// <summary>
    /// 取り直しを指示する。指示したものは、結果が出るまで「確認中」として小窓に出す
    /// (置き換わるまで 30 秒以上かかる。その間、押したのに何も起きていないように見せない)。
    /// </summary>
    /// <returns>取り直しの対象になった件数。</returns>
    internal int RequestRefetch(IReadOnlyList<string> names)
    {
        var accepted = _controller?.RefetchChanged(names) ?? 0;
        _log.Info($"利用者の操作で、取り直しを指示しました: 対象 {names.Count:N0} 件のうち {accepted:N0} 件を受け付けました ({UiLog.Names(names)})。");
        if (accepted > 0)
        {
            foreach (var name in names)
            {
                _manualRefetch.Add(name);
            }

            _manualRefetchSinceUtc = DateTime.UtcNow;
            UpdateStatus();
        }

        return accepted;
    }

    /// <summary>指示した取り直しのうち、結果が出たものを「確認中」から外す (0.5 秒ごとに呼ばれる)。</summary>
    private void TrackManualRefetch(WatcherStatus? status)
    {
        if (_demo)
        {
            return;
        }

        while (_refetchFinished.TryDequeue(out var finished))
        {
            _manualRefetch.Remove(finished);
        }

        if (_manualRefetch.Count == 0)
        {
            _manualRefetchSinceUtc = null;
            return;
        }

        if (_controller is not { } controller || status is null || IsFinished(status.State)
            || DateTime.UtcNow - _manualRefetchSinceUtc > TimeSpan.FromMinutes(30))
        {
            // 監視が止まった (止まるときに、取り直しの途中のものは「取得後に変わったもの」へ戻る)。または、長すぎる (念のための打ち切り)。
            _manualRefetch.Clear();
            _manualRefetchSinceUtc = null;
            return;
        }

        // 置き換えずに「取得後に変わったもの」へ戻ったもの (サーバー側の方が小さいので保留、など) は、理由が一覧に出ている。
        foreach (var back in controller.GetChangedAfterCompletion())
        {
            _manualRefetch.Remove(back.Name);
        }

        if (_manualRefetch.Count == 0)
        {
            _manualRefetchSinceUtc = null;
        }
    }

    // ---------------------------------------------------------------- 訂正の一覧と、切り戻しの情報

    // 訂正の一覧 (保存先の .sftpwatcher\corrections.tsv) の件数。ファイルは、数秒おきに、画面のスレッドではないスレッドで読む。
    private int _corrections;
    private string _correctionsFor = string.Empty;
    private long _correctionsCheckedAt;
    private bool _correctionsReading;

    /// <summary>訂正の一覧の件数を、ときどき読み直す (保存先が変わったら、すぐ)。</summary>
    private void RefreshCorrections(string localDirectory)
    {
        if (_demo || _correctionsReading || localDirectory.Length == 0)
        {
            return;
        }

        var now = Environment.TickCount64;
        if (string.Equals(localDirectory, _correctionsFor, StringComparison.OrdinalIgnoreCase) && now - _correctionsCheckedAt < 5000)
        {
            return;
        }

        _correctionsReading = true;
        _correctionsCheckedAt = now;
        var ui = SynchronizationContext.Current;
        _ = Task.Run(() =>
        {
            var count = CorrectionList.Read(CorrectionList.PathFor(localDirectory)).Count;
            void Apply()
            {
                _corrections = count;
                _correctionsFor = localDirectory;
                _correctionsReading = false;
            }

            if (ui is not null)
            {
                ui.Post(_ => Apply(), null);
            }
            else
            {
                Apply();
            }
        });
    }

    private void btnCorrections_Click(object? sender, EventArgs e) => OpenCorrections();

    /// <summary>訂正の一覧を開く (無ければ、そのことを知らせる)。</summary>
    private void OpenCorrections()
    {
        var directory = _context.LocalDirectory;
        var corrections = directory.Length == 0 ? [] : CorrectionList.Read(CorrectionList.PathFor(directory));
        _log.Debug($"利用者の操作: [訂正の一覧を開く] ({corrections.Count:N0} 件、{(directory.Length == 0 ? "保存先が未設定" : CorrectionList.PathFor(directory))})");
        if (corrections.Count == 0)
        {
            MessageBox.Show(this, "入れ替えた画像は、ありません (訂正の一覧は空です)。", "訂正の一覧", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        using var dialog = new CorrectionsDialog(corrections, directory);
        dialog.ShowDialog(this);
    }

    // ---- まだ取得していない画像の名前 (切り戻しの情報に出す)。[詳細・ログ] を開いたとき・コピーを押したときにだけ読む。
    private NotFetchedSnapshot? _notFetched;

    /// <summary>試験用: まだ取得していない画像の名前を、監視から読んだ回数。</summary>
    internal int NotFetchedReads { get; private set; }

    private NotFetchedList? _demoNotFetched;

    /// <summary>開発用: 偽の状況で出す、まだ取得していない画像の名前。</summary>
    internal void ShowDemoNotFetched(NotFetchedList? list)
    {
        _demoNotFetched = list;
        _notFetched = null;
        if (IsHandleCreated)
        {
            UpdateStatus();
        }
    }

    /// <summary>
    /// まだ取得していない画像の名前を読む。保存先が固まっていると、取得の状態を読む処理が戻らないことがあるので、
    /// 画面のスレッドでは短い時間だけ待ち、戻らなければ「読めなかった」とする (画面を固めない)。
    /// </summary>
    private NotFetchedSnapshot? TakeNotFetched()
    {
        if (_demo)
        {
            return _demoNotFetched is { } demo ? new NotFetchedSnapshot(demo, DateTime.UtcNow) : null;
        }

        if (_controller is not { } controller)
        {
            return null;
        }

        NotFetchedReads++;
        var reading = Task.Run(() => controller.GetNotFetched(NotFetchedSnapshot.Shown));
        try
        {
            return new NotFetchedSnapshot(reading.Wait(TimeSpan.FromSeconds(1)) ? reading.Result : null, DateTime.UtcNow);
        }
        catch (AggregateException ex)
        {
            _log.Warn("まだ取得していない画像の名前を、読めませんでした: " + ex.InnerException?.Message);
            return new NotFetchedSnapshot(null, DateTime.UtcNow);
        }
    }

    /// <summary>[詳細・ログ] を開いている間は、開いたときに 1 回だけ読む。閉じたら捨てる (開き直すと、読み直す)。</summary>
    private void TrackNotFetched()
    {
        if (_compact || !_detailsOpen || !ReferenceEquals(_notFetchedFor, _controller))
        {
            // 閉じた・別の監視を始めた。前の一覧は捨てる。
            _notFetched = null;
            _notFetchedFor = _controller;
        }

        if (!_compact && _detailsOpen && _notFetched is null)
        {
            _notFetched = TakeNotFetched();
        }
    }

    private WatcherController? _notFetchedFor;

    /// <summary>[WinSCP に戻すための情報をコピー] で写す文 (名前の一覧は、押した時点で読み直す)。</summary>
    internal string HandoverText()
    {
        var fresh = TakeNotFetched();
        if (_detailsOpen && !_compact)
        {
            _notFetched = fresh;
        }

        return StatusPresenter.Handover(CurrentStatus(), _context with { NotFetched = fresh }, DateTime.UtcNow);
    }

    private void btnCopyHandover_Click(object? sender, EventArgs e)
    {
        try
        {
            Clipboard.SetText(HandoverText());
            _log.Info("WinSCP に戻すための情報を、クリップボードへ写しました。");
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            _log.Warn("クリップボードへ写せませんでした (ほかのアプリが使っています)。もう一度押してください。");
        }
    }

    // ---------------------------------------------------------------- ログをまとめる

    /// <summary>[ログをまとめる] で作った zip を置くフォルダ (ふだんはデスクトップ。試験で差し替える)。</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal string BundleDirectory { get; set; } = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);

    /// <summary>作った zip を、エクスプローラーで、そのファイルを選んだ状態で開く (試験で差し替える)。</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal Action<string> RevealBundle { get; set; } = path =>
        Process.Start(new ProcessStartInfo { FileName = "explorer.exe", Arguments = $"/select,\"{path}\"", UseShellExecute = false });

    private async void btnBundleLogs_Click(object? sender, EventArgs e) => await CreateLogBundleAsync();

    private void btnManual_Click(object? sender, EventArgs e) => OpenManual();

    /// <summary>説明書を書き出すフォルダ (記録の置き場所。ふつうは <c>%LOCALAPPDATA%\SftpWatcher</c>)。</summary>
    internal string ManualDirectory => Path.GetDirectoryName(Path.GetFullPath(_logDirectory)) ?? Path.GetFullPath(_logDirectory);

    /// <summary>ファイルを関連付けられたアプリで開く方法 (試験で差し替える)。開けなければ理由を返す。</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal Func<string, Exception?> LaunchFile { get; set; } = BundledDocs.Launch;

    /// <summary>[説明書を開く]: 内蔵の説明書を書き出して開く。</summary>
    internal string? OpenManual() => BundledDocs.OpenManual(this, ManualDirectory, _log, LaunchFile);

    private void btnAbout_Click(object? sender, EventArgs e)
    {
        _log.Debug("利用者の操作: [このソフトについて]");
        using var about = new AboutDialog(() => OpenManual());
        about.ShowDialog(this);
    }

    /// <summary>
    /// ログと記録を 1 つの zip にまとめて <see cref="BundleDirectory"/> に置き、エクスプローラーで見せる。監視中でも、止まっていても使える。
    /// 重い読み書き (ログのファイル・保存先の記録) は裏のスレッドで行い、画面は固めない。作った zip のパスを返す (作れなければ null)。
    /// </summary>
    internal async Task<string?> CreateLogBundleAsync()
    {
        if (_bundling)
        {
            return null;
        }

        _bundling = true;
        btnBundleLogs.Enabled = false;
        try
        {
            var input = CollectBundleInput();
            var progress = new Progress<string>(text =>
            {
                if (!IsDisposed)
                {
                    lblBundle.Text = text;
                }
            });
            _log.Info($"ログをまとめています (置き場所: {input.OutputDirectory})。");
            var path = await Task.Run(() => LogBundle.Create(input, progress));
            var size = new FileInfo(path).Length;
            _log.Info($"ログをまとめました: {path} ({DiagnosticReport.Bytes(size)})。この zip を担当の方に送ってください。");
            if (!IsDisposed)
            {
                lblBundle.Text = $"作りました: {Path.GetFileName(path)}";
                toolTip.SetToolTip(lblBundle, $"{path}\r\nこの zip を担当の方に送ってください。版: {AppDiagnostics.Build.Short}");
            }

            try
            {
                RevealBundle(path);
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or FileNotFoundException)
            {
                _log.Warn($"エクスプローラーを開けませんでした ({ex.Message})。zip は {path} にあります。");
            }

            return path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or System.Security.SecurityException)
        {
            _log.Warn($"ログをまとめられませんでした: {ex.Message}");
            if (!IsDisposed)
            {
                lblBundle.Text = "まとめられませんでした (理由は上の記録に出しました)";
            }

            return null;
        }
        finally
        {
            _bundling = false;
            if (!IsDisposed)
            {
                btnBundleLogs.Enabled = true;
            }
        }
    }

    /// <summary>まとめる材料のうち、画面の側にあるもの (いまの状態・切り戻しの情報・画面の表示) を集める。</summary>
    private LogBundleInput CollectBundleInput()
    {
        var status = CurrentStatus();
        string? handover;
        try
        {
            handover = HandoverText();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            handover = $"(WinSCP に戻すための情報を作れませんでした: {ex.Message})";
        }

        return new LogBundleInput
        {
            LogDirectory = _logDirectory,
            SettingsPath = _store.Path,
            RecordPath = _records.Path,
            StatusJson = status is null ? null : DiagnosticReport.ToJson(status, indented: true),
            Handover = handover,
            ScreenText = $"見出し: {_view.Headline}\r\n\r\n{_view.Details}\r\n",
            LocalDirectory = _context.LocalDirectory,
            OutputDirectory = BundleDirectory,
            Detail = _detail,
            Notes = [$"画面の見出し: {_view.Headline}", $"監視: {(IsWatching ? "している" : "していない")}、直近の実行の番号 {(_diagnosticRun > 0 ? "r" + _diagnosticRun : "なし")}"],
        };
    }

    /// <summary>
    /// 取り直しで退避した古い版のフォルダ (保存先の <c>.sftpwatcher\replaced</c>) を開く。
    /// このアプリは古い版を自動では消さないので、不要になったら利用者がここを片付ける。
    /// </summary>
    private void btnOpenReplaced_Click(object? sender, EventArgs e)
    {
        if (_context.LocalDirectory.Length == 0)
        {
            return;
        }

        var folder = Path.Combine(_context.LocalDirectory, LocalFileStore.StateDirectoryName, "replaced");
        _log.Debug($"利用者の操作: [退避フォルダを開く] ({folder})");
        if (!Directory.Exists(folder))
        {
            MessageBox.Show(this, $"退避した古い版のフォルダは、まだありません。\r\n\r\n{folder}", "SftpWatcher", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        Process.Start(new ProcessStartInfo { FileName = "explorer.exe", ArgumentList = { folder }, UseShellExecute = false });
    }

    // ---------------------------------------------------------------- 状況とログの表示

    private void timer_Tick(object? sender, EventArgs e) => Tick();

    /// <summary>0.5 秒ごとの更新 (ログの取り込み、状況の表示、記録)。</summary>
    internal void Tick()
    {
        DrainLog();
        UpdateStatus();
    }

    /// <summary>試験用: いま動かしている監視と、組み立て済みの表示。</summary>
    internal WatcherController? Controller => _controller;

    internal StatusView View => _view;

    /// <summary>
    /// 開始のボタンの文言。続きから取得する相手 (この起動で監視していた Run、または前回の Run の記録) があれば「監視を再開」。
    /// </summary>
    internal string StartButtonText =>
        _controller is not null || _demoStatus is not null || _previous is not null ? "監視を再開" : "監視開始";

    internal StatusContext Context => _context;

    /// <summary>
    /// 取得の側が書いた行を、ログの欄へ足す。1 回に足すのは <see cref="MaxLogLinesPerTick"/> 行まで (残りは次の更新で)。
    /// 画面の更新が追いつかずに捨てた行があれば、その数を 1 行で示す (ログのファイルには、全部が残っている)。
    /// </summary>
    private void DrainLog()
    {
        if (_pendingLog.IsEmpty)
        {
            return;
        }

        var (entries, dropped) = _pendingLog.Take(MaxLogLinesPerTick);
        var builder = new System.Text.StringBuilder();
        if (dropped > 0)
        {
            var at = entries.Count > 0 ? entries[0].Time : DateTime.Now;
            builder.Append(new LogEntry(at, LogLevel.Info, DroppedLogLine(dropped))).Append("\r\n");
        }

        foreach (var entry in entries)
        {
            builder.Append(entry.ToString()).Append("\r\n");
            NoteLogEntry(entry);
        }

        AppendLogText(builder.ToString());
    }

    // 1 回の更新 (0.5 秒ごと) でログの欄へ足す行数の上限。
    internal const int MaxLogLinesPerTick = 500;

    /// <summary>画面の更新が追いつかずに、ログの欄へ出さなかった行の知らせ。</summary>
    internal static string DroppedLogLine(int dropped) =>
        $"画面の更新が追いつかなかったので、ログ {dropped:N0} 行をここには出していません。ログのファイルには全部残っています。";

    private void AppendLog(LogEntry entry) => AppendLogText(entry + "\r\n");

    /// <summary>
    /// ログの欄へ足す。[詳細・ログ] を閉じている間も、ここへ貯め続ける (開いたときに、それまでの記録が読める)。
    /// 一番下を見ているときは新しい行に付いていき、利用者が上へ戻して読んでいるときは、見えている位置を動かさない。
    /// 行が増えすぎたら古い方を捨てる (長時間運転で増え続けないように。ファイルのログには全部残っている)。
    /// </summary>
    /// <remarks>
    /// 以前は <see cref="TextBoxBase.AppendText"/> と <c>Lines</c> の入れ替えだけだった。欄が見えていない間に足した分は
    /// 末尾へ送られないので、[詳細・ログ] を開くと先頭 (古い記録) が見え、見えているときは、上へ戻して読んでいても末尾へ引き戻された。
    /// </remarks>
    internal void AppendLogText(string text) =>
        _logFollowing = TextBoxScroll.Append(txtLog, text, MaxLogLines, forceFollow: !LogShown);

    // [詳細・ログ] を開いているか (窓そのものが見えているかは問わない)。閉じている間に足した分は、開いたときに一番下を見せる。
    private bool LogShown => _detailsOpen && !_compact;

    // ログの欄が、一番下の新しい行に付いていく状態か (窓の大きさを変えたときに、一番下を保つため)。
    private bool _logFollowing = true;

    private void txtLog_Resize(object? sender, EventArgs e)
    {
        if (_logFollowing && LogShown)
        {
            TextBoxScroll.ScrollToEnd(txtLog);
        }
    }

    // 利用者がログの欄を動かした (ホイール・キー・スクロールバー)。一番下に付いていくかを、その場で覚え直す
    // (上へ戻して読んだ後に窓の大きさを変えても、読んでいる位置から動かさないため)。
    private void txtLog_UserScrolled(object? sender, EventArgs e)
    {
        if (LogShown && txtLog.Height > 0)
        {
            _logFollowing = TextBoxScroll.IsAtEnd(txtLog);
        }
    }

    /// <summary>試験用: ログの欄へ流れる行だけを受け取るログ (取得の側のスレッドが書く代わり。ログのファイルには書かない)。</summary>
    internal IWatcherLog UiLogForTest => _uiLog;

    /// <summary>試験用: ログの欄へまだ足していない行の数。</summary>
    internal int PendingLogCountForTest => _pendingLog.Count;

    /// <summary>ログの欄の、見えている最初の行と、一番下を見ているか (試験用)。</summary>
    internal (int First, bool AtEnd, int Lines) LogView => (TextBoxScroll.FirstVisibleLine(txtLog), TextBoxScroll.IsAtEnd(txtLog), TextBoxScroll.LineCount(txtLog));

    /// <summary>試験用: 利用者がログの欄を、指定の行まで戻して読んでいる状態にする。</summary>
    internal void ScrollLogForTest(int firstLine)
    {
        TextBoxScroll.ScrollToLine(txtLog, firstLine);
        _logFollowing = TextBoxScroll.IsAtEnd(txtLog);
    }

    /// <summary>いまの状況を読み、表示を作り直す。</summary>
    private void UpdateStatus()
    {
        if (IsDisposed)
        {
            return;
        }

        var status = CurrentStatus();
        RecordSpeed(status, Environment.TickCount64);
        RecordProgress(status);
        RetryRecordWrite();
        TrackLoginWait(status);
        TrackManualRefetch(status);
        CheckDestinationRejection();
        UpdateSleepGuard();
        TrackNotFetched();
        _context = BuildContext(status) with { Corrections = _corrections, NotFetched = _notFetched };
        RefreshCorrections(_context.LocalDirectory);
        _view = StatusPresenter.Build(status, _context, DateTime.UtcNow);
        LogViewChanges(_view);
        Render();
    }

    /// <summary>
    /// 受信の速さを、グラフの記録に足す。監視している間 (止まった・失敗で終わった、以外) だけ足し、それ以外のときは古い点を捨てるだけにする
    /// (止めている間に 0 を描くと、「監視しているが届いていない」と区別が付かないため。止めていた間は、線が途切れる)。
    /// </summary>
    internal void RecordSpeed(WatcherStatus? status, long nowMs)
    {
        if (status is not null && !IsFinished(status.State))
        {
            _speed.Add(nowMs, status.BytesPerSecond);
            _speedNow = status.BytesPerSecond;
        }
        else
        {
            _speed.Trim(nowMs);
            _speedNow = null;
        }
    }

    /// <summary>試験用: 受信の速さの記録。</summary>
    internal SpeedHistory Speed => _speed;

    /// <summary>受信の速さの数字の欄の文 (例「受信 1.2 MB/s」。監視していないときは「受信 -」)。</summary>
    internal string SpeedLine => _speedNow is { } speed ? "受信 " + SpeedScale.Format(speed) : "受信 -";

    // 受信の速さの欄の文。
    internal const string SpeedHelp = "受信の無い状態が続くと 0 になります。";
    internal const string SpeedEmptyText = "監視を始めると、ここに受信の速さを描きます。";

    // グラフの横軸の範囲 (直近 20 分・5 分・1 分)。窓の位置と同じ記録に覚え、次の起動でも使う。
    private SpeedRange _speedRange = SpeedRanges.Default;

    /// <summary>グラフの横軸の範囲の切り替えと、それぞれの範囲。</summary>
    private (RadioButton Button, SpeedRange Range)[] SpeedRangeButtons() =>
        [(rdoSpeed20, SpeedRange.TwentyMinutes), (rdoSpeed5, SpeedRange.FiveMinutes), (rdoSpeed1, SpeedRange.OneMinute)];

    /// <summary>試験用: 主窓のツールチップ。</summary>
    internal ToolTip ToolTipForTest => toolTip;

    /// <summary>いまグラフに描いている横軸の範囲 (試験用)。</summary>
    internal SpeedRange ShownSpeedRange => _speedRange;

    /// <summary>いまの、グラフと速さの欄のツールチップ (選んでいる範囲に合わせる)。</summary>
    internal string SpeedTip => SpeedRanges.GraphTip(_speedRange);

    /// <summary>グラフの横軸の範囲を切り替える (切り替えのボタンを押したのと同じ。記録は消さない)。</summary>
    internal void SelectSpeedRange(SpeedRange range)
    {
        var target = SpeedRangeButtons().First(pair => pair.Range == range).Button;
        if (target.Checked)
        {
            ShowSpeedRange(range);
        }
        else
        {
            target.Checked = true;
        }
    }

    private void SpeedRangeButton_CheckedChanged(object? sender, EventArgs e)
    {
        if (sender is RadioButton { Checked: true } button)
        {
            var range = SpeedRangeButtons().First(pair => pair.Button == button).Range;
            if (range != _speedRange)
            {
                ShowSpeedRange(range);
                SaveWindow();
            }
        }
        else
        {
            UpdateSpeedRangeColors();
        }
    }

    /// <summary>範囲をグラフ・切り替え・ツールチップに反映する。</summary>
    private void ShowSpeedRange(SpeedRange range)
    {
        _speedRange = range;
        speedGraph.Range = range;
        foreach (var (button, each) in SpeedRangeButtons())
        {
            button.Checked = each == range;
        }

        UpdateSpeedRangeColors();
        toolTip.SetToolTip(lblSpeed, SpeedTip);
        toolTip.SetToolTip(lblSpeedHelp, SpeedTip);
        toolTip.SetToolTip(speedGraph, SpeedTip);
    }

    /// <summary>選んでいる範囲のボタンだけ、選択の色 (地は強調の色、文字は強調の文字の色) にする。ハイ コントラストでも分かるよう、システムの色を使う。</summary>
    private void UpdateSpeedRangeColors()
    {
        foreach (var (button, _) in SpeedRangeButtons())
        {
            button.ForeColor = button.Checked ? SystemColors.HighlightText : SystemColors.ControlText;
        }
    }

    // 直近にログへ書いた小窓の見出しと知らせの行 (数字を伏せた形。件数や秒数が変わるだけでは書き直さない)。
    private string? _loggedHeadline;
    private string? _loggedNotice;

    /// <summary>
    /// 小窓の見出し (状態) が変わったら、前 → 後を残す (0.5 秒ごとの更新のたびには書かない。変わったときだけ)。
    /// 知らせの行の変化は、詳しいログにだけ残す。
    /// </summary>
    private void LogViewChanges(StatusView view)
    {
        if (_demo)
        {
            return;
        }

        // ふだんは画面のスレッドだけが呼ぶが、待ち合わせの続きが別のスレッドで動いても、同じ変化を 2 回書かないように。
        lock (_viewLogGate)
        {
            var headline = $"{view.Kind}|{WithoutNumbers(view.Headline)}";
            if (headline != _loggedHeadline)
            {
                var before = _loggedHeadline is null ? "(起動)" : _loggedHeadlineText;
                _loggedHeadline = headline;
                _loggedHeadlineText = $"{view.Mark} {view.Headline.Replace('　', ' ')}";
                _log.Info($"小窓の表示: {before} → {_loggedHeadlineText}");
            }

            var notice = WithoutNumbers(view.NoticeLine);
            if (notice != _loggedNotice)
            {
                _loggedNotice = notice;
                _log.Debug(view.NoticeLine.Length == 0
                    ? "小窓の知らせの行: (なし)"
                    : $"小窓の知らせの行{(view.NoticeWarning ? " (注意の色)" : string.Empty)}: {view.NoticeLine}{(view.MoreNotices > 0 ? $" (ほかの知らせ {view.MoreNotices} 件)" : string.Empty)}");
            }
        }

        static string WithoutNumbers(string text) => System.Text.RegularExpressions.Regex.Replace(text, @"[0-9][0-9,.:]*", "n");
    }

    private string _loggedHeadlineText = string.Empty;
    private readonly object _viewLogGate = new();

    /// <summary>小窓の表示を作る材料のうち、監視の状況に無いもの (対象・止まった理由・画面の側の知らせ) をまとめる。</summary>
    private StatusContext BuildContext(WatcherStatus? status)
    {
        var notices = new List<AppNotice>();
        if (!_store.CurrentIsSaved)
        {
            notices.Add(new AppNotice(StatusHelp.Join("設定をファイルに保存できていません。", "いまの設定は、アプリを終了するまでの間だけ有効です ([設定] で保存し直せます)。"), Warning: true));
        }

        // 前回の Run の記録を書けないことは、監視中も止まっているときも出し続ける
        // (気付かないまま終了すると、次に起動したときに、古い Run が「前回の Run」として出てしまう)。
        if (_records.WriteProblem is { } recordProblem && !_demo)
        {
            var last = _records.LastWrittenUtc is { } written
                ? $"最後に保存できたのは {StatusText.FormatClockTime(written.ToLocalTime(), DateTime.Now)} です"
                : "この起動では、まだ 1 度も保存できていません";
            notices.Add(new AppNotice(StatusHelp.Join($"前回の Run の記録を保存できません ({recordProblem.TrimEnd('。')})。", $"{last}。", "監視は続けられますが、次に起動したときに出る「前回の Run」が、古いものになります。"), Warning: true));
        }

        if (status is not null && !IsFinished(status.State) && !_demo)
        {
            if (_sleepNotice is { } slept)
            {
                notices.Insert(0, slept);
            }

            if (_hostKeyNotice is { } keyChanged)
            {
                notices.Add(keyChanged);
            }

            if (!Settings.PreventSleep)
            {
                notices.Add(new AppNotice(StatusHelp.SleepAllowed, Warning: false));
            }
        }

        if (_demo && _demoNotice is { } demoNotice)
        {
            notices.Insert(0, demoNotice);
        }

        if (status is not null && CurrentOptions is { } options)
        {
            if (IsFinished(status.State) && _activeSource is { } active && !_demo
                && !RunTarget.FromSettings(active).SameRunAs(RunTarget.FromSettings(Settings)))
            {
                notices.Insert(0, new AppNotice(StatusHelp.Join("保存してある設定が、この Run と違っています。", "[監視を再開] を押すと、どちらで始めるかを選べます。"), Warning: true));
            }

            // この起動で監視している (していた)。実際に使っている対象を見せる。
            return new StatusContext
            {
                Host = options.Connection.Host,
                Identity = options.Connection.Identity,
                RemoteDirectory = options.RemoteDirectory,
                LocalDirectory = options.LocalDirectory,
                Options = options,
                StartedUtc = _startedUtc,
                StoppedReason = _demo ? _demoStoppedReason : (_stopRequested ? "利用者が停止" : null),
                AppNotices = notices,
                ExitAfterStop = _exitAfterStop,
                LoginWaitSinceUtc = _loginWaitSinceUtc,
                ServerNotice = _demo ? _demoServerNotice : _prompter.LastNotice,
                ManualRefetchPending = _manualRefetch.Count,
                ManualRefetchSinceUtc = _manualRefetchSinceUtc,
                DestinationOwnedBy = (_controller?.DestinationRejection as DestinationOwnedByOtherException)?.OtherSource,
                DestinationUnknownReason = (_controller?.DestinationRejection as DestinationOriginUnknownException)?.Reason,
                DestinationNotSameReason = (_controller?.DestinationRejection as DestinationNotSameException)?.Reason,

                // 保存先に書けずに待っている (ドライブが外れた、など)。取得は止まっている。
                DestinationUnwritable = status.State == WatcherState.DestinationUnavailable
                    ? (string.IsNullOrWhiteSpace(status.Detail) ? "保存先に書けません" : status.Detail)
                    : null,

                // 通信が、警告の時間を超えて進んでいない段階 (見張りは表示と記録だけ。打ち切りはしない)。
                TransferStalled = status.Stalled is { } stalled
                    ? (StatusPresenter.PlainStage(stalled.Stage), stalled.SinceProgress)
                    : null,

                // 回線が遅いので、転送を合計 1 件に控えている (設定で最初から 1 件のときは出さない。応答待ちを延ばしただけのときも出さない)。
                SingleTransferOnly = status.TransferThrottleNote is not null && status.EffectiveTransferConcurrency == 1
                    && options.TransferConcurrency * Math.Max(1, options.TransferConnections) > 1,
            };
        }

        if (_previous is { } previous)
        {
            // この起動ではまだ監視していない。前回の Run を「前回」と明記して見せ、1 回の操作で再開できるようにする。
            var target = previous.Target;
            var differs = !target.SameRunAs(RunTarget.FromSettings(Settings));
            if (previous.State == RunEndState.Running)
            {
                var waited = previous.LoginWaitSinceUtc is { } loginSince
                    ? $"終わる前、{StatusText.FormatClockTime(loginSince.ToLocalTime(), DateTime.Now)} からは、ログインの入力待ちで、取得が止まっていました。"
                    : string.Empty;
                notices.Add(new AppNotice(StatusHelp.Join(StatusHelp.Interrupted.What, StatusHelp.Interrupted.Action, waited), Warning: true));
            }
            else if (previous.State == RunEndState.Failed)
            {
                notices.Add(new AppNotice(StatusHelp.Join($"前回の Run は、エラーで止まっています{(string.IsNullOrWhiteSpace(previous.EndDetail) ? string.Empty : $" ({previous.EndDetail!.TrimEnd('。')})")}。", "原因を確認してから [監視を再開] を押してください。"), Warning: true));
            }
            else
            {
                notices.Add(new AppNotice("[監視を再開] で、前回の続きから取得します (取得済みで、変わっていない画像は取り直しません)。", Warning: false));
            }

            if (differs)
            {
                notices.Insert(0, new AppNotice(StatusHelp.Join("保存してある設定が、前回の Run と違っています。", "[監視を再開] を押すと、どちらで始めるかを選べます。"), Warning: true));
            }

            return new StatusContext
            {
                Host = target.Host,
                Identity = target.Identity,
                RemoteDirectory = target.RemoteDirectory,
                LocalDirectory = target.LocalDirectory,
                IsPrevious = true,
                StartedUtc = previous.StartedUtc,
                StoppedReason = "前回は" + PreviousEnding(previous),
                PreviousScanUtc = previous.LastScanUtc,
                PreviousSaveUtc = previous.LastNewSaveUtc,
                AppNotices = notices,
            };
        }

        if (_recordLoaded.Kind == RunRecordLoadKind.Broken && !_unreadableRecordConfirmed && !_demo)
        {
            notices.Add(new AppNotice("前回の Run の記録を読めませんでした。取得元と保存先を確かめてから、監視を始めてください。", Warning: true));
        }

        // まだ監視していない。設定から決まる対象を見せる。
        var settings = Settings;
        var missing = new List<SettingsProblem>();
        missing.AddRange(SettingsRules.ValidateForConnection(settings));
        missing.AddRange(SettingsRules.ValidateForWatch(settings));
        if (missing.Count > 0)
        {
            var names = missing.Select(p => p.Field switch
            {
                SettingsField.Host => "サーバー",
                SettingsField.UserName => "ユーザー名",
                SettingsField.RemotePath => "サーバー側のフォルダ",
                SettingsField.LocalDirectory => "保存先",
                _ => "設定",
            });
            notices.Insert(0, new AppNotice($"設定が済んでいません。[設定] を開いて入力してください: {string.Join("、", names)}", Warning: true));
        }

        return new StatusContext
        {
            Host = settings.Host.Trim(),
            Identity = $"{settings.UserName.Trim()}@{settings.Host.Trim()}:{settings.Port}",
            RemoteDirectory = settings.RemotePath.Trim(),
            LocalDirectory = SettingsRules.ResolveLocalDirectory(settings),
            StoppedReason = _demo ? _demoStoppedReason : (missing.Count > 0 ? "設定が済んでいません" : null),
            AppNotices = notices,
        };
    }

    /// <summary>組み立て済みの表示 (<see cref="_view"/>) を、画面の部品へ写す。長いパスや名前は、いまの幅に合わせて省略する。</summary>
    private void Render()
    {
        if (IsDisposed || !IsHandleCreated)
        {
            return;
        }

        var view = _view;
        var context = _context;
        var color = view.Kind switch
        {
            StatusKind.Watching => Color.ForestGreen,
            StatusKind.Waiting => Color.DarkGoldenrod,
            StatusKind.Attention => Color.Firebrick,
            _ => SystemColors.ControlText,
        };
        var run = view.RunName.Length > 0 ? $"　{StatusText.EllipsizeMiddle(view.RunName, 18)}" : string.Empty;
        var source = context.RemoteDirectory.Length == 0 ? "(未設定)" : $"{context.Host}:{context.RemoteDirectory}";
        var dest = context.LocalDirectory.Length == 0 ? "(未設定)" : context.LocalDirectory;

        // 窓のタイトルにも状態を入れる (最小化していても、タスクバーで状態と Run が読める)。
        // タスクバーのボタンには、状態の印も重ねる (使えない環境では、何も起きない)。
        SetText(this, view.Title);
        _overlay.Show(this, view.Kind, $"{view.Mark} {view.Headline}");

        // ---- ボタン (どちらの表示でも、状態に合わせておく)
        btnStart.Visible = !view.Running;
        btnStart.Enabled = !_busy && !_closing;
        SetText(btnStart, StartButtonText);
        btnStop.Visible = view.Running && !view.Stopping;
        btnAbort.Visible = view.Stopping;

        // ログインの入力待ちのときだけ、[入力して再開] を出す (どちらの表示でも、知らせの行の右。知らせの文が、このボタンを押すように言っている)。
        // 押した直後は、もう一度押せないようにする。
        btnLogin.Visible = view.NeedsLogin;
        btnCLogin.Visible = view.NeedsLogin;
        btnLogin.Enabled = btnCLogin.Enabled = !_closing && _resumeRequestedAt == 0;

        // [停止…] は右端に、ほかのボタンとは離して置く。出ている間は、ボタンの列がその下に潜り込まないよう、列の幅を詰める。
        flowButtons.Width = (btnStop.Visible ? btnStop.Left - Px(4) : pnlNormal.ClientSize.Width - Px(8)) - flowButtons.Left;
        btnSettings.Enabled = !_busy;
        btnOpenLatest.Enabled = CurrentStatus()?.LatestPath is not null;

        if (_compact)
        {
            // 最小表示: 状態は一言だけにして、Run の名前が切れないようにする (理由は下の 1 行に出す)。
            // 同じ番号の Run を取り違えないよう、パスの中に課題番号らしい名前があれば添える (無ければ、何も添えない)。
            // 幅が足りないときに切れるのは、こちら。
            // 課題番号は、全部が入るときだけ出す (途中で切れた番号は、区別に使えない)。Run の番号が先。
            // 入らないときは、課題番号を出さない。(取得元のフォルダの名前は「Run」と札を付けずに出す。標準の取得元は実験のフォルダで、Run のフォルダはその中にできるため。)
            var word = view.Headline.Split('　')[0];
            var first = $"{view.Mark} {word}{run}";
            var candidates = view.ProposalName.Length > 0
                ? new[] { $"{first} ({view.ProposalName})", $"{view.Mark} {word}　{StatusText.EllipsizeMiddle(view.RunName, 18)} ({view.ProposalName})", first }
                : [first];
            bool Fits(string text) => TextRenderer.MeasureText(text, lblCState.Font, Size.Empty, TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Width + Px(6) <= lblCState.Width;
            SetText(lblCState, candidates.FirstOrDefault(Fits) ?? first);
            lblCState.ForeColor = color;
            SetText(lblCScan, view.ScanClock);
            SetText(lblCSave, view.SaveClock);
            SetText(lblCLatest, view.LatestNote is not null
                ? "最新 " + view.Latest
                : Fit(lblCLatest, "最新 " + view.Latest, units => "最新 " + StatusText.ShortenFileName(view.Latest, units - 5)));
            SetTip(lblCLatest, view.LatestNote ?? view.Latest);
            SetText(lblCCounts, view.Counts);
            SetText(lnkCAttention, view.Attention);
            lnkCAttention.LinkColor = view.AttentionCount > 0 ? Color.Firebrick : SystemColors.GrayText;
            lnkCAttention.Left = lblCCounts.Right + Px(8);
            // 知らせの行の右には、ふだんは [詳しく] を、ログインの入力待ちのときは [入力して再開] を置く。
            lnkCMore.Visible = !view.NeedsLogin;
            lblCNotice.Width = Math.Max(Px(40), (view.NeedsLogin ? btnCLogin.Left : lnkCMore.Left) - Px(4) - lblCNotice.Left);
            SetText(lblCNotice, view.NoticeLine);
            lblCNotice.ForeColor = view.NoticeWarning ? Color.Firebrick : SystemColors.ControlText;
            SetTip(lblCNotice, view.NoticeLine);
            SetTip(lblCState, $"{view.Mark} {view.Headline}\r\n取得元: {source}\r\n保存先: {dest}");

            // 知らせが出た・消えたら、その 1 行ぶん窓の高さを変える。
            var notice = view.NoticeLine.Length > 0;
            if (notice != _compactNotice)
            {
                _compactNotice = notice;
                ApplyLayout();
            }

            return;
        }

        // ---- 通常表示
        // 状態の一言 → Run の名前 → 補足の順に並べる (幅が足りないときに切れるのが、Run の名前ではなく補足になるように)。
        var words = view.Headline.Split('　', 2);
        SetText(lblState, $"{view.Mark} {words[0]}{run}{(words.Length > 1 ? "　" + words[1] : string.Empty)}");
        lblState.ForeColor = color;
        lblState.Width = Math.Max(Px(60), (btnAbort.Visible ? btnAbort.Left : btnCompact.Left) - lblState.Left - Px(6));
        SetTip(lblState, lblState.Text);

        SetText(lblSourceCaption, view.SourceCaption);
        SetText(lblDestCaption, view.DestCaption);
        var left = Math.Max(lblSourceCaption.Right, lblDestCaption.Right) + Px(8);
        var right = pnlNormal.ClientSize.Width - Px(10);
        lblSource.SetBounds(left, lblSource.Top, Math.Max(Px(40), right - left), lblSource.Height);
        lblDest.SetBounds(left, lblDest.Top, Math.Max(Px(40), right - left), lblDest.Height);
        SetText(lblSource, Fit(lblSource, source, units => StatusText.ShortenRemote(context.Host, context.RemoteDirectory, units)));
        SetTip(lblSource, source);
        SetText(lblDest, Fit(lblDest, dest, units => StatusText.ShortenLocal(dest, units)));
        SetTip(lblDest, dest);

        SetText(lblScan, view.ScanClock);
        SetText(lblSave, view.SaveClock);

        // 最新画像・件数・要確認は 1 行に並べる。件数と要確認を右に寄せ、残りの幅を画像の名前に使う。
        SetText(lblCounts, view.Counts);
        SetText(lnkAttention, view.Attention);
        lnkAttention.LinkColor = view.AttentionCount > 0 ? Color.Firebrick : SystemColors.GrayText;
        lnkAttention.Left = right - lnkAttention.Width;
        lblCounts.Left = lnkAttention.Left - Px(10) - lblCounts.Width;
        lblLatest.Left = lblLatestCaption.Right + Px(8);
        lblLatest.Width = Math.Max(Px(40), lblCounts.Left - Px(8) - lblLatest.Left);
        // 最新の画像を開けないとき (取り直しの途中) は、名前の代わりに理由を出す (無効なボタンにはツールチップが出ないので、ここで伝える)。
        SetText(lblLatest, view.LatestNote is not null ? view.Latest : Fit(lblLatest, view.Latest, units => StatusText.ShortenFileName(view.Latest, units)));
        SetTip(lblLatest, view.LatestNote ?? view.Latest);

        // 知らせの行の右には、ふだんは「ほか n 件」を、ログインの入力待ちのときは [入力して再開] を置く (ほかの知らせは [詳細・ログ] で読める)。
        // 知らせが無く、順調に取得できているときは、「置いておいて大丈夫」と分かる一言を、控えめな色で出す。
        var noticeText = view.NoticeLine.Length > 0 ? view.NoticeLine : view.CalmLine;
        lblNotice.Width = Math.Max(Px(60), (view.NeedsLogin ? btnLogin.Left : lnkMoreNotices.Left) - Px(4) - lblNotice.Left);
        SetText(lblNotice, noticeText);
        lblNotice.ForeColor = view.NoticeLine.Length == 0 ? SystemColors.GrayText : view.NoticeWarning ? Color.Firebrick : SystemColors.ControlText;
        SetTip(lblNotice, noticeText);
        lnkMoreNotices.Visible = view.MoreNotices > 0 && !view.NeedsLogin;
        SetText(lnkMoreNotices, $"ほかの知らせ {view.MoreNotices} 件");

        // 受信の速さ: いまの数字と、その右に短い説明。数字の桁が変わるたびに説明が左右に動かないよう、数字の欄の幅は
        // ふだんの桁数の幅を下限にする。グラフは時間とともに左へ流れるので、毎回描き直す。
        SetText(lblSpeed, SpeedLine);
        var speedWidth = Math.Max(TextRenderer.MeasureText(lblSpeed.Text, lblSpeed.Font).Width, TextRenderer.MeasureText("受信 88.8 MB/s", lblSpeed.Font).Width);
        // 範囲の切り替えは、グラフの右上 (この行の右端) に置く。説明は、切り替えの手前までの幅にする。
        pnlSpeedRange.Left = right - pnlSpeedRange.Width;
        lblSpeed.Width = Math.Min(speedWidth, pnlSpeedRange.Left - lblSpeed.Left - Px(48));
        lblSpeedHelp.SetBounds(lblSpeed.Right + Px(8), lblSpeedHelp.Top, Math.Max(Px(40), pnlSpeedRange.Left - Px(8) - lblSpeed.Right - Px(8)), lblSpeedHelp.Height);
        speedGraph.Invalidate();

        // 退避した古い版があるときだけ、その件数と [退避フォルダを開く] を出す。
        var replaced = CurrentStatus() is { ReplacedFiles: > 0 } current
            ? $"退避した古い版: {current.ReplacedFiles:N0} 件・{StatusText.FormatBytes(current.ReplacedBytes)} (自動では消しません)"
            : null;
        btnOpenReplaced.Enabled = replaced is not null;
        btnCorrections.Enabled = context.Corrections > 0;
        SetTip(lblReplaced, replaced ?? string.Empty);

        // 窓の幅が狭いと、右の件数の欄はほとんど見えない。ボタンのツールチップにも、件数を出す。
        SetTip(btnOpenReplaced, replaced is null ? OpenReplacedTip : $"{OpenReplacedTip}\r\n{replaced}");
        SetText(lblReplaced, replaced ?? string.Empty);

        if (_detailsOpen && !(txtDetails.Focused && txtDetails.SelectionLength > 0))
        {
            // 選択している最中 (コピーしようとしている) は、書き換えない。書き換えても、利用者が送った位置は保つ
            // (以前は書き換えのたびに先頭へ戻り、下の方を読めなかった)。
            TextBoxScroll.SetTextKeepingScroll(txtDetails, view.Details.Replace("\r\n", "\n").Replace("\n", "\r\n"));
        }
    }

    /// <summary>
    /// ラベルの幅に収まるように、長い文字列を省略する。そのまま収まるなら省略しない。
    /// </summary>
    /// <param name="label">表示するラベル (いまの幅と書体で測る)。</param>
    /// <param name="full">省略しない全文。</param>
    /// <param name="shorten">見た目の幅 (半角 1・全角 2) の上限を受け取り、省略した文字列を返す。</param>
    private string Fit(Control label, string full, Func<int, string> shorten)
    {
        // 0.5 秒ごとに呼ばれる。中身と幅が前と同じなら、測り直さない。
        var key = (full, label.Width, label.Font);
        if (_fitted.TryGetValue(label, out var cached) && cached.Key == key)
        {
            return cached.Text;
        }

        var text = full;
        if (Measure(full) > label.Width)
        {
            for (var units = StatusText.DisplayWidth(full) - 1; units >= 8; units -= 2)
            {
                text = shorten(units);
                if (Measure(text) <= label.Width)
                {
                    break;
                }
            }
        }

        _fitted[label] = (key, text);
        return text;

        int Measure(string candidate) => TextRenderer.MeasureText(candidate, label.Font, Size.Empty, TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Width + 4;
    }

    /// <summary>内容が変わったときだけ書き換える (0.5 秒ごとに呼ばれるので、ちらつきと無駄な描画を避ける)。</summary>
    private static void SetText(Control control, string text)
    {
        if (!string.Equals(control.Text, text, StringComparison.Ordinal))
        {
            control.Text = text;
        }
    }

    /// <summary>ツールチップも、内容が変わったときだけ付け直す (付け直すたびに、表示中のツールチップが消えるため)。</summary>
    private void SetTip(Control control, string text)
    {
        if (!_tips.TryGetValue(control, out var current) || current != text)
        {
            _tips[control] = text;
            toolTip.SetToolTip(control, text);
        }
    }

    protected override void WndProc(ref Message m)
    {
        base.WndProc(ref m);
        if (m.Msg == TaskbarOverlay.TaskbarButtonCreatedMessage && !IsDisposed)
        {
            // タスクバーのボタンが作られた (エクスプローラーが再起動したときにも届く)。状態の印を付け直す。
            _overlay.Show(this, _view.Kind, $"{_view.Mark} {_view.Headline}", force: true);
        }
    }

    /// <summary>
    /// 同じ設定で、もう 1 つ起動しようとした人が居る。この窓を前面に出す (合図は画面のスレッドではないスレッドに届く)。
    /// </summary>
    internal void ShowFromAnotherInstance()
    {
        try
        {
            if (!IsDisposed && IsHandleCreated)
            {
                BeginInvoke(() =>
                {
                    SingleInstance.BringToFront(this);
                    _log.Info("SftpWatcher は、この設定ですでに起動しています (もう 1 つ起動しようとしたので、この窓を前面に出しました)。");
                });
            }
        }
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException)
        {
            // 閉じている最中。
        }
    }

    /// <summary>開発用: タスクバーの印を付けた結果 (0 なら成功)。</summary>
    internal int OverlayResult => _overlay.LastResult;

    // ---------------------------------------------------------------- 開発用 (画面の撮影)

    /// <summary>
    /// 偽の状況を流し込んで、状態ごとの見た目を確かめる (実際のサーバーへは接続しない)。
    /// </summary>
    internal void ShowDemo(WatcherStatus? status, WatchOptions? options, bool compact, bool details, string? stoppedReason = null, IReadOnlyList<ChangedAfterCompletion>? changed = null)
    {
        _demo = true;
        _demoStatus = status;
        _demoOptions = options;
        _demoStoppedReason = stoppedReason;
        _demoChanged = changed ?? [];
        _stopRequested = status?.State == WatcherState.Stopping;
        _compact = compact;
        _detailsOpen = details;
        SeedDemoSpeed(status, Environment.TickCount64);
        ShowSpeedRange(SpeedRanges.Default);
        if (IsHandleCreated)
        {
            UpdateStatus();
            ApplyLayout();
        }
    }

    /// <summary>
    /// 開発用: 受信の速さのグラフに、作り物の直近 20 分を入れる (画像が数秒おきに届く速さの揺れと、測定の合間の休み)。
    /// 最後は偽の状況の速さに合わせる (0 なら、最後の 1 分半は 0)。監視していない状況では、何も入れない。
    /// </summary>
    private void SeedDemoSpeed(WatcherStatus? status, long nowMs)
    {
        _speed.Clear();
        if (status is null || IsFinished(status.State))
        {
            return;
        }

        var end = status.BytesPerSecond;
        var typical = end > 0 ? end : 58.0 * SpeedScale.Mega;
        for (var at = nowMs - _speed.SpanMs + 500; at < nowMs; at += 500)
        {
            var ago = (nowMs - at) / 1000.0;
            double value;
            if (end <= 0 && ago < 90)
            {
                value = 0;
            }
            else if (ago is > 190 and < 215 or > 640 and < 700 or > 1010 and < 1030)
            {
                // 測定の合間の休み (新しい画像が無い)。
                value = 0;
            }
            else
            {
                value = typical * (0.86 + 0.08 * Math.Sin(ago / 7.0) + 0.05 * Math.Sin(ago / 1.3 + 0.4));
            }

            _speed.Add(at, value);
        }
    }

    /// <summary>開発用: ログインの入力待ちに入った時刻と、サーバーの案内を、偽の状況に添える。</summary>
    internal void ShowDemoLogin(DateTime? waitingSinceUtc, ServerNotice? notice)
    {
        _loginWaitSinceUtc = waitingSinceUtc;
        _demoServerNotice = notice;
        if (IsHandleCreated)
        {
            UpdateStatus();
            ApplyLayout();
        }
    }

    /// <summary>開発用: [詳細・ログ] を、指定した文字のある行まで送る。</summary>
    internal void ScrollDetailsForDemo(string marker)
    {
        var index = txtDetails.Text.IndexOf(marker, StringComparison.Ordinal);
        if (index >= 0)
        {
            txtDetails.SelectionStart = txtDetails.TextLength;
            txtDetails.ScrollToCaret();
            txtDetails.SelectionStart = index;
            txtDetails.SelectionLength = 0;
            txtDetails.ScrollToCaret();
        }
    }

    /// <summary>開発用: スリープから戻った直後の知らせを、偽の状況に添える。</summary>
    internal void ShowDemoSlept(DateTime startedUtc, DateTime resumedUtc)
    {
        _demoNotice = new AppNotice(StatusHelp.Join(StatusPresenter.SleepNotice(startedUtc, resumedUtc), StatusHelp.DismissHint), Warning: true);
        if (IsHandleCreated)
        {
            UpdateStatus();
        }
    }

    private AppNotice? _demoNotice;

    /// <summary>開発用: 訂正の一覧の件数を、偽の状況に添える。</summary>
    internal void ShowDemoCorrections(int count)
    {
        _corrections = count;
        if (IsHandleCreated)
        {
            UpdateStatus();
        }
    }

    /// <summary>開発用: 取り直しを指示した直後 (確認中) の見た目を確かめる。</summary>
    internal void ShowDemoRefetchPending(IEnumerable<string> names)
    {
        foreach (var name in names)
        {
            _manualRefetch.Add(name);
        }

        _manualRefetchSinceUtc = DateTime.UtcNow.AddSeconds(-12);
        if (IsHandleCreated)
        {
            UpdateStatus();
        }
    }

    /// <summary>開発用: 前回の Run の記録があるときの、起動した直後の見た目を確かめる。</summary>
    internal void ShowDemoPrevious(RunInfo previous)
    {
        _demo = true;
        _previous = previous;
    }

    /// <summary>開発用: 「要確認」を押す (一覧の画面を写すため)。</summary>
    internal void OpenAttentionListForDemo() => lnkAttention_LinkClicked(this, new LinkLabelLinkClickedEventArgs(null));

    /// <summary>開発用: 名前で指定したボタンを押す (確認の画面を写すため)。</summary>
    internal void ClickForDemo(string button) => Controls.Find(button, searchAllChildren: true).OfType<Button>().Single().PerformClick();
}
