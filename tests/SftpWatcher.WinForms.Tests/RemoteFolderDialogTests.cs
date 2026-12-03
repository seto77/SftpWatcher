using System.Reflection;
using SftpWatcher.Core;
using SftpWatcher.Core.Sftp;
using SftpWatcher.Core.Tests;
using Xunit;

namespace SftpWatcher.WinForms.Tests;

public sealed class RemoteFolderDialogTests
{
    /// <summary>画面の部品と読み込みの入口 (どれも非公開) を、試験から触れるようにまとめたもの。</summary>
    private sealed class Screen : IDisposable
    {
        private const BindingFlags Fields = BindingFlags.Instance | BindingFlags.NonPublic;
        private readonly Type _type = Assembly.Load("SftpWatcher").GetType("SftpWatcher.WinForms.RemoteFolderDialog", true)!;
        private readonly Form _dialog;
        private readonly ISftpSession _session;

        public Screen()
        {
            var options = new ConnectionSettings { Host = "fake", UserName = "u" };
            _dialog = (Form)Activator.CreateInstance(_type, Remote, options, "/first", "*.img")!;
            _session = Remote.Create(options);
            _session.ConnectAsync(default).GetAwaiter().GetResult();
            _type.GetField("_session", Fields)!.SetValue(_dialog, _session);
            Remote.Put("sub-a", [], kind: RemoteEntryKind.Directory);
            Remote.Put("sub-b", [], kind: RemoteEntryKind.Directory);
        }

        public FakeRemote Remote { get; } = new();
        public Button Ok => Control<Button>("_ok");
        public Button Up => Control<Button>("_up");
        public TextBox Path => Control<TextBox>("_path");
        public ListView List => Control<ListView>("_list");
        public string Status => Control<Label>("_status").Text;
        public string Current => (string)_type.GetField("_current", Fields)!.GetValue(_dialog)!;
        public bool WaitCursor => _dialog.UseWaitCursor;

        private T Control<T>(string name) => (T)_type.GetField(name, Fields)!.GetValue(_dialog)!;

        /// <summary>読み込みを最後まで待つ。読めたら true、読めなければ false、途中でやめたら null。</summary>
        public bool? Load(string path)
        {
            var task = (Task<bool>)_type.GetMethod("LoadAsync", Fields)!.Invoke(_dialog, [path])!;
            while (!task.IsCompleted)
            {
                Application.DoEvents();
                Thread.Sleep(1);
            }

            return task.IsCanceled ? null : task.GetAwaiter().GetResult();
        }

        public void Dispose()
        {
            _session.DisposeAsync().GetAwaiter().GetResult();
            _dialog.Dispose();
        }
    }

