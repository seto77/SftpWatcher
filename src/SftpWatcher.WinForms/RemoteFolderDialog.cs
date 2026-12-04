using SftpWatcher.Core;
using SftpWatcher.Core.Sftp;

namespace SftpWatcher.WinForms;

/// <summary>
/// サーバーに接続して、監視するリモートのフォルダを一覧から選ぶダイアログ。
/// </summary>
/// <remarks>
/// フォルダの場所を番号などから組み立てないので、施設側のディレクトリ構成が変わっても、そのまま選べる。
/// 行うのは一覧の取得だけで、サーバー側は何も変更しない。
/// Windows のエクスプローラーに慣れた人が迷わないよう、フォルダと一緒に中のファイルも見せ (取得の対象かどうかも分かる)、
/// いまいる場所を、階層ごとに押して戻れる形 (パンくず) で出す。フォルダは、中へ入ってから選んでも、一覧で選んでからボタンを押してもよい。
/// ファイルを右クリックすると、その名前を設定の「取得しないファイルの名前」に足せる (2026-12-05 作者の依頼。足した名前は、設定画面の [保存] で確定する)。
/// </remarks>
internal sealed class RemoteFolderDialog : Form
{
    /// <summary>
    /// 一覧に出すファイルの上限。数万件あるフォルダで画面が固まらないよう、新しい順にここまでを見せ、残りは件数だけを出す
    /// (フォルダは選ぶ相手なので、全部見せる)。
    /// </summary>
    internal const int FileRowLimit = 100;

    private enum RowKind
    {
        Folder,
        File,
        More,
    }

    private readonly ISftpSessionFactory _factory;
    private readonly ConnectionSettings _connection;

    // 取得するファイルの名前の条件 (設定の「取得するファイルの名前」)。
    private readonly string _pattern;

    // 取得の条件だけで、除外を当てない照合。対象外のファイルのうち、取得しないファイルの名前に合って外れたものを言い分ける。
    private readonly FileNameFilter _patternOnly;

    // 取得しないファイルの名前の条件。右クリックで名前を足すと変わる。
    private string _exclude;

    // 取得するかどうかの照合 (取得の条件と除外)。除外に名前を足したら作り直す。
    private FileNameFilter _filter;

    // 右クリックで、取得しないファイルの名前に足した名前 (足した順)。
    private readonly List<string> _added = [];

    // 一覧に出ているファイルの行のうち、取得の対象のものの名前。右クリックで足せるのは、これだけ。
    private readonly HashSet<string> _targetRows = new(StringComparer.Ordinal);

    // 一覧に出ているフォルダの、数の行 (状況の 2 行目)。
    private string _summary = string.Empty;

    // いちばん最近の読み込みが失敗したときの理由。
    private string? _failure;

    // 名前の合うシンボリックリンクを、監視が取得するか (設定の「シンボリックリンクも取得する」)。対象の数え方を、監視の本体とそろえる。
    private readonly bool _followSymlinks;

    // 移動に失敗して、前のフォルダの表示に戻った直後か。戻ったフォルダを、確かめずに確定させない。
    private string? _revertedFrom;
    private readonly string _initialPath;
    private readonly CancellationTokenSource _lifetime = new();

    private readonly Label _guide = new();
    private readonly LinkLabel _crumbs = new();
    private readonly TextBox _path = new();
    private readonly Button _go = new();
    private readonly Button _up = new();
    private readonly FileList _list = new();
    private readonly Label _status = new();
    private readonly Label _notice = new();
    private readonly Button _ok = new();
    private readonly Button _cancel = new();
    private readonly ToolTip _toolTip = new();
    private readonly ImageList _icons = new();
    private readonly ContextMenuStrip _fileMenu = new();
    private readonly ToolStripMenuItem _excludeItem = new();

    private ISftpSession? _session;
    private CancellationTokenSource? _loading;

    // 一覧に出ているフォルダ (読み終えて確かめたもの)。読み込みに失敗・中止しても、一覧と一緒にこのまま残す。
    private string _current = string.Empty;

    // 一覧に出ているフォルダにある、取得の対象の数 (通常のファイル + 名前の合うリンク)。
    private int _currentTargets;

    // 一覧に出ているフォルダにある、サブフォルダの数。
    private int _currentFolders;

    // 一覧に出ているフォルダにある、通常のファイルの数 (取得の対象でないものも)。
    private int _currentFiles;

    // パス欄をこちらで書き換えている間は、利用者の入力として扱わない。
    private bool _settingPath;

    public RemoteFolderDialog(ISftpSessionFactory factory, ConnectionSettings connection, string initialPath, string pattern)
        : this(factory, connection, initialPath, pattern, followSymlinks: true)
    {
    }

