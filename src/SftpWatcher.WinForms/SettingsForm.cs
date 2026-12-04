using System.Globalization;
using SftpWatcher.Core;
using SftpWatcher.Core.Sftp;

namespace SftpWatcher.WinForms;

/// <summary>設定画面を開いた理由 (上の案内の文を変える)。</summary>
public enum SettingsOpenReason
{
    /// <summary>利用者が [設定] を押した。</summary>
    Normal,

    /// <summary>設定ファイルがまだ無い (初めての起動)。</summary>
    FirstRun,

    /// <summary>設定ファイルはあるのに読めなかった。</summary>
    Unreadable,
}

/// <summary>
/// 起動している間だけ覚えておく秘密 (パスワードと、秘密鍵のパスフレーズ)。ファイルには書かない
/// (パスワードは、利用者が「この PC に保存する」を選んだときだけ <see cref="AppSettings"/> が暗号化して保存する)。
/// </summary>
public sealed class SessionSecrets
{
    public string Password { get; private set; } = string.Empty;

    /// <summary>パスワードが、どの接続先 (user@host:port) のものか。</summary>
    public string? PasswordTarget { get; private set; }

    public string Passphrase { get; set; } = string.Empty;

    /// <summary>指定した接続先へ送ってよいパスワード (別の接続先のためのものなら空)。</summary>
    public string PasswordFor(string target) =>
        string.Equals(PasswordTarget, target, StringComparison.Ordinal) ? Password : string.Empty;

    public void SetPassword(string password, string target)
    {
        Password = password;
        PasswordTarget = password.Length > 0 ? target : null;
        if (password.Length > 0)
        {
            _noPasswordTarget = null;
        }
    }

    // 利用者が「パスワードを入力せずに開始する」と選んだ接続先 (この起動の間だけ)。
    private string? _noPasswordTarget;

    /// <summary>
    /// この接続先では、パスワードを入力せずに開始すると、利用者が選んだか (開始のたびに、空のパスワードの入力を求めないため)。
    /// </summary>
    public bool StartsWithoutPassword(string target) => string.Equals(_noPasswordTarget, target, StringComparison.Ordinal);

    public void RememberNoPassword(string target) => _noPasswordTarget = target;

    public void ForgetNoPassword() => _noPasswordTarget = null;

    /// <summary>設定に保存してあるパスワードがあれば、それを覚える (起動時)。</summary>
    public void RestoreFrom(AppSettings settings) => SetPassword(settings.GetPassword(), settings.CurrentTarget);
}

/// <summary>
/// 設定画面 (4 つのタブ: 接続と認証 / 取得元と保存先 / 監視と転送 / 表示)。
/// </summary>
/// <remarks>
/// 編集するのは確定済みの設定の写しで、[保存] を押したときだけ検証して設定ファイルへ確定する。
/// [サーバーを参照] と [接続と保存先をテスト] は編集中の値で動き、設定ファイルは書き換えない
/// (その場で照合したホスト鍵も、写しに仮登録するだけ。[キャンセル] で捨てられる)。
/// 監視中は、接続・取得元・保存先・取得条件を読み取り専用にし、「表示」タブだけ変えられる
/// (動いている監視と設定が食い違わないように)。
/// </remarks>
public partial class SettingsForm : Form
{
    private readonly SettingsStore _store;
    private readonly SessionSecrets _secrets;
    private readonly ISftpSessionFactory _factory;
    private readonly IWatcherLog _log;
    private readonly bool _watching;
    private readonly ConnectionUi _ui;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly PasswordBinding _password = new();

    // サーバーの質問を尋ねる窓口と、質問への答えを覚えておく入れ物。小窓 (監視) と同じものを使う。
    private readonly LoginPrompter _prompter;
    private readonly AuthenticationMemories _memories;

    // 編集中の設定 (確定済みの設定の写し)。ホスト鍵の登録もここに持つ。
    private readonly AppSettings _draft;

    // 開いた時点の内容。未保存の変更があるかを、これと比べて調べる。
    private AppSettings _baseline = new();
    private string _baselinePassword = string.Empty;
    private string _baselinePassphrase = string.Empty;
    private string _baselineExpected = string.Empty;

    // ホスト鍵の欄に出しているのが、どの接続先 (サーバー名:ポート) の登録か。
    private string _hostKeysFor = string.Empty;

    private bool _loading;
    private bool _busy;
    private bool _closeWhenIdle;
    private bool _saved;

    /// <param name="store">設定の読み書き。</param>
    /// <param name="secrets">起動している間だけ覚えておく秘密。</param>
    /// <param name="factory">接続の作り方。</param>
    /// <param name="log">ログ。</param>
    /// <param name="watching">監視中か (「表示」以外を読み取り専用にする)。</param>
    /// <param name="reason">開いた理由。</param>
    /// <param name="running">
    /// 監視中のときの、実際に開始した Run の設定の写し。接続・取得元・保存先・取得条件は、これを見せる
    /// (保存してある設定が、動いている Run と違っていることがある。動いているものと違う内容を「いまの設定」として見せない)。
    /// </param>
    /// <param name="prompter">サーバーの質問を尋ねる窓口 (小窓と共有する。無ければ、この画面だけのものを作る)。</param>
    /// <param name="memories">質問への答えを覚えておく入れ物 (小窓と共有する。無ければ、この画面だけのものを作る)。</param>
    public SettingsForm(
        SettingsStore store,
        SessionSecrets secrets,
        ISftpSessionFactory factory,
        IWatcherLog log,
        bool watching,
        SettingsOpenReason reason = SettingsOpenReason.Normal,
        AppSettings? running = null,
        LoginPrompter? prompter = null,
        AuthenticationMemories? memories = null)
    {
        InitializeComponent();
        _sinceNote = lblSinceNote.Text;
        _store = store;
        _secrets = secrets;
        _factory = factory;
        _log = log;
        _watching = watching;
        _ui = new ConnectionUi(factory, log, _lifetime.Token);
        _prompter = prompter ?? new LoginPrompter(SynchronizationContext.Current, log) { Owner = () => this };
        _memories = memories ?? new AuthenticationMemories(store, SynchronizationContext.Current, log);
        _draft = (watching && running is not null ? running : store.Current).Clone();
        if (watching)
        {
            // 「表示」の項目だけは、保存してある設定のものを出す (監視中に変えられるのは、ここだけ)。
            _draft.ViewerPath = store.Current.ViewerPath;
            _draft.AlwaysOnTop = store.Current.AlwaysOnTop;
            _draft.PreventSleep = store.Current.PreventSleep;
        }

        var runningDiffers = watching && running is not null && !RunTarget.FromSettings(running).SameRunAs(RunTarget.FromSettings(store.Current));

        SetToolTips();
        LoadControls();

        lblBanner.Text = reason switch
        {
            SettingsOpenReason.FirstRun =>
                "はじめに、接続先と、取得元・保存先のフォルダを設定します。左のタブから順に入力して、最後に [保存] を押してください。",
            SettingsOpenReason.Unreadable =>
                "前の設定を読めなかったため、初めの状態を表示しています。元のファイルは残してあります。入力し直して [保存] を押すと、元のファイルを別名で残してから、新しい設定を保存します。",
            _ when runningDiffers =>
                "いま動いている Run の内容を表示しています (保存してある設定とは違います)。監視中に変えられるのは「表示」タブだけです。",
            _ when watching =>
                "監視中は、「表示」タブ以外の項目は変えられません (内容を見ることはできます)。変えるときは、小窓の [停止…] で監視を止めてから開いてください。",
            _ => "設定は、[保存] を押したときに確定します。[キャンセル] を押すと、この画面での変更は捨てられます。",
        };
        if (reason == SettingsOpenReason.Unreadable || watching)
        {
            lblBanner.ForeColor = Color.Firebrick;
        }

        toolTip.SetToolTip(lblBanner, $"設定ファイルの場所: {store.Path}");

        if (watching)
        {
            MakeReadOnly(tabConnection);
            MakeReadOnly(tabFolders);
            MakeReadOnly(tabWatch);
            tabControl.SelectedTab = tabDisplay;
        }
    }

