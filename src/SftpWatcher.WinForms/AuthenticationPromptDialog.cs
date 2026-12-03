using SftpWatcher.Core;

namespace SftpWatcher.WinForms;

/// <summary>
/// サーバーの質問 (ワンタイムコード、パスワードなど) に答える画面。1 回に 1 問。
/// </summary>
/// <remarks>
/// 使うのは初心者の学生なので、取り違えないことを優先する:
/// <list type="bullet">
/// <item>サーバーの質問文は、言い換えずにそのまま、入力欄のすぐ上に出す (どの質問への答えを打つのかが分かるように)。</item>
/// <item>入力した文字を見せるのは、サーバーが「見せてよい」とした質問だけ。それ以外は伏せる。</item>
/// <item>残り時間を出し、切れたら閉じる (過ぎた後で打った答えは、どこにも送られない)。</item>
/// <item>サーバーから来た文字列は、ただの文字として出す (制御文字は除き、長すぎるものは切る。リンクにしない)。</item>
/// <item>画面が急に前へ出てくるので、ほかのアプリに打っていた Enter で送ってしまわないよう、出た直後の 1 秒は [送信] を受け付けない。
/// 何も入力せずに送るのは、2 回押したときだけ。</item>
/// </list>
/// 答えは、呼び出し側へ返すだけで、どこにも保存しない。
/// </remarks>
internal sealed class AuthenticationPromptDialog : Form
{
    // 出た直後は、[送信] を受け付けない時間 (ミリ秒)。
    private const int AcceptDelayMs = 1000;

    // 残り時間がこれ以下になったら、注意の色にする (秒)。
    private const int HurrySeconds = 20;

