using System.Reflection;
using SftpWatcher.Core;
using SftpWatcher.Core.Sftp;
using SftpWatcher.Core.Tests;
using Xunit;

namespace SftpWatcher.WinForms.Tests;

/// <summary>
/// サーバー側のフォルダを選ぶ画面の、エクスプローラー風の振る舞い (ファイルの表示と上限、1 回クリックでの選択、パンくず、
/// 対象 0 件の知らせ) を、偽のセッションで確かめる。
/// </summary>
public sealed class RemoteFolderBrowsingTests
{
    private sealed class Screen : IDisposable
    {
        private const BindingFlags Fields = BindingFlags.Instance | BindingFlags.NonPublic;
        private readonly ISftpSession _session;

        public Screen(string pattern = "*.img", bool followSymlinks = true, string? exclude = null)
        {
            var options = new ConnectionSettings { Host = "fake", UserName = "u" };
            Dialog = new RemoteFolderDialog(Remote, options, "/first", pattern, followSymlinks, exclude);
            _session = Remote.Create(options);
            _session.ConnectAsync(default).GetAwaiter().GetResult();
            Dialog.UseSession(_session);
        }

        public FakeRemote Remote { get; } = new();
        public RemoteFolderDialog Dialog { get; }
        public Button Ok => Field<Button>("_ok");
        public ListView List => Field<ListView>("_list");
        public LinkLabel Crumbs => Field<LinkLabel>("_crumbs");
        public string Status => Field<Label>("_status").Text;
        public string Notice => Field<Label>("_notice").Text;
        public string Current => (string)typeof(RemoteFolderDialog).GetField("_current", Fields)!.GetValue(Dialog)!;
        public IEnumerable<string> Names => List.Items.Cast<ListViewItem>().Select(i => i.Text);

        private T Field<T>(string name) => (T)typeof(RemoteFolderDialog).GetField(name, Fields)!.GetValue(Dialog)!;

        public ToolStripMenuItem ExcludeItem => Field<ToolStripMenuItem>("_excludeItem");
        public ContextMenuStrip FileMenu => Field<ContextMenuStrip>("_fileMenu");
        public Button Cancel => Field<Button>("_cancel");
        public Label StatusLabel => Field<Label>("_status");
        public Label NoticeLabel => Field<Label>("_notice");
        public string CancelTip => Field<ToolTip>("_toolTip").GetToolTip(Cancel) ?? string.Empty;
        public string ListTip => Field<ToolTip>("_toolTip").GetToolTip(List) ?? string.Empty;

        public void Go(string path) => Wait(Dialog.NavigateAsync(path));

        public bool Choose(Func<string, bool> confirmEmpty) => Wait(Dialog.ChooseAsync(confirmEmpty));

        /// <summary>右クリックのメニューを開こうとする (出すなら true。出すときの項目は <see cref="ExcludeItem"/>)。</summary>
        public bool OpenMenu() => Dialog.PrepareFileMenu();

        public bool Exclude(string name) => Wait(Dialog.ExcludeFileAsync(name));

        public Dictionary<string, ListViewItem> Rows => List.Items.Cast<ListViewItem>().ToDictionary(i => i.Text);

        /// <summary>部品の保護されたイベントの口 (OnMouseDown など) を、画面に出さずに呼ぶ。</summary>
        public static void Raise(object target, string method, EventArgs args) =>
            target.GetType().GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic, [args.GetType()])!.Invoke(target, [args]);

        public static void WaitUntil(Func<bool> done)
        {
            var until = DateTime.UtcNow.AddSeconds(10);
            while (!done() && DateTime.UtcNow < until)
            {
                Application.DoEvents();
                Thread.Sleep(1);
            }

            Assert.True(done(), "時間内に終わりませんでした。");
        }

        public void Select(string name)
        {
            // 一覧の選択は、ウィンドウの実体 (ハンドル) があるときだけ記録される。画面には出さずに、実体だけを作る。
            _ = List.Handle;
            foreach (ListViewItem item in List.Items)
            {
                item.Selected = item.Text == name;
            }
        }

        private static void Wait(Task task)
        {
            while (!task.IsCompleted)
            {
                Application.DoEvents();
                Thread.Sleep(1);
            }

            task.GetAwaiter().GetResult();
        }

        private static T Wait<T>(Task<T> task)
        {
            Wait((Task)task);
            return task.Result;
        }

