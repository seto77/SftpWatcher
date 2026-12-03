using System.Runtime.InteropServices;

namespace SftpWatcher.WinForms;

/// <summary>
/// 複数行の入力欄 (読み取り専用のログ・詳しい内容) の、見えている位置を扱う。
/// </summary>
/// <remarks>
/// <para>
/// <see cref="TextBoxBase.AppendText"/> は、選択を末尾へ移してから足す (Windows の EM_REPLACESEL)。欄が見えているときは、
/// それで末尾まで送られる (利用者が上へ戻して読んでいても、引き戻される)。欄が見えていない間 ([詳細・ログ] を閉じている間) は送られず、
/// 開いたときには先頭が見える。<see cref="Control.Text"/> を入れ替えると (古い行を捨てるとき・詳しい内容を書き直すとき)、先頭へ戻る。
/// </para>
/// <para>
/// ここでは、見えている最初の行を自分で覚えて戻す (EM_LINESCROLL は、欄が見えていなくても効く)。
/// 書き換えの間は描き直しを止めるので、途中の位置は画面に出ない。
/// </para>
/// </remarks>
internal static class TextBoxScroll
{
    private const int EmGetFirstVisibleLine = 0x00CE;
    private const int EmGetLineCount = 0x00BA;
    private const int EmLineScroll = 0x00B6;
    private const int WmSetRedraw = 0x000B;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint SendMessage(nint hWnd, int msg, nint wParam, nint lParam);

    /// <summary>見えている最初の行 (0 始まり)。</summary>
    public static int FirstVisibleLine(TextBox box) =>
        box.IsHandleCreated ? (int)SendMessage(box.Handle, EmGetFirstVisibleLine, 0, 0) : 0;

    /// <summary>行の数 (末尾の改行の後の、空の行を含む)。</summary>
    public static int LineCount(TextBox box) =>
        box.IsHandleCreated ? Math.Max(1, (int)SendMessage(box.Handle, EmGetLineCount, 0, 0)) : Math.Max(1, box.Lines.Length);

    /// <summary>一度に見える行の数。</summary>
    public static int VisibleLines(TextBox box) => Math.Max(1, box.ClientSize.Height / Math.Max(1, box.Font.Height));

    /// <summary>
    /// 一番下の行が見えているか (新しい行に付いていく状態か)。末尾の改行の後の空の行は、数えない。
    /// </summary>
    public static bool IsAtEnd(TextBox box)
    {
        if (!box.IsHandleCreated)
        {
            return true;
        }

        var lastTextLine = LastTextLine(box);
        return FirstVisibleLine(box) + VisibleLines(box) > lastTextLine;
    }

    /// <summary>一番下の行まで送る (一番下の行が、欄の下の端に来るように)。選択は末尾に置く。</summary>
    public static void ScrollToEnd(TextBox box)
    {
        if (!box.IsHandleCreated)
        {
            return;
        }

        box.Select(box.TextLength, 0);
        ScrollToLine(box, Math.Max(0, LastTextLine(box) + 1 - VisibleLines(box)));
    }

    /// <summary>見えている最初の行を、指定の行にする。</summary>
    public static void ScrollToLine(TextBox box, int first)
    {
        if (!box.IsHandleCreated)
        {
            return;
        }

        var delta = first - FirstVisibleLine(box);
        if (delta != 0)
        {
            SendMessage(box.Handle, EmLineScroll, 0, delta);
        }
    }

    /// <summary>
    /// ログの欄へ足す。一番下を見ていたら新しい行に付いていき、上へ戻して読んでいたら、見えている位置と選択を動かさない。
    /// 行が <paramref name="maxLines"/> を超えたら、古い方から半分を捨てる (そのときも、読んでいる位置は同じ行のまま)。
    /// </summary>
    /// <returns>足した後に、一番下に付いていく状態か。</returns>
    public static bool Append(TextBox box, string text, int maxLines, bool forceFollow = false)
    {
        if (text.Length == 0)
        {
            return IsAtEnd(box);
        }

        if (!box.IsHandleCreated)
        {
            // まだ欄が作られていない。AppendText も、ここで作る (作られる前の位置は無いので、一番下に付いていく扱い)。
            _ = box.Handle;
            forceFollow = true;
        }

        var follow = forceFollow || IsAtEnd(box);
        var first = FirstVisibleLine(box);
        var selectionStart = box.SelectionStart;
        var selectionLength = box.SelectionLength;
        WithoutRedraw(box, () =>
        {
            box.AppendText(text);
            var removed = Trim(box, maxLines);
            if (follow)
            {
                ScrollToEnd(box);
            }
            else
            {
                // 利用者が読んでいる所 (見えている最初の行と、選択) を、捨てた分だけずらして戻す。
                // 選択が捨てた所にまたがっていたら、残った部分だけを選んだままにする。
                var start = Math.Max(0, selectionStart - removed.Chars);
                var length = Math.Max(0, selectionStart + selectionLength - removed.Chars) - start;
                box.Select(start, length);
                ScrollToLine(box, Math.Max(0, first - removed.Lines));
            }
        });

        return follow;
    }