    private readonly LoginQuestion _question;
    private readonly Func<long> _clock;
    private readonly TextBox _input = new();
    private readonly Label _remaining = new();
    private readonly Label _emptyNote = new();
    private readonly Button _send = new();
    private readonly Button _cancel = new();
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 250 };
    private readonly ToolTip _toolTip = new() { AutoPopDelay = 20000 };
    private readonly long _acceptFrom;
    private CancellationTokenRegistration _withdrawn;
    private bool _emptyConfirmed;

    /// <param name="question">出す質問。</param>
    /// <param name="clock">時刻の読み方 (試験用。既定は <see cref="Environment.TickCount64"/>)。</param>
    public AuthenticationPromptDialog(LoginQuestion question, Func<long>? clock = null)
    {
        _question = question;
        _clock = clock ?? (() => Environment.TickCount64);
        _acceptFrom = _clock() + AcceptDelayMs;
        var prompt = question.Prompt;

        Text = "サーバーからの質問 — SftpWatcher";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterParent;
        MinimizeBox = false;
        MaximizeBox = false;
        ShowInTaskbar = false;

        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(0, 0, 12, 10);

        const int width = 440;
        var layout = new TableLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            Location = new Point(12, 10),
            Margin = Padding.Empty,
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, width));

        // ---- 何の画面か
        var number = prompt.Count > 1 ? $" (質問 {prompt.Index} / {prompt.Count})" : string.Empty;
        HeadingText = $"サーバー {ServerText.OneLine(question.Identity, 80)} が、ログインのための入力を求めています{number}。";
        layout.Controls.Add(Paragraph(HeadingText, width, bottom: 8));

        // ---- サーバーの案内 (ログイン前の表示と、質問に添えられた説明)。長いことがあるので、質問文とは別の場所に出す。
        BannerText = ServerText.Clean(prompt.Banner, maxLength: 2000, maxLines: 40);
        if (BannerText.Length > 0)
        {
            layout.Controls.Add(Caption("サーバーの表示 (ログイン前の案内):"));
            layout.Controls.Add(ReadOnlyBox(BannerText, width, lines: 4));
        }

        InstructionText = ServerText.Clean(prompt.Instruction, maxLength: 1000, maxLines: 20);
        if (InstructionText.Length > 0)
        {
            layout.Controls.Add(Caption("サーバーからの説明:"));
            layout.Controls.Add(InstructionText.Length > 240 || InstructionText.Split('\n').Length > 5
                ? ReadOnlyBox(InstructionText, width, lines: 5)
                : Paragraph(InstructionText, width, bottom: 8));
        }

        // ---- 同じ回で、先に済んだ質問 (いま何問目に答えているのかを、取り違えないように)
        if (question.Earlier.Count > 0)
        {
            EarlierText = EarlierLines(question.Earlier);
            var earlier = Paragraph(EarlierText, width, bottom: 8);
            earlier.ForeColor = SystemColors.GrayText;
            layout.Controls.Add(earlier);
        }

        // ---- なぜ、もう一度尋ねられているのか
        var rejectedLines = new List<string>();
        if (PreviousAnswerText(prompt.PreviousAnswer, prompt.Kind) is { } previous)
        {
            rejectedLines.Add(previous);
        }

        if (prompt.SavedPasswordWasRejected)
        {
            rejectedLines.Add("設定のパスワードでは、通りませんでした。ここに、正しいパスワードを入力してください。");
        }
        else if (prompt.SavedPasswordNotResentAfterCombinedFailure)
        {
            rejectedLines.Add(SavedPasswordNotResentText);
        }

        if (rejectedLines.Count > 0)
        {
            RejectedText = string.Join("\r\n", rejectedLines);
            var rejected = Paragraph(RejectedText, width, bottom: 8);
            rejected.ForeColor = Color.Firebrick;
            layout.Controls.Add(rejected);
        }

        // ---- 質問文 (そのまま) と、そのすぐ下の入力欄
        layout.Controls.Add(Caption("サーバーの質問:"));
        QuestionText = ServerText.Clean(prompt.Request, maxLength: 400, maxLines: 8);
        if (QuestionText.Length == 0)
        {
            QuestionText = "(質問文はありません)";
        }

        var questionLabel = Paragraph(QuestionText, width, bottom: 4);
        questionLabel.Font = new Font(Font, FontStyle.Bold);
        layout.Controls.Add(questionLabel);

        _input.Width = width;
        _input.Margin = new Padding(0, 0, 0, 4);
        _input.UseSystemPasswordChar = !prompt.IsEchoed;
        _input.MaxLength = 1024;
        _input.TextChanged += (_, _) =>
        {
            _emptyConfirmed = false;
            ShowEmptyNote(false);
        };
        layout.Controls.Add(_input);
        _toolTip.SetToolTip(_input, "上の「サーバーの質問」への答えを入力します。入力した内容は、サーバーへ送るだけで、保存しません。");

        var kind = prompt.Kind switch
        {
            InteractivePromptKind.OneTimeCode => "ワンタイムコード (認証アプリやメールで届く、その場かぎりの数字など) を尋ねているようです。",
            InteractivePromptKind.Password => "ログインのパスワードを尋ねているようです。",
            _ => string.Empty,
        };
        HintText = (prompt.IsEchoed
            ? "入力した文字は、そのまま表示します (サーバーの指定)。"
            : "入力した文字は、伏せて表示します (サーバーの指定)。") + kind;
        var hint = Paragraph(HintText, width, bottom: 6);
        hint.ForeColor = SystemColors.GrayText;
        layout.Controls.Add(hint);

        _emptyNote.AutoSize = true;
        _emptyNote.MaximumSize = new Size(width, 0);
        _emptyNote.Margin = new Padding(0, 0, 0, 6);
        _emptyNote.ForeColor = Color.Firebrick;
        _emptyNote.UseMnemonic = false;
        _emptyNote.Text = "何も入力されていません。空のまま送るときは、もう一度 [送信] を押してください。";
        _emptyNote.Visible = false;
        layout.Controls.Add(_emptyNote);

        // ---- 残り時間
        _remaining.AutoSize = true;
        _remaining.MaximumSize = new Size(width, 0);
        _remaining.Margin = new Padding(0, 0, 0, 8);
        _remaining.UseMnemonic = false;
        layout.Controls.Add(_remaining);
        _toolTip.SetToolTip(_remaining, "この時間のうちに [送信] を押してください。過ぎると、この画面は閉じ、サーバーへは何も送りません\r\n(サーバーが接続を打ち切る前に、こちらからやめるためです)。もう一度やり直せます。");

        // ---- ボタン
        _send.Text = "送信";
        _send.Size = new Size(96, 28);
        _send.Margin = new Padding(6, 0, 0, 0);
        _send.Click += (_, _) => Send();
        _toolTip.SetToolTip(_send, "入力した内容を、サーバーへ送ります。");

        _cancel.Text = "取り消し";
        _cancel.Size = new Size(96, 28);
        _cancel.Margin = new Padding(6, 0, 0, 0);
        _cancel.Click += (_, _) => Finish(LoginPromptOutcome.Cancelled, null);
        _toolTip.SetToolTip(_cancel, "何も送らずに、接続をやめます。あとで、もう一度やり直せます。");

        var buttons = new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.RightToLeft,
            Anchor = AnchorStyles.Right,
            Margin = Padding.Empty,
            WrapContents = false,
        };
        buttons.Controls.Add(_cancel);
        buttons.Controls.Add(_send);
        layout.Controls.Add(buttons);

        Controls.Add(layout);
        AcceptButton = _send;
        CancelButton = _cancel;
        ActiveControl = _input;

        _timer.Tick += (_, _) => UpdateClock();
        UpdateClock();
    }

    /// <summary>入力された答え (取り消し・時間切れ・取り下げなら null)。</summary>
    public string? Answer { get; private set; }

    /// <summary>どう終わったか。</summary>
    public LoginPromptOutcome Outcome { get; private set; } = LoginPromptOutcome.Cancelled;

    // ---- 試験と撮影のための読み出し口
    internal string HeadingText { get; }

    internal string BannerText { get; }

    internal string InstructionText { get; }

    internal string EarlierText { get; } = string.Empty;

    /// <summary>前の答え・設定のパスワードが通らなかったことの知らせ (無ければ空)。</summary>
    internal string RejectedText { get; } = string.Empty;

    /// <summary>同じ回で先に済んだ質問を、1 問 1 行で示す (答えそのものは出さない)。</summary>
    internal static string EarlierLines(IReadOnlyList<EarlierPrompt> earlier) => string.Join("\r\n", earlier.Select((asked, index) =>
    {
        var text = $"{index + 1} 問目「{ServerText.OneLine(asked.Question, 80)}」は、";
        return text + asked.Answer switch
        {
            EarlierAnswer.SavedPassword => "設定のパスワードで自動で答えました。",
            EarlierAnswer.Remembered => "前に入力した答えで自動で答えました。",
            _ => "入力済みです。",
        };
    }));

    /// <summary>
    /// 前に入力した答えで、ログインできなかったことの知らせ (なぜもう一度尋ねられるのかが分かるように)。
    /// 同じ回に入力した答えが複数あった (パスワードとコードを両方入力した、同じ文の質問が 2 つあった) ときは、どれが違っていたのかは分からないので、
    /// この質問の答えが違っていたとは言わない (r3-out.md A4)。
    /// </summary>
    internal static string PreviousAnswerRejectedText(InteractivePromptKind kind) => kind == InteractivePromptKind.OneTimeCode
        ? "前回の入力ではログインできませんでした。今回の質問に答えてください (コードは、いま表示されているものを入力してください)。"
        : "前回の入力ではログインできませんでした。今回の質問に答えてください。";

    /// <summary>
    /// 設定のパスワードを、ほかの質問への答えと一緒に送ってログインできなかったので、自動では送り直していないことの知らせ。
    /// どれが違っていたのかは分からないので、パスワードが違うとは言わない (r4-out.md A4)。
    /// </summary>
    internal const string SavedPasswordNotResentText =
        "前回は、設定のパスワードをほかの質問への答えと一緒に送りましたが、ログインできませんでした (どれが違っていたのかは分かりません)。"
        + "設定のパスワードは自動では送り直していないので、ここにパスワードを入力してください。";

    /// <summary>
    /// なぜもう一度尋ねられるのかの知らせ。どの答えが違っていたのか分からないときは、入力したコードだけが誤りと決めつけない。
    /// 初めて尋ねる質問なら null。
    /// </summary>
    internal static string? PreviousAnswerText(PreviousAnswer previous, InteractivePromptKind kind) => previous switch
    {
        PreviousAnswer.AskedAgain => kind == InteractivePromptKind.OneTimeCode
            ? "サーバーが、もう一度コードの入力を求めています。いま表示されているコードを入力してください。"
            : "サーバーが、もう一度この質問への入力を求めています。答えを確かめて、入力してください。",
        PreviousAnswer.Rejected => PreviousAnswerRejectedText(kind),
        PreviousAnswer.RejectedWithSavedPassword =>
            "前回はログインできませんでした (設定のパスワードと、入力した答えのどちらが違っていたのかは分かりません)。設定のパスワードも確認し、今回の質問に答えてください。",
        PreviousAnswer.RejectedWithAutomatic =>
            "前回はログインできませんでした (自動で答えた質問もあるので、どの答えが違っていたのかは分かりません)。今回の質問に、正しい答えを入力してください。",
        _ => null,
    };

    internal string QuestionText { get; }

    internal string HintText { get; }

    internal string RemainingText => _remaining.Text;

    internal bool RemainingIsUrgent => _remaining.ForeColor == Color.Firebrick;

    internal bool IsMasked => _input.UseSystemPasswordChar;

    internal bool EmptyNoteShown { get; private set; }

    private void ShowEmptyNote(bool show)
    {
        EmptyNoteShown = show;
        _emptyNote.Visible = show;
    }

    internal bool Finished { get; private set; }

    /// <summary>入力欄に文字を入れる (試験と撮影用)。</summary>
    internal void TypeForTest(string text) => _input.Text = text;

    /// <summary>[送信] を押したのと同じ (試験用)。</summary>
    internal void SendForTest() => Send();

    /// <summary>時計を 1 回進める (試験用)。</summary>
    internal void TickForTest() => UpdateClock();

    /// <summary>
    /// 前面に出さず、フォーカスも取らずに開く (開発用の撮影と、試験のとき。開発に使っている PC の作業を邪魔しないため)。
    /// ふだんは false: 小窓が最小表示でも、ほかの窓の後ろでも、気付けるように前へ出す。
    /// </summary>
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    internal bool Quiet { get; set; } = Screenshot.Active;

    protected override bool ShowWithoutActivation => Quiet;

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        _timer.Start();

        // サーバーや監視の側が質問を取り下げたら (切断・停止・Core の側の時間切れ)、開いたままにしない。
        var token = _question.Prompt.CancellationToken;
        if (token.IsCancellationRequested)
        {
            Finish(LoginPromptOutcome.Withdrawn, null);
            return;
        }

        _withdrawn = token.Register(() =>
        {
            try
            {
                if (!IsDisposed && IsHandleCreated)
                {
                    BeginInvoke(() => Finish(LoginPromptOutcome.Withdrawn, null));
                }
            }
            catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException)
            {
                // 閉じている最中。
            }
        });

        if (!Quiet)
        {
            TopMost = true;
            Activate();
            _input.Focus();
        }
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _timer.Stop();
        _withdrawn.Dispose();
        base.OnFormClosed(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _timer.Dispose();
            _toolTip.Dispose();
            _withdrawn.Dispose();
        }

        base.Dispose(disposing);
    }

    private void Send()
    {
        if (Finished)
        {
            return;
        }

        if (_clock() < _acceptFrom)
        {
            // 出た直後。ほかのアプリに打っていた Enter が、ここへ届いただけかもしれない。
            return;
        }

        if (_input.Text.Length == 0 && !_emptyConfirmed)
        {
            // 空の答えを送ると、サーバーの側ではログインの失敗が 1 回増える。うっかりでは送らない。
            _emptyConfirmed = true;
            ShowEmptyNote(true);
            _input.Focus();
            return;
        }

        Finish(LoginPromptOutcome.Answered, _input.Text);
    }

    private void Finish(LoginPromptOutcome outcome, string? answer)
    {
        if (Finished)
        {
            return;
        }

        Finished = true;
        Outcome = outcome;
        Answer = answer;
        _timer.Stop();
        DialogResult = outcome == LoginPromptOutcome.Answered ? DialogResult.OK : DialogResult.Cancel;
        if (IsHandleCreated)
        {
            Close();
        }
    }

    private void UpdateClock()
    {
        if (Finished)
        {
            return;
        }

        if (_question.DeadlineTick <= 0)
        {
            _remaining.Text = string.Empty;
            return;
        }

        var left = _question.DeadlineTick - _clock();
        if (left <= 0)
        {
            _remaining.Text = "時間切れです。";
            Finish(LoginPromptOutcome.TimedOut, null);
            return;
        }

        var seconds = (int)Math.Ceiling(left / 1000.0);
        _remaining.Text = $"残り {seconds / 60}:{seconds % 60:00}　(過ぎると、この画面は閉じます。何も送りません)";
        _remaining.ForeColor = seconds <= HurrySeconds ? Color.Firebrick : SystemColors.ControlText;
    }

    private static Label Caption(string text) => new()
    {
        AutoSize = true,
        Margin = new Padding(0, 0, 0, 2),
        ForeColor = SystemColors.GrayText,
        UseMnemonic = false,
        Text = text,
    };

    /// <summary>折り返して全文を出す文 (リンクにも、ショートカットの下線にもしない)。</summary>
    private static Label Paragraph(string text, int width, int bottom) => new()
    {
        AutoSize = true,
        MaximumSize = new Size(width, 0),
        Margin = new Padding(0, 0, 0, bottom),
        UseMnemonic = false,
        Text = text,
    };

    /// <summary>長い文を、決まった高さの中で読めるようにする (選択してコピーできる。書き換えはできない)。</summary>
    private static TextBox ReadOnlyBox(string text, int width, int lines) => new()
    {
        Multiline = true,
        ReadOnly = true,
        ScrollBars = ScrollBars.Vertical,
        TabStop = false,
        Width = width,
        Height = 8 + (lines * 16),
        Margin = new Padding(0, 0, 0, 8),
        Text = text,
    };
}
