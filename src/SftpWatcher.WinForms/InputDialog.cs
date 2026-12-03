namespace SftpWatcher.WinForms;

/// <summary>1 行の入力を求める小さなダイアログ (秘密鍵のパスフレーズ、開始のときのパスワード)。</summary>
/// <remarks>
/// サーバーの質問 (ワンタイムコードなど) には、<see cref="AuthenticationPromptDialog"/> を使う (残り時間や、サーバーの文面の扱いが要るため)。
/// </remarks>
internal sealed class InputDialog : Form
{
    private readonly TextBox _input = new();
    private readonly ToolTip _toolTip = new() { AutoPopDelay = 20000 };
    private bool _alternateChosen;

    private InputDialog(string title, string message, bool secret, int messageLines, string? alternate, string? alternateTip)
    {
        // 説明の行数に合わせて、高さを決める (既定は 3 行ぶん)。
        var extra = Math.Max(0, messageLines - 3) * 18;
        Text = title;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterParent;
        MinimizeBox = false;
        MaximizeBox = false;
        ShowInTaskbar = false;
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(440, 150 + extra);

        var label = new Label
        {
            Text = message,
            Location = new Point(14, 14),
            Size = new Size(412, 58 + extra),
            UseMnemonic = false,
        };

        _input.Location = new Point(14, 76 + extra);
        _input.Size = new Size(412, 23);
        _input.UseSystemPasswordChar = secret;

        var ok = new Button { Text = "OK", DialogResult = DialogResult.OK, Location = new Point(256, 112 + extra), Size = new Size(82, 27) };
        var cancel = new Button { Text = "キャンセル", DialogResult = DialogResult.Cancel, Location = new Point(344, 112 + extra), Size = new Size(82, 27) };

        Controls.AddRange([label, _input, ok, cancel]);
        if (alternate is not null)
        {
            // もう 1 つの進み方 (入力せずに進む)。入力が空のまま [OK] を押しても進まないようにして、うっかりを防ぐ。
            var other = new Button { Text = alternate, Location = new Point(14, 112 + extra), Size = new Size(236, 27) };
            other.Click += (_, _) =>
            {
                _alternateChosen = true;
                DialogResult = DialogResult.OK;
                Close();
            };
            Controls.Add(other);
            if (alternateTip is not null)
            {
                _toolTip.SetToolTip(other, alternateTip);
            }

            ok.Enabled = false;
            _input.TextChanged += (_, _) => ok.Enabled = _input.Text.Length > 0;
        }

        AcceptButton = ok;
        CancelButton = cancel;
    }

    /// <summary>開発用の撮影のときは、開いてもフォーカスを取らない (ふだんは、ふつうに前面へ出る)。</summary>
    protected override bool ShowWithoutActivation => Screenshot.Active;

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _toolTip.Dispose();
        }

        base.Dispose(disposing);
    }

    /// <summary>入力を求める。キャンセルされたら null。</summary>
    /// <param name="messageLines">説明の行数 (3 行を超えるときに指定する)。</param>
    public static string? Ask(IWin32Window owner, string title, string message, bool secret, int messageLines = 3)
    {
        using var dialog = new InputDialog(title, message, secret, messageLines, null, null);
        return dialog.ShowDialog(owner) == DialogResult.OK ? dialog._input.Text : null;
    }

    /// <summary>
    /// 入力を求める。入力せずに進む、もう 1 つのボタンを付ける。
    /// </summary>
    /// <returns>キャンセルなら null。もう 1 つのボタンで進んだら空の文字列。入力して [OK] なら、その入力 (空ではない)。</returns>
    public static string? AskOrSkip(IWin32Window owner, string title, string message, bool secret, int messageLines, string alternate, string alternateTip)
    {
        using var dialog = new InputDialog(title, message, secret, messageLines, alternate, alternateTip);
        if (dialog.ShowDialog(owner) != DialogResult.OK)
        {
            return null;
        }

        return dialog._alternateChosen ? string.Empty : dialog._input.Text;
    }
}