    /// <summary>
    /// 内容を書き換える。見えている最初の行は、そのまま保つ (書き直すたびに先頭へ戻さない)。
    /// </summary>
    public static void SetTextKeepingScroll(TextBox box, string text)
    {
        if (string.Equals(box.Text, text, StringComparison.Ordinal))
        {
            return;
        }

        if (!box.IsHandleCreated)
        {
            box.Text = text;
            return;
        }

        var first = FirstVisibleLine(box);
        WithoutRedraw(box, () =>
        {
            box.Text = text;
            ScrollToLine(box, Math.Min(first, Math.Max(0, LineCount(box) - 1)));
        });
    }

    // 文字のある最後の行 (末尾の改行の後の、空の行を除く)。
    private static int LastTextLine(TextBox box)
    {
        var count = LineCount(box);
        return box.TextLength > 0 && box.Text.EndsWith('\n') ? Math.Max(0, count - 2) : count - 1;
    }

    /// <summary>行が多すぎたら、古い方から捨てる。捨てた行と文字の数を返す。</summary>
    private static (int Lines, int Chars) Trim(TextBox box, int maxLines)
    {
        var lines = LineCount(box);
        if (lines <= maxLines)
        {
            return (0, 0);
        }

        // 長時間運転で画面のログが増え続けないよう、古い方を捨てて半分にする (ファイルのログには全部残っている)。
        var drop = lines - (maxLines / 2);
        var chars = box.IsHandleCreated ? box.GetFirstCharIndexFromLine(drop) : IndexOfLine(box.Text, drop);
        if (chars <= 0)
        {
            return (0, 0);
        }

        box.Text = box.Text[chars..];
        return (drop, chars);
    }

    private static int IndexOfLine(string text, int line)
    {
        var index = 0;
        for (var i = 0; i < line; i++)
        {
            var next = text.IndexOf('\n', index);
            if (next < 0)
            {
                return -1;
            }

            index = next + 1;
        }

        return index;
    }

    private static void WithoutRedraw(TextBox box, Action change)
    {
        if (!box.Visible)
        {
            // 見えていない (描かれない)。描き直しを止める必要は無い。止めた後の WM_SETREDRAW (再開) は、隠れた窓を表示させてしまうことがある
            // (Windows は、描き直しの停止を「見えない印」で行う)。その間は、見えている位置の送り (EM_LINESCROLL) も効かない。
            change();
            return;
        }

        SendMessage(box.Handle, WmSetRedraw, 0, 0);
        try
        {
            change();
        }
        finally
        {
            SendMessage(box.Handle, WmSetRedraw, 1, 0);
            box.Invalidate();
        }
    }
}

/// <summary>
/// ログの欄。利用者が実際に動かしたとき (ホイール・キー・スクロールバー・マウスでの選択) に <see cref="UserScrolled"/> を出す。
/// 「一番下に付いていくか」を、そのたびに覚え直すため (以前は、新しい行を足したときにしか覚え直さなかったので、上へ戻して読んだ後、
/// 新しい行が来ないうちに窓の大きさを変える・最小化から戻すと、一番下へ引き戻された)。
/// </summary>
internal sealed class LogTextBox : TextBox
{
    private const int WmKeyDown = 0x0100;
    private const int WmKeyUp = 0x0101;
    private const int WmVScroll = 0x0115;
    private const int WmLButtonUp = 0x0202;
    private const int WmMouseWheel = 0x020A;

    /// <summary>利用者の操作で、見えている位置が変わったかもしれない (ウィンドウの既定の処理を終えた後に出す)。</summary>
    public event EventHandler? UserScrolled;

    protected override void WndProc(ref Message m)
    {
        base.WndProc(ref m);
        if (m.Msg is WmVScroll or WmMouseWheel or WmKeyDown or WmKeyUp or WmLButtonUp)
        {
            UserScrolled?.Invoke(this, EventArgs.Empty);
        }
    }
}