    /// <param name="factory">接続の作り方。</param>
    /// <param name="connection">接続の指定。</param>
    /// <param name="initialPath">最初に開くフォルダ。</param>
    /// <param name="pattern">取得するファイルの名前の条件。</param>
    /// <param name="followSymlinks">名前の合うシンボリックリンクも取得する設定か。</param>
    /// <param name="exclude">取得しないファイルの名前の条件 (空なら外すものは無い)。</param>
    public RemoteFolderDialog(ISftpSessionFactory factory, ConnectionSettings connection, string initialPath, string pattern, bool followSymlinks, string? exclude = null)
    {
        _followSymlinks = followSymlinks;
        _factory = factory;
        _connection = connection;
        _initialPath = initialPath;
        _pattern = pattern;
        _exclude = exclude ?? string.Empty;
        _filter = new FileNameFilter(_pattern, _exclude);
        _patternOnly = new FileNameFilter(_pattern);

        Text = $"サーバー側のフォルダを選ぶ — {connection.UserName}@{connection.Host}";
        StartPosition = FormStartPosition.CenterParent;
        MinimizeBox = false;
        ShowInTaskbar = false;
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(680, 540);
        MinimumSize = new Size(560, 420);

        _guide.Text = "取得するフォルダ (通常は実験のフォルダ) を開いて、下のボタンを押してください。\r\nフォルダはダブルクリックで開きます。一覧でフォルダを 1 回クリックしてから押すと、そのフォルダを選びます。";
        _guide.Location = new Point(12, 8);
        _guide.Size = new Size(656, 34);
        _guide.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

        _up.Text = "上へ";
        _up.Location = new Point(12, 48);
        _up.Size = new Size(56, 27);
        _up.Click += (_, _) => Navigate(ParentOf(UpFrom));

        _crumbs.Location = new Point(76, 53);
        _crumbs.Size = new Size(592, 18);
        _crumbs.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
        _crumbs.AutoSize = false;
        _crumbs.LinkBehavior = LinkBehavior.HoverUnderline;
        _crumbs.Text = string.Empty;
        _crumbs.LinkClicked += (_, e) =>
        {
            if (e.Link?.LinkData is string target)
            {
                Navigate(target);
            }
        };
        _crumbs.SizeChanged += (_, _) => ShowCrumbs();

        _path.Location = new Point(12, 82);
        _path.Size = new Size(590, 23);
        _path.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
        _path.TextChanged += (_, _) =>
        {
            if (_settingPath)
            {
                return;
            }

            // 利用者が書き換えた。読み込みの途中なら打ち切る (読み終えた結果で、書きかけのパスを上書きしないため)。
            _loading?.Cancel();
            UpdateButtons();
        };
        _path.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter)
            {
                e.SuppressKeyPress = true;
                Navigate(_path.Text.Trim());
            }
        };

        _go.Text = "移動";
        _go.Location = new Point(608, 80);
        _go.Size = new Size(60, 27);
        _go.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        _go.Click += (_, _) => Navigate(_path.Text.Trim());

        _list.Location = new Point(12, 114);
        _list.Size = new Size(656, 300);
        _list.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
        _list.View = View.Details;
        _list.FullRowSelect = true;
        _list.MultiSelect = false;
        _list.HideSelection = false;
        _list.SmallImageList = _icons;
        // 種類の列は、いちばん長い「対象外 (リンクは取得しない設定)」が切れない幅にする (名前の列から回す。合わせた幅は変えない)。
        _list.Columns.Add("名前", 235);
        _list.Columns.Add("種類", 175);
        _list.Columns.Add("更新日時", 130);
        _list.Columns.Add("大きさ", 84, HorizontalAlignment.Right);
        _list.ItemActivate += (_, _) =>
        {
            if (_list.SelectedItems.Count != 1)
            {
                return;
            }

            if (_list.SelectedItems[0].Tag is RowKind.Folder)
            {
                Navigate(Join(_current, _list.SelectedItems[0].Text));
            }
            else if (_list.SelectedItems[0].Tag is RowKind.File)
            {
                SetStatus($"{_current}\r\nファイルは選べません。選ぶのはフォルダです (通常は実験のフォルダ)。", error: false);
            }
        };
        _list.SelectedIndexChanged += (_, _) => UpdateButtons();

        // ファイルを右クリックすると、その名前を「取得しないファイルの名前」に足すメニューを出す (キーボードのメニューのキーでも、選んでいる行に出す)。
        // 右クリックした行を先に選ぶ (メニューは、選んでいる行のものを出す。メニューにも名前を出して、どのファイルかを見せる)。
        _list.MouseDown += (_, e) =>
        {
            if (e.Button == MouseButtons.Right && _list.HitTest(e.Location).Item is { } hit)
            {
                hit.Selected = true;
                hit.Focused = true;
            }
        };
        _excludeItem.Click += async (_, _) =>
        {
            if (_list.SelectedItems.Count == 1)
            {
                await ExcludeFileAsync(_list.SelectedItems[0].Text);
            }
        };
        _fileMenu.Items.Add(_excludeItem);
        _fileMenu.ShowItemToolTips = true;
        _fileMenu.Opening += (_, e) => e.Cancel = !PrepareFileMenu();
        _list.ContextMenuStrip = _fileMenu;

        _status.Location = new Point(12, 420);
        _status.Size = new Size(656, 34);
        _status.Anchor = AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
        _status.AutoEllipsis = true;

        // ファイルやフォルダの名前の & を、キーの印とみなさずに、そのまま出す (状況の行と知らせの両方)。
        _status.UseMnemonic = false;

        // 選ぼうとしているフォルダに取得の対象が 1 つも無いときの知らせ。見落とさないよう、状況の行とは別に、色を変えて出す。
        _notice.Location = new Point(12, 456);
        _notice.Size = new Size(656, 34);
        _notice.Anchor = AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
        _notice.ForeColor = Color.Firebrick;
        _notice.UseMnemonic = false;

        // 取得しないファイルの名前が長くて収まらないときは、末尾を「…」にする (マウスを乗せると全文が出る)。
        _notice.AutoEllipsis = true;

        _ok.Text = "表示中のフォルダを、監視するフォルダにする";
        _ok.Location = new Point(218, 498);
        _ok.Size = new Size(360, 30);
        _ok.Anchor = AnchorStyles.Bottom | AnchorStyles.Right;
        _ok.Enabled = false;
        _ok.Click += async (_, _) => await ChooseAsync(ConfirmEmptyFolder);

        _cancel.Text = "キャンセル";
        _cancel.Location = new Point(584, 498);
        _cancel.Size = new Size(84, 30);
        _cancel.Anchor = AnchorStyles.Bottom | AnchorStyles.Right;
        _cancel.DialogResult = DialogResult.Cancel;

        _toolTip.AutoPopDelay = 20000;
        _toolTip.SetToolTip(_up, "1 つ上のフォルダへ移ります。");
        _toolTip.SetToolTip(_crumbs, "いま表示しているフォルダの場所です。途中の名前を押すと、そのフォルダへ戻れます。");
        _toolTip.SetToolTip(_path, "フォルダの場所を直接入力して Enter キー (または「移動」) で、そのフォルダを表示します。/ で始まる場所を入力します。");
        _toolTip.SetToolTip(_go, "左に入力した場所のフォルダを表示します。");
        _toolTip.SetToolTip(_list, $"フォルダをダブルクリックすると、中へ入ります。\r\nファイルは、新しい順に {FileRowLimit} 個までを見せています (取得の対象かどうかは「種類」の列で分かります)。\r\n"
            + "ファイルを右クリックすると、そのファイルを、取得しないファイルとして登録できます。");
        _toolTip.SetToolTip(_ok, "このフォルダを、取得元として設定画面に入れます。\r\n一覧でフォルダを選んでいればそのフォルダ、選んでいなければ表示中のフォルダが対象です。");
        _toolTip.SetToolTip(_cancel, "フォルダを選ばずに閉じます。");

        Controls.AddRange([_guide, _up, _crumbs, _path, _go, _list, _status, _notice, _ok, _cancel]);
        CancelButton = _cancel;
    }

    /// <summary>選ばれたフォルダの絶対パス。</summary>
    public string? SelectedPath { get; private set; }

    /// <summary>取得しないファイルの名前の条件 (右クリックで足した名前を含む)。</summary>
    public string ExcludePattern => _exclude;

    /// <summary>右クリックで、取得しないファイルの名前に足した名前 (足した順。足していなければ空)。</summary>
    public IReadOnlyList<string> AddedExcludes => _added;

    /// <summary>
    /// 開発用 (画面の撮影) と試験用: 接続済みのセッションを先に渡しておく (渡してあれば、表示のときに接続し直さない)。
    /// </summary>
    internal void UseSession(ISftpSession session) => _session = session;

    /// <summary>開発用の撮影のときは、開いてもフォーカスを取らない (ふだんは、ふつうに前面へ出る)。</summary>
    protected override bool ShowWithoutActivation => Screenshot.Active;

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);

        // 一覧の列の幅とアイコンの大きさは、自動では画面の拡大率に追随しないので、ここで合わせる。
        var scale = DeviceDpi / 96f * Screenshot.ExtraScale;
        foreach (ColumnHeader column in _list.Columns)
        {
            column.Width = (int)Math.Round(column.Width * scale);
        }

        LoadIcons((int)Math.Round(16 * scale));
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);

        // 表示の拡大率が違う画面へ移った。一覧の列の幅とアイコンは自動では追随しないので、同じ比率で合わせる。
        if (e.DeviceDpiOld > 0 && e.DeviceDpiNew != e.DeviceDpiOld)
        {
            var factor = e.DeviceDpiNew / (float)e.DeviceDpiOld;
            foreach (ColumnHeader column in _list.Columns)
            {
                column.Width = (int)Math.Round(column.Width * factor);
            }

            LoadIcons((int)Math.Round(16 * e.DeviceDpiNew / 96f * Screenshot.ExtraScale));
        }
    }

    /// <summary>フォルダ・ファイル・リンクの、Windows 標準のアイコンを用意する (取れなければ、アイコン無しで続ける)。</summary>
    private void LoadIcons(int size)
    {
        try
        {
            _icons.Images.Clear();
            _icons.ColorDepth = ColorDepth.Depth32Bit;
            _icons.ImageSize = new Size(size, size);
            Add("folder", StockIconId.Folder, StockIconOptions.SmallIcon);
            Add("file", StockIconId.DocumentNoAssociation, StockIconOptions.SmallIcon);
            Add("folder-link", StockIconId.Folder, StockIconOptions.SmallIcon | StockIconOptions.LinkOverlay);
            Add("file-link", StockIconId.DocumentNoAssociation, StockIconOptions.SmallIcon | StockIconOptions.LinkOverlay);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or System.Runtime.InteropServices.ExternalException)
        {
            _icons.Images.Clear();
        }

        void Add(string key, StockIconId id, StockIconOptions options)
        {
            using var icon = SystemIcons.GetStockIcon(id, options);
            _icons.Images.Add(key, icon);
        }
    }

    protected override async void OnShown(EventArgs e)
    {
        base.OnShown(e);
        SetStatus("接続しています…", error: false);
        try
        {
            if (_session is null)
            {
                var created = _factory.Create(_connection);
                _session = created;
                await created.ConnectAsync(_lifetime.Token);
            }

            var session = _session;

            // 前に指定していたフォルダがあればそこから、無ければログイン直後の場所 (ふつうはホーム) から始める。
            var start = _initialPath.StartsWith('/') ? _initialPath : session.InitialDirectory ?? "/";
            if (!await LoadAsync(start) && start != (session.InitialDirectory ?? "/"))
            {
                // 前に指定していたフォルダがもう無い、など。ログイン直後の場所からやり直す。
                await LoadAsync(session.InitialDirectory ?? "/");
            }
        }
        catch (OperationCanceledException)
        {
            // 閉じられた。
        }
        catch (Exception ex) when (ex is SftpWatcherException or System.Net.Sockets.SocketException)
        {
            SetStatus(ex.Message, error: true);
        }
    }

    private async void Navigate(string path) => await NavigateAsync(path);

    /// <summary>指定したフォルダへ移る (パンくず・「上へ」・「移動」・ダブルクリックで共通)。</summary>
    internal async Task NavigateAsync(string path)
    {
        if (_session is null || path.Length == 0)
        {
            return;
        }

        if (!path.StartsWith('/'))
        {
            SetStatus("フォルダは / で始まる絶対パスで指定してください。", error: true);
            return;
        }

        try
        {
            await LoadAsync(path);
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>「上へ」の起点。一覧に出ているフォルダ。まだ 1 つも読めていなければ、パス欄の内容。</summary>
    private string UpFrom => _current.Length > 0 ? _current : Normalize(_path.Text.Trim());

    /// <summary>一覧で選んでいるフォルダの名前 (フォルダを選んでいなければ null)。</summary>
    private string? SelectedFolderName =>
        _list.SelectedItems.Count == 1 && _list.SelectedItems[0].Tag is RowKind.Folder ? _list.SelectedItems[0].Text : null;

    /// <summary>
    /// 選べるのは、一覧に出ているフォルダだけ (パス欄がそれと同じで、読み込みの途中でもないとき)。
    /// 入力しただけ・読んでいる途中・読めなかったフォルダを、確かめないまま選ばせない。
    /// </summary>
    private void UpdateButtons()
    {
        _ok.Enabled = _loading is null && _current.Length > 0 && _path.Text == _current;
        _up.Enabled = UpFrom != "/";

        // ボタンには、押すとどのフォルダが選ばれるのかを書く。
        var name = SelectedFolderName ?? (_current.Length == 0 ? null : LastName(_current));
        _ok.Text = name is null
            ? "表示中のフォルダを、監視するフォルダにする"
            : $"『{StatusText.EllipsizeMiddle(name, 26)}』を、監視するフォルダにする";
    }

    private void SetPath(string path)
    {
        _settingPath = true;
        try
        {
            _path.Text = path;
        }
        finally
        {
            _settingPath = false;
        }
    }

    /// <summary>フォルダの中身を読み、サブフォルダとファイルを一覧に出す。読めたら true。</summary>
    /// <remarks>
    /// 読めなかったとき・途中でやめたときは、前に読めていたフォルダと一覧をそのまま残す
    /// (一覧を先に消してしまうと、開けないフォルダを 1 回選んだだけで、戻る手段がパスの手入力しか無くなる)。
    /// </remarks>
    private async Task<bool> LoadAsync(string path)
    {
        if (_session is not { } session)
        {
            return false;
        }

        // 前の読み込みが終わっていなければ打ち切る (大きなフォルダを読んでいる途中で別のフォルダへ移ったとき)。
        _loading?.Cancel();
        path = Normalize(path);
        using var loading = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _loading = loading;

        // 読んでいる間、一覧は前のフォルダのまま。パス欄と食い違うので、一覧は操作できないようにしておく。
        SetPath(path);
        _list.Enabled = false;
        UpdateButtons();
        SetStatus($"{path} を読んでいます…", error: false);
        UseWaitCursor = true;

        var folders = new List<RemoteEntry>();

        // ファイルは、新しい順に上限までだけを持つ (数万件を全部は持たない)。いちばん古いものが先頭に来る並びにして、あふれたら捨てる。
        var newest = new PriorityQueue<(RemoteEntry Entry, bool Target), (DateTime Modified, string Name)>(
            Comparer<(DateTime Modified, string Name)>.Create((a, b) =>
                a.Modified != b.Modified ? a.Modified.CompareTo(b.Modified) : string.CompareOrdinal(b.Name, a.Name)));
        int files = 0, matching = 0, matchingLinks = 0, unknown = 0, subfolders = 0;
        string? failure = null;
        var canceled = false;
        var superseded = false;
        try
        {
            await foreach (var entry in session.ListDirectoryAsync(path, 16, loading.Token))
            {
                if (entry.Name is "." or "..")
                {
                    continue;
                }

                switch (entry.Kind)
                {
                    case RemoteEntryKind.Symlink when _filter.IsMatch(entry.Name):
                        // 取得の対象の名前を持つリンクは、ファイルを指すリンクとして数える
                        // (中身がリンクばかりのフォルダで、1 万件のリンクをフォルダの候補として並べないため)。
                        // 取得の対象になるのは、設定でリンクを取得することにしているときだけ (監視の本体と同じ)。
                        matchingLinks++;
                        Keep(entry, target: _followSymlinks);
                        break;
                    case RemoteEntryKind.Unknown when _filter.IsMatch(entry.Name):
                        // サーバーが種類を返さなかったもの。監視の本体は、1 件ずつ問い合わせて、ファイルなら取得する。
                        // ここでは問い合わせないので、「対象かもしれないもの」として数える (対象 0 件とは言わない)。
                        unknown++;
                        Keep(entry, target: true);
                        break;
                    case RemoteEntryKind.Unknown: // フォルダかもしれないので、候補として見せる
                    case RemoteEntryKind.Directory:
                        // 監視は、この中も取得する (Run のフォルダなど)。
                        subfolders++;
                        folders.Add(entry);
                        break;
                    case RemoteEntryKind.Symlink: // リンクの先がフォルダかもしれないので、候補として見せる (監視は、リンクの中へは入らない)
                        folders.Add(entry);
                        break;
                    case RemoteEntryKind.File:
                        files++;
                        var match = _filter.IsMatch(entry.Name);
                        if (match)
                        {
                            matching++;
                        }

                        Keep(entry, match);
                        break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            canceled = true;
        }
        catch (RemoteNotFoundException)
        {
            failure = $"{path} はありません (または、フォルダではありません)。";
        }
        catch (RemoteAccessDeniedException)
        {
            failure = $"{path} を読む権限がありません。";
        }
        catch (SftpWatcherException ex)
        {
            failure = ex.Message;
        }
        finally
        {
            // 想定していない例外で抜けるときも、読み込み中の表示のまま取り残さない。
            if (ReferenceEquals(_loading, loading))
            {
                _loading = null;
                if (!IsDisposed)
                {
                    UseWaitCursor = false;
                    _list.Enabled = true;
                }
            }
            else
            {
                // 次の読み込みがもう始まっている。画面はそちらのもの。
                superseded = true;
            }
        }

        if (superseded || IsDisposed || _lifetime.IsCancellationRequested)
        {
            throw new OperationCanceledException(loading.Token);
        }

        // 打ち切った読み込みが、たまたま別の失敗で終わることもある。どちらも「やめた」として扱う。
        canceled |= loading.IsCancellationRequested;
        if (canceled)
        {
            // 読んでいる途中で、利用者がパス欄を書き換えた。書きかけのパスはそのままにする。
            UpdateButtons();
            SetStatus(_current.Length > 0
                ? $"読み込みを中止しました。一覧は {_current} のままです。\r\nEnter キーか「移動」で、入力したフォルダを読みます。"
                : "読み込みを中止しました。Enter キーか「移動」で、入力したフォルダを読みます。", error: false);
            throw new OperationCanceledException(loading.Token);
        }

        if (failure is not null)
        {
            if (_current.Length > 0)
            {
                // 前に読めていたフォルダへ戻す。一覧はそのフォルダのまま残してあるので、続けて選び直せる。
                SetPath(_current);

                // 読めなかったフォルダを、確かめずには選ばせない (下のボタンを押すと、1 回確かめる)。
                _revertedFrom = path;
                if (path == _current)
                {
                    // 表示中のフォルダの読み直し (パンくずの右端・取得しないファイルの登録の後など) に失敗した。移ってはいないので、「戻った」とは言わない。
                    failure += "\r\n一覧は、前に読んだときのままです。";
                    _notice.Text = $"『{LastName(path)}』を読み直せませんでした。一覧は、前に読んだときのままです。\r\n"
                        + "いま下のボタンを押すと、このフォルダでよいかを確かめてから選びます。";
                }
                else
                {
                    failure += $"\r\n{_current} の表示に戻しました。";

                    // 戻ったことを、はっきり示す (下のボタンで選ばれるのは、移ろうとしたフォルダではなく、戻った方)。
                    _notice.Text = $"『{LastName(path)}』は開けなかったので、表示は『{LastName(_current)}』に戻っています。\r\n"
                        + $"いま下のボタンを押すと、選ばれるのは『{LastName(_current)}』です。";
                }
            }

            UpdateButtons();
            _failure = failure;
            SetStatus(failure, error: true);
            return false;
        }

        _current = path;
        _revertedFrom = null;
        _currentTargets = matching + (_followSymlinks ? matchingLinks : 0) + unknown;
        _currentFolders = subfolders;
        _currentFiles = files;
        SetPath(path);

        // 新しい順に並べ直す (優先度付きの列は、古いものから出てくる)。
        var shown = new List<(RemoteEntry Entry, bool Target)>(newest.Count);
        while (newest.TryDequeue(out var kept, out _))
        {
            shown.Add(kept);
        }

        shown.Reverse();

        _list.BeginUpdate();
        _list.Items.Clear();
        _targetRows.Clear();
        foreach (var folder in folders.OrderBy(f => f.Name, StringComparer.Ordinal))
        {
            var link = folder.Kind == RemoteEntryKind.Symlink;
            var item = new ListViewItem(folder.Name) { Tag = RowKind.Folder, ImageKey = link ? "folder-link" : "folder" };
            item.SubItems.Add(link ? "リンク" : "フォルダ");
            item.SubItems.Add(FormatTime(folder.LastWriteTimeUtc));
            item.SubItems.Add(string.Empty);
            _list.Items.Add(item);
        }

        var hidden = files + matchingLinks + unknown - shown.Count;
        if (hidden > 0)
        {
            // 全部は出していないことを、ファイルの並びの先頭でも知らせる (末尾まで送らないと気付けない、を避ける)。
            _list.Items.Add(new ListViewItem($"新しい {FileRowLimit} 個を表示 (ほか {hidden:N0} 個)")
            {
                Tag = RowKind.More,
                ForeColor = SystemColors.GrayText,
            });
        }

        foreach (var (entry, target) in shown)
        {
            var link = entry.Kind == RemoteEntryKind.Symlink;
            var item = new ListViewItem(entry.Name) { Tag = RowKind.File, ImageKey = link ? "file-link" : "file" };
            item.SubItems.Add(entry.Kind == RemoteEntryKind.Unknown ? "取得の対象 (種類は未確認)"
                : target ? (link ? "取得の対象 (リンク)" : "取得の対象")
                : link ? "対象外 (リンクは取得しない設定)"
                : _patternOnly.IsMatch(entry.Name) ? "対象外 (取得しないファイル)"
                : "対象外のファイル");
            if (target)
            {
                _targetRows.Add(entry.Name);
            }

            item.SubItems.Add(FormatTime(entry.LastWriteTimeUtc));

            // リンクの大きさは、リンクそのものの大きさ (先のファイルのものではない) なので出さない。
            item.SubItems.Add(link || entry.Kind == RemoteEntryKind.Unknown ? string.Empty : StatusText.FormatBytes(entry.Size));
            if (!target)
            {
                item.ForeColor = SystemColors.GrayText;
            }

            _list.Items.Add(item);
        }

        if (hidden > 0)
        {
            _list.Items.Add(new ListViewItem($"… ほか {hidden:N0} 個のファイル")
            {
                Tag = RowKind.More,
                ForeColor = SystemColors.GrayText,
            });
        }

        _list.EndUpdate();
        UpdateButtons();
        ShowCrumbs();

        // 選ぼうとしているフォルダに、取得の対象になるファイルがどれだけあるかを見せる (選び間違いに気付けるように)。
        var linkNote = (matchingLinks > 0 ? $" + シンボリックリンク {matchingLinks:N0} 個{(_followSymlinks ? string.Empty : " (設定で、リンクは取得しないことにしているので、対象外)")}" : string.Empty)
            + (unknown > 0 ? $" + 種類を確認できないもの {unknown:N0} 個 (監視では、1 件ずつ確かめてから取得します)" : string.Empty);
        _summary = _filter.TakesEverything
            ? $"サブフォルダ {folders.Count:N0} 個 / ファイル {files:N0} 個{linkNote}"
            : $"サブフォルダ {folders.Count:N0} 個 / ファイル {files:N0} 個 (うち、取得の対象 [{_filter.Description}] は {matching:N0} 個{linkNote})";
        SetStatus($"{path}\r\n{_summary}", error: false);
        _notice.Text = IsEmptyForWatching ? EmptyFolderNotice(path) : string.Empty;
        return true;

        void Keep(RemoteEntry entry, bool target)
        {
            newest.Enqueue((entry, target), (entry.LastWriteTimeUtc, entry.Name));
            if (newest.Count > FileRowLimit)
            {
                newest.Dequeue();
            }
        }
    }

    /// <summary>
    /// 取得するファイルを絞っていて (名前の決まりが「*」でない)、表示中のフォルダに、取得するものがまだ何も無いか
    /// (決まりに合うファイルも、中のフォルダも無い)。中にフォルダがあれば知らせない (サブフォルダの中も取得する)。
    /// すべてのファイルを取得するときは知らせない (実験の前の、空の実験のフォルダを選ぶのは、ふつうの使い方。空のフォルダも写す)。
    /// ただし、取得しないファイルの名前があり、ファイルはあるのに、どれも外れて取得するものが無いときは知らせる (codex2 k12)。
    /// </summary>
    private bool IsEmptyForWatching =>
        _currentTargets == 0 && _currentFolders == 0 && (!_filter.MatchesAll || (_filter.Excludes && _currentFiles > 0));

    private string EmptyFolderNotice(string path) =>
        $"『{LastName(path)}』には、取得の対象 [{_filter.Description}] のファイルも、中のフォルダも、まだありません。\r\n"
        + "これからできるなら、このまま選べます。";

    /// <summary>
    /// ボタンを押したときの処理。一覧でフォルダを選んでいればそのフォルダ、選んでいなければ表示中のフォルダを選ぶ。
    /// </summary>
    /// <remarks>
    /// 一覧で選んだだけのフォルダは、まだ中身を確かめていない。先にそのフォルダを読み、読めたときだけ選べるようにする
    /// (読めないフォルダ・フォルダではないリンクを、確かめないまま設定に入れないため。取得の対象の数も、読んで初めて分かる)。
    /// </remarks>
    /// <param name="confirmEmpty">
    /// 取得の対象が 1 つも無いフォルダを、それでも選ぶかを利用者に尋ねる (引数は知らせの文)。移動に失敗して戻ったフォルダを、
    /// そのまま選ぶかどうかも、これで尋ねる。
    /// </param>
    /// <returns>フォルダが選ばれて、画面を閉じたら true。</returns>
    internal async Task<bool> ChooseAsync(Func<string, bool> confirmEmpty)
    {
        if (!_ok.Enabled)
        {
            return false;
        }

        // 移動に失敗して、前のフォルダの表示に戻った直後。利用者は、移ろうとしたフォルダを選んだつもりかもしれないので、
        // 戻ったフォルダでよいかを 1 回確かめる (一覧でほかのフォルダを選び直しているときは、そちらを読んで確かめる)。
        if (_revertedFrom is { } failed && SelectedFolderName is null)
        {
            // 表示中のフォルダの読み直しに失敗したときは、移ってはいないので、そう書く (フォルダが消えたかもしれないので、確かめるのは同じ)。
            var what = failed == _current
                ? $"『{LastName(failed)}』を読み直せませんでした。一覧は、前に読んだときのままです。\r\n"
                : $"『{LastName(failed)}』は開けませんでした。表示は『{LastName(_current)}』に戻っています。\r\n";
            if (!confirmEmpty(what + $"選ばれるのは『{LastName(_current)}』({_current}) です。このフォルダでよいですか。"))
            {
                return false;
            }

            _revertedFrom = null;
        }

        if (SelectedFolderName is { } name)
        {
            try
            {
                if (!await LoadAsync(Join(_current, name)))
                {
                    return false;
                }
            }
            catch (OperationCanceledException)
            {
                return false;
            }
        }

        // 実験が始まる前のフォルダを先に指定しておく使い方があるので、空でも禁止はしない。ただし、選ぶ前にはっきり知らせる。
        if (IsEmptyForWatching && !confirmEmpty(EmptyFolderNotice(_current)))
        {
            return false;
        }

        SelectedPath = _current;
        DialogResult = DialogResult.OK;
        Close();
        return true;
    }

    // ---------------------------------------------------------------- 取得しないファイルとして登録 (右クリック)

    /// <summary>
    /// 右クリックのメニューを、選んでいる行に合わせて用意する。ファイルの行でなければ (フォルダ・件数の行・何も選んでいない)、メニューを出さない (false)。
    /// 足せないファイル (もう外れている・もともと対象でない・条件の書き方と区別できない名前) には、理由を書いて押せない形で出す。
    /// </summary>
    internal bool PrepareFileMenu()
    {
        if (_loading is not null || _list.SelectedItems.Count != 1 || _list.SelectedItems[0].Tag is not RowKind.File)
        {
            return false;
        }

        var name = _list.SelectedItems[0].Text;

        // メニューの文字の & は、キーの印 (下線) とみなされるので、重ねて & そのものを出す。
        var shown = StatusText.EllipsizeMiddle(name, 40).Replace("&", "&&", StringComparison.Ordinal);
        if (!IsTargetRow(name))
        {
            var excluded = _patternOnly.IsMatch(name) && !_filter.IsMatch(name);
            _excludeItem.Enabled = false;
            _excludeItem.Text = excluded ? $"『{shown}』は、もう取得しないファイルです" : $"『{shown}』は、もともと取得の対象ではありません";
            _excludeItem.ToolTipText = excluded
                ? "設定の「取得しないファイルの名前」に合っているので、取得しません。\r\n取得するように戻すときは、設定画面のその欄から消してください。"
                : _list.SelectedItems[0].ImageKey == "file-link" && _filter.IsMatch(name)
                    ? "設定で、シンボリックリンクは取得しないことにしているので、もともと取得しません。"
                    : "設定の「取得するファイルの名前」に合わないので、もともと取得しません。";
            return true;
        }

        if (!CanRegister(name))
        {
            _excludeItem.Enabled = false;
            _excludeItem.Text = $"『{shown}』は、ここからは登録できません";
            _excludeItem.ToolTipText = "名前に ; * ? か、前後の空白か、タブなどの見えない文字があるので、名前の条件の書き方と区別できません。\r\n"
                + "外すときは、設定画面の「取得しないファイルの名前」の欄に、合う条件を直接書いてください (? は、どれか 1 文字に合います)。";
            return true;
        }

        _excludeItem.Enabled = true;
        _excludeItem.Text = $"『{shown}』を、取得しないファイルとして登録";
        _excludeItem.ToolTipText = "このファイルの名前を、設定の「取得しないファイルの名前」に足します。\r\n"
            + "この名前のファイルは、どのフォルダにあっても取得しません (取得済みのものは、保存先に残ります)。\r\n"
            + "設定画面の [保存] で確定します。";
        return true;
    }

    /// <summary>
    /// ファイルの名前を、取得しないファイルの名前に足す (右クリックのメニュー)。足したら、表示中のフォルダを読み直して、種類と数を見せ直す。
    /// 足せるのは、一覧に出ている取得の対象のファイルで、名前の条件の書き方と区別できる名前だけ。足したら true。
    /// </summary>
    internal async Task<bool> ExcludeFileAsync(string name)
    {
        if (_loading is not null || !IsTargetRow(name) || !CanRegister(name))
        {
            return false;
        }

        _exclude = AppendExclude(_exclude, name);
        _added.Add(name);
        _filter = new FileNameFilter(_pattern, _exclude);

        // 足した名前は、どう閉じても設定画面の欄に入る。「キャンセル」のままだと取り消せるように読めるので、「閉じる」にする。
        _cancel.Text = "閉じる";
        _toolTip.SetToolTip(_cancel, "フォルダは変えずに閉じます。\r\n登録した名前は、設定画面の「取得しないファイルの名前」の欄に入ります ([保存] で確定します)。");

        // 名前だけで外すので、どのフォルダの同じ名前も外れる (Run ごとに同じ名前のファイルがあると、全部の Run で取得しない)。
        var note = $"『{StatusText.EllipsizeMiddle(name, 26)}』を登録しました。どのフォルダのこの名前も取得しません。[保存] で確定します。";

        // 移動に失敗して前のフォルダの表示に戻った直後なら、読み直せた後も、そのことを残す
        // (一覧は、移ろうとしたフォルダのものではないまま。下のボタンで選ぶ前に確かめるのも同じ)。
        var reverted = _revertedFrom;
        var revertedNotice = _notice.Text;
        bool reloaded;
        try
        {
            reloaded = await LoadAsync(_current);
        }
        catch (OperationCanceledException)
        {
            // 閉じられた、またはほかのフォルダへ移った。足した名前は、そのまま設定画面へ渡す。
            return true;
        }

        if (!reloaded)
        {
            SetStatus($"{note}\r\n一覧を読み直せませんでした: {FirstLine(_failure)}", error: true);
            return true;
        }

        if (reverted is not null && reverted != _current)
        {
            _revertedFrom = reverted;
            _notice.Text = revertedNotice;
        }

        // 足したファイルを選び直して見せる (ふつうのファイルは、取得しないファイルとして、薄い色で出る)。
        // リンクと種類の分からない項目は、外すとフォルダかもしれないものとしてフォルダの並びへ移るので、選び直さない
        // (フォルダの行を選ぶと、下のボタンがそのフォルダを選ぶ形に変わるため)。
        foreach (ListViewItem item in _list.Items)
        {
            if (item.Tag is RowKind.File && item.Text == name)
            {
                item.Selected = true;
                item.Focused = true;
                item.EnsureVisible();
                break;
            }
        }

        SetStatus($"{note}\r\n{_summary}", error: false);
        return true;
    }

    /// <summary>
    /// 一覧に出ている、取得の対象のファイルか。足した後で一覧を読み直せなかったときも、足した名前を対象とは扱わない (二重に足さない)。
    /// </summary>
    private bool IsTargetRow(string name) => _targetRows.Contains(name) && _filter.IsMatch(name);

    /// <summary>
    /// 名前を、そのまま取得しないファイルの名前の条件にできるか。条件の書き方 (<c>;</c> 区切り・<c>*</c>・<c>?</c>・前後の空白を除く) と
    /// 区別できない名前は、足すと別のファイルまで外したり、合わなかったりするので足さない。
    /// </summary>
    internal static bool CanRegister(string name) =>
        name.Length > 0 && name.IndexOfAny([';', '*', '?']) < 0 && name.Trim().Length == name.Length && !name.Any(char.IsControl);

    /// <summary>取得しないファイルの名前の条件の末尾に、名前を足す (末尾の区切りと空白はまとめる。前に書いてある条件は、書いたまま残す)。</summary>
    internal static string AppendExclude(string exclude, string name)
    {
        var end = exclude.Length;
        while (end > 0 && (exclude[end - 1] == ';' || char.IsWhiteSpace(exclude[end - 1])))
        {
            end--;
        }

        var basis = exclude[..end].TrimStart();
        return basis.Length == 0 ? name : $"{basis};{name}";
    }

    private static string FirstLine(string? text)
    {
        var line = text ?? string.Empty;
        var index = line.IndexOf('\r');
        return index < 0 ? line : line[..index];
    }

    private bool ConfirmEmptyFolder(string notice)
    {
        var choose = new TaskDialogButton("このフォルダにする");
        var back = new TaskDialogButton("選び直す");
        return TaskDialog.ShowDialog(this, new TaskDialogPage
        {
            Caption = "サーバー側のフォルダを選ぶ",
            Heading = notice.Contains("読み直せませんでした", StringComparison.Ordinal) ? "表示中のフォルダを読み直せませんでした"
                : notice.Contains("開けませんでした", StringComparison.Ordinal) ? "移ろうとしたフォルダは開けませんでした"
                : "このフォルダには、取得するものがまだありません",
            Text = $"{_current}\r\n\r\n{notice}",
            Icon = TaskDialogIcon.Warning,
            Buttons = { choose, back },
            DefaultButton = back,
        }) == choose;
    }

    // ---------------------------------------------------------------- パンくず

    /// <summary>
    /// パスを、階層ごとの (表示する名前, そこまでのパス) に分ける。先頭はルート (/)。
    /// </summary>
    internal static IReadOnlyList<(string Text, string Path)> BuildCrumbs(string path)
    {
        var crumbs = new List<(string, string)> { ("/", "/") };
        var soFar = string.Empty;
        foreach (var part in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            soFar += "/" + part;
            crumbs.Add((part, soFar));
        }

        return crumbs;
    }

    /// <summary>
    /// 幅に収まらないときに、途中の階層を「…」にまとめる。ルートと、末尾の <paramref name="keepTail"/> 個は残す。
    /// 「…」を押すと、まとめた中でいちばん深い階層へ移る。
    /// </summary>
    internal static IReadOnlyList<(string Text, string Path)> CollapseCrumbs(IReadOnlyList<(string Text, string Path)> crumbs, int keepTail)
    {
        if (crumbs.Count <= keepTail + 2)
        {
            return crumbs;
        }

        var result = new List<(string, string)> { crumbs[0], ("…", crumbs[^(keepTail + 1)].Path) };
        result.AddRange(crumbs.Skip(crumbs.Count - keepTail));
        return result;
    }

    private void ShowCrumbs()
    {
        if (_current.Length == 0)
        {
            return;
        }

        const string separator = "  ›  ";
        var all = BuildCrumbs(_current);
        var crumbs = all;
        for (var keep = all.Count - 1; keep >= 1; keep--)
        {
            crumbs = CollapseCrumbs(all, keep);
            if (TextRenderer.MeasureText(string.Join(separator, crumbs.Select(c => c.Text)), _crumbs.Font).Width <= _crumbs.Width)
            {
                break;
            }
        }

        _crumbs.Links.Clear();
        _crumbs.Text = string.Join(separator, crumbs.Select(c => c.Text));
        var position = 0;
        foreach (var (text, target) in crumbs)
        {
            // いちばん右 (いまいる場所) も、押せば読み直しになるので、リンクのままにしておく。
            _crumbs.Links.Add(position, text.Length, target);
            position += text.Length + separator.Length;
        }
    }

    private void SetStatus(string text, bool error)
    {
        if (IsDisposed)
        {
            return;
        }

        _status.Text = text;
        _status.ForeColor = error ? Color.Firebrick : SystemColors.ControlText;
    }

    private static string FormatTime(DateTime utc) =>
        utc == DateTime.MinValue ? string.Empty : utc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");

    private static string Normalize(string path)
    {
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return "/" + string.Join('/', parts);
    }

    private static string ParentOf(string path)
    {
        var index = path.TrimEnd('/').LastIndexOf('/');
        return index <= 0 ? "/" : path[..index];
    }

    private static string LastName(string path)
    {
        var trimmed = path.TrimEnd('/');
        return trimmed.Length == 0 ? "/" : trimmed[(trimmed.LastIndexOf('/') + 1)..];
    }

    private static string Join(string directory, string name) => directory == "/" ? "/" + name : directory + "/" + name;

    /// <summary>
    /// 一覧。見出し (列の名前の帯) の上で右クリックしても、ファイルのメニューを出さない
    /// (見出しの右クリックでは行を選び直さないので、前に選んだファイルのメニューが、見出しの上に出てしまう)。
    /// </summary>
    private sealed class FileList : ListView
    {
        private const int WmContextMenu = 0x007B;

        protected override void WndProc(ref Message m)
        {
            // wParam は、右クリックされた窓。見出しの上なら見出しの窓になる (行の上・空いているところ・キーボードのメニューのキーなら、一覧そのもの)。
            if (m.Msg == WmContextMenu && m.WParam != Handle)
            {
                return;
            }

            base.WndProc(ref m);
        }
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        base.OnFormClosed(e);
        _lifetime.Cancel();
        if (_session is { } session)
        {
            // 接続の後始末は裏で行う (閉じる操作を待たせない)。
            _ = Task.Run(async () => await session.DisposeAsync());
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _toolTip.Dispose();
            _icons.Dispose();
            _fileMenu.Dispose();
        }

        base.Dispose(disposing);
    }
}
