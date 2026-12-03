using SftpWatcher.Core;
using SftpWatcher.Core.Tests;
using Xunit;

namespace SftpWatcher.WinForms.Tests;

/// <summary>
/// サーバーの質問を尋ねる窓口 (<see cref="LoginPrompter"/>) と、質問の画面 (<see cref="AuthenticationPromptDialog"/>) を確かめる。
/// 質問は通信のスレッドから来て、画面は画面のスレッドに出す。互いに待ち合って固まらないこと、答えが 1 回だけ返ることを見る。
/// </summary>
public sealed class LoginPrompterTests
{
    private const string Identity = "tanaka@xhpcfep:22";

    private static InteractivePrompt Prompt(string request = "Verification code:", bool echoed = false, CancellationToken token = default, int index = 1, int count = 1, double timeoutSeconds = 90) =>
        new(string.Empty, request, echoed)
        {
            CancellationToken = token,
            Index = index,
            Count = count,
            Timeout = TimeSpan.FromSeconds(timeoutSeconds),
            Kind = InteractivePromptKind.OneTimeCode,
        };

    /// <summary>画面のスレッドの処理を進めながら、通信のスレッドの仕事が終わるのを待つ。</summary>
    private static T Pump<T>(Task<T> task, int timeoutMs = 10000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!task.IsCompleted)
        {
            Application.DoEvents();
            Assert.True(Environment.TickCount64 < deadline, "時間内に終わりませんでした。");
            Thread.Sleep(5);
        }