    /// <summary>画面の部品は、作ったスレッド (STA) の上でだけ触れる。</summary>
    private static void OnScreen(Action<Screen> body)
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                using var screen = new Screen();
                body(screen);
            }
            catch (Exception ex)
            {
                error = ex;
            }
        });
        thread.IsBackground = true;
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(10)));
        if (error is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
        }
    }

    [Fact]
    public void 入力しただけの未確認のフォルダは選べない() => OnScreen(screen =>
    {
        Assert.True(screen.Load("/first"));
        Assert.True(screen.Ok.Enabled);

        // パス欄を書き換えただけでは、そのフォルダも、前に読んだフォルダも選べない。
        screen.Path.Text = "/unconfirmed";
        Assert.False(screen.Ok.Enabled);
        Assert.Equal("/first", screen.Current);

        // 一覧に出ているフォルダへ書き戻せば、また選べる。
        screen.Path.Text = "/first";
        Assert.True(screen.Ok.Enabled);

        screen.Path.Text = "/unconfirmed";
        Assert.True(screen.Load("/next"));
        Assert.True(screen.Ok.Enabled);
        Assert.Equal("/next", screen.Current);
    });

    [Fact]
    public void 移動に失敗したら前の場所と一覧に戻す() => OnScreen(screen =>
    {
        Assert.True(screen.Load("/first"));
        Assert.Equal(["sub-a", "sub-b"], screen.List.Items.Cast<ListViewItem>().Select(i => i.Text));

        // 開けないフォルダ (ファイルを指すリンク、権限の無いフォルダなど) を選んだ。
        screen.Remote.DirectoryExists = false;
        Assert.False(screen.Load("/first/sub-a"));

        // 前に読めていたフォルダの表示に戻り、そこから続けて操作できる。
        Assert.Equal("/first", screen.Current);
        Assert.Equal("/first", screen.Path.Text);
        Assert.Equal(["sub-a", "sub-b"], screen.List.Items.Cast<ListViewItem>().Select(i => i.Text));
        Assert.True(screen.List.Enabled);
        Assert.True(screen.Up.Enabled);
        Assert.True(screen.Ok.Enabled);
        Assert.False(screen.WaitCursor);
        Assert.Contains("/first/sub-a はありません", screen.Status);
        Assert.Contains("/first の表示に戻しました", screen.Status);

        screen.Remote.DirectoryExists = true;
        Assert.True(screen.Load("/first/sub-b"));
        Assert.Equal("/first/sub-b", screen.Current);
    });

    [Fact]
    public void 最初の読み込みに失敗しても上へ移動できる() => OnScreen(screen =>
    {
        // 前に指定していたフォルダがもう無い。戻る先の一覧はまだ無い。
        screen.Remote.DirectoryExists = false;
        Assert.False(screen.Load("/gone/deep"));
        Assert.Equal(string.Empty, screen.Current);
        Assert.Equal("/gone/deep", screen.Path.Text);
        Assert.False(screen.Ok.Enabled);
        Assert.True(screen.Up.Enabled);
        Assert.Empty(screen.List.Items);
        Assert.DoesNotContain("表示に戻しました", screen.Status);
    });

    [Fact]
    public void 読み込み中にパス欄へ入力したら読み込みを止めて表示を直す() => OnScreen(screen =>
    {
        Assert.True(screen.Load("/first"));

        // 一覧を受け取っている最中に、利用者がパス欄を書き換える。
        var during = (Ok: true, List: true, Wait: false);
        screen.Remote.ListingEntries = entries =>
        {
            during = (screen.Ok.Enabled, screen.List.Enabled, screen.WaitCursor);
            screen.Path.Text = "/typed";
            return entries;
        };
        Assert.Null(screen.Load("/slow"));
        screen.Remote.ListingEntries = null;

        // 読んでいる間は選べず、一覧も操作できない。
        Assert.Equal((false, false, true), during);

        // 止めた後: 書きかけのパスはそのまま。一覧は前のフォルダのままで、「読んでいます」の表示は残さない。
        Assert.Equal("/typed", screen.Path.Text);
        Assert.Equal("/first", screen.Current);
        Assert.Equal(2, screen.List.Items.Count);
        Assert.True(screen.List.Enabled);
        Assert.False(screen.WaitCursor);
        Assert.False(screen.Ok.Enabled);
        Assert.DoesNotContain("読んでいます", screen.Status);
        Assert.Contains("読み込みを中止しました。一覧は /first のままです。", screen.Status);

        Assert.True(screen.Load("/typed"));
        Assert.Equal("/typed", screen.Current);
        Assert.True(screen.Ok.Enabled);
    });

    [Fact]
    public void 続けて移動したときは後の読み込みの結果だけを表示する() => OnScreen(screen =>
    {
        Assert.True(screen.Load("/first"));

        // 1 つ目を読んでいる途中で、2 つ目の読み込みが始まって先に終わる。
        bool? second = null;
        screen.Remote.ListingEntries = entries =>
        {
            screen.Remote.ListingEntries = null;
            second = screen.Load("/second");
            return entries;
        };
        Assert.Null(screen.Load("/slow"));

        Assert.True(second);
        Assert.Equal("/second", screen.Current);
        Assert.Equal("/second", screen.Path.Text);
        Assert.True(screen.Ok.Enabled);
        Assert.True(screen.List.Enabled);
        Assert.False(screen.WaitCursor);
        Assert.StartsWith("/second", screen.Status);
    });
}