    /// <summary>開発用の撮影のときは、開いてもフォーカスを取らない (ふだんは、ふつうに前面へ出る)。</summary>
    protected override bool ShowWithoutActivation => Screenshot.Active;

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);

        // 画面が小さい・表示の拡大率が高いときは、画面に収まる大きさまで縮める (タブの中は送って読める。ボタンは右下に付いていく)。
        if (!Screenshot.Active)
        {
            var area = System.Windows.Forms.Screen.FromControl(Owner ?? (Control)this).WorkingArea;
            Size = new Size(Math.Min(Width, area.Width), Math.Min(Height, area.Height));
            Location = new Point(Math.Clamp(Left, area.Left, Math.Max(area.Left, area.Right - Width)), Math.Clamp(Top, area.Top, Math.Max(area.Top, area.Bottom - Height)));
        }
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);

        // 表示の拡大率が違う画面へ移った。個別に書体を指定している部品 (ホスト鍵の欄) は自動では拡大されないので、ここで合わせる。
        DpiFonts.Rescale(this, e.DeviceDpiOld, e.DeviceDpiNew);
    }

    /// <summary>開いたときに見せるタブ (0: 接続と認証 〜 3: 表示)。開発用の画面の撮影で使う。</summary>
    internal void SelectTab(int index) => tabControl.SelectedIndex = Math.Clamp(index, 0, tabControl.TabCount - 1);

    private void SetToolTips()
    {
        toolTip.AutoPopDelay = 20000;
        toolTip.SetToolTip(txtHost, "接続するサーバーの名前です。施設から案内された名前をそのまま入力します (例: xhpcfep.hpc.spring8.or.jp)。");
        toolTip.SetToolTip(numPort, "サーバーのポート番号です。特に案内が無ければ 22 のままにします。");
        toolTip.SetToolTip(txtUser, "サーバーにログインするときのユーザー名 (アカウント名) です。大文字と小文字は区別されます。");
        toolTip.SetToolTip(txtPassword, "サーバーにログインするときのパスワードです。\r\nサーバー・ポート・ユーザー名を変えると、入力したパスワードは消えます (別のサーバーへ送らないため)。");
        toolTip.SetToolTip(chkSavePassword, "パスワードを Windows の機能で暗号化して、この PC のこのユーザーだけが読める形で保存します (パスワードを入れると選べます)。\r\n同じ Windows のアカウントを何人かで使っている PC では、保存しないでください。");
        toolTip.SetToolTip(txtKey, "パスワードの代わりに (またはパスワードと併せて) 秘密鍵で認証するときに指定します。施設から鍵を渡されていなければ、空のままにします。\r\nOpenSSH 形式・PEM 形式・PuTTY の .ppk の鍵ファイルを選べます。");
        toolTip.SetToolTip(btnKeyBrowse, "秘密鍵のファイルを選びます。");
        toolTip.SetToolTip(txtPassphrase, "秘密鍵にパスフレーズを付けている場合に入力します (秘密鍵のファイルを指定すると、入力できるようになります)。\r\n保存はされず、アプリを終了すると消えます。空欄のままでも、必要になったときに尋ねます。");
        toolTip.SetToolTip(txtHostKeys, "このサーバーのものとして信頼するホスト鍵のフィンガープリントです (上のサーバーとポートごとに覚えます)。\r\n施設が案内している正規の値 (SHA256:... の形) を貼り付けることもできます。複数あるときは , か改行で区切ります。\r\n空欄にすると、次の接続のときに提示された鍵を確認する画面が出ます。\r\nここに登録した値と違う鍵が提示されたときは、必ず接続を中止します。");

        toolTip.SetToolTip(lblNoCredentials, "サーバーによっては、パスワードやワンタイムコードを、ログインのときの質問で尋ねてきます。\r\nそのときは、質問に答える画面が出るので、そこで入力します。パスワードだけで入るサーバーなら、上の欄に入力しておいてください。");
        toolTip.SetToolTip(cmbSharing, "サーバーへの接続を、監視用 (フォルダの一覧) と転送用 (画像の取得) で分けるかどうかです。\r\n"
            + "自動: ワンタイムコードなどを入力して入ったときだけ 1 本にまとめます (2 本目を張ると、もう一度入力を求められるため)。それ以外は分けます。\r\n"
            + "分ける: 常に分けます。コードが要るサーバーでは、接続の本数だけ入力を求められます。\r\n"
            + "1 本にまとめる: 常に 1 本で行います。同時に転送する数は 2 件までになります。");
        toolTip.SetToolTip(lblPromptsCount, "サーバーの質問のうち、「設定のパスワードで答えればよい」と分かったものの数です (質問の文面だけを覚えています。答えは保存していません)。\r\n覚えた質問には、次からは尋ねずに自動で答えるので、回線が切れても無人で再接続できます。");
        toolTip.SetToolTip(btnForgetPrompts, "この接続先について覚えた質問を、すべて消します。次に接続するときは、サーバーの質問を、もう一度尋ねます。\r\n押すと、すぐに消えます ([キャンセル] を押しても戻りません)。");

        toolTip.SetToolTip(txtRemote, "取得するサーバー側のフォルダです (通常は実験のフォルダ)。\r\nここを数秒おきに調べて、新しいファイルをこの PC へ取得します。\r\n/ で始まる場所を入力するか、「サーバーを参照」で一覧から選びます。まだ作られていないフォルダも指定できます。現れるまで待ちます。");
        toolTip.SetToolTip(btnBrowseRemote, "いま入力している接続先でサーバーにつなぎ、フォルダを一覧から選びます。\r\nサーバー側は何も変更しません。設定も保存しません。\r\n"
            + "一覧でファイルを右クリックすると、そのファイルを、取得しないファイルとして登録できます (下の「取得しないファイルの名前」の欄に足します)。");
        toolTip.SetToolTip(txtLocal, "この PC で、取得したファイルを保存するフォルダです。空き容量の十分なドライブを選んでください。");
        toolTip.SetToolTip(btnBrowseLocal, "この PC の保存先のフォルダを選びます。");
        toolTip.SetToolTip(chkSubfolder, "保存先の中に、サーバー側のフォルダと同じ名前のフォルダを作って、そこへ保存します。\r\nサーバー側のフォルダを変えたときに保存先を変え忘れて、別の取得元の画像と混ざるのを防ぎます。");
        toolTip.SetToolTip(txtEffective, "取得したファイルが入るフォルダです。上のチェックを入れていると、保存先の中の、サーバー側のフォルダと同じ名前のフォルダになります。\r\n選択してコピーできます。");
        toolTip.SetToolTip(txtPattern, "取得するファイルの名前の条件です。* だけなら、すべてのファイルを取得します。\r\n"
            + "一部だけを取得するときは、*.img (名前が .img で終わるファイル) のように書きます。* は「どんな文字でも」を表します。\r\n"
            + "; で区切って複数指定できます (例: *.img;*.tif)。空欄にすると * (すべて) になります。");
        toolTip.SetToolTip(txtExclude, "取得しないファイルの名前の条件です。空欄なら、外すファイルはありません。\r\n"
            + "書き方は上の欄と同じです。* は「どんな文字でも」、? は「どれか 1 文字」を表します。; で区切って複数指定できます (例: *.tmp;*.bak)。\r\n"
            + "この欄に合うファイルは、上の欄に合っていても取得しません (監視もしません)。フォルダの名前では外しません。取得済みのファイルは、保存先に残ります。\r\n"
            + "[サーバーを参照] の一覧で、ファイルを右クリックして足すこともできます。");
        toolTip.SetToolTip(chkFollowLinks, "サーバー側のフォルダの中身がシンボリックリンク (別の場所にあるファイルへの参照) のときに有効にします。\r\nリンクの先のファイルを、リンクの名前で保存します。\r\nリンクの先の大きさと更新日時は 1 件ずつ問い合わせる必要があるので、まだ取得していないリンクの数だけ問い合わせが増えます。");
        toolTip.SetToolTip(chkFollowFolderLinks, "サーバー側のフォルダの中に、別の場所にあるフォルダへの参照 (シンボリックリンク) があるとき、その中のファイルも取得します。\r\n"
            + "保存先には、リンクと同じ名前のフォルダを作って、その中に保存します。\r\n"
            + "取得元のフォルダの中にあるフォルダを指すリンクには、入りません (同じファイルを二重に取得しないため)。リンクの中にあるリンクにも入りません。");
        toolTip.SetToolTip(chkSince, "チェックすると、サーバー側のファイルの更新日時が、右の日時と同じか後のものだけを取得します (それより前のファイルは取得しません)。\r\n"
            + "前の実験の画像が残っているフォルダで、これからの画像だけを取りたいときに使います。\r\n"
            + "それより前のファイルでも、後からサーバー側で更新されれば取得します。すでに取得した画像は、そのまま残ります。");
        toolTip.SetToolTip(dtpSince, "この PC の時刻で、日付と時刻 (時・分) を指定します。チェックを入れたときは、その時点の日時が入ります。\r\n"
            + "日付は右の ▼ で選べます。時刻は、時か分を選んで数字を入力するか、↑↓ キーで変えます。");
        toolTip.SetToolTip(btnTest, "いま入力している内容で、サーバーにつながるか、サーバー側のフォルダを読めるか、保存先に書けるかを順に確かめます。\r\n設定は保存しません。");

        toolTip.SetToolTip(numInterval, "サーバー側のフォルダを調べ直す間隔です (既定は 5 秒)。短いほど、新しい画像が早く届きます。\r\n調べ直すたびに、サーバーはフォルダの中の全ファイルの属性を集めます。施設から控えるように言われたら、延ばしてください。");
        toolTip.SetToolTip(numStability, "サイズと更新日時がこの時間変わらなければ、書き込みが終わったとみなします。\r\n長くすると途中のファイルを取りにくくなりますが、その分だけ取得が遅れます。");
        toolTip.SetToolTip(cmbExpected, "完成した画像のサイズが決まっているときに指定します。このサイズに達するまで完成とみなしません。\r\n一覧の値は 3840 × 3840 画素・ヘッダー 4096 バイトと仮定した参考値です。実際のファイルで確かめてから使ってください。\r\nすべてのファイルを取得するとき (名前が *) は、画像の拡張子 (.img .tif .cbf .h5 など) のファイルにだけ当てます。");
        toolTip.SetToolTip(chkEmpty, "作られた直後で、まだ中身が書かれていないファイル (0 バイト) を取得しないようにします。\r\n"
            + "画像でないファイル (テキストなど) は、1 分たっても空のままなら、空のまま取得します。");
        toolTip.SetToolTip(chkUniform, "検出器の画像のように、どのファイルも同じ大きさになる場合に有効にします。\r\nいつもの大きさより小さいファイルは、書き込みの途中で止まっているかもしれないとみて、安定待ちの 5 倍まで待ってから取得します。\r\n大きさのまちまちなファイルを扱うときは外してください (小さいファイルの取得が遅れます)。\r\nすべてのファイルを取得するとき (名前が *) は、画像の拡張子のファイルにだけ当てます。");
        toolTip.SetToolTip(chkAutoRefetch, "画像を取得した後で、サーバー側の同じ名前のファイルの大きさ・更新日時・内容が変わったら (書き込みの途中を取得してしまった場合など)、\r\n書き込みが終わったことを確かめてから、自動で取り直して置き換えます。新しい画像の取得を優先し、取り直しはその合間に行います。\r\n古い方は消さずに、保存先の .sftpwatcher\\replaced フォルダへ退避します (自動では消えないので、不要になったら片付けてください)。\r\n外すと、変わったことを知らせるだけになり、小窓の「要確認」から手動で取り直します。");
        toolTip.SetToolTip(cmbOrder, "「古いものを優先」(おすすめ) は、転送できる状態になった画像のうち、サーバーの更新日時が古いものから取るので、画像はおおむね実験の順に届きます\r\n"
            + "(同時に何件かを転送する・書き終わりの確認に時間のかかる画像がある、などのため、前後することはあります)。条件を変えながら進める実験で、順番が入れ替わって混乱しないためです。\r\n"
            + "溜まっている画像があるとき (開始・再接続・再開の直後など) は、古い画像を優先するため、新しい画像が待つことがあります (小窓に「古い画像から取得中」などと出ます)。\r\n"
            + "「新しいものを優先」は、溜まっている画像があるとき (再接続や再開の直後など)、いま撮れた画像を先に取ります。届く順は実験の順と変わります\r\n"
            + "(古いものが永久に待たされないよう、4 回に 1 回は最も長く待っているものを取ります)。");
        toolTip.SetToolTip(numConcurrency, "転送用の接続 1 本の中で、同時に転送するファイルの数です (全体では「同時転送数 × 転送用の接続数」になります)。\r\nふつうは 2 のままにします。「転送待ちが増えています」が続くとき、小さいファイルが大量にあるなら、上げると速くなることがあります (サーバーの負担が増えます。説明書の「転送待ちが増え続けるとき」)。");
        toolTip.SetToolTip(numConnections, "転送に使う接続の本数です (監視用の 1 本は別に使います)。ふつうは 1 のままにします。\r\nサーバーの接続数の制限に従ってください。「接続の本数」を「1 本にまとめる」にしているときは、使いません。");
        toolTip.SetToolTip(lblTotal, "同時に転送するファイルの数の上限です (同時転送数 × 転送用の接続数)。");
        toolTip.SetToolTip(chkFastListing, "サーバーへの問い合わせをまとめて先に送り、一覧取得の待ち時間を減らします。\r\n数万件のフォルダでは、回線の遅延が大きいほど効果があります。\r\n"
            + "中身の変わっていないサブフォルダの中は、毎回は読みません (順番に読み直して確かめます)。\r\nチェックを外すと、調べるたびに、全部のフォルダの中を読みます。");
        toolTip.SetToolTip(chkPredictNames, "サーバーのフォルダの中身を調べるのに時間がかかるとき (ファイルが数万件ある、サーバーが混んでいる)、\r\n"
            + "届いた画像の名前の並び (data_000529.img の次は data_000530.img、など) から次の名前を予測して、その名前だけを先に問い合わせます。\r\n"
            + "フォルダ全体の確認も、間隔を空けて続けるので、予測が外れても取りこぼしません。フォルダの確認が速いサーバーでは、何もしません。\r\n"
            + "サブフォルダの中には、まだ働きません。");
        toolTip.SetToolTip(chkNameOnlyListing, "サーバーのフォルダの中身を調べるのに時間がかかるとき、サーバーの上で、名前だけを並べる読み取り専用のコマンド (find か ls) を動かし、\r\n"
            + "新しい名前だけを問い合わせます。サーバー側のファイルは、何も変えません。\r\n"
            + "監視を始めたときに 1 回だけ使えるかを試し、コマンドを許していないサーバーでは、黙って使わずに続けます。\r\n"
            + "サブフォルダの中には、まだ働きません。");

        toolTip.SetToolTip(txtViewer, "小窓の「最新画像を開く」で使うアプリの実行ファイルです。空欄なら、Windows で関連付けられたアプリで開きます。");
        toolTip.SetToolTip(btnViewerBrowse, "画像を開くアプリの実行ファイルを選びます。");
        toolTip.SetToolTip(chkAlwaysOnTop, "小窓を、ほかのウィンドウに隠れないよう常に手前に出します。\r\n監視中でも切り替えられます。");
        toolTip.SetToolTip(chkPreventSleep, "監視している間、Windows が自動でスリープしないようにします (監視を止めると、元に戻ります)。\r\n放置の間に PC がスリープすると、取得は黙って止まります。一晩置いておく使い方では、外さないでください。\r\n画面が消えるのは妨げません。ふたを閉じる・電源ボタン・電池切れでのスリープは防げません。監視中でも切り替えられます。");
        toolTip.SetToolTip(btnSave, "入力を確かめて、設定を保存します。");
        toolTip.SetToolTip(btnManual, "使い方の説明書 (PDF) を開きます。2 章に、設定の入れ方があります。");
        toolTip.SetToolTip(btnCancel, "この画面での変更を捨てて閉じます。");
    }

    // ---------------------------------------------------------------- 設定 → 画面

    private void LoadControls()
    {
        _loading = true;
        var s = _draft;
        txtHost.Text = s.Host;
        numPort.Value = Math.Clamp(s.Port, 1, 65535);
        txtUser.Text = s.UserName;
        chkSavePassword.Checked = s.SavePassword;

        // いまの接続先のためのパスワードだけを欄に入れる (前の接続先のためのものが残っていても、ここで落とす)。
        _password.Restore(_secrets.PasswordFor(s.CurrentTarget), s.CurrentTarget);
        txtPassword.Text = _password.Password;
        txtKey.Text = s.PrivateKeyPath;
        txtPassphrase.Text = _secrets.Passphrase;
        _passphraseKey = (s.PrivateKeyPath ?? string.Empty).Trim();
        _hostKeysFor = s.HostKeyId;
        ShowHostKeys();

        txtRemote.Text = s.RemotePath;
        txtLocal.Text = s.LocalDirectory;
        chkSubfolder.Checked = s.LocalSubfolder;
        txtPattern.Text = s.FilePattern;
        txtExclude.Text = s.ExcludePattern;
        chkFollowLinks.Checked = s.FollowSymlinks;
        chkFollowFolderLinks.Checked = s.FollowFolderLinks;
        chkSince.Checked = s.ModifiedSinceUtc is not null;
        dtpSince.Value = SinceForPicker(s.ModifiedSinceUtc?.ToLocalTime() ?? DateTime.Now);
        _loadedSinceUtc = ModifiedSince.ToUtc(s.ModifiedSinceUtc);
        _loadedSincePicker = dtpSince.Value;

        numInterval.Value = Math.Clamp(s.ScanIntervalSeconds, 1, 3600);
        numStability.Value = (decimal)Math.Clamp(s.StabilitySeconds, 0, 600);
        cmbExpected.Text = s.ExpectedFileSize?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
        chkEmpty.Checked = s.TreatEmptyAsIncomplete;
        chkUniform.Checked = s.UniformFileSize;
        chkAutoRefetch.Checked = s.AutoRefetchChanged;
        cmbOrder.SelectedIndex = s.TransferOrder == TransferOrder.OldestFirst ? 0 : 1;
        numConcurrency.Value = Math.Clamp(s.TransferConcurrency, 1, 64);
        numConnections.Value = Math.Clamp(s.TransferConnections, 1, 8);
        chkFastListing.Checked = s.FastListing;
        chkPredictNames.Checked = s.PredictNamesWhenListingSlow;
        chkNameOnlyListing.Checked = s.NameOnlyListingWhenSlow;

        txtViewer.Text = s.ViewerPath;
        chkAlwaysOnTop.Checked = s.AlwaysOnTop;
        chkPreventSleep.Checked = s.PreventSleep;
        cmbSharing.SelectedIndex = SharingIndex(s.ConnectionSharing);
        _loading = false;

        UpdatePathPreview();
        UpdateTransferTotal();
        UpdateLoginNotes();
        UpdateDependencies();

        _baseline = ReadDraft(out _).Clone();
        _baselinePassword = txtPassword.Text;
        _baselinePassphrase = txtPassphrase.Text;
        _baselineExpected = cmbExpected.Text.Trim();
    }

    private void ShowHostKeys()
    {
        var wasLoading = _loading;
        _loading = true;
        txtHostKeys.Text = string.Join("\r\n", _draft.TrustedHostKeys.TryGetValue(_hostKeysFor, out var list) ? list : []);
        _loading = wasLoading;
    }

    /// <summary>ホスト鍵の欄の内容を、欄に出している接続先の登録として写しに入れる (空欄なら登録を消す)。</summary>
    private void StoreHostKeys()
    {
        if (_hostKeysFor.Length == 0)
        {
            return;
        }

        var fingerprints = SettingsRules.ParseFingerprints(txtHostKeys.Text);
        if (fingerprints.Length == 0)
        {
            _draft.TrustedHostKeys.Remove(_hostKeysFor);
        }
        else
        {
            _draft.TrustedHostKeys[_hostKeysFor] = [.. fingerprints];
        }
    }

    private static void MakeReadOnly(Control parent)
    {
        foreach (Control control in parent.Controls)
        {
            switch (control)
            {
                case TextBox text:
                    // 入力欄は、無効にせず読み取り専用にする (薄くならず、内容を選択してコピーできる)。
                    text.ReadOnly = true;
                    break;
                case Label:
                    break;
                case GroupBox:
                    MakeReadOnly(control);
                    break;
                default:
                    control.Enabled = false;
                    break;
            }
        }
    }

    // ---------------------------------------------------------------- 画面 → 設定

    /// <summary>いまの接続先 (user@host:port)。ユーザー名は大文字小文字を区別する。</summary>
    private string TargetFromInputs() =>
        $"{txtUser.Text.Trim()}@{txtHost.Text.Trim().ToLowerInvariant()}:{(int)numPort.Value}";

    /// <summary>
    /// 画面の入力を、編集中の写しへ写して返す。設定ファイルにも、確定済みの設定にも触れない。
    /// </summary>
    /// <param name="problems">入力を値として読めなかったもの (期待サイズ)。</param>
    internal AppSettings ReadDraft(out List<SettingsProblem> problems)
    {
        problems = [];
        var s = _draft;
        s.Host = txtHost.Text.Trim();
        s.Port = (int)numPort.Value;
        s.UserName = txtUser.Text.Trim();
        s.SavePassword = chkSavePassword.Checked;
        s.PrivateKeyPath = txtKey.Text.Trim();
        StoreHostKeys();

        s.RemotePath = txtRemote.Text.Trim();
        s.LocalDirectory = txtLocal.Text.Trim();
        s.LocalSubfolder = chkSubfolder.Checked;
        s.FilePattern = txtPattern.Text.Trim();
        s.ExcludePattern = txtExclude.Text.Trim();
        s.FollowSymlinks = chkFollowLinks.Checked;
        s.FollowFolderLinks = chkFollowFolderLinks.Checked;
        s.ModifiedSinceUtc = SinceToSave();

        s.ScanIntervalSeconds = (int)numInterval.Value;
        s.StabilitySeconds = (double)numStability.Value;
        if (SettingsRules.TryParseExpectedSize(cmbExpected.Text, out var expected))
        {
            s.ExpectedFileSize = expected;
        }
        else
        {
            problems.Add(new SettingsProblem(SettingsField.ExpectedSize, SettingsRules.ExpectedSizeProblem));
        }

        s.TreatEmptyAsIncomplete = chkEmpty.Checked;
        s.UniformFileSize = chkUniform.Checked;
        s.AutoRefetchChanged = chkAutoRefetch.Checked;
        s.TransferOrder = cmbOrder.SelectedIndex == 0 ? TransferOrder.OldestFirst : TransferOrder.NewestFirst;
        s.TransferConcurrency = (int)numConcurrency.Value;
        s.TransferConnections = (int)numConnections.Value;
        s.FastListing = chkFastListing.Checked;
        s.PredictNamesWhenListingSlow = chkPredictNames.Checked;
        s.NameOnlyListingWhenSlow = chkNameOnlyListing.Checked;

        s.ViewerPath = txtViewer.Text.Trim();
        s.AlwaysOnTop = chkAlwaysOnTop.Checked;
        s.PreventSleep = chkPreventSleep.Checked;
        s.ConnectionSharing = SharingAt(cmbSharing.SelectedIndex);
        return s;
    }

    // ---------------------------------------------------------------- ログインの方式まわり (ふだんは変えない設定)

    private static int SharingIndex(ConnectionSharing sharing) => sharing switch
    {
        ConnectionSharing.Separate => 1,
        ConnectionSharing.Single => 2,
        _ => 0,
    };

    private static ConnectionSharing SharingAt(int index) => index switch
    {
        1 => ConnectionSharing.Separate,
        2 => ConnectionSharing.Single,
        _ => ConnectionSharing.Auto,
    };

    /// <summary>接続の本数の選択肢ごとの、1 行の説明。</summary>
    internal static string SharingNote(ConnectionSharing sharing) => sharing switch
    {
        ConnectionSharing.Separate => "常に監視用と転送用を別の接続にします (コードが要るサーバーでは、接続の数だけ入力します)。",
        ConnectionSharing.Single => "常に監視と転送を 1 本の接続で行います (同時に転送するのは 2 件まで)。",
        _ => "コードなどを入力してログインしたときだけ、監視と転送を 1 本の接続で行います。",
    };

    private void cmbSharing_SelectedIndexChanged(object? sender, EventArgs e)
    {
        lblSharingNote.Text = SharingNote(SharingAt(cmbSharing.SelectedIndex));
        UpdateDependencies();
        UpdateTransferTotal();
    }

    private void credentials_Changed(object? sender, EventArgs e)
    {
        if (!_loading)
        {
            if (sender == txtKey)
            {
                KeyChanged();
            }

            UpdateLoginNotes();
            UpdateDependencies();
        }
    }

    // 鍵のパスフレーズ欄の値が、どの鍵のためのものか (開いたときの鍵、または入力した後の鍵)。
    private string _passphraseKey = string.Empty;

    /// <summary>
    /// 秘密鍵のファイルが変わった (取り替えた・空にした)。前の鍵のためのパスフレーズを、新しい鍵へ引き継がない。
    /// </summary>
    private void KeyChanged()
    {
        var key = txtKey.Text.Trim();
        if (string.Equals(key, _passphraseKey, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _passphraseKey = key;
        if (txtPassphrase.Text.Length > 0)
        {
            txtPassphrase.Text = string.Empty;
            toolTip.Show("秘密鍵のファイルが変わったので、鍵のパスフレーズを消しました。", txtPassphrase, 0, txtPassphrase.Height + 2, 4000);
        }
    }

    /// <summary>
    /// 日時の欄に入れる値 (秒は切り捨てる。欄には分までしか出ないので、見えない秒を残さない)。欄で選べる範囲に収める。
    /// </summary>
    internal static DateTime SinceForPicker(DateTime local)
    {
        var minute = new DateTime(local.Year, local.Month, local.Day, local.Hour, local.Minute, 0, DateTimeKind.Local);
        return minute < DateTimePicker.MinimumDateTime ? DateTimePicker.MinimumDateTime
            : minute > DateTimePicker.MaximumDateTime ? DateTimePicker.MaximumDateTime
            : minute;
    }

    // 開いたときの「指定した日時以降」の日時 (協定世界時。指定なしは null) と、そのとき日時の欄に入れた値。
    private DateTime? _loadedSinceUtc;
    private DateTime _loadedSincePicker;

    // 日時の欄の下の説明 (画面の設計の文。画面の部品を作り終えるまでは null)。
    private readonly string? _sinceNote;

    /// <summary>夏時間が切り替わる時刻 (2 回ある・無い時刻) を新しく指定したときに、日時の欄の下に足す一言。</summary>
    internal const string SinceDaylightNote = "夏時間が切り替わる時刻なので、1 時間ずれることがあります。  切り替わりの 1 時間を外して指定してください。";

    /// <summary>日時の欄を、開いたときの値から変えたか (開いたときに指定が無ければ、チェックを入れた時点で変えたことになる)。</summary>
    private bool SinceEdited => _loadedSinceUtc is null || dtpSince.Value != _loadedSincePicker;

    /// <summary>
    /// 保存する「指定した日時以降」の日時。日時の欄を変えていなければ、開いたときの協定世界時をそのまま返す
    /// (地方時から組み立て直すと、夏時間の切り替わりで 2 回ある時刻が、もう一方の時刻に変わるため。codex2_261126b r7-out.md B)。
    /// </summary>
    private DateTime? SinceToSave() =>
        !chkSince.Checked ? null
        : !SinceEdited ? _loadedSinceUtc
        : ModifiedSince.FromLocal(dtpSince.Value);

    /// <summary>その地方時が、夏時間の切り替わりで 2 回ある、または無い時刻か (分まで。日本の時刻では起きない)。</summary>
    internal static bool IsDaylightEdge(DateTime local, TimeZoneInfo zone)
    {
        var minute = new DateTime(local.Year, local.Month, local.Day, local.Hour, local.Minute, 0, DateTimeKind.Unspecified);
        return zone.IsAmbiguousTime(minute) || zone.IsInvalidTime(minute);
    }

    /// <summary>日時の欄の下の説明を合わせる (夏時間が切り替わる時刻を新しく指定したときだけ、一言を足す)。</summary>
    private void UpdateSinceNote()
    {
        if (_sinceNote is null)
        {
            return;
        }

        var edge = !_watching && chkSince.Checked && SinceEdited && IsDaylightEdge(dtpSince.Value, TimeZoneInfo.Local);
        lblSinceNote.Text = edge ? _sinceNote + "\r\n" + SinceDaylightNote : _sinceNote;
    }

    private void dtpSince_ValueChanged(object? sender, EventArgs e)
    {
        if (!_loading)
        {
            UpdateSinceNote();
        }
    }

    /// <summary>
    /// 「指定した日時以降のファイルだけ取得する」を切り替えた。チェックを入れたときは、その時点の日時を最初の値にする
    /// (これから始める実験の画像だけを取る、という使い方がいちばん多いため)。
    /// </summary>
    private void chkSince_CheckedChanged(object? sender, EventArgs e)
    {
        if (_loading)
        {
            return;
        }

        if (chkSince.Checked)
        {
            dtpSince.Value = SinceForPicker(DateTime.Now);
        }

        UpdateDependencies();
    }

    private void dependency_Changed(object? sender, EventArgs e)
    {
        if (!_loading)
        {
            UpdateDependencies();
        }
    }

    // ---------------------------------------------------------------- 入力どうしの関係 (意味の無い欄は無効にする)

    /// <summary>転送の順序の選択肢ごとの、1 行の説明 (作者の決定、2026-11-26: 既定は古いものから)。</summary>
    internal static string OrderNote(TransferOrder order) => order == TransferOrder.OldestFirst
        ? "おすすめ。更新日時の古い画像から取るので、おおむね実験の順に届きます。溜まった画像があると、新しい画像は後まわしになります。"
        : "溜まった画像があるとき (再接続の直後など) は最新の画像を先に取るので、届く順番が実験の順と変わります。";

    /// <summary>期待サイズを指定したときの、使わなくなる項目の説明。</summary>
    internal const string ExpectedSizeMakesUnused = "期待サイズを指定したので、使いません";

    /// <summary>
    /// ある欄に入れると意味が変わる欄の、有効・無効と説明を合わせる。無効にした欄の値は消さずに残し、そのまま保存する
    /// (検証の規則 <see cref="SettingsRules"/> は、これらの値を問わない。監視の本体も、使わない値として扱う)。
    /// </summary>
    /// <remarks>
    /// <list type="bullet">
    /// <item>パスワードが空なら「この PC に保存する」は無効 (保存するものが無い)。</item>
    /// <item>秘密鍵のファイルが空なら「鍵のパスフレーズ」は無効 (使う鍵が無い)。</item>
    /// <item>接続の本数が「1 本にまとめる」なら「転送用の接続数」は無効 (同時の転送は、1 本の中で 2 件まで)。</item>
    /// <item>期待サイズを指定したら「空のファイルは待つ」「大きさがそろっている」は無効 (指定の大きさになるまで待つので、どちらも効かない)。</item>
    /// <item>「指定した日時以降のファイルだけ取得する」にチェックが無ければ、日時の欄は無効 (使わない)。</item>
    /// </list>
    /// 監視中は、表示以外のすべてを読み取り専用にしてあるので、ここでは有効にしない。
    /// </remarks>
    private void UpdateDependencies()
    {
        var hasPassword = txtPassword.Text.Length > 0;
        var hasKey = txtKey.Text.Trim().Length > 0;
        var single = SharingAt(cmbSharing.SelectedIndex) == ConnectionSharing.Single;
        var expected = SettingsRules.TryParseExpectedSize(cmbExpected.Text, out var size) && size is not null;

        lblPassphraseNote.Text = hasKey ? "鍵にパスフレーズを付けたときだけ入力します (保存しません)。" : "秘密鍵のファイルを指定すると入力できます";
        lblEmptyNote.Text = expected ? ExpectedSizeMakesUnused : "通常はチェック";
        lblUniformNote.Text = expected ? ExpectedSizeMakesUnused : "通常はチェック (まちまちなら外します)";
        lblOrderNote.Text = OrderNote(cmbOrder.SelectedIndex == 1 ? TransferOrder.NewestFirst : TransferOrder.OldestFirst);
        UpdateSinceNote();
        if (_watching)
        {
            return;
        }

        chkSavePassword.Enabled = hasPassword;
        txtPassphrase.Enabled = hasKey;
        lblPassphrase.Enabled = hasKey;
        numConnections.Enabled = !single;
        lblConnections.Enabled = !single;
        chkEmpty.Enabled = !expected;
        chkUniform.Enabled = !expected;
        dtpSince.Enabled = chkSince.Checked;
    }

    /// <summary>
    /// パスワードも秘密鍵も空のときの一言と、いま画面にある接続先について覚えている質問の数を出す。
    /// </summary>
    private void UpdateLoginNotes()
    {
        lblNoCredentials.Visible = SettingsRules.NoCredentialsNote(txtPassword.Text, txtKey.Text) is not null;
        var count = _memories.SavedCount(IdentityFromInputs());
        lblPromptsCount.Text = count > 0
            ? $"{count} 件 (質問の文面だけ。答えは保存していません)"
            : "ありません";
        btnForgetPrompts.Enabled = count > 0 && !_watching;
    }

    /// <summary>いま画面にある接続先 (Core が使う名前の形)。</summary>
    private string IdentityFromInputs() => $"{txtUser.Text.Trim()}@{txtHost.Text.Trim()}:{(int)numPort.Value}";

    private void btnForgetPrompts_Click(object? sender, EventArgs e)
    {
        var identity = IdentityFromInputs();
        var forget = new TaskDialogButton("消す");
        var cancel = new TaskDialogButton("やめる");
        var choice = UiLog.Ask(this, new TaskDialogPage
        {
            Caption = "設定",
            Heading = "覚えた質問を消しますか?",
            Text = $"{identity}\r\n\r\nこの接続先について覚えた質問 (設定のパスワードで答える、と分かったもの) を、すべて消します。\r\n"
                   + "次に接続するときは、サーバーの質問を、もう一度尋ねます。パスワードや設定は、消えません。\r\n\r\n"
                   + "この操作は、すぐに反映されます ([キャンセル] を押しても戻りません)。",
            Icon = TaskDialogIcon.Warning,
            Buttons = { forget, cancel },
            DefaultButton = cancel,
            AllowCancel = true,
        }, _log, "覚えた質問を消す確認");
        if (choice != forget)
        {
            return;
        }

        var forgotten = _memories.Forget(identity);
        _log.Info($"利用者の操作で、{identity} について覚えた質問を消しました{(forgotten ? string.Empty : " (設定ファイルには書けませんでした)")}。");
        if (!forgotten)
        {
            MessageBox.Show(this, "設定ファイルに書けませんでした。覚えた質問は、アプリを終了するまでの間だけ消えています。", "設定", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        UpdateLoginNotes();
    }

    /// <summary>開いた時点から変わった入力があるか。</summary>
    internal bool IsDirty()
    {
        if (_watching)
        {
            return txtViewer.Text.Trim() != _baseline.ViewerPath || chkAlwaysOnTop.Checked != _baseline.AlwaysOnTop
                || chkPreventSleep.Checked != _baseline.PreventSleep;
        }

        return !SettingsRules.SameContent(ReadDraft(out _), _baseline)
               || txtPassword.Text != _baselinePassword
               || txtPassphrase.Text != _baselinePassphrase
               || cmbExpected.Text.Trim() != _baselineExpected;
    }

    private void txtPassword_TextChanged(object? sender, EventArgs e)
    {
        if (!_loading)
        {
            // 利用者が入力した。いま画面にある接続先とユーザー名のためのパスワードとして覚える。
            _password.UserTyped(txtPassword.Text, TargetFromInputs());
        }
    }

    /// <summary>
    /// ユーザー名・サーバー名・ポートが変わったときに呼ばれる。
    /// パスワード欄に、変わる前の接続先のためのパスワードが残っていたら消す。ホスト鍵の欄は、新しい接続先の登録に切り替える。
    /// </summary>
    private void target_Changed(object? sender, EventArgs e)
    {
        if (_loading)
        {
            return;
        }

        if (_password.TargetChanged(TargetFromInputs()))
        {
            _loading = true;
            txtPassword.Text = string.Empty;
            _loading = false;
            toolTip.Show("接続先またはユーザー名が変わったので、パスワードを消しました。", txtPassword, 0, txtPassword.Height + 2, 4000);
        }

        var hostKeyId = $"{txtHost.Text.Trim()}:{(int)numPort.Value}";
        if (!string.Equals(hostKeyId, _hostKeysFor, StringComparison.OrdinalIgnoreCase))
        {
            StoreHostKeys();
            _hostKeysFor = hostKeyId;
            ShowHostKeys();
        }

        UpdateLoginNotes();

        // パスワードを消した間は、ふだんの依存の更新を飛ばしている (_loading)。消した後の状態で、欄の有効・無効を合わせ直す
        // (パスワードが空なのに「この PC に保存する」を押せる、を残さない)。
        UpdateDependencies();
    }

    private void pathInput_Changed(object? sender, EventArgs e)
    {
        if (!_loading)
        {
            UpdatePathPreview();
        }
    }

    /// <summary>入力から決まる実際の保存先を見せる (開始・テスト・「保存先を開く」が同じ決め方を使う)。</summary>
    private void UpdatePathPreview()
    {
        var effective = SettingsRules.ResolveLocalDirectory(txtLocal.Text, txtRemote.Text, chkSubfolder.Checked);
        txtEffective.Text = effective.Length == 0 ? "(保存先を指定すると、ここに表示されます)" : effective;
        lblEffectiveWarning.Text = SettingsRules.SubfolderWarning(txtLocal.Text, txtRemote.Text, chkSubfolder.Checked) ?? string.Empty;
    }

    private void transfer_Changed(object? sender, EventArgs e) => UpdateTransferTotal();

    private void UpdateTransferTotal()
    {
        // 1 本にまとめるときは、監視の本体が同時の転送を 2 件までに抑える (WatcherController.MaxSingleConnectionTransfers)。
        var single = SharingAt(cmbSharing.SelectedIndex) == ConnectionSharing.Single;
        var total = single ? Math.Min((int)numConcurrency.Value, 2) : (int)numConcurrency.Value * (int)numConnections.Value;
        lblTotal.Text = $"= 最大 {total} 件を同時に";
        lblConnectionsNote.Text = single
            ? "「接続と認証」で「1 本にまとめる」を選んでいるので、転送用の接続数は使いません (同時に転送するのは 2 件まで)。"
            : "通常は 2 × 1。転送待ちが増え続けるときだけ上げます (このほかに監視用の接続を 1 本使います)。";
    }

    // ---------------------------------------------------------------- 保存とキャンセル

    /// <summary>
    /// 入力を検証して、設定ファイルへ確定する。画面には何も出さない (出すのは呼び出し側)。
    /// </summary>
    /// <param name="problems">入力の誤り。1 つでもあれば保存はしていない。</param>
    /// <returns>保存を試みた結果。入力に誤りがあって保存を試みなかったときは null。</returns>
    internal SettingsSaveResult? TrySave(out IReadOnlyList<SettingsProblem> problems)
    {
        var toSave = BuildSettingsToSave(out problems);
        if (toSave is null)
        {
            return null;
        }

        var before = _store.Current.Clone();
        var result = _store.Commit(toSave);
        if (result.Ok)
        {
            LogSaved(before, toSave, persisted: true);
            AdoptSecrets(toSave);
        }
        else
        {
            _log.Warn($"設定を保存できませんでした: {result.Problem}");
        }

        return result;
    }

    /// <summary>
    /// 設定を確定したことと、変わった項目と前後の値を、ログに残す。パスワードとパスフレーズは、欄を変えたかどうかだけ (値も長さも書かない)。
    /// </summary>
    private void LogSaved(AppSettings before, AppSettings saved, bool persisted)
    {
        var changes = UiLog.SettingsChanges(before, saved);
        if (!_watching)
        {
            if (txtPassword.Text != _baselinePassword)
            {
                changes.Add("パスワードの欄: 変えました (値は書きません)");
            }

            if (txtPassphrase.Text != _baselinePassphrase)
            {
                changes.Add("秘密鍵のパスフレーズの欄: 変えました (値は書きません。保存もしません)");
            }
        }

        var how = persisted ? "設定を保存しました" : "設定を保存できなかったので、利用者の選択で、保存せずに今回だけ使います";
        _log.Info($"{how}{(_watching ? " (監視中なので「表示」だけ)" : string.Empty)}: 変わった項目 {changes.Count} 件{(changes.Count > 0 ? " — " + string.Join(" / ", changes) : string.Empty)}");
    }

    private AppSettings? BuildSettingsToSave(out IReadOnlyList<SettingsProblem> problems)
    {
        AppSettings toSave;
        List<SettingsProblem> found;
        if (_watching)
        {
            // 監視中に変えられるのは「表示」の項目だけ。ほかは確定済みの設定のまま書く。
            toSave = _store.Current.Clone();
            toSave.ViewerPath = txtViewer.Text.Trim();
            toSave.AlwaysOnTop = chkAlwaysOnTop.Checked;
            toSave.PreventSleep = chkPreventSleep.Checked;
            found = [.. SettingsRules.ValidateForSave(toSave).Where(p => p.Field == SettingsField.Viewer)];
        }
        else
        {
            toSave = ReadDraft(out found).Clone();
            found.AddRange(SettingsRules.ValidateForSave(toSave));

            // パスワードは、いまの接続先のためのものだけを保存の対象にする (保存を選んでいなければ、ここで消える)。
            toSave.SetPassword(_password.For(toSave.CurrentTarget));
        }

        problems = found;
        return found.Count > 0 ? null : toSave;
    }

    /// <summary>確定した設定に合わせて、この起動の間だけ覚えておく秘密を更新する。</summary>
    private void AdoptSecrets(AppSettings saved)
    {
        if (!_watching)
        {
            _secrets.SetPassword(_password.For(saved.CurrentTarget), saved.CurrentTarget);
            _secrets.Passphrase = txtPassphrase.Text;
        }

        _saved = true;
    }

    private void btnSave_Click(object? sender, EventArgs e)
    {
        if (_busy)
        {
            return;
        }

        _log.Debug("設定の画面で [保存] が押されました。");
        var toSave = BuildSettingsToSave(out var problems);
        if (toSave is null)
        {
            ShowProblem(problems[0]);
            return;
        }

        // 監視を始めるのに要る項目が空のまま。途中まで入れて保存することもできるが、気付かずに閉じないよう、まず知らせる
        // (既定は「入力に戻る」。戻ったら、足りない欄へ移る)。
        if (!_watching && MissingForStart(toSave) is { Count: > 0 } missing)
        {
            var back = new TaskDialogButton("入力に戻る");
            var anyway = new TaskDialogButton("このまま保存する");
            var choice = UiLog.Ask(this, new TaskDialogPage
            {
                Caption = "設定",
                Heading = "まだ入力していない項目があります",
                Text = string.Join("\r\n", missing.Select(p => "・" + p.Message))
                       + "\r\n\r\nこのままでも保存できますが、監視は始められません。",
                Icon = TaskDialogIcon.Warning,
                Buttons = { back, anyway },
                DefaultButton = back,
                AllowCancel = true,
            }, _log, "保存の確認 (まだ入力していない項目)");
            if (choice != anyway)
            {
                FocusProblem(missing[0]);
                return;
            }
        }

        var before = _store.Current.Clone();
        while (true)
        {
            var result = _store.Commit(toSave);
            if (result.Ok)
            {
                LogSaved(before, toSave, persisted: true);
                AdoptSecrets(toSave);
                if (result.BackupPath is { } backup)
                {
                    MessageBox.Show(this, $"設定を保存しました。\r\n\r\n読めなかった元の設定ファイルは、次の名前で残してあります:\r\n{backup}", "設定", MessageBoxButtons.OK, MessageBoxIcon.Information);
                }

                break;
            }

            // 保存できなかった。入力は残したまま、理由を見せて選んでもらう。
            _log.Warn($"設定を保存できませんでした: {result.Problem}");
            var retry = new TaskDialogButton("もう一度保存する");
            var useOnce = new TaskDialogButton("保存せずに、今回だけこの設定を使う");
            var back = new TaskDialogButton("設定画面に戻る");
            var choice = UiLog.Ask(this, new TaskDialogPage
            {
                Caption = "設定",
                Heading = "設定を保存できませんでした",
                Text = $"{result.Problem}\r\n\r\n入力した内容は、この画面に残っています。\r\n"
                       + "「今回だけこの設定を使う」を選ぶと、アプリを終了するまでこの設定で動きますが、次に起動したときには元に戻ります。",
                Icon = TaskDialogIcon.Warning,
                Buttons = { retry, useOnce, back },
                DefaultButton = back,
            }, _log, "設定を保存できなかったときの選択");
            if (choice == retry)
            {
                continue;
            }

            if (choice != useOnce)
            {
                return;
            }

            _store.UseWithoutSaving(toSave);
            LogSaved(before, toSave, persisted: false);
            AdoptSecrets(toSave);
            break;
        }

        DialogResult = DialogResult.OK;
        Close();
    }

    /// <summary>監視を始めるのに要るのに、まだ入っていない項目 (サーバー・ユーザー名・サーバー側のフォルダ・保存先)。</summary>
    internal static IReadOnlyList<SettingsProblem> MissingForStart(AppSettings settings) =>
        [.. SettingsRules.ValidateForConnection(settings), .. SettingsRules.ValidateForWatch(settings)];

    /// <summary>
    /// 開いたら、この項目の欄へ移る (小窓で [監視開始] を押したが、設定が足りなかったとき)。
    /// </summary>
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    internal SettingsProblem? InitialProblem { get; set; }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        if (InitialProblem is { } problem && !_watching)
        {
            FocusProblem(problem);
        }
    }

    /// <summary>その項目の欄のあるタブを開いて、カーソルを置く (知らせは、呼び出し側が済ませている)。</summary>
    internal void FocusProblem(SettingsProblem problem)
    {
        var (tab, control) = Locate(problem);
        tabControl.SelectedTab = tab;
        control.Focus();
    }

    /// <summary>入力の誤りを見せ、その欄のあるタブを開いてカーソルを置く。</summary>
    private void ShowProblem(SettingsProblem problem)
    {
        var (tab, control) = Locate(problem);
        tabControl.SelectedTab = tab;
        _log.Debug($"設定の画面で、入力の誤りを知らせます ({problem.Field}): {problem.Message}");
        MessageBox.Show(this, problem.Message, "入力を確認してください", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        control.Focus();
    }

    /// <summary>いま開いているタブの名前 (試験用)。</summary>
    internal string SelectedTabName => tabControl.SelectedTab?.Name ?? string.Empty;

    private (TabPage Tab, Control Control) Locate(SettingsProblem problem)
    {
        var (tab, control) = problem.Field switch
        {
            SettingsField.Host => (tabConnection, (Control)txtHost),
            SettingsField.Port => (tabConnection, numPort),
            SettingsField.UserName => (tabConnection, txtUser),
            SettingsField.Password => (tabConnection, txtPassword),
            SettingsField.PrivateKey => (tabConnection, txtKey),
            SettingsField.HostKeys => (tabConnection, txtHostKeys),
            SettingsField.RemotePath => (tabFolders, txtRemote),
            SettingsField.LocalDirectory => (tabFolders, txtLocal),
            SettingsField.FilePattern => (tabFolders, txtPattern),
            SettingsField.ExcludePattern => (tabFolders, txtExclude),
            SettingsField.ExpectedSize => (tabWatch, cmbExpected),
            SettingsField.Transfer => (tabWatch, numConcurrency),
            SettingsField.Viewer => (tabDisplay, txtViewer),
            _ => (tabControl.SelectedTab!, tabControl),
        };
        return (tab, control);
    }

    private void SettingsForm_FormClosing(object? sender, FormClosingEventArgs e)
    {
        if (_busy)
        {
            // 鍵の確認や接続テストの途中。操作を打ち切り、それが片付いてから閉じる
            // (閉じた後の画面に、遅れて結果が届くことがないように)。
            e.Cancel = true;
            _closeWhenIdle = true;
            _lifetime.Cancel();
            return;
        }

        // Windows の終了などで閉じられるときは、確認で引き止めない。
        var asked = e.CloseReason is CloseReason.UserClosing or CloseReason.None;
        if (!_saved && asked && IsDirty())
        {
            var discard = new TaskDialogButton("保存せずに閉じる");
            var back = new TaskDialogButton("編集に戻る");
            var choice = UiLog.Ask(this, new TaskDialogPage
            {
                Caption = "設定",
                Heading = "保存していない変更があります",
                Text = "このまま閉じると、この画面で変更した内容は捨てられます。",
                Icon = TaskDialogIcon.Warning,
                Buttons = { discard, back },
                DefaultButton = back,
            }, _log, "保存していない変更の確認");
            if (choice != discard)
            {
                e.Cancel = true;
                DialogResult = DialogResult.None;
                return;
            }
        }

        _log.Debug(_saved ? "設定の画面を閉じました (保存しました)。" : "設定の画面を閉じました (保存していません)。");
        _lifetime.Cancel();
    }

    // ---------------------------------------------------------------- 参照とテスト (編集中の値で動く。保存はしない)

    private void SetBusy(bool busy)
    {
        _busy = busy;
        UseWaitCursor = busy;
        tabControl.Enabled = !busy;
        btnSave.Enabled = !busy;
        btnCancel.Enabled = !busy;
        if (!busy)
        {
            // 接続の操作が終わった。サーバーの案内を出していたら、上の案内の行を元に戻す。覚えた質問の数も、変わったかもしれない。
            if (_bannerBeforeNotice is { } before)
            {
                lblBanner.Text = before.Text;
                lblBanner.ForeColor = before.Color;
                _bannerBeforeNotice = null;
            }

            UpdateLoginNotes();
        }

        if (!busy && _closeWhenIdle)
        {
            _closeWhenIdle = false;
            BeginInvoke(Close);
        }
    }

    /// <summary>
    /// 編集中の値から接続の指定を組み立てる。足りないものがあれば知らせて null を返す。
    /// 秘密鍵がパスフレーズで保護されていれば、ここで尋ねる。
    /// </summary>
    internal ConnectionSettings? PrepareConnection()
    {
        var draft = ReadDraft(out _);
        var password = _password.For(draft.CurrentTarget);
        var problems = new List<SettingsProblem>();
        problems.AddRange(SettingsRules.ValidateForSave(draft).Where(p => p.Field is SettingsField.Host or SettingsField.Port or SettingsField.PrivateKey));
        problems.AddRange(SettingsRules.ValidateForConnection(draft));
        if (problems.Count > 0)
        {
            ShowProblem(problems[0]);
            return null;
        }

        var passphrase = txtPassphrase.Text;
        if (!ConnectionUi.EnsurePassphrase(this, draft.PrivateKeyPath, ref passphrase))
        {
            return null;
        }

        txtPassphrase.Text = passphrase;

        // サーバーの質問は、質問の画面で尋ねる。答えた内容は、小窓 (監視) と同じ入れ物に覚える
        // (テストで答えた直後に監視を始めたときに、同じ質問をもう一度尋ねないため)。
        var identity = AuthenticationMemories.IdentityOf(draft);
        _prompter.ClearNotice();
        return SettingsRules.BuildConnection(
            draft,
            password,
            passphrase,
            prompt => _lifetime.IsCancellationRequested ? null : _prompter.Ask(prompt, identity),
            notice => OnServerNotice(notice, identity),
            _memories.For(identity));
    }

    /// <summary>
    /// 接続の途中にサーバーが出した案内 (「スマートフォンで承認してください」など) を、待っている間に読めるよう、上の案内の行に出す。
    /// 通信のスレッドから呼ばれる。
    /// </summary>
    private void OnServerNotice(AuthenticationNotice notice, string identity)
    {
        _prompter.Notice(notice, identity);
        if (notice.IsBanner || ServerText.OneLine(notice.Text, 200) is not { Length: > 0 } text)
        {
            return;
        }

        try
        {
            if (!IsDisposed && IsHandleCreated)
            {
                BeginInvoke(() =>
                {
                    if (_busy && !IsDisposed)
                    {
                        _bannerBeforeNotice ??= (lblBanner.Text, lblBanner.ForeColor);
                        lblBanner.Text = "サーバーからの案内: " + text;
                        lblBanner.ForeColor = SystemColors.ControlText;
                    }
                });
            }
        }
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException)
        {
            // 閉じている最中。
        }
    }

    // サーバーの案内を出す前の、上の案内の行の内容 (接続の操作が終わったら戻す)。
    private (string Text, Color Color)? _bannerBeforeNotice;

    /// <summary>
    /// 初めて見るホスト鍵なら、利用者に照合してもらい、編集中の写しに仮登録する ([保存] を押すまで、設定ファイルには書かない)。
    /// </summary>
    /// <returns>信頼済みの鍵で接続できる指定。利用者がやめた・接続できなかったら null。</returns>
    private async Task<ConnectionSettings?> EnsureHostKeyAsync(ConnectionSettings connection)
    {
        var (ok, accepted) = await _ui.CheckHostKeyAsync(this, connection);
        if (!ok)
        {
            return null;
        }

        if (accepted is null)
        {
            return connection;
        }

        _draft.TrustFingerprint(accepted.DisplaySha256);
        _hostKeysFor = _draft.HostKeyId;
        ShowHostKeys();
        lblHostKeysNote.Text = "いま照合した鍵を仮に登録しました。[保存] で確定し、[キャンセル] で取り消します。";
        return connection with { TrustedHostKeyFingerprints = [.. _draft.TrustedFingerprintsForCurrentHost()] };
    }

    /// <summary>
    /// サーバー側のフォルダを、サーバーに接続して一覧から選ぶ。
    /// (フォルダの場所を番号などから組み立てないので、施設側のフォルダの構成が変わっても、そのまま選べる。)
    /// </summary>
    private async void btnBrowseRemote_Click(object? sender, EventArgs e)
    {
        if (_busy || PrepareConnection() is not { } connection)
        {
            return;
        }

        SetBusy(true);
        try
        {
            if (await EnsureHostKeyAsync(connection) is not { } trusted)
            {
                return;
            }

            // 対象の数え方を監視の本体とそろえるため、ファイル名の条件と、リンクを取得するかどうかも渡す。
            var start = txtRemote.Text.Trim();
            _log.Info($"利用者の操作: [サーバーを参照] ({trusted.Identity}、初めのフォルダ {(start.Length == 0 ? "(空欄)" : start)})");
            using var dialog = new RemoteFolderDialog(_factory, trusted, start, SettingsRules.NormalizePattern(txtPattern.Text), chkFollowLinks.Checked, SettingsRules.NormalizeExclude(txtExclude.Text));
            var chosen = dialog.ShowDialog(this) == DialogResult.OK;
            ApplyBrowseResult(chosen ? dialog.SelectedPath : null, dialog.AddedExcludes, dialog.ExcludePattern);
        }
        finally
        {
            SetBusy(false);
        }
    }

    /// <summary>
    /// サーバーの参照を閉じた後の処理。フォルダが選ばれていれば、取得元に入れる。
    /// 一覧でファイルを右クリックして、取得しないファイルの名前に足していれば、フォルダを選ばずに閉じても欄に入れる。
    /// どちらも保存はしない ([保存] で確定し、[キャンセル] で取り消す)。
    /// </summary>
    /// <param name="selected">選ばれたフォルダ (選ばずに閉じたなら null)。</param>
    /// <param name="added">右クリックで足した名前 (足していなければ空)。</param>
    /// <param name="exclude">足した後の、取得しないファイルの名前の条件。</param>
    internal void ApplyBrowseResult(string? selected, IReadOnlyList<string> added, string exclude)
    {
        if (added.Count > 0)
        {
            txtExclude.Text = exclude;
            lblExcludeNote.Text = "サーバーの参照で足しました。[保存] で確定します。";
            _log.Info($"サーバーの参照で、取得しないファイルの名前に足しました (まだ保存していません): {string.Join(" / ", added)}");
        }

        if (selected is { Length: > 0 })
        {
            _log.Info($"サーバーの参照で、フォルダを選びました: {selected}");
            txtRemote.Text = selected;
            UpdatePathPreview();
        }
        else
        {
            _log.Info("サーバーの参照を、フォルダを選ばずに閉じました。");
        }
    }

    private async void btnTest_Click(object? sender, EventArgs e)
    {
        if (_busy || PrepareConnection() is not { } connection)
        {
            return;
        }

        // 画像を開くアプリが見つからないことは、接続にも取得にも関係が無いので、テストを止める理由にしない ([保存] のときに知らせる)。
        var draft = ReadDraft(out var problems);
        problems.AddRange(SettingsRules.ValidateForSave(draft).Where(p => p.Field != SettingsField.Viewer));
        problems.AddRange(SettingsRules.ValidateForWatch(draft));
        if (problems.Count > 0)
        {
            ShowProblem(problems[0]);
            return;
        }

        SetBusy(true);
        try
        {
            if (await EnsureHostKeyAsync(connection) is not { } trusted)
            {
                return;
            }

            var options = SettingsRules.BuildOptions(draft, trusted);
            var invalid = WatcherController.Validate(options);
            if (invalid.Count > 0)
            {
                _log.Debug("接続テストの前の確かめで、入力の誤りを知らせます: " + string.Join(" / ", invalid));
                MessageBox.Show(this, string.Join("\r\n", invalid), "入力を確認してください", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            await _ui.RunTestAsync(this, options);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void btnBrowseLocal_Click(object? sender, EventArgs e)
    {
        if (Directory.Exists(txtLocal.Text))
        {
            folderBrowserDialog.SelectedPath = txtLocal.Text;
        }

        if (folderBrowserDialog.ShowDialog(this) == DialogResult.OK)
        {
            txtLocal.Text = folderBrowserDialog.SelectedPath;
            UpdatePathPreview();
        }
    }

    private void btnKeyBrowse_Click(object? sender, EventArgs e)
    {
        openFileDialog.Title = "秘密鍵のファイルを選んでください";
        openFileDialog.Filter = "すべてのファイル (*.*)|*.*";
        openFileDialog.FileName = string.Empty;
        var sshDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh");
        if (Directory.Exists(sshDirectory))
        {
            openFileDialog.InitialDirectory = sshDirectory;
        }

        if (openFileDialog.ShowDialog(this) == DialogResult.OK)
        {
            txtKey.Text = openFileDialog.FileName;
        }
    }

    private void btnManual_Click(object? sender, EventArgs e) =>
        BundledDocs.OpenManual(this, Path.GetDirectoryName(Path.GetFullPath(AppSettings.LogDirectory)) ?? AppSettings.StateDirectory, _log);

    private void btnViewerBrowse_Click(object? sender, EventArgs e)
    {
        openFileDialog.Title = "画像を開くアプリを選んでください";
        openFileDialog.Filter = "アプリ (*.exe)|*.exe|すべてのファイル (*.*)|*.*";
        openFileDialog.FileName = string.Empty;
        if (openFileDialog.ShowDialog(this) == DialogResult.OK)
        {
            txtViewer.Text = openFileDialog.FileName;
        }
    }
}