        return task.GetAwaiter().GetResult();
    }

    [Fact]
    public void 質問は画面のスレッドで尋ね_答えを通信のスレッドへ返す() => Sta.Run(() =>
    {
        using var anchor = new Control();
        var log = new ListLog();
        var prompter = new LoginPrompter(SynchronizationContext.Current, log);
        var uiThread = Environment.CurrentManagedThreadId;
        LoginQuestion? seen = null;
        var shownOn = 0;
        prompter.ShowQuestion = question =>
        {
            seen = question;
            shownOn = Environment.CurrentManagedThreadId;
            Assert.True(prompter.IsAsking);
            return "SECRET-123456";
        };

        var answer = Pump(Task.Run(() => prompter.Ask(Prompt(), Identity)));

        Assert.Equal("SECRET-123456", answer);
        Assert.Equal(uiThread, shownOn);
        Assert.Equal(Identity, seen!.Identity);
        Assert.Equal("Verification code:", seen.Prompt.Request);
        Assert.Equal(1, prompter.Asked);
        Assert.False(prompter.IsAsking);

        // ログには、質問文と、入力があったことだけを残す。答えは残さない。
        Assert.Contains(log.Entries, e => e.Message.Contains("質問に答える画面を出します: 「Verification code:」", StringComparison.Ordinal));
        Assert.DoesNotContain(log.Entries, e => e.Message.Contains("SECRET", StringComparison.Ordinal));
    });

    [Fact]
    public void 取り消しは_null_を返す() => Sta.Run(() =>
    {
        using var anchor = new Control();
        var prompter = new LoginPrompter(SynchronizationContext.Current, new ListLog()) { ShowQuestion = _ => null };
        Assert.Null(Pump(Task.Run(() => prompter.Ask(Prompt(), Identity))));
    });

    [Fact]
    public void 画面のスレッドが空いていなくても_質問を取り下げれば_通信のスレッドは待ち続けない() => Sta.Run(() =>
    {
        // 画面のスレッドが、監視の停止を待って止まっている (ここでは、メッセージを処理しないことで模擬する)。
        using var anchor = new Control();
        var prompter = new LoginPrompter(SynchronizationContext.Current, new ListLog());
        var shown = 0;
        prompter.ShowQuestion = _ =>
        {
            shown++;
            return "late";
        };

        using var withdrawn = new CancellationTokenSource();
        var asking = Task.Run(() => prompter.Ask(Prompt(token: withdrawn.Token), Identity));
        Thread.Sleep(200);
        Assert.False(asking.IsCompleted);

        // Core が質問を取り下げた (停止・切断・時間切れ)。画面のスレッドが動いていなくても、すぐに戻る。
        withdrawn.Cancel();
        Assert.True(asking.Wait(TimeSpan.FromSeconds(5)));
        Assert.Null(asking.Result);

        // 取り下げた後で画面のスレッドが動き出しても、その質問の画面は出さない。答えも、どこにも渡らない。
        Application.DoEvents();
        Assert.Equal(0, shown);

        // 次の質問は、ふつうに尋ねられる (前の質問が、順番待ちを塞いだままにならない)。
        Assert.Equal("late", Pump(Task.Run(() => prompter.Ask(Prompt(), Identity))));
        Assert.Equal(1, shown);
    });

    [Fact]
    public void 質問の画面は_同時に_2_つ出さない() => Sta.Run(() =>
    {
        using var anchor = new Control();
        var prompter = new LoginPrompter(SynchronizationContext.Current, new ListLog());
        var open = 0;
        var maxOpen = 0;
        prompter.ShowQuestion = question =>
        {
            open++;
            maxOpen = Math.Max(maxOpen, open);

            // 画面を開いている間も、画面のスレッドはメッセージを処理している (もう 1 つの質問が、ここへ割り込めてしまわないか)。
            var until = Environment.TickCount64 + 150;
            while (Environment.TickCount64 < until)
            {
                Application.DoEvents();
                Thread.Sleep(5);
            }

            open--;
            return question.Prompt.Request;
        };

        var first = Task.Run(() => prompter.Ask(Prompt("first:"), Identity));
        var second = Task.Run(() => prompter.Ask(Prompt("second:"), Identity));
        Assert.Equal("first:", Pump(first));
        Assert.Equal("second:", Pump(second));
        Assert.Equal(1, maxOpen);
    });

    [Fact]
    public void 残り時間は_質問のまとまりの最初から数える()
    {
        // Core の期限は、サーバーが 1 回に送ってきた質問の組ごとに 1 つ。2 問目に、また 90 秒と出さない。
        var prompter = new LoginPrompter(null, new ListLog());
        var first = prompter.Describe(Prompt("Password:", index: 1, count: 2), Identity);
        Thread.Sleep(60);
        var second = prompter.Describe(Prompt("Code:", index: 2, count: 2), Identity);
        Assert.Equal(first.DeadlineTick, second.DeadlineTick);
        Assert.InRange(first.DeadlineTick - Environment.TickCount64, 80_000, 90_000);

        // 次のまとまり (1 問目) では、数え直す。
        Thread.Sleep(30);
        Assert.True(prompter.Describe(Prompt("Password:", index: 1, count: 1), Identity).DeadlineTick > first.DeadlineTick);

        // 期限が無い質問。
        Assert.Equal(0, prompter.Describe(Prompt(timeoutSeconds: 0), Identity).DeadlineTick);
    }

    [Fact]
    public void 残り時間は_Core_の期限の時刻から数え_2_問目でも_90_秒に戻らない()
    {
        // Core は、2 問目には残りの時間 (Timeout) と、まとまり全体の期限 (DeadlineUtc) を渡す。
        var ticks = 1_000_000L;
        var utc = new DateTimeOffset(2026, 11, 26, 7, 0, 0, TimeSpan.Zero);
        var prompter = new LoginPrompter(null, new ListLog()) { Ticks = () => ticks, UtcNow = () => utc };
        var deadline = utc.AddSeconds(90);

        var first = prompter.Describe(Prompt("Password:", index: 1, count: 2) with { DeadlineUtc = deadline }, Identity);
        Assert.Equal(90_000, first.DeadlineTick - ticks);

        // 1 問目で 70 秒使った。
        ticks += 70_000;
        utc = utc.AddSeconds(70);
        var second = prompter.Describe(Prompt("Code:", index: 2, count: 2, timeoutSeconds: 20) with { DeadlineUtc = deadline }, Identity);
        Assert.InRange(second.DeadlineTick - ticks, 19_000, 21_000);

        // 期限を過ぎてから届いた質問は、すぐに時間切れ (「期限なし」の 0 にはしない)。
        utc = utc.AddSeconds(30);
        var late = prompter.Describe(Prompt("Code:", index: 2, count: 2, timeoutSeconds: 0) with { DeadlineUtc = deadline }, Identity);
        Assert.NotEqual(0, late.DeadlineTick);
        Assert.True(late.DeadlineTick <= ticks);
    }

    [Fact]
    public void 同じ回で先に済んだ質問は_Core_が知らせたものだけを添え_窓口では持ち越さない()
    {
        var prompter = new LoginPrompter(null, new ListLog()) { ShowQuestion = _ => "answer" };
        LoginQuestion? shown = null;
        prompter.ShowQuestion = question =>
        {
            shown = question;
            return "x";
        };

        // 1 回目の接続: 2 問とも画面で尋ねる (1 問目のパスワードも人が答えた)。
        prompter.Ask(Prompt("Password:", index: 1, count: 2), Identity);
        Assert.Empty(shown!.Earlier);
        prompter.Ask(Prompt("Verification code:", index: 2, count: 2) with { Earlier = [new EarlierPrompt("Password:", EarlierAnswer.Typed)] }, Identity);
        Assert.Equal([new EarlierPrompt("Password:", EarlierAnswer.Typed)], shown.Earlier);

        // 不具合の再現: 2 回目の接続で、1 問目を設定のパスワードで自動で答え、2 問目だけを尋ねる (画面は 2 問目から始まる)。
        // 前の接続で画面に答えた質問を「1 問目」として残さず、Core が知らせた、この回の 1 問目 (自動で答えたもの) だけを出す。
        prompter.Ask(Prompt("Verification code:", index: 2, count: 2) with { Earlier = [new EarlierPrompt("Password:", EarlierAnswer.SavedPassword)] }, Identity);
        Assert.Equal([new EarlierPrompt("Password:", EarlierAnswer.SavedPassword)], shown.Earlier);
        Assert.Equal("1 問目「Password:」は、設定のパスワードで自動で答えました。", AuthenticationPromptDialog.EarlierLines(shown.Earlier));

        // Core が何も知らせない回には、何も添えない。
        prompter.Ask(Prompt("Verification code:", index: 2, count: 2), Identity);
        Assert.Empty(shown.Earlier);
    }

    [Fact]
    public void 先に済んだ質問は_誰が何で答えたかを書き分ける()
    {
        Assert.Equal(
            "1 問目「Password:」は、入力済みです。\r\n2 問目「Cluster password:」は、前に入力した答えで自動で答えました。\r\n3 問目「Token:」は、設定のパスワードで自動で答えました。",
            AuthenticationPromptDialog.EarlierLines([
                new EarlierPrompt("Password:", EarlierAnswer.Typed),
                new EarlierPrompt("Cluster password:", EarlierAnswer.Remembered),
                new EarlierPrompt("Token:\u001b[0m", EarlierAnswer.SavedPassword),
            ]));
    }

    [Fact]
    public void 前に入力した答えが通らなかった質問には_そのことを赤い字で添える() => Sta.Run(() =>
    {
        // 前の回・前の接続で、入力した答えだけを返して通らなかった。入力した答えが複数 (パスワードとコードを両方入力した、同じ文の質問が 2 つ)
        // のこともあるので、この質問の答えが違っていたとは言わない (r3-out.md A4)。
        var code = Prompt("Verification code:", index: 2, count: 2) with { PreviousAnswer = PreviousAnswer.Rejected, Earlier = [new EarlierPrompt("Password:", EarlierAnswer.Typed)] };
        using var dialog = new AuthenticationPromptDialog(new LoginQuestion(code, Identity, 0, code.Earlier));
        Assert.Equal("前回の入力ではログインできませんでした。今回の質問に答えてください (コードは、いま表示されているものを入力してください)。", dialog.RejectedText);
        Assert.DoesNotContain("コードでは", dialog.RejectedText);
        Assert.DoesNotContain("受け付けられませんでした", dialog.RejectedText);
        Assert.Equal("1 問目「Password:」は、入力済みです。", dialog.EarlierText);

        var other = new InteractivePrompt(string.Empty, "Answer:", IsEchoed: false) { PreviousAnswer = PreviousAnswer.Rejected };
        using var otherDialog = new AuthenticationPromptDialog(new LoginQuestion(other, Identity, 0, []));
        Assert.Equal("前回の入力ではログインできませんでした。今回の質問に答えてください。", otherDialog.RejectedText);

        // 前の接続で、設定のパスワード (自動) とコードを一緒に返して通らなかった: どちらが違っていたのかは分からない。コードだけが誤りと言わない。
        var mixed = code with { PreviousAnswer = PreviousAnswer.RejectedWithSavedPassword };
        using var mixedDialog = new AuthenticationPromptDialog(new LoginQuestion(mixed, Identity, 0, mixed.Earlier));
        Assert.Equal("前回はログインできませんでした (設定のパスワードと、入力した答えのどちらが違っていたのかは分かりません)。設定のパスワードも確認し、今回の質問に答えてください。", mixedDialog.RejectedText);
        Assert.DoesNotContain("コードでは", mixedDialog.RejectedText);

        // 覚えた答え (自動) と一緒に返して通らなかった。
        using var automaticDialog = new AuthenticationPromptDialog(new LoginQuestion(code with { PreviousAnswer = PreviousAnswer.RejectedWithAutomatic }, Identity, 0, []));
        Assert.StartsWith("前回はログインできませんでした (自動で答えた質問もあるので、", automaticDialog.RejectedText);

        // 同じ接続の次の回で、サーバーがもう一度尋ねている (通らなかったとは、まだ分からない)。
        using var again = new AuthenticationPromptDialog(new LoginQuestion(code with { PreviousAnswer = PreviousAnswer.AskedAgain }, Identity, 0, []));
        Assert.Equal("サーバーが、もう一度コードの入力を求めています。いま表示されているコードを入力してください。", again.RejectedText);
        using var againOther = new AuthenticationPromptDialog(new LoginQuestion(other with { PreviousAnswer = PreviousAnswer.AskedAgain }, Identity, 0, []));
        Assert.Equal("サーバーが、もう一度この質問への入力を求めています。答えを確かめて、入力してください。", againOther.RejectedText);

        // 設定のパスワードを、覚えた答えと一緒に送って通らなかった (r4-out.md A4): 送り直していないことだけを添え、パスワードが違うとは言わない。
        var withheld = new InteractivePrompt(string.Empty, "Password:", IsEchoed: false) { Kind = InteractivePromptKind.Password, SavedPasswordNotResentAfterCombinedFailure = true };
        using var withheldDialog = new AuthenticationPromptDialog(new LoginQuestion(withheld, Identity, 0, []));
        Assert.Equal(AuthenticationPromptDialog.SavedPasswordNotResentText, withheldDialog.RejectedText);
        Assert.Contains("どれが違っていたのかは分かりません", withheldDialog.RejectedText);
        Assert.DoesNotContain("通りませんでした", withheldDialog.RejectedText);

        // 何も通らなかったことが無ければ、何も出さない。
        using var plain = new AuthenticationPromptDialog(new LoginQuestion(Prompt(), Identity, 0, []));
        Assert.Equal(string.Empty, plain.RejectedText);
    });

    [Fact]
    public void サーバーの案内は_待たずに受け取り_同じバナーをログに積まない()
    {
        var log = new ListLog();
        var prompter = new LoginPrompter(null, log);
        Assert.Null(prompter.LastNotice);

        prompter.Notice(new AuthenticationNotice("Authorized use only.\u001b[0m", IsBanner: true), Identity);
        prompter.Notice(new AuthenticationNotice("Authorized use only.\u001b[0m", IsBanner: true), Identity);
        Assert.Equal("Authorized use only.", prompter.LastNotice!.Text);
        Assert.True(prompter.LastNotice.IsBanner);
        Assert.Single(log.Entries, e => e.Message.Contains("Authorized use only.", StringComparison.Ordinal));

        prompter.Notice(new AuthenticationNotice("スマートフォンで承認してください", IsBanner: false), Identity);
        Assert.Equal("スマートフォンで承認してください", prompter.LastNotice.Text);
        Assert.False(prompter.LastNotice.IsBanner);
        Assert.Contains(log.Entries, e => e.Message.Contains("からの案内: スマートフォンで承認してください", StringComparison.Ordinal));

        prompter.ClearNotice();
        Assert.Null(prompter.LastNotice);
    }

    // ---------------------------------------------------------------- 質問の画面

    private static LoginQuestion Question(InteractivePrompt prompt, long deadline = 0, params EarlierPrompt[] earlier) => new(prompt, Identity, deadline, earlier);

    [Fact]
    public void 質問文は入力欄の上にそのまま出し_サーバーが許した欄だけ文字を見せる() => Sta.Run(() =>
    {
        var prompt = new InteractivePrompt("認証アプリの 6 桁のコードを入力してください。\u0007", "Verification code:‮", IsEchoed: false)
        {
            Banner = "This system is for authorized use only.\r\nhttps://example.invalid/terms",
            Index = 2,
            Count = 2,
            Kind = InteractivePromptKind.OneTimeCode,
            SavedPasswordWasRejected = false,
        };
        using var masked = new AuthenticationPromptDialog(Question(prompt, 0, new EarlierPrompt("Password:", EarlierAnswer.Typed)));
        Assert.Equal("Verification code:", masked.QuestionText);
        Assert.Equal("認証アプリの 6 桁のコードを入力してください。", masked.InstructionText);
        Assert.Contains("authorized use only.", masked.BannerText);
        Assert.Contains("(質問 2 / 2)", masked.HeadingText);
        Assert.Contains(Identity, masked.HeadingText);
        Assert.Equal("1 問目「Password:」は、入力済みです。", masked.EarlierText);
        Assert.True(masked.IsMasked);
        Assert.StartsWith("入力した文字は、伏せて表示します (サーバーの指定)。", masked.HintText);
        Assert.Contains("ワンタイムコード", masked.HintText);
        Assert.Equal(string.Empty, masked.RemainingText);

        // サーバーの文字列は、ただの文字として出す (リンクにする部品を使わない)。
        Assert.Empty(Descendants(masked).OfType<LinkLabel>());
        Assert.All(Descendants(masked).OfType<Label>(), label => Assert.False(label.UseMnemonic));

        using var echoed = new AuthenticationPromptDialog(Question(new InteractivePrompt(string.Empty, "Username:", IsEchoed: true)));
        Assert.False(echoed.IsMasked);
        Assert.StartsWith("入力した文字は、そのまま表示します (サーバーの指定)。", echoed.HintText);
        Assert.DoesNotContain("(質問", echoed.HeadingText);
    });

    [Fact]
    public void 出た直後の送信は受け付けず_空のまま送るのは_2_回押したときだけ() => Sta.Run(() =>
    {
        long now = 1_000_000;
        using var dialog = new AuthenticationPromptDialog(Question(Prompt()), () => now);

        // 出た直後 (1 秒以内) の [送信]: ほかのアプリに打っていた Enter が届いただけかもしれない。
        dialog.TypeForTest("123456");
        dialog.SendForTest();
        Assert.False(dialog.Finished);

        now += 1500;
        dialog.TypeForTest(string.Empty);
        dialog.SendForTest();
        Assert.False(dialog.Finished);
        Assert.True(dialog.EmptyNoteShown);

        // 入力すれば、ふつうに送れる。答えは、打ったとおり (前後の空白も削らない)。
        dialog.TypeForTest(" 123 456 ");
        Assert.False(dialog.EmptyNoteShown);
        dialog.SendForTest();
        Assert.True(dialog.Finished);
        Assert.Equal(LoginPromptOutcome.Answered, dialog.Outcome);
        Assert.Equal(" 123 456 ", dialog.Answer);

        // 終わった後の [送信] は、何も変えない (答えは 1 回だけ)。
        dialog.TypeForTest("other");
        dialog.SendForTest();
        Assert.Equal(" 123 456 ", dialog.Answer);

        // 空のまま 2 回押せば、空の答えを送れる (Enter を押すだけの質問がある)。
        using var empty = new AuthenticationPromptDialog(Question(Prompt()), () => now);
        now += 2000;
        empty.SendForTest();
        Assert.False(empty.Finished);
        empty.SendForTest();
        Assert.Equal(string.Empty, empty.Answer);
        Assert.Equal(LoginPromptOutcome.Answered, empty.Outcome);
    });

    [Fact]
    public void 残り時間を出し_切れたら閉じて_何も返さない() => Sta.Run(() =>
    {
        long now = 1_000_000;
        using var dialog = new AuthenticationPromptDialog(Question(Prompt(), deadline: now + 90_000), () => now);
        Assert.StartsWith("残り 1:30", dialog.RemainingText);
        Assert.False(dialog.RemainingIsUrgent);

        now += 71_000;
        dialog.TickForTest();
        Assert.StartsWith("残り 0:19", dialog.RemainingText);
        Assert.True(dialog.RemainingIsUrgent);

        // 期限の後に押した [送信] は、どこにも渡らない。
        dialog.TypeForTest("123456");
        now += 20_000;
        dialog.TickForTest();
        Assert.True(dialog.Finished);
        Assert.Equal(LoginPromptOutcome.TimedOut, dialog.Outcome);
        dialog.SendForTest();
        Assert.Null(dialog.Answer);
    });

    [Fact]
    public void 質問が取り下げられたら_開いている画面を閉じる() => Sta.Run(() =>
    {
        using var withdrawn = new CancellationTokenSource();
        using var dialog = new AuthenticationPromptDialog(Question(Prompt(token: withdrawn.Token, timeoutSeconds: 0)));

        // 試験の間、利用者の画面に窓を出さない (画面の外に、前面に出さずに開く)。
        dialog.Quiet = true;
        dialog.ShowInTaskbar = false;
        dialog.StartPosition = FormStartPosition.Manual;
        dialog.Location = new Point(-30000, -30000);
        var closeAt = Environment.TickCount64 + 300;
        var timer = new System.Windows.Forms.Timer { Interval = 50 };
        timer.Tick += (_, _) =>
        {
            if (Environment.TickCount64 >= closeAt)
            {
                timer.Stop();

                // 通信のスレッドから取り下げる (停止・切断・Core の側の時間切れ)。
                Task.Run(withdrawn.Cancel);
            }
        };
        timer.Start();

        // 取り下げが無ければ、この呼び出しは戻らない (試験全体の制限時間で不合格になる)。
        dialog.ShowDialog();
        timer.Dispose();
        Assert.Equal(LoginPromptOutcome.Withdrawn, dialog.Outcome);
        Assert.Null(dialog.Answer);

        // 開く前に取り下げられていたら、すぐに閉じる。
        using var late = new AuthenticationPromptDialog(Question(Prompt(token: withdrawn.Token)));
        late.Quiet = true;
        late.StartPosition = FormStartPosition.Manual;
        late.Location = new Point(-30000, -30000);
        late.ShowDialog();
        Assert.Equal(LoginPromptOutcome.Withdrawn, late.Outcome);
    });

    private static IEnumerable<Control> Descendants(Control root)
    {
        foreach (Control child in root.Controls)
        {
            yield return child;
            foreach (var deeper in Descendants(child))
            {
                yield return deeper;
            }
        }
    }
}