        public void Dispose()
        {
            _session.DisposeAsync().GetAwaiter().GetResult();
            Dialog.Dispose();
        }
    }

    private static void OnScreen(Action<Screen> body, string pattern = "*.img", bool followSymlinks = true, string? exclude = null) => Sta.Run(() =>
    {
        using var screen = new Screen(pattern, followSymlinks, exclude);
        body(screen);
    });

    private static readonly DateTime Start = new(2026, 11, 26, 7, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void フォルダと一緒にファイルも見せ_取得の対象かどうかが分かる() => OnScreen(screen =>
    {
        screen.Remote.Put("sub-b", [], kind: RemoteEntryKind.Directory);
        screen.Remote.Put("sub-a", [], kind: RemoteEntryKind.Directory);
        screen.Remote.Put("old.img", [1, 2, 3], Start);
        screen.Remote.Put("new.img", new byte[2048], Start.AddMinutes(5));
        screen.Remote.Put("notes.txt", [1], Start.AddMinutes(9));
        screen.Go("/first");

        // フォルダが先 (名前順)、そのあとにファイル (新しい順)。
        Assert.Equal(["sub-a", "sub-b", "notes.txt", "new.img", "old.img"], screen.Names);
        var rows = screen.List.Items.Cast<ListViewItem>().ToDictionary(i => i.Text);
        Assert.Equal("フォルダ", rows["sub-a"].SubItems[1].Text);
        Assert.Equal("取得の対象", rows["new.img"].SubItems[1].Text);
        Assert.Equal("対象外のファイル", rows["notes.txt"].SubItems[1].Text);
        Assert.Equal("2 KB", rows["new.img"].SubItems[3].Text);
        Assert.Equal("3 B", rows["old.img"].SubItems[3].Text);
        Assert.Equal(Start.AddMinutes(5).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"), rows["new.img"].SubItems[2].Text);

        // 対象外のファイルは薄い色。対象があるので、「対象が無い」の知らせは出ない。
        Assert.Equal(SystemColors.GrayText, rows["notes.txt"].ForeColor);
        Assert.NotEqual(SystemColors.GrayText, rows["new.img"].ForeColor);
        Assert.Equal(string.Empty, screen.Notice);
        Assert.Contains("サブフォルダ 2 個 / ファイル 3 個 (うち、取得の対象 [*.img] は 2 個)", screen.Status);
    });

    [Fact]
    public void ファイルは新しい順に上限までを見せ_残りは件数で知らせる() => OnScreen(screen =>
    {
        const int total = 12_480;
        screen.Remote.Put("runs", [], kind: RemoteEntryKind.Directory);
        for (var i = 1; i <= total; i++)
        {
            screen.Remote.Put($"det_{i:000000}.img", [1], Start.AddSeconds(i));
        }

        screen.Go("/first");

        var limit = RemoteFolderDialog.FileRowLimit;
        var names = screen.Names.ToList();

        // フォルダ 1 行 + 「全部は出していない」の知らせ + 上限までのファイル + 「ほか」の行。
        Assert.Equal(1 + 1 + limit + 1, names.Count);
        Assert.Equal("runs", names[0]);
        Assert.Contains($"新しい {limit} 個を表示", names[1]);
        Assert.Contains($"ほか {total - limit:N0} 個", names[1]);
        Assert.Equal($"det_{total:000000}.img", names[2]);
        Assert.Equal($"det_{total - limit + 1:000000}.img", names[1 + limit]);
        Assert.Equal($"… ほか {total - limit:N0} 個のファイル", names[^1]);

        // 件数は、出していない分も含めた全体の数。
        Assert.Contains($"ファイル {total:N0} 個 (うち、取得の対象 [*.img] は {total:N0} 個)", screen.Status);
    });

    [Fact]
    public void 名前の合うリンクは通常のファイルと分けて数え_フォルダの候補には並べない() => OnScreen(screen =>
    {
        screen.Remote.Put("raw", [], kind: RemoteEntryKind.Directory);
        screen.Remote.PutLink("a.img", [1, 2]);
        screen.Remote.PutLink("b.img", [1, 2]);
        screen.Remote.PutLink("current", [1]); // 名前が条件に合わないリンクは、フォルダかもしれないので候補として見せる
        screen.Go("/first");

        var rows = screen.List.Items.Cast<ListViewItem>().ToDictionary(i => i.Text);
        Assert.Equal("リンク", rows["current"].SubItems[1].Text);
        Assert.Equal("取得の対象 (リンク)", rows["a.img"].SubItems[1].Text);
        Assert.Equal(string.Empty, rows["a.img"].SubItems[3].Text);
        Assert.Contains("ファイル 0 個 (うち、取得の対象 [*.img] は 0 個 + シンボリックリンク 2 個)", screen.Status);
        Assert.Equal(string.Empty, screen.Notice);
    });

    [Fact]
    public void 一覧でフォルダを_1_回選んでボタンを押すと_そのフォルダを確かめてから選ぶ() => OnScreen(screen =>
    {
        // 偽のサーバーをフォルダの区別のある形にする (run1 の中にも画像がある)。
        screen.Remote.Root = "/first";
        screen.Remote.Put("run1/det_000002.img", [1]);
        screen.Remote.Put("det_000001.img", [1]);
        screen.Go("/first");

        // 何も選んでいなければ、表示中のフォルダが対象。ボタンに、選ばれるフォルダの名前が出る。
        Assert.Equal("『first』を、監視するフォルダにする", screen.Ok.Text);

        // ファイルを選んでも、対象は表示中のフォルダのまま。
        screen.Select("det_000001.img");
        Assert.Equal("『first』を、監視するフォルダにする", screen.Ok.Text);

        screen.Select("run1");
        Assert.Equal("『run1』を、監視するフォルダにする", screen.Ok.Text);

        var asked = 0;
        Assert.True(screen.Choose(_ => { asked++; return true; }));
        Assert.Equal("/first/run1", screen.Dialog.SelectedPath);
        Assert.Equal(DialogResult.OK, screen.Dialog.DialogResult);

        // run1 には対象の画像があるので、確認は出ない。
        Assert.Equal(0, asked);
    });

    [Fact]
    public void 一覧で選んだフォルダを読めなければ選ばない() => OnScreen(screen =>
    {
        screen.Remote.Put("broken-link", [], kind: RemoteEntryKind.Directory);
        screen.Remote.Put("det_000001.img", [1]);
        screen.Go("/first");
        screen.Select("broken-link");

        // 選んだものが、開けないフォルダ (ファイルを指すリンク、権限の無いフォルダなど) だった。
        screen.Remote.DirectoryExists = false;
        Assert.False(screen.Choose(_ => true));

        Assert.Null(screen.Dialog.SelectedPath);
        Assert.Equal("/first", screen.Current);
        Assert.Contains("/first/broken-link はありません", screen.Status);
        Assert.True(screen.Ok.Enabled);
    });

    [Fact]
    public void 移動に失敗して戻った直後は_戻ったフォルダを確かめずに確定しない() => OnScreen(screen =>
    {
        screen.Remote.Put("det_000001.img", [1]);
        screen.Go("/first");

        // 別のフォルダへ移ろうとして、失敗した。表示は /first に戻る。
        screen.Remote.DirectoryExists = false;
        screen.Go("/first/wanted");
        screen.Remote.DirectoryExists = true;
        Assert.Equal("/first", screen.Current);

        // 戻ったことを、はっきり示す。
        Assert.Contains("『wanted』は開けなかったので、表示は『first』に戻っています。", screen.Notice);
        Assert.Contains("選ばれるのは『first』です。", screen.Notice);

        // そのままボタンを押しても、確かめずに /first を確定しない (利用者は、移ろうとしたフォルダを選んだつもりかもしれない)。
        var asked = 0;
        string? question = null;
        Assert.False(screen.Choose(text => { asked++; question = text; return false; }));
        Assert.Equal(1, asked);
        Assert.Contains("『wanted』は開けませんでした。", question);
        Assert.Null(screen.Dialog.SelectedPath);

        // 確かめたうえでなら、戻ったフォルダを選べる。
        Assert.True(screen.Choose(_ => true));
        Assert.Equal("/first", screen.Dialog.SelectedPath);
    });

    [Fact]
    public void 移動に失敗した後で_ほかのフォルダを開き直せば_確認は要らない() => OnScreen(screen =>
    {
        screen.Remote.Put("det_000001.img", [1]);
        screen.Go("/first");
        screen.Remote.DirectoryExists = false;
        screen.Go("/first/wanted");
        screen.Remote.DirectoryExists = true;

        // あらためて、読めるフォルダへ移った。
        screen.Go("/second");
        Assert.Equal(string.Empty, screen.Notice);
        var asked = 0;
        Assert.True(screen.Choose(_ => { asked++; return false; }));
        Assert.Equal(0, asked);
        Assert.Equal("/second", screen.Dialog.SelectedPath);
    });

    [Fact]
    public void リンクを取得しない設定のときは_名前の合うリンクを対象に数えない() => OnScreen(
        screen =>
        {
            screen.Remote.PutLink("a.img", [1, 2]);
            screen.Remote.PutLink("b.img", [1, 2]);
            screen.Go("/data/run1");

            // 監視の本体と同じ数え方: リンクは取得しないので、対象は 0 件。
            var rows = screen.List.Items.Cast<ListViewItem>().ToDictionary(i => i.Text);
            Assert.Equal("対象外 (リンクは取得しない設定)", rows["a.img"].SubItems[1].Text);
            Assert.Equal(SystemColors.GrayText, rows["a.img"].ForeColor);
            Assert.Contains("シンボリックリンク 2 個 (設定で、リンクは取得しないことにしているので、対象外)", screen.Status);
            Assert.Contains("『run1』には、取得の対象 [*.img] のファイルも、中のフォルダも、まだありません。", screen.Notice);

            // 選ぶ前に確認する。
            var asked = 0;
            Assert.False(screen.Choose(_ => { asked++; return false; }));
            Assert.Equal(1, asked);

            // 通常のファイルが 1 つでもあれば、対象はある。
            screen.Remote.Put("c.img", [1]);
            screen.Go("/data/run1");
            Assert.Equal(string.Empty, screen.Notice);
        },
        followSymlinks: false);

    [Fact]
    public void 種類を確認できないものは_対象かもしれないものとして数える() => OnScreen(screen =>
    {
        // サーバーが種類を返さなかった (監視の本体は、1 件ずつ問い合わせて、ファイルなら取得する)。
        screen.Remote.Put("x.img", [1, 2, 3], kind: RemoteEntryKind.Unknown);
        screen.Remote.Put("y.img", [1, 2, 3], kind: RemoteEntryKind.Unknown);
        screen.Remote.Put("maybe-folder", [], kind: RemoteEntryKind.Unknown);
        screen.Go("/data/run1");

        var rows = screen.List.Items.Cast<ListViewItem>().ToDictionary(i => i.Text);
        Assert.Equal("取得の対象 (種類は未確認)", rows["x.img"].SubItems[1].Text);
        Assert.Contains("種類を確認できないもの 2 個 (監視では、1 件ずつ確かめてから取得します)", screen.Status);

        // 「対象が 1 つも無い」とは言わない。
        Assert.Equal(string.Empty, screen.Notice);
        var asked = 0;
        Assert.True(screen.Choose(_ => { asked++; return false; }));
        Assert.Equal(0, asked);

        // 名前が条件に合わないものは、フォルダかもしれないので、移動できる候補として見せる。
        Assert.Contains("maybe-folder", rows.Keys);
    });

    [Fact]
    public void 取得の対象が_0_件のフォルダは_選ぶ前に知らせて確認する() => OnScreen(screen =>
    {
        screen.Remote.Put("notes.txt", [1]);
        screen.Go("/data/run9");

        // 一覧を出した時点で、対象が無いことをはっきり出す。
        Assert.Contains("『run9』には、取得の対象 [*.img] のファイルも、中のフォルダも、まだありません。", screen.Notice);
        Assert.Contains("これからできるなら、このまま選べます。", screen.Notice);

        // 選ぶ前に確認する。「選び直す」なら選ばない。
        string? shown = null;
        Assert.False(screen.Choose(text => { shown = text; return false; }));
        Assert.Contains("まだありません", shown);
        Assert.Null(screen.Dialog.SelectedPath);

        // 禁止はしない (実験が始まる前のフォルダを先に指定しておく使い方がある)。
        Assert.True(screen.Choose(_ => true));
        Assert.Equal("/data/run9", screen.Dialog.SelectedPath);
    });

    [Fact]
    public void 実験のフォルダ_中はRunのフォルダだけ_は知らせずにそのまま選べる() => OnScreen(screen =>
    {
        // 標準の使い方: 実験のフォルダを選ぶ。中は Run のフォルダだけで、画像はその中にある (サブフォルダの中も取得する)。
        screen.Remote.Put("123456", [], kind: RemoteEntryKind.Directory);
        screen.Remote.Put("123457", [], kind: RemoteEntryKind.Directory);
        screen.Go("/xustrg0/2026A8001");
        Assert.Equal(string.Empty, screen.Notice);
        Assert.Contains("サブフォルダ 2 個 / ファイル 0 個", screen.Status);
        var asked = 0;
        Assert.True(screen.Choose(_ => { asked++; return false; }));
        Assert.Equal(0, asked);
        Assert.Equal("/xustrg0/2026A8001", screen.Dialog.SelectedPath);
    });

    [Fact]
    public void すべてのファイルを取得するときは_空のフォルダも知らせずに選べる() => OnScreen(screen =>
    {
        // 既定 (「*」): 実験の前の、まだ空の実験のフォルダを選ぶのは、ふつうの使い方。知らせず、尋ねずに選べる。
        screen.Go("/xustrg0/2026A8001");
        Assert.Equal(string.Empty, screen.Notice);
        Assert.Contains("サブフォルダ 0 個 / ファイル 0 個", screen.Status);
        Assert.DoesNotContain("取得の対象 [", screen.Status);
        var asked = 0;
        Assert.True(screen.Choose(_ => { asked++; return false; }));
        Assert.Equal(0, asked);
        Assert.Equal("/xustrg0/2026A8001", screen.Dialog.SelectedPath);
    }, pattern: "*");

    [Fact]
    public void すべてのファイルを取得するときは_どのファイルも取得の対象として見せる() => OnScreen(screen =>
    {
        screen.Remote.Put("run.txt", [1]);
        screen.Remote.Put("data_000001.img", [1, 2]);
        screen.Go("/xustrg0/2026A8001");
        var rows = screen.List.Items.Cast<ListViewItem>().ToDictionary(i => i.Text);
        Assert.Equal("取得の対象", rows["run.txt"].SubItems[1].Text);
        Assert.NotEqual(SystemColors.GrayText, rows["run.txt"].ForeColor);
        Assert.Contains("サブフォルダ 0 個 / ファイル 2 個", screen.Status);
        Assert.DoesNotContain("取得の対象 [", screen.Status);
        Assert.Equal(string.Empty, screen.Notice);
    }, pattern: "*");

    [Fact]
    public void 取得しないファイルの名前があれば_合うファイルを対象外と見せ_数え方に添える() => OnScreen(screen =>
    {
        screen.Remote.Put("run.tmp", [1]);
        screen.Remote.Put("data_000001.img", [1, 2]);
        screen.Remote.Put("scratch.tmp", [], kind: RemoteEntryKind.Directory); // フォルダは外さない
        screen.Go("/xustrg0/2026A8001");
        var rows = screen.List.Items.Cast<ListViewItem>().ToDictionary(i => i.Text);
        Assert.Equal("対象外 (取得しないファイル)", rows["run.tmp"].SubItems[1].Text); // 名前の条件に合わないもの (「対象外のファイル」) と言い分ける
        Assert.Equal("取得の対象", rows["data_000001.img"].SubItems[1].Text);
        Assert.Equal("フォルダ", rows["scratch.tmp"].SubItems[1].Text);
        Assert.Contains("サブフォルダ 1 個 / ファイル 2 個 (うち、取得の対象 [すべてのファイル (*.tmp を除く)] は 1 個", screen.Status);
        Assert.Equal(string.Empty, screen.Notice); // すべてのファイルを取るときと同じく、空のフォルダの知らせはしない
    }, pattern: "*", exclude: "*.tmp");

    [Fact]
    public void ファイルを右クリックして登録すると_取得しないファイルの名前に足し_種類と数を見せ直す() => OnScreen(screen =>
    {
        screen.Remote.Put("data_000001.img", [1, 2], Start);
        screen.Remote.Put("run.log", [1], Start.AddMinutes(1));
        screen.Remote.Put("a.tmp", [1], Start.AddMinutes(2));
        screen.Go("/xustrg0/2026A8001");
        Assert.Contains("(うち、取得の対象 [すべてのファイル (*.tmp を除く)] は 2 個)", screen.Status);

        // 取得の対象のファイルを右クリックすると、名前を出して、登録の項目を出す。
        screen.Select("run.log");
        Assert.True(screen.OpenMenu());
        Assert.True(screen.ExcludeItem.Enabled);
        Assert.Equal("『run.log』を、取得しないファイルとして登録", screen.ExcludeItem.Text);
        Assert.Contains("設定画面の [保存] で確定します", screen.ExcludeItem.ToolTipText);
        Assert.Contains("この名前のファイルは、どのフォルダにあっても取得しません", screen.ExcludeItem.ToolTipText);
        Assert.Same(screen.FileMenu, screen.List.ContextMenuStrip);
        Assert.Contains("ファイルを右クリックすると、そのファイルを、取得しないファイルとして登録できます。", screen.ListTip);
        Assert.Equal("キャンセル", screen.Cancel.Text);

        Assert.True(screen.Exclude("run.log"));

        // 条件の末尾に足す (前に書いてある条件はそのまま)。設定画面へ渡すのは、足した名前と、足した後の条件。
        Assert.Equal("*.tmp;run.log", screen.Dialog.ExcludePattern);
        Assert.Equal(["run.log"], screen.Dialog.AddedExcludes);

        // 一覧を読み直して、種類と数を見せ直す。足したファイルを選んだまま見せる。
        var rows = screen.Rows;
        Assert.Equal("対象外 (取得しないファイル)", rows["run.log"].SubItems[1].Text);
        Assert.Equal(SystemColors.GrayText, rows["run.log"].ForeColor);
        Assert.True(rows["run.log"].Selected);
        Assert.Equal("取得の対象", rows["data_000001.img"].SubItems[1].Text);
        Assert.Contains("『run.log』を登録しました。どのフォルダのこの名前も取得しません。[保存] で確定します。", screen.Status);
        Assert.Contains("(うち、取得の対象 [すべてのファイル (*.tmp;run.log を除く)] は 1 個)", screen.Status);

        // 足した名前は、どう閉じても設定画面の欄に入るので、「キャンセル」(取り消し) ではなく「閉じる」にする。
        Assert.Equal("閉じる", screen.Cancel.Text);
        Assert.Contains("設定画面の「取得しないファイルの名前」の欄に入ります", screen.CancelTip);

        // もう外れているので、2 回目は足さない (押せない形で、理由を出す)。
        Assert.True(screen.OpenMenu());
        Assert.False(screen.ExcludeItem.Enabled);
        Assert.Equal("『run.log』は、もう取得しないファイルです", screen.ExcludeItem.Text);
        Assert.False(screen.Exclude("run.log"));
        Assert.Equal("*.tmp;run.log", screen.Dialog.ExcludePattern);

        // 続けて別のファイルも足せる。前から外れていたファイル (*.tmp) にも、同じ理由を出す。
        Assert.True(screen.Exclude("data_000001.img"));
        Assert.Equal("*.tmp;run.log;data_000001.img", screen.Dialog.ExcludePattern);
        Assert.Equal(["run.log", "data_000001.img"], screen.Dialog.AddedExcludes);
        screen.Select("a.tmp");
        Assert.True(screen.OpenMenu());
        Assert.Equal("『a.tmp』は、もう取得しないファイルです", screen.ExcludeItem.Text);

        // どのファイルも外れたので、空のフォルダの知らせを出す (選ぶ前の確かめも、足した後の条件で)。
        Assert.Contains("まだありません", screen.Notice);
        var asked = 0;
        Assert.False(screen.Choose(_ => { asked++; return false; }));
        Assert.Equal(1, asked);
    }, pattern: "*", exclude: "*.tmp");

    [Fact]
    public void 右クリックした行を選んでから_その行のメニューを出し_押すと足す() => OnScreen(screen =>
    {
        screen.Remote.Put("data_000001.img", [1], Start);
        screen.Remote.Put("run.log", [1], Start.AddMinutes(1));
        screen.Go("/data/run1");

        // 別の行を選んでいても、右クリックした行を選び直してから、メニューを出す。
        screen.Select("data_000001.img");
        var row = screen.Rows["run.log"];
        var at = row.Bounds.Location + new Size(4, 4);
        Screen.Raise(screen.List, "OnMouseDown", new MouseEventArgs(MouseButtons.Right, 1, at.X, at.Y, 0));
        Assert.True(row.Selected);
        Assert.False(screen.Rows["data_000001.img"].Selected);
        var opening = new System.ComponentModel.CancelEventArgs();
        Screen.Raise(screen.FileMenu, "OnOpening", opening);
        Assert.False(opening.Cancel);
        Assert.Equal("『run.log』を、取得しないファイルとして登録", screen.ExcludeItem.Text);

        // 押すと、足して一覧を読み直す。
        screen.ExcludeItem.PerformClick();
        Screen.WaitUntil(() => screen.Status.Contains("を登録しました", StringComparison.Ordinal));
        Assert.Equal("run.log", screen.Dialog.ExcludePattern);
        Assert.Equal("対象外 (取得しないファイル)", screen.Rows["run.log"].SubItems[1].Text);

        // フォルダの行を右クリックしたら、その行を選び、メニューは出さない
        // (空いているところの右クリックは、Windows の一覧そのものが選択を外すので、何も選んでいないときと同じ。別の試験で確かめている)。
        screen.Remote.Put("sub", [], kind: RemoteEntryKind.Directory);
        screen.Go("/data/run1");
        screen.Select("run.log");
        var folder = screen.Rows["sub"];
        at = folder.Bounds.Location + new Size(4, 4);
        Screen.Raise(screen.List, "OnMouseDown", new MouseEventArgs(MouseButtons.Right, 1, at.X, at.Y, 0));
        Assert.True(folder.Selected);
        opening = new System.ComponentModel.CancelEventArgs();
        Screen.Raise(screen.FileMenu, "OnOpening", opening);
        Assert.True(opening.Cancel);
    }, pattern: "*");

    [Fact]
    public void フォルダと件数の行には右クリックのメニューを出さず_対象外のファイルには理由を出して押せない形にする() => OnScreen(screen =>
    {
        screen.Remote.Put("sub", [], kind: RemoteEntryKind.Directory);
        screen.Remote.Put("notes.txt", [1], Start);
        for (var i = 1; i <= RemoteFolderDialog.FileRowLimit; i++)
        {
            screen.Remote.Put($"det_{i:000000}.img", [1], Start.AddSeconds(i));
        }

        screen.Go("/xustrg0/2026A8001");

        // フォルダ・件数の行・何も選んでいないときは、メニューを出さない。
        screen.Select("sub");
        Assert.False(screen.OpenMenu());
        screen.Select(screen.Names.First(n => n.StartsWith("新しい ", StringComparison.Ordinal)));
        Assert.False(screen.OpenMenu());
        screen.Select("(none)");
        Assert.False(screen.OpenMenu());

        // 名前の条件に合わないファイルは、もともと取得しない。押せない形で、理由を出す。
        screen.Remote.Put("notes.txt", [1], Start.AddDays(1)); // 新しい 100 個に入るように
        screen.Go("/xustrg0/2026A8001");
        screen.Select("notes.txt");
        Assert.True(screen.OpenMenu());
        Assert.False(screen.ExcludeItem.Enabled);
        Assert.Equal("『notes.txt』は、もともと取得の対象ではありません", screen.ExcludeItem.Text);
        Assert.Equal("設定の「取得するファイルの名前」に合わないので、もともと取得しません。", screen.ExcludeItem.ToolTipText);
        Assert.False(screen.Exclude("notes.txt"));
        Assert.Empty(screen.Dialog.AddedExcludes);
        Assert.Equal(string.Empty, screen.Dialog.ExcludePattern);
    });

    [Fact]
    public void リンクを取得しない設定では_名前の合うリンクも_もともと取得の対象ではないと出す() => OnScreen(
        screen =>
        {
            screen.Remote.PutLink("a.img", [1, 2]);
            screen.Go("/data/run1");
            screen.Select("a.img");
            Assert.True(screen.OpenMenu());
            Assert.False(screen.ExcludeItem.Enabled);
            Assert.Equal("『a.img』は、もともと取得の対象ではありません", screen.ExcludeItem.Text);
            Assert.Equal("設定で、シンボリックリンクは取得しないことにしているので、もともと取得しません。", screen.ExcludeItem.ToolTipText);
        },
        followSymlinks: false);

    [Fact]
    public void リンクと種類の分からない項目を登録すると_フォルダの候補へ移り_その行は選ばない() => OnScreen(screen =>
    {
        // 名前の合うリンクは、ファイルを指すリンクとして数える。外すと、リンクの先がフォルダかもしれないものとして、フォルダの並びへ移る (これまでの扱い)。
        screen.Remote.PutLink("a.img", [1, 2]);
        screen.Remote.Put("b.img", [1], Start);
        screen.Remote.Put("x.img", [1, 2, 3], Start, kind: RemoteEntryKind.Unknown);
        screen.Go("/data/run1");
        Assert.Equal("取得の対象 (リンク)", screen.Rows["a.img"].SubItems[1].Text);
        screen.Select("a.img");
        Assert.True(screen.OpenMenu());
        Assert.True(screen.ExcludeItem.Enabled);

        Assert.True(screen.Exclude("a.img"));
        Assert.Equal("a.img", screen.Dialog.ExcludePattern);
        Assert.Equal("リンク", screen.Rows["a.img"].SubItems[1].Text);

        // フォルダの行を選ぶと、下のボタンがそのフォルダを選ぶ形に変わるので、選び直さない (表示中のフォルダを選ぶまま)。
        Assert.False(screen.Rows["a.img"].Selected);
        Assert.Equal("『run1』を、監視するフォルダにする", screen.Ok.Text);
        Assert.Contains("『a.img』を登録しました。", screen.Status);

        // 種類の分からない項目も同じ (外すと、フォルダかもしれないものとして並ぶ)。
        Assert.Equal("取得の対象 (種類は未確認)", screen.Rows["x.img"].SubItems[1].Text);
        Assert.True(screen.Exclude("x.img"));
        Assert.Equal("a.img;x.img", screen.Dialog.ExcludePattern);
        Assert.Equal("フォルダ", screen.Rows["x.img"].SubItems[1].Text);
        Assert.False(screen.Rows["x.img"].Selected);
        Assert.Equal("『run1』を、監視するフォルダにする", screen.Ok.Text);
    }, pattern: "*");

    [Fact]
    public void 移動に失敗して戻った後で登録しても_戻ったことの知らせと選ぶ前の確かめは残す() => OnScreen(screen =>
    {
        screen.Remote.Put("data_000001.img", [1], Start);
        screen.Remote.Put("run.log", [1], Start.AddMinutes(1));
        screen.Go("/first");
        screen.Remote.DirectoryExists = false;
        screen.Go("/first/wanted");
        screen.Remote.DirectoryExists = true;

        // 一覧 (実は /first の中身) のファイルを登録する。読み直しは成功する。
        screen.Select("run.log");
        Assert.True(screen.Exclude("run.log"));
        Assert.Equal("対象外 (取得しないファイル)", screen.Rows["run.log"].SubItems[1].Text);

        // 一覧は、移ろうとしたフォルダのものではないまま。知らせを残し、選ぶ前に 1 回確かめる。
        Assert.Contains("『wanted』は開けなかったので、表示は『first』に戻っています。", screen.Notice);
        string? question = null;
        Assert.False(screen.Choose(text => { question = text; return false; }));
        Assert.Contains("『wanted』は開けませんでした。", question);
    }, pattern: "*");

    [Fact]
    public void 読み直しの途中で別のフォルダへ移っても_足した名前は渡し_読み込み中は足さない() => OnScreen(screen =>
    {
        screen.Remote.Put("data_000001.img", [1], Start);
        screen.Remote.Put("run.log", [1], Start.AddMinutes(1));
        screen.Go("/data/run1");
        screen.Select("run.log");

        // 足した後の読み直しの途中で、メニューを開こうとし、別のファイルも足そうとし、別のフォルダへ移る。
        bool? menu = null, again = null;
        screen.Remote.ListingEntries = entries =>
        {
            screen.Remote.ListingEntries = null;
            menu = screen.OpenMenu();
            var task = screen.Dialog.ExcludeFileAsync("data_000001.img");
            again = task.IsCompleted ? task.Result : null;
            screen.Go("/data/run2");
            return entries;
        };
        Assert.True(screen.Exclude("run.log"));

        // 読み込みの途中は、メニューを出さず、足さない。
        Assert.False(menu);
        Assert.False(again);

        // 読み直しは打ち切られても、足した名前は設定画面へ渡す。
        Assert.Equal("run.log", screen.Dialog.ExcludePattern);
        Assert.Equal(["run.log"], screen.Dialog.AddedExcludes);
        Assert.Equal("/data/run2", screen.Current);
        Assert.Equal("閉じる", screen.Cancel.Text);
    }, pattern: "*");

    [Fact]
    public void 見出しの上で右クリックしても_ファイルのメニューを出さない() => OnScreen(screen =>
    {
        screen.Remote.Put("run.log", [1], Start);
        screen.Go("/data/run1");
        screen.Select("run.log");

        // 見出しの右クリックでは行を選び直さないので、そこでメニューを出すと、前に選んだファイルのメニューが見出しの上に出てしまう。
        var opened = 0;
        screen.FileMenu.Opening += (_, e) =>
        {
            opened++;
            e.Cancel = true; // 試験では、実際には出さない
        };
        var header = SendMessage(screen.List.Handle, LvmGetHeader, IntPtr.Zero, IntPtr.Zero);
        Assert.NotEqual(IntPtr.Zero, header);
        var at = screen.List.PointToScreen(new Point(8, 8));
        SendMessage(screen.List.Handle, WmContextMenu, header, (IntPtr)((at.Y << 16) | (at.X & 0xFFFF)));
        Assert.Equal(0, opened);

        // 一覧そのもの (行の上・キーボードのメニューのキー) なら出す。
        SendMessage(screen.List.Handle, WmContextMenu, screen.List.Handle, (IntPtr)(-1));
        Assert.Equal(1, opened);
    }, pattern: "*");

    private const int WmContextMenu = 0x007B;
    private const int LvmGetHeader = 0x1000 + 31;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);

    [Fact]
    public void 名前の条件の書き方と区別できない名前は_右クリックからは登録しない() => OnScreen(screen =>
    {
        screen.Remote.Put("a;b.img", [1], Start);
        screen.Remote.Put("x&y.img", [1], Start.AddMinutes(1));
        screen.Go("/data/run1");

        screen.Select("a;b.img");
        Assert.True(screen.OpenMenu());
        Assert.False(screen.ExcludeItem.Enabled);
        Assert.Equal("『a;b.img』は、ここからは登録できません", screen.ExcludeItem.Text);
        Assert.Contains("名前に ; * ? か、前後の空白か、タブなどの見えない文字があるので", screen.ExcludeItem.ToolTipText);
        Assert.Contains("直接書いてください", screen.ExcludeItem.ToolTipText);
        Assert.False(screen.Exclude("a;b.img"));
        Assert.Equal(string.Empty, screen.Dialog.ExcludePattern);

        // & は、メニューではキーの印とみなされるので、重ねて出す。登録する名前はそのまま。
        screen.Select("x&y.img");
        Assert.True(screen.OpenMenu());
        Assert.True(screen.ExcludeItem.Enabled);
        Assert.Equal("『x&&y.img』を、取得しないファイルとして登録", screen.ExcludeItem.Text);
        Assert.True(screen.Exclude("x&y.img"));
        Assert.Equal("x&y.img", screen.Dialog.ExcludePattern);

        // 状況の行と知らせでは、& をキーの印とみなさずに、そのまま出す (メニューと同じ名前に見える)。
        Assert.Contains("『x&y.img』を登録しました。", screen.Status);
        Assert.False(screen.StatusLabel.UseMnemonic);
        Assert.False(screen.NoticeLabel.UseMnemonic);

        Assert.False(RemoteFolderDialog.CanRegister(string.Empty));
        Assert.False(RemoteFolderDialog.CanRegister("a*b.img"));
        Assert.False(RemoteFolderDialog.CanRegister("a?b.img"));
        Assert.False(RemoteFolderDialog.CanRegister(" a.img"));
        Assert.False(RemoteFolderDialog.CanRegister("a.img "));
        Assert.False(RemoteFolderDialog.CanRegister("a\tb.img"));
        Assert.True(RemoteFolderDialog.CanRegister("run 1.img"));
        Assert.True(RemoteFolderDialog.CanRegister("データ_000001.img"));
    });

    [Fact]
    public void 取得しないファイルの名前は_末尾に区切りを1つ置いて足し_前の条件は書いたまま残す()
    {
        Assert.Equal("run.log", RemoteFolderDialog.AppendExclude(string.Empty, "run.log"));
        Assert.Equal("run.log", RemoteFolderDialog.AppendExclude(" ; ;", "run.log"));
        Assert.Equal("*.tmp;run.log", RemoteFolderDialog.AppendExclude("*.tmp", "run.log"));
        Assert.Equal("*.tmp;run.log", RemoteFolderDialog.AppendExclude(" *.tmp ; ; ", "run.log"));
        Assert.Equal("*.tmp; *.bak;run.log", RemoteFolderDialog.AppendExclude("*.tmp; *.bak", "run.log"));

        // 足した結果は、元の条件に合うものと、足した名前の両方を外す (大文字小文字は区別しない)。
        var filter = new FileNameFilter("*", RemoteFolderDialog.AppendExclude("*.tmp;", "Run.LOG"));
        Assert.False(filter.IsMatch("a.tmp"));
        Assert.False(filter.IsMatch("123456/run.log"));
        Assert.True(filter.IsMatch("run.log.img"));
    }

    [Fact]
    public void 登録の後で一覧を読み直せなくても_足した名前は残し_二重には足さない() => OnScreen(screen =>
    {
        screen.Remote.Put("data_000001.img", [1, 2], Start);
        screen.Remote.Put("run.log", [1], Start.AddMinutes(1));
        screen.Go("/xustrg0/2026A8001");
        screen.Select("run.log");

        // 読み直す前に、フォルダが消えた (または、接続が切れた)。
        screen.Remote.DirectoryExists = false;
        Assert.True(screen.Exclude("run.log"));
        Assert.Equal("run.log", screen.Dialog.ExcludePattern);
        Assert.Equal(["run.log"], screen.Dialog.AddedExcludes);
        Assert.Contains("『run.log』を登録しました。", screen.Status);
        Assert.Contains("一覧を読み直せませんでした: /xustrg0/2026A8001 はありません", screen.Status);
        Assert.Equal("閉じる", screen.Cancel.Text);

        // 移ってはいないので、「戻った」とは言わない。読めなかったフォルダは、確かめてから選ぶ (消えたフォルダを、そのまま設定に入れない)。
        Assert.Contains("『2026A8001』を読み直せませんでした。一覧は、前に読んだときのままです。", screen.Notice);
        Assert.DoesNotContain("戻っています", screen.Notice);
        string? question = null;
        Assert.False(screen.Choose(text => { question = text; return false; }));
        Assert.Contains("『2026A8001』を読み直せませんでした。", question);
        Assert.DoesNotContain("開けませんでした", question);
        Assert.Null(screen.Dialog.SelectedPath);

        // 一覧は前のままでも、足した名前は対象として扱わない (もう一度押しても、二重には足さない)。
        Assert.True(screen.OpenMenu());
        Assert.False(screen.ExcludeItem.Enabled);
        Assert.Equal("『run.log』は、もう取得しないファイルです", screen.ExcludeItem.Text);
        Assert.False(screen.Exclude("run.log"));
        Assert.Equal("run.log", screen.Dialog.ExcludePattern);
    }, pattern: "*");

    [Fact]
    public void 取得しないファイルの名前で_どのファイルも外れるフォルダは_知らせ_確かめてから選ぶ() => OnScreen(screen =>
    {
        screen.Remote.Put("a.tmp", [1]);
        screen.Remote.Put("b.TMP", [2]);
        screen.Go("/xustrg0/2026A8001");
        Assert.Contains("取得の対象 [すべてのファイル (*.tmp を除く)] のファイルも、中のフォルダも、まだありません", screen.Notice);
        var asked = 0;
        Assert.False(screen.Choose(_ => { asked++; return false; }));
        Assert.Equal(1, asked);
    }, pattern: "*", exclude: "*.tmp");

    [Fact]
    public void 取得しないファイルの名前があっても_空のフォルダは知らせずに選べる() => OnScreen(screen =>
    {
        // 実験の前の、まだ空の実験のフォルダを選ぶのは、ふつうの使い方 (除外が無いときと同じ)。
        screen.Go("/xustrg0/2026A8001");
        Assert.Equal(string.Empty, screen.Notice);
        var asked = 0;
        Assert.True(screen.Choose(_ => { asked++; return false; }));
        Assert.Equal(0, asked);
    }, pattern: "*", exclude: "*.tmp");

    [Fact]
    public void 中がリンクだけのフォルダは_取得するものが無いと知らせ_確かめてから選ぶ() => OnScreen(screen =>
    {
        // 監視はリンクの中へ入らない。リンク (名前が条件に合わない) だけのフォルダを、「中の画像も取得する」とは言わない。
        screen.Remote.PutLink("latest", [1]);
        screen.Go("/xustrg0/2026A8001");
        Assert.NotEqual(string.Empty, screen.Notice);
        Assert.Contains("サブフォルダ 1 個 / ファイル 0 個", screen.Status);
        Assert.DoesNotContain("中の画像も取得します", screen.Status);
        var asked = 0;
        Assert.False(screen.Choose(_ => { asked++; return false; }));
        Assert.Equal(1, asked);
    });

    [Fact]
    public void パンくずの各階層から_そのフォルダへ戻れる() => OnScreen(screen =>
    {
        screen.Remote.Put("det_000001.img", [1]);
        screen.Go("/xustrg0/2026A8001/123456");

        var links = screen.Crumbs.Links.Cast<LinkLabel.Link>().ToList();
        Assert.Equal(["/", "/xustrg0", "/xustrg0/2026A8001", "/xustrg0/2026A8001/123456"], links.Select(l => (string)l.LinkData!));
        Assert.Equal(
            ["/", "xustrg0", "2026A8001", "123456"],
            links.Select(l => screen.Crumbs.Text.Substring(l.Start, l.Length)));

        // 途中の階層を押す = そのパスへ移る。
        screen.Go((string)links[2].LinkData!);
        Assert.Equal("/xustrg0/2026A8001", screen.Current);
        Assert.Equal(3, screen.Crumbs.Links.Count);
        Assert.Equal("『2026A8001』を、監視するフォルダにする", screen.Ok.Text);

        screen.Go("/");
        Assert.Equal("/", screen.Current);
        Assert.Equal("/", screen.Crumbs.Text);
    });

    [Fact]
    public void パンくずの組み立てと_長いときのまとめ方()
    {
        Assert.Equal([("/", "/")], RemoteFolderDialog.BuildCrumbs("/"));
        var crumbs = RemoteFolderDialog.BuildCrumbs("/a/b/c/d/e");
        Assert.Equal([("/", "/"), ("a", "/a"), ("b", "/a/b"), ("c", "/a/b/c"), ("d", "/a/b/c/d"), ("e", "/a/b/c/d/e")], crumbs);

        // 収まるときは、そのまま。
        Assert.Same(crumbs, RemoteFolderDialog.CollapseCrumbs(crumbs, 4));
        Assert.Same(crumbs, RemoteFolderDialog.CollapseCrumbs(crumbs, 5));

        // 途中をまとめた「…」は、まとめた中でいちばん深い階層へ移る。末尾は残す。
        Assert.Equal([("/", "/"), ("…", "/a/b/c"), ("d", "/a/b/c/d"), ("e", "/a/b/c/d/e")], RemoteFolderDialog.CollapseCrumbs(crumbs, 2));
        Assert.Equal([("/", "/"), ("…", "/a/b/c/d"), ("e", "/a/b/c/d/e")], RemoteFolderDialog.CollapseCrumbs(crumbs, 1));
    }
}
