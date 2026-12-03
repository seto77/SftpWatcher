using SftpWatcher.Core.Tests;
using Xunit;

namespace SftpWatcher.WinForms.Tests;

/// <summary>
/// [詳細・ログ] のログの欄と詳しい内容の欄の、見えている位置 (画面は出さず、欄の見えている最初の行で確かめる)。
/// 作者の確認で出た不具合: 開くと前半 (古い記録) が見え、Ctrl + End で下を見ても、すぐ上へ戻された。
/// </summary>
public sealed class LogViewTests : IDisposable
{
    private readonly TempDirectory _dir = new();
    private readonly FakeRemote _remote = new();

    public void Dispose() => _dir.Dispose();

    private MainForm Open()
    {
        var settings = new AppSettings { Host = "fake", UserName = "u", RemotePath = "/data/run1", LocalDirectory = Path.Combine(_dir.Path, "data") };
        Assert.True(new SettingsStore(_dir.File("settings.json")).Commit(settings).Ok);
        var form = new MainForm(_remote, new SettingsStore(_dir.File("settings.json")), new RunRecordStore(_dir.File("runtime.json")), _dir.File("logs"));
        form.CreateControl();
        return form;
    }

    private static void Lines(MainForm form, string prefix, int count)
    {
        var text = new System.Text.StringBuilder();
        for (var i = 0; i < count; i++)
        {
            text.Append(prefix).Append(' ').Append(i).Append("\r\n");
        }

        form.AppendLogText(text.ToString());
    }

    [Fact]
    public void 閉じている間に溜まった記録は_開いたときに一番下の最新が見える() => Sta.Run(() =>
    {
        using var form = Open();
        Lines(form, "closed", 300);
        form.ShowDetails(true);

        var view = form.LogView;
        Assert.True(view.AtEnd);
        Assert.True(view.First > 250, $"見えている最初の行が {view.First} (先頭の方が見えています)。");
        Assert.Equal("closed 299", form.Find<TextBox>("txtLog").Lines[view.Lines - 2]);
    });

    [Fact]
    public void 一番下を見ているときは_新しい行に付いていく() => Sta.Run(() =>
    {
        using var form = Open();
        form.ShowDetails(true);
        Lines(form, "a", 100);
        var before = form.LogView;
        Lines(form, "b", 40);

        Assert.True(form.LogView.AtEnd, $"{before} -> {form.LogView}");
        Assert.True(form.LogView.First >= before.First + 40, $"{before} -> {form.LogView}");

        // 何度足しても (タイマーの更新をはさんでも)、一番下のまま。
        for (var i = 0; i < 5; i++)
        {
            form.Tick();
            Lines(form, "c" + i, 3);
            Assert.True(form.LogView.AtEnd);
        }
    });

    [Fact]
    public void 上へ戻して読んでいるときは_新しい行が来ても_見えている位置と選択を動かさない() => Sta.Run(() =>
    {
        using var form = Open();
        form.ShowDetails(true);
        Lines(form, "a", 200);
        var log = form.Find<TextBox>("txtLog");
        form.ScrollLogForTest(30);
        log.Select(log.GetFirstCharIndexFromLine(31), 5);
        Assert.False(form.LogView.AtEnd);

        for (var i = 0; i < 5; i++)
        {
            Lines(form, "b" + i, 20);
            form.Tick();
        }

        Assert.Equal(30, form.LogView.First);
        Assert.False(form.LogView.AtEnd);
        Assert.Equal((log.GetFirstCharIndexFromLine(31), 5), (log.SelectionStart, log.SelectionLength));

        // 一番下まで戻すと (Ctrl + End など)、また付いていく。
        log.Select(log.TextLength, 0);
        form.ScrollLogForTest(form.LogView.Lines);
        Lines(form, "c", 10);
        Assert.True(form.LogView.AtEnd);
    });

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern nint SendMessage(nint hWnd, int msg, nint wParam, nint lParam);

    [Fact]
    public void 実際のスクロールバーとキーで上へ戻した後は_新しい行が来ないうちに窓の大きさを変えても_読んでいる位置から動かさない() => Sta.Run(() =>
    {
        // 点検で見つかった残り: 試験用の送りでは「付いていく」を覚え直していたが、実際のホイール・キー・スクロールバーでは覚え直さず、
        // 上へ戻して読んだ後に窓の大きさを変える (最小化から戻す) と、一番下へ引き戻された。
        using var form = Open();
        form.ShowDetails(true);
        Lines(form, "a", 300);
        var log = form.Find<TextBox>("txtLog");
        Assert.True(form.LogView.AtEnd);

        // スクロールバーで 1 画面ずつ上へ (WM_VSCROLL / SB_PAGEUP)。欄の既定の処理が動かし、その後で覚え直す。
        const int WmVScroll = 0x0115, SbPageUp = 2;
        SendMessage(log.Handle, WmVScroll, SbPageUp, 0);
        SendMessage(log.Handle, WmVScroll, SbPageUp, 0);
        var reading = form.LogView.First;
        Assert.False(form.LogView.AtEnd, form.LogView.ToString());

        // 窓の大きさを変える (欄が小さくなり、また大きくなる。最小化と元に戻すのと同じ流れ)。
        log.Height /= 2;
        log.Height *= 2;
        form.Size = new Size(form.Width + 40, form.Height + 60);
        Assert.Equal(reading, form.LogView.First);
        Assert.False(form.LogView.AtEnd);

        // キーで一番下へ戻すと (Ctrl + End)、また付いていく。大きさを変えても、一番下のまま。
        log.Focus();
        log.Select(log.TextLength, 0);
        TextBoxScroll.ScrollToEnd(log);
        const int WmKeyUp = 0x0101, VkEnd = 0x23;
        SendMessage(log.Handle, WmKeyUp, VkEnd, 0);
        log.Height /= 2;
        Assert.True(form.LogView.AtEnd);
        log.Height *= 2;
        Assert.True(form.LogView.AtEnd);
    });

    [Fact]
    public void 行が増えすぎて古い方を捨てても_読んでいる行は同じ行のままで_一番下を見ていれば一番下のまま() => Sta.Run(() =>
    {
        using var form = Open();
        form.ShowDetails(true);
        var log = form.Find<TextBox>("txtLog");
        Lines(form, "old", 2990);

        // 読んでいる: 2,000 行目を見ている。捨てると、その行は上へ詰まるが、見えている行の中身は同じ。
        form.ScrollLogForTest(2000);
        var reading = log.Lines[2000];
        Lines(form, "new", 30);
        Assert.True(form.LogView.Lines <= 3001, "古い方を捨てていません。");
        Assert.Equal(reading, log.Lines[form.LogView.First]);
        Assert.False(form.LogView.AtEnd);

        // 一番下を見ている: 捨てても一番下のまま。
        log.Select(log.TextLength, 0);
        form.ScrollLogForTest(form.LogView.Lines);
        Lines(form, "more", 1600);
        Assert.True(form.LogView.AtEnd);
        Assert.Equal("more 1599", log.Lines[form.LogView.Lines - 2]);
    });

    [Fact]
    public void 詳しい内容の欄は_書き直しても_利用者が送った位置を保つ() => Sta.Run(() =>
    {
        using var host = new Form();
        var box = new TextBox { Multiline = true, ScrollBars = ScrollBars.Vertical, Size = new Size(300, 120) };
        host.Controls.Add(box);
        host.CreateControl();
        _ = box.Handle;
        TextBoxScroll.SetTextKeepingScroll(box, string.Join("\r\n", Enumerable.Range(0, 80).Select(i => $"行 {i}")));
        TextBoxScroll.ScrollToLine(box, 40);
        Assert.Equal(40, TextBoxScroll.FirstVisibleLine(box));

        // 毎秒の書き直し (時刻などが変わる)。以前は、ここで先頭へ戻った。
        TextBoxScroll.SetTextKeepingScroll(box, string.Join("\r\n", Enumerable.Range(0, 80).Select(i => $"行 {i} (更新)")));
        Assert.Equal(40, TextBoxScroll.FirstVisibleLine(box));

        // 短くなったら、収まる所まで。
        TextBoxScroll.SetTextKeepingScroll(box, "1 行だけ");
        Assert.Equal(0, TextBoxScroll.FirstVisibleLine(box));
    });
}