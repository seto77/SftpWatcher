using Renci.SshNet;
using Renci.SshNet.Common;
using SftpWatcher.Core.Sftp;

namespace SftpWatcher.Core.Tests;

/// <summary>
/// 認証の対話の決まり (何を自動で答えるか、どこまで待つか) を、SSH.NET の待ちを模擬して、実際の経路
/// (<see cref="AuthenticationExchange.RunInteractive"/> と <see cref="AuthenticationExchange.OnPrompt"/>) を通して確かめる。
/// </summary>
public sealed class AuthenticationExchangeTests
{
    private const string Saved = "saved-password-1";

    /// <summary>SSH のセッションの代わり。閉じられたら、待っている「サーバーの応答待ち」を起こす。</summary>
    private sealed class FakeSession : IAuthenticationSession
    {
        public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(20);

        public ManualResetEventSlim Closed { get; } = new();

        public int Disconnects;

        public List<TimeSpan> TimeoutsSeen { get; } = [];

        public void Disconnect()
        {
            Interlocked.Increment(ref Disconnects);
            Closed.Set();
        }
    }

    private static AuthenticationPromptEventArgs Request(string instruction, params (string Text, bool Echo)[] prompts) =>
        new("user", instruction, "", [.. prompts.Select((p, i) => new AuthenticationPrompt(i, p.Echo, p.Text))]);

    /// <summary>
    /// SSH.NET の keyboard-interactive の動きを模擬する: 質問を 1 まとまりずつ別のスレッドで処理させ、例外が出たらそれを投げ、
    /// 全部に答えたら <paramref name="result"/> を返す。<paramref name="silentAfter"/> 個の質問の後は、サーバーが黙る
    /// (接続が閉じられるまで待って、SSH.NET と同じ例外を投げる)。
    /// </summary>
    private static Func<AuthenticationResult> Server(
        AuthenticationExchange exchange, FakeSession session, AuthenticationResult result, int? silentAfter, params AuthenticationPromptEventArgs[] requests)
    {
        return () =>
        {
            session.TimeoutsSeen.Add(session.Timeout);
            for (var i = 0; i < requests.Length; i++)
            {
                if (silentAfter == i)
                {
                    break;
                }

                var request = requests[i];
                var answer = Task.Run(() => exchange.OnPrompt(request));
                // 回答が決まるか、接続が閉じられるかを待つ (スレッドプールのスレッドを塞いだまま残さないよう、この場で待つ)。
                var index = WaitHandle.WaitAny([((IAsyncResult)answer).AsyncWaitHandle, session.Closed.WaitHandle]);
                if (index != 0 && !answer.IsCompleted)
                {
                    throw new SshConnectionException("Client not connected.");
                }

                if (answer.IsFaulted)
                {
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(answer.Exception!.GetBaseException()).Throw();
                }

                if (request.Prompts.Any(p => p.Response is null))
                {
                    throw new SshAuthenticationException("Response is null");
                }
            }

            if (silentAfter is not null)
            {
                session.Closed.Wait();
                throw new SshConnectionException("Client not connected.");
            }

            return result;
        };
    }

    private static ConnectionSettings Settings(Func<InteractivePrompt, string?>? handler = null, string? password = Saved, AuthenticationMemory? memory = null, bool attended = true) => new()
    {
        Host = "h",
        UserName = "user",
        Password = password,
        InteractivePromptHandler = handler,
        AuthenticationMemory = memory,
        Attended = attended,
        ConnectTimeout = TimeSpan.FromSeconds(20),
        InteractiveAnswerTimeout = TimeSpan.FromSeconds(120),
    };

    private static AuthenticationResult Run(AuthenticationExchange exchange, FakeSession session, AuthenticationResult result, params AuthenticationPromptEventArgs[] requests) =>
        exchange.RunInteractive(session, Server(exchange, session, result, null, requests));

    // ---------------------------------------------------------------- 何を自動で答えるか

    [Fact]
    public void 通常のパスワードの質問には保存値を答え_コードは人に尋ねる()
    {
        var asked = new List<InteractivePrompt>();
        var exchange = new AuthenticationExchange(Settings(p => { asked.Add(p); return "123456"; }), default);
        var request = Request("", ("Password: ", false), ("Verification code: ", false));

        Assert.Equal(AuthenticationResult.Success, Run(exchange, new FakeSession(), AuthenticationResult.Success, request));

        Assert.Equal(Saved, request.Prompts[0].Response);
        Assert.Equal("123456", request.Prompts[1].Response);
        var prompt = Assert.Single(asked);
        Assert.Equal("Verification code: ", prompt.Request);
        Assert.Equal(InteractivePromptKind.OneTimeCode, prompt.Kind);
        Assert.Equal((2, 2), (prompt.Index, prompt.Count));
        Assert.True(exchange.UsedInteractiveInput);
    }

    [Fact]
    public void 同じ回で先に済んだ質問と_どう答えたかを_尋ねる質問に添え_回ごとに数え直す()
    {
        var asked = new List<InteractivePrompt>();
        var memory = new AuthenticationMemory();
        var exchange = new AuthenticationExchange(Settings(p => { asked.Add(p); return "typed"; }, memory: memory), default);
        var first = Request("", ("Password: ", false), ("Verification code: ", false));
        var second = Request("", ("Token: ", false));

        Run(exchange, new FakeSession(), AuthenticationResult.Success, first, second);

        // 1 回目の 2 問目: 1 問目は、設定のパスワードで自動で答えた。
        Assert.Equal("Verification code: ", asked[0].Request);
        Assert.Equal([new EarlierPrompt("Password:", EarlierAnswer.SavedPassword)], asked[0].Earlier);

        // 次の回の 1 問目: 前の回のものは持ち越さない。
        Assert.Equal("Token: ", asked[1].Request);
        Assert.Empty(asked[1].Earlier);
        Assert.All(asked, p => Assert.False(p.PreviousAnswerRejected));
    }

    [Fact]
    public void コードが拒まれた後の接続では_1問目を自動で答え_前のコードが通らなかったことを添える()
    {
        // 作者の確認で出た場面: 1 回の keyboard-interactive で「Password:」と「Verification code:」の 2 問。
        // 1 問目は設定のパスワードで自動で答え、2 問目を画面で尋ねる。1 回目の接続でコードがサーバーに拒まれ、2 回目の接続でもう一度尋ねる。
        var memory = new AuthenticationMemory();
        var asked = new List<InteractivePrompt>();
        var firstConnection = new AuthenticationExchange(Settings(p => { asked.Add(p); return "111111"; }, memory: memory), default);
        Assert.Equal(AuthenticationResult.Failure, Run(firstConnection, new FakeSession(), AuthenticationResult.Failure,
            Request("", ("Password: ", false), ("Verification code: ", false))));
        Assert.True(firstConnection.HumanAnswerRejected);

        var secondConnection = new AuthenticationExchange(Settings(p => { asked.Add(p); return "222222"; }, memory: memory), default);
        var request = Request("", ("Password: ", false), ("Verification code: ", false));
        Assert.Equal(AuthenticationResult.Success, Run(secondConnection, new FakeSession(), AuthenticationResult.Success, request));

        Assert.Equal(2, asked.Count);
        Assert.False(asked[0].PreviousAnswerRejected);

        // 2 回目: 本当の 1 問目 (Password:) は、自動で答えたものとして示す (前の接続で画面に入れたコードを「1 問目」にしない)。
        Assert.Equal(Saved, request.Prompts[0].Response);
        Assert.Equal([new EarlierPrompt("Password:", EarlierAnswer.SavedPassword)], asked[1].Earlier);

        // 1 回目は、設定のパスワード (自動) とコードを一緒に返して通らなかった。どちらが違っていたのかは分からない
        // (コードだけが誤りと決めつけず、設定のパスワードも確かめるよう添える)。
        Assert.Equal(PreviousAnswer.RejectedWithSavedPassword, asked[1].PreviousAnswer);
        Assert.True(asked[1].PreviousAnswerRejected);
        Assert.Equal((2, 2), (asked[1].Index, asked[1].Count));

        // 通った後は、印を消す (3 回目の接続では、もう添えない)。
        var third = new AuthenticationExchange(Settings(p => { asked.Add(p); return "333333"; }, memory: memory), default);
        Run(third, new FakeSession(), AuthenticationResult.Success, Request("", ("Password: ", false), ("Verification code: ", false)));
        Assert.False(asked[2].PreviousAnswerRejected);
    }

    [Fact]
    public void 同じ接続の次の回で同じ質問をもう一度尋ねられたら_サーバーがもう一度求めていると添え_通らなかったとは言わない()
    {
        // PAM などは、コードが違うと、同じ対話の中でもう一度同じ質問を送ってくる (失敗の応答は来ない)。ただし、続けて別の確認を
        // 求めるだけのサーバーもあり、この方式は最後に成功することもあるので、「通らなかった」とは決めない。
        var asked = new List<InteractivePrompt>();
        var exchange = new AuthenticationExchange(Settings(p => { asked.Add(p); return "123456"; }), default);
        Run(exchange, new FakeSession(), AuthenticationResult.Success,
            Request("", ("Verification code: ", false)),
            Request("", ("Verification code: ", false)));

        Assert.Equal(2, asked.Count);
        Assert.Equal(PreviousAnswer.None, asked[0].PreviousAnswer);
        Assert.Equal(PreviousAnswer.AskedAgain, asked[1].PreviousAnswer);
        Assert.False(asked[1].PreviousAnswerRejected);
    }

    [Fact]
    public void 同じまとまりに同じ文面の質問が_2_つあっても_2_問目に前の答えの知らせを付けない()
    {
        // サーバーへ答えを返す前なので、1 問目の答えが通らなかったかどうかは、まだ何も分からない。
        var asked = new List<InteractivePrompt>();
        var exchange = new AuthenticationExchange(Settings(p => { asked.Add(p); return "x"; }, password: null), default);
        Run(exchange, new FakeSession(), AuthenticationResult.Success, Request("", ("Code: ", false), ("Code: ", false)));

        Assert.Equal(2, asked.Count);
        Assert.All(asked, p => Assert.Equal(PreviousAnswer.None, p.PreviousAnswer));
    }

    [Fact]
    public void 自動の答えだけで通らなかったときは_前の答えの知らせを付けず_設定のパスワードの知らせだけにする()
    {
        var memory = new AuthenticationMemory();
        var first = new AuthenticationExchange(Settings(_ => throw new InvalidOperationException("尋ねない"), memory: memory), default);
        Assert.Equal(AuthenticationResult.Failure, Run(first, new FakeSession(), AuthenticationResult.Failure, Request("", ("Password: ", false))));
        Assert.False(first.HumanAnswerRejected);

        // 次の接続: 拒否された設定のパスワードは送り直さず、人に尋ねる。添えるのは「設定のパスワードでは通らなかった」だけ。
        var asked = new List<InteractivePrompt>();
        var second = new AuthenticationExchange(Settings(p => { asked.Add(p); return "typed"; }, memory: memory), default);
        Run(second, new FakeSession(), AuthenticationResult.Success, Request("", ("Password: ", false)));
        var prompt = Assert.Single(asked);
        Assert.Equal(PreviousAnswer.None, prompt.PreviousAnswer);
        Assert.True(prompt.SavedPasswordWasRejected);
    }

    [Fact]
    public void 設定のパスワードと入力したコードを一緒に返して通らなかったら_同じ接続の次のパスワードの質問に_パスワードが通らなかったとは添えない()
    {
        // r3-out.md A4: 設定のパスワード (自動) と、利用者が入力したコードを同じ方式で返して拒否された。どちらが違っていたのかは分からない。
        // この接続では設定のパスワードを自動で送り直さない (人に尋ねる) が、「設定のパスワードでは、通りませんでした」とは添えない。
        var asked = new List<InteractivePrompt>();
        var exchange = new AuthenticationExchange(Settings(p => { asked.Add(p); return "typed"; }), default);
        Assert.Equal(AuthenticationResult.Failure, Run(exchange, new FakeSession(), AuthenticationResult.Failure,
            Request("", ("Password: ", false), ("Verification code: ", false))));
        Assert.True(exchange.SavedPasswordFailed);

        var request = Request("", ("Password: ", false), ("Verification code: ", false));
        Run(exchange, new FakeSession(), AuthenticationResult.Success, request);
        Assert.Equal("typed", request.Prompts[0].Response);   // 自動では送り直さない判断は、そのまま
        Assert.Equal(["Verification code: ", "Password: ", "Verification code: "], asked.Select(p => p.Request));
        var password = asked[1];
        Assert.False(password.SavedPasswordWasRejected);

        // コードの質問は、前の回に入力した答えと一緒に通らなかった: どれが違っていたのかは言わない (知らせは、設定のパスワードとの組のもの)。
        Assert.Equal(PreviousAnswer.RejectedWithSavedPassword, asked[2].PreviousAnswer);
    }

    [Fact]
    public void 設定のパスワードだけを返して通らなかったら_同じ接続の次のパスワードの質問に_そのことを添える()
    {
        // 原因を特定できる場合: 同じ方式で返したのは、設定のパスワードだけだった。
        var asked = new List<InteractivePrompt>();
        var exchange = new AuthenticationExchange(Settings(p => { asked.Add(p); return "typed"; }), default);
        Assert.Equal(AuthenticationResult.Failure, Run(exchange, new FakeSession(), AuthenticationResult.Failure, Request("", ("Password: ", false))));
        Run(exchange, new FakeSession(), AuthenticationResult.Success, Request("", ("Password: ", false)));
        var prompt = Assert.Single(asked);
        Assert.True(prompt.SavedPasswordWasRejected);
        Assert.Equal(PreviousAnswer.None, prompt.PreviousAnswer);
    }

    [Fact]
    public void 設定のパスワードと覚えた答えを両方自動で送って通らなかったら_次の接続でもパスワードが通らなかったとは言わない()
    {
        // r4-out.md A4: 「Password:」には設定のパスワード、「Cluster password:」には前に入力して覚えた答えを、どちらも自動で答えて拒否された。
        // どちらが違っていたのかは分からない。設定のパスワードを自動で送り直さない判断は保つが、次の接続でも
        // 「設定のパスワードでは、通りませんでした」とは言わない (画面でも、無人のときの終了の理由でも)。
        static bool IsCluster(InteractivePrompt p) => p.Request.StartsWith("Cluster", StringComparison.Ordinal);
        static AuthenticationPromptEventArgs Both() => Request("", ("Password: ", false), ("Cluster password: ", false));
        var memory = new AuthenticationMemory();
        var learn = new AuthenticationExchange(Settings(p => IsCluster(p) ? "cluster-secret" : throw new InvalidOperationException("尋ねない"), memory: memory), default);
        Assert.Equal(AuthenticationResult.Success, Run(learn, new FakeSession(), AuthenticationResult.Success, Both()));
        Assert.Equal(1, memory.Count);

        // 接続 1 (無人): 2 問とも自動で答えて、拒否された。
        var first = new AuthenticationExchange(Settings(_ => throw new InvalidOperationException("尋ねない"), memory: memory, attended: false), default);
        var sent = Both();
        Assert.Equal(AuthenticationResult.Failure, Run(first, new FakeSession(), AuthenticationResult.Failure, sent));
        Assert.Equal([Saved, "cluster-secret"], sent.Prompts.Select(p => p.Response));
        Assert.True(first.SavedPasswordFailed);
        Assert.True(first.RememberedAnswerRejected);
        Assert.False(first.SavedPasswordRejectedAlone);
        Assert.Equal(0, memory.Count); // 覚えていた答えは忘れる
        var firstReason = first.RememberedAnswerRejectedMessage();
        Assert.Contains("どちらが違っていたのかは分かりません", firstReason);
        Assert.DoesNotContain("覚えていた答えでは、認証できませんでした", firstReason);

        // 接続 2 (無人): 設定のパスワードは送り直さずに止める。理由は中立な文 (前の接続で「拒否されています」と断定しない)。
        var unattended = new AuthenticationExchange(Settings(null, memory: memory, attended: false), default);
        Assert.False(unattended.BeginPasswordMethod());
        var held = Both();
        var stopped = Assert.Throws<SftpAuthenticationException>(() => Run(unattended, new FakeSession(), AuthenticationResult.Success, held));
        Assert.Null(held.Prompts[0].Response);
        Assert.True(unattended.SavedPasswordWithheld);
        Assert.False(unattended.SavedPasswordRejectedAlone);
        Assert.Contains("どれが違っていたのかは分かりません", stopped.Message);
        Assert.Contains("送り直していません", stopped.Message);
        Assert.DoesNotContain("拒否されています", stopped.Message);
        Assert.Equal(stopped.Message, unattended.SavedPasswordFailureMessage()); // 認証の失敗で終わったときの文も同じ

        // 接続 3 (人がいる): 2 問とも尋ねる。パスワードの質問には、送り直していないことだけを添え、通らなかったとは言わない。
        var asked = new List<InteractivePrompt>();
        var attended = new AuthenticationExchange(Settings(p => { asked.Add(p); return IsCluster(p) ? "cluster-secret" : Saved; }, memory: memory), default);
        Assert.Equal(AuthenticationResult.Success, Run(attended, new FakeSession(), AuthenticationResult.Success, Both()));
        Assert.Equal(["Password: ", "Cluster password: "], asked.Select(p => p.Request));
        Assert.All(asked, p => Assert.False(p.SavedPasswordWasRejected));
        Assert.True(asked[0].SavedPasswordNotResentAfterCombinedFailure);
        Assert.False(asked[1].SavedPasswordNotResentAfterCombinedFailure); // 設定のパスワードで答える質問ではない

        // 利用者が同じパスワードを打ち直して通った。接続 4 (無人): また 2 問とも自動で答える。
        var again = new AuthenticationExchange(Settings(_ => throw new InvalidOperationException("尋ねない"), memory: memory, attended: false), default);
        var resent = Both();
        Assert.Equal(AuthenticationResult.Success, Run(again, new FakeSession(), AuthenticationResult.Success, resent));
        Assert.Equal([Saved, "cluster-secret"], resent.Prompts.Select(p => p.Response));
    }

    [Fact]
    public void 一度でも設定のパスワードだけで拒否されていれば_その後に覚えた答えと一緒に拒否されても_パスワードが通らなかったと言う()
    {
        var memory = new AuthenticationMemory();
        memory.MarkSavedPasswordRejected(Saved, byPasswordMethod: true, alone: true);
        memory.MarkSavedPasswordRejected(Saved, byPasswordMethod: false, alone: false);
        Assert.True(memory.IsSavedPasswordRejected(Saved, out var alone));
        Assert.True(alone);

        // 別の値の印に変われば、前の値の「単独で拒否された」は引き継がない。
        memory.MarkSavedPasswordRejected("other-password", byPasswordMethod: false, alone: false);
        Assert.True(memory.IsSavedPasswordRejected("other-password", out alone));
        Assert.False(alone);

        var exchange = new AuthenticationExchange(Settings(null, password: "other-password", memory: memory, attended: false), default);
        var ex = Assert.Throws<SftpAuthenticationException>(() => Run(exchange, new FakeSession(), AuthenticationResult.Success, Request("", ("Password: ", false))));
        Assert.Contains("どれが違っていたのかは分かりません", ex.Message);
    }

    [Fact]
    public void 通ったら_自動で答えた質問の_通らなかったの印も消す()
    {
        var memory = new AuthenticationMemory();
        var key = LoginPrompts.KeyOf("Cluster password: ", string.Empty);

        // 前に、この質問に利用者が入力した答えでは通らなかった。その後、設定のパスワードで答える質問だと覚えた。
        memory.MarkAnswerRejected(key);
        memory.RememberUsesSavedPassword(key);
        var exchange = new AuthenticationExchange(Settings(_ => throw new InvalidOperationException("尋ねない"), memory: memory), default);
        var request = Request("", ("Cluster password: ", false));
        Assert.Equal(AuthenticationResult.Success, Run(exchange, new FakeSession(), AuthenticationResult.Success, request));
        Assert.Equal(Saved, request.Prompts[0].Response);
        Assert.False(memory.WasAnswerRejected(key));
    }

    [Fact]
    public void 覚える入れ物が無くても_同じ接続の中では_拒まれたことを覚え_別の質問には添えない()
    {
        var asked = new List<InteractivePrompt>();
        var exchange = new AuthenticationExchange(Settings(p => { asked.Add(p); return "x"; }, password: null), default);
        Assert.Equal(AuthenticationResult.Failure, Run(exchange, new FakeSession(), AuthenticationResult.Failure, Request("", ("Code A: ", false))));
        Run(exchange, new FakeSession(), AuthenticationResult.Success, Request("", ("Code B: ", false)), Request("", ("Code A: ", false)));

        Assert.Equal(["Code A: ", "Code B: ", "Code A: "], asked.Select(p => p.Request));
        Assert.Equal([PreviousAnswer.None, PreviousAnswer.None, PreviousAnswer.Rejected], asked.Select(p => p.PreviousAnswer));
    }

    [Fact]
    public void 無人の再接続でも_通常のパスワードの質問には自動で答える()
    {
        var calls = 0;
        var exchange = new AuthenticationExchange(Settings(_ => { calls++; return "x"; }, attended: false), default);
        var request = Request("", ("(user@host) Password: ", false));

        Assert.Equal(AuthenticationResult.Success, Run(exchange, new FakeSession(), AuthenticationResult.Success, request));

        Assert.Equal(Saved, request.Prompts[0].Response);
        Assert.Equal(0, calls);
        Assert.False(exchange.UsedInteractiveInput);
    }

    [Fact]
    public void 二問目のパスワードと_別の回のパスワードには_保存値を繰り返さない()
    {
        var asked = new List<string>();
        var exchange = new AuthenticationExchange(Settings(p => { asked.Add(p.Request); return "typed"; }), default);
        var first = Request("", ("Username: ", true), ("Password: ", false));
        var second = Request("", ("Password: ", false));
        var third = Request("", ("Password: ", false));

        Run(exchange, new FakeSession(), AuthenticationResult.Success, first, second, third);

        // 先頭でない Password は人に尋ねる。次の回の先頭の Password には保存値を 1 回だけ使い、その次は人に尋ねる。
        Assert.Equal(["typed", "typed"], first.Prompts.Select(p => p.Response));
        Assert.Equal(Saved, second.Prompts[0].Response);
        Assert.Equal("typed", third.Prompts[0].Response);
        Assert.Equal(["Username: ", "Password: ", "Password: "], asked);
    }

    [Fact]
    public void 説明文がコードを求めているときは_Password_の質問でも保存値を答えない()
    {
        var exchange = new AuthenticationExchange(Settings(_ => "654321"), default);
        var request = Request("Enter the code from your authenticator app", ("Password: ", false));

        Run(exchange, new FakeSession(), AuthenticationResult.Success, request);

        Assert.Equal("654321", request.Prompts[0].Response);
    }

    [Fact]
    public void password方式で失敗した値を_対話で自動では送り直さない()
    {
        var asked = new List<InteractivePrompt>();
        var exchange = new AuthenticationExchange(Settings(p => { asked.Add(p); return "retyped"; }), default);

        Assert.True(exchange.BeginPasswordMethod());
        exchange.Report(AuthenticationResult.Failure);
        var request = Request("", ("Password: ", false));
        Run(exchange, new FakeSession(), AuthenticationResult.Success, request);

        Assert.Equal("retyped", request.Prompts[0].Response);
        Assert.True(Assert.Single(asked).SavedPasswordWasRejected);
        Assert.False(exchange.BeginPasswordMethod()); // password 方式ももう送らない
    }

    [Fact]
    public void 部分成功の後なら_同じ値を別の方式で使ってよい()
    {
        var exchange = new AuthenticationExchange(Settings(), default);

        Assert.True(exchange.BeginPasswordMethod());
        exchange.Report(AuthenticationResult.PartialSuccess);
        var request = Request("", ("Password: ", false));
        Run(exchange, new FakeSession(), AuthenticationResult.Success, request);

        Assert.Equal(Saved, request.Prompts[0].Response);
    }

    [Fact]
    public void 対話で失敗した後は_password方式でも送り直さない()
    {
        var exchange = new AuthenticationExchange(Settings(), default);
        var request = Request("", ("Password: ", false));

        Assert.Equal(AuthenticationResult.Failure, Run(exchange, new FakeSession(), AuthenticationResult.Failure, request));

        Assert.False(exchange.BeginPasswordMethod());
    }

    [Fact]
    public void 新しいパスワードを求める質問には答えず_認証のエラーで止める()
    {
        var calls = 0;
        var exchange = new AuthenticationExchange(Settings(_ => { calls++; return "x"; }), default);
        var request = Request("You are required to change your password", ("New password: ", false), ("Retype new password: ", false));

        var ex = Assert.Throws<SftpAuthenticationException>(() => Run(exchange, new FakeSession(), AuthenticationResult.Success, request));

        Assert.Contains("パスワードの変更", ex.Message);
        Assert.All(request.Prompts, p => Assert.Null(p.Response));
        Assert.Equal(0, calls);
    }

    // ---------------------------------------------------------------- 覚えた質問

    [Fact]
    public void 人が保存値と同じ値で答えた質問を覚え_再接続では同じ文面にだけ自動で答える()
    {
        var memory = new AuthenticationMemory();
        var first = new AuthenticationExchange(Settings(_ => Saved, memory: memory), default);
        Run(first, new FakeSession(), AuthenticationResult.Success, Request("", ("Cluster secret phrase: ", false)));
        Assert.Equal(1, memory.Count);
        Assert.False(first.UsedInteractiveInput); // 覚えたので、次の接続では人に尋ねない

        // 再接続 (無人)。同じ文面には保存値を返す。
        var calls = 0;
        var again = new AuthenticationExchange(Settings(_ => { calls++; return "x"; }, memory: memory, attended: false), default);
        var same = Request("", ("Cluster secret phrase: ", false));
        Assert.Equal(AuthenticationResult.Success, Run(again, new FakeSession(), AuthenticationResult.Success, same));
        Assert.Equal(Saved, same.Prompts[0].Response);
        Assert.Equal(0, calls);

        // 文面が違えば答えない (人の入力が要る)。
        var other = new AuthenticationExchange(Settings(_ => "x", memory: memory, attended: false), default);
        var different = Request("", ("Cluster secret phrase (2): ", false));
        var ex = Assert.Throws<SftpInteractionRequiredException>(() => Run(other, new FakeSession(), AuthenticationResult.Success, different));
        Assert.Equal(InteractionRequiredReason.Unattended, ex.Reason);
        Assert.Null(different.Prompts[0].Response);
    }

    [Fact]
    public void コードらしく見える質問でも_人が保存値と同じ値で答えて通ったなら_パスワードの質問として覚える()
    {
        // 説明文に「verification code」とあるので、見立てはワンタイムコード。最初は自動では答えない。
        const string instruction = "Enter your verification code or password";
        var memory = new AuthenticationMemory();
        var asked = new List<InteractivePrompt>();
        var first = new AuthenticationExchange(Settings(p => { asked.Add(p); return Saved; }, memory: memory), default);
        Run(first, new FakeSession(), AuthenticationResult.Success, Request(instruction, ("Password: ", false)));
        Assert.Equal(InteractivePromptKind.OneTimeCode, Assert.Single(asked).Kind);

        // 人が保存値と同じ値で答え、認証が通った。見立てより、この事実を優先する。
        Assert.Equal(1, memory.Count);
        Assert.False(first.UsedInteractiveInput);
        var again = new AuthenticationExchange(Settings(_ => throw new InvalidOperationException("尋ねてはいけない"), memory: memory, attended: false), default);
        var request = Request(instruction, ("Password: ", false));
        Assert.Equal(AuthenticationResult.Success, Run(again, new FakeSession(), AuthenticationResult.Success, request));
        Assert.Equal(Saved, request.Prompts[0].Response);
    }

    [Fact]
    public void 質問文の前に案内が付いていても_最後の行が通常のパスワードの質問なら自動で答える()
    {
        // OpenSSH (10.0 まで) が PAM の案内文を質問文の前につないで送る形。「code」「typing」の語に釣られない。
        var exchange = new AuthenticationExchange(Settings(_ => throw new InvalidOperationException("尋ねてはいけない"), attended: false), default);
        var request = Request("", ("Please read the code of conduct before typing.\nPassword: ", false));

        Assert.Equal(AuthenticationResult.Success, Run(exchange, new FakeSession(), AuthenticationResult.Success, request, Request("")));
        Assert.Equal(Saved, request.Prompts[0].Response);
    }

    [Fact]
    public void パスワード欄が空で質問画面に打ったパスワードを_監視の間だけ覚える()
    {
        var memory = new AuthenticationMemory();
        var first = new AuthenticationExchange(Settings(_ => "typed-in-dialog", password: null, memory: memory), default);
        Run(first, new FakeSession(), AuthenticationResult.Success, Request("", ("Password: ", false)));

        var again = new AuthenticationExchange(Settings(_ => throw new InvalidOperationException("尋ねてはいけない"), password: null, memory: memory, attended: false), default);
        var request = Request("", ("Password: ", false));
        Run(again, new FakeSession(), AuthenticationResult.Success, request);

        Assert.Equal("typed-in-dialog", request.Prompts[0].Response);
        Assert.DoesNotContain("typed-in-dialog", memory.ToString());
    }

    [Fact]
    public void 覚えた答えは_別の接続先の接続では使わない()
    {
        var memory = new AuthenticationMemory();
        var first = new AuthenticationExchange(Settings(_ => "typed", password: null, memory: memory), default);
        Run(first, new FakeSession(), AuthenticationResult.Success, Request("", ("Password: ", false)));
        Assert.Equal(1, memory.Count);

        // 同じ入れ物を、別のサーバーへの接続に渡してしまった場合。覚えた答えは送らず、忘れる。
        var elsewhere = Settings(null, password: null, memory: memory, attended: false) with { Host = "another-host" };
        var request = Request("", ("Password: ", false));
        Assert.Throws<SftpInteractionRequiredException>(() => Run(new AuthenticationExchange(elsewhere, default), new FakeSession(), AuthenticationResult.Success, request));

        Assert.Null(request.Prompts[0].Response);
        Assert.Equal(0, memory.Count);
    }

    [Fact]
    public void 覚えた質問文の一覧を保存して_次の起動で戻せる_答えは含まない()
    {
        const string hostKey = "SHA256:AAAA";
        var memory = new AuthenticationMemory();
        var changes = 0;
        memory.PasswordPromptsChanged += _ => changes++;
        var settings = Settings(_ => Saved, memory: memory);
        Assert.Null(memory.ExportPasswordPrompts()); // まだ接続先もホスト鍵も決まっていない
        memory.BindTo(settings.Identity, hostKey);   // 接続では、ホスト鍵の検証を通った時点で結び付く

        // 知らない文面の質問に、人が保存値と同じ値で答えて通った。打った値を覚える質問 (パスワード欄と違う値) も 1 つ。
        var first = new AuthenticationExchange(settings, default);
        Run(first, new FakeSession(), AuthenticationResult.Success, Request("", ("Cluster secret phrase: ", false)));
        var typed = new AuthenticationExchange(Settings(_ => "another-typed-secret", memory: memory), default);
        Run(typed, new FakeSession(), AuthenticationResult.Success, Request("", ("Second password: ", false)));

        var saved = memory.ExportPasswordPrompts();
        Assert.NotNull(saved);
        Assert.Equal((settings.Identity, hostKey), (saved.Identity, saved.HostKey));
        Assert.Equal(["Cluster secret phrase:"], saved.Prompts); // 質問文だけ。打った値で答える質問は入らない
        Assert.Equal(1, changes);
        Assert.DoesNotContain(Saved, saved.ToString());
        Assert.DoesNotContain("another-typed-secret", string.Join("|", saved.Prompts));

        // 次の起動: 保存した一覧を戻すと、最初の接続から (人に尋ねずに) 自動で答える。
        var restored = new AuthenticationMemory();
        restored.ImportPasswordPrompts(saved);
        restored.BindTo(settings.Identity, hostKey);
        var next = new AuthenticationExchange(Settings(_ => throw new InvalidOperationException("尋ねてはいけない"), memory: restored, attended: false), default);
        var request = Request("", ("Cluster secret phrase: ", false));
        Run(next, new FakeSession(), AuthenticationResult.Success, request);
        Assert.Equal(Saved, request.Prompts[0].Response);
    }

    [Fact]
    public void 保存した質問文の一覧は_ホスト鍵か接続先が違う相手には使わない()
    {
        var saved = new SavedPasswordPrompts("user@h:22", "SHA256:AAAA", ["Cluster secret phrase:"]);

        // ホスト鍵が変わっていた (別のサーバーかもしれない)。一覧は捨てる。
        var memory = new AuthenticationMemory();
        memory.ImportPasswordPrompts(saved);
        memory.BindTo("user@h:22", "SHA256:BBBB");
        Assert.Equal(0, memory.Count);
        var exchange = new AuthenticationExchange(Settings(null, memory: memory, attended: false), default);
        var request = Request("", ("Cluster secret phrase: ", false));
        Assert.Throws<SftpInteractionRequiredException>(() => Run(exchange, new FakeSession(), AuthenticationResult.Success, request));
        Assert.Null(request.Prompts[0].Response);

        // 接続先 (ユーザー名・サーバー・ポート) が違う。
        var other = new AuthenticationMemory();
        other.ImportPasswordPrompts(saved);
        other.BindTo("user@elsewhere:22", "SHA256:AAAA");
        Assert.Equal(0, other.Count);
    }

    [Fact]
    public void ワンタイムコードと_画面に見える入力と_失敗した答えは覚えない()
    {
        var memory = new AuthenticationMemory();
        var codes = new AuthenticationExchange(Settings(_ => "123456", password: null, memory: memory), default);
        Run(codes, new FakeSession(), AuthenticationResult.Success, Request("", ("Verification code: ", false), ("Login name: ", true)));
        Assert.Equal(0, memory.Count);
        Assert.True(codes.UsedInteractiveInput);

        var failed = new AuthenticationExchange(Settings(_ => "wrong", password: null, memory: memory), default);
        Run(failed, new FakeSession(), AuthenticationResult.Failure, Request("", ("Password: ", false)));
        Assert.Equal(0, memory.Count);
        Assert.True(failed.HumanAnswerRejected);
    }

    [Fact]
    public void 覚えた答えで失敗したら忘れ_同じ答えを送り続けない()
    {
        var memory = new AuthenticationMemory();
        var first = new AuthenticationExchange(Settings(_ => "typed", password: null, memory: memory), default);
        Run(first, new FakeSession(), AuthenticationResult.Success, Request("", ("Password: ", false)));
        Assert.Equal(1, memory.Count);

        var again = new AuthenticationExchange(Settings(null, password: null, memory: memory, attended: false), default);
        Run(again, new FakeSession(), AuthenticationResult.Failure, Request("", ("Password: ", false)));

        Assert.Equal(0, memory.Count);
        Assert.True(again.RememberedAnswerRejected);
    }

    [Fact]
    public void コードの打ち間違いでは_覚えたパスワードまで忘れない()
    {
        var memory = new AuthenticationMemory();
        var first = new AuthenticationExchange(Settings(p => p.Kind == InteractivePromptKind.Password ? "typed" : "123456", password: null, memory: memory), default);
        Run(first, new FakeSession(), AuthenticationResult.Success, Request("", ("Password: ", false), ("Verification code: ", false)));
        Assert.Equal(1, memory.Count);

        // 再開: パスワードは覚えた値で答え、コードは利用者が打ち間違えた。どちらが違ったのかは分からない。
        var typo = new AuthenticationExchange(Settings(_ => "000000", password: null, memory: memory), default);
        Run(typo, new FakeSession(), AuthenticationResult.Failure, Request("", ("Password: ", false), ("Verification code: ", false)));
        Assert.True(typo.HumanAnswerRejected);
        Assert.False(typo.RememberedAnswerRejected);
        Assert.Equal(1, memory.Count); // パスワードの覚えは残す

        // 覚えた答えだけで失敗したのなら (利用者の入力は無い)、忘れる。
        var alone = new AuthenticationExchange(Settings(null, password: null, memory: memory, attended: false), default);
        Run(alone, new FakeSession(), AuthenticationResult.Failure, Request("", ("Password: ", false)));
        Assert.Equal(0, memory.Count);
    }

    [Fact]
    public void 監視を止めるときは_打った値と拒否の印を忘れ_質問文の一覧だけを残す()
    {
        var memory = new AuthenticationMemory();
        memory.BindTo("user@h:22", "SHA256:AAAA");
        var learn = new AuthenticationExchange(Settings(p => p.Request.StartsWith("Cluster", StringComparison.Ordinal) ? Saved : "typed-secret", memory: memory), default);
        Run(learn, new FakeSession(), AuthenticationResult.Success, Request("", ("Cluster secret phrase: ", false)), Request("", ("Second password: ", false)));
        Assert.Equal(2, memory.Count);

        memory.ForgetAnswers();

        Assert.Equal(1, memory.Count);
        Assert.Equal(["Cluster secret phrase:"], memory.ExportPasswordPrompts()!.Prompts);

        memory.Clear();
        Assert.Equal(0, memory.Count);
    }

    [Fact]
    public void password方式は通らず対話で同じ値が通ったら_次の接続ではpassword方式を試さない()
    {
        var memory = new AuthenticationMemory();
        var first = new AuthenticationExchange(Settings(p => p.Kind == InteractivePromptKind.Password ? Saved : "123456", memory: memory), default);
        Assert.True(first.BeginPasswordMethod());
        first.Report(AuthenticationResult.Failure);
        Run(first, new FakeSession(), AuthenticationResult.Success, Request("", ("Password: ", false), ("Verification code: ", false)));

        // 次の接続: 失敗すると分かっている password 方式は送らず、対話の Password には保存値を自動で答える。
        var again = new AuthenticationExchange(Settings(_ => "654321", memory: memory), default);
        Assert.False(again.BeginPasswordMethod());
        var request = Request("", ("Password: ", false), ("Verification code: ", false));
        Run(again, new FakeSession(), AuthenticationResult.Success, request);
        Assert.Equal([Saved, "654321"], request.Prompts.Select(p => p.Response));
    }

    [Fact]
    public void 拒否された保存値は_次の接続でも自動では送らず_人が打ち直して通ったらまた使う()
    {
        var memory = new AuthenticationMemory();

        // 接続 1: password 方式で拒否された。利用者は質問画面を取り消した。
        var first = new AuthenticationExchange(Settings(_ => null, memory: memory), default);
        Assert.True(first.BeginPasswordMethod());
        first.Report(AuthenticationResult.Failure);
        Assert.Throws<SftpInteractionRequiredException>(() => Run(first, new FakeSession(), AuthenticationResult.Success, Request("", ("Password: ", false))));

        // 接続 2 (再開): 同じ値を、password 方式でも対話でも、自動では送らない (サーバー側の失敗を増やさない)。
        var asked = new List<InteractivePrompt>();
        var second = new AuthenticationExchange(Settings(p => { asked.Add(p); return Saved; }, memory: memory), default);
        Assert.False(second.BeginPasswordMethod());
        var request = Request("", ("Password: ", false));
        Run(second, new FakeSession(), AuthenticationResult.Success, request);
        Assert.True(Assert.Single(asked).SavedPasswordWasRejected);

        // 利用者が同じ値を打ち直して通った (password 方式だけが通らないサーバーだった)。
        // 接続 3: 対話では自動で答え、password 方式は試さない。
        var third = new AuthenticationExchange(Settings(_ => throw new InvalidOperationException("尋ねてはいけない"), memory: memory, attended: false), default);
        Assert.False(third.BeginPasswordMethod());
        var again = Request("", ("Password: ", false));
        Run(third, new FakeSession(), AuthenticationResult.Success, again);
        Assert.Equal(Saved, again.Prompts[0].Response);
    }

    [Fact]
    public void 無人で保存値が拒否された後のパスワードの質問は_入力待ちではなく_原因を伝えて止める()
    {
        // password と keyboard-interactive の両方を出すサーバー (OpenSSH の既定) で、パスワードが変わっていた場合。
        var memory = new AuthenticationMemory();
        var exchange = new AuthenticationExchange(Settings(_ => throw new InvalidOperationException("尋ねてはいけない"), memory: memory, attended: false), default);
        Assert.True(exchange.BeginPasswordMethod());
        exchange.Report(AuthenticationResult.Failure);

        var request = Request("", ("Password: ", false));
        var ex = Assert.Throws<SftpAuthenticationException>(() => Run(exchange, new FakeSession(), AuthenticationResult.Success, request));

        Assert.Contains("保存してあるパスワードが通りませんでした", ex.Message);
        Assert.Null(request.Prompts[0].Response); // 同じ値を送り直していない

        // 次の接続 (同じ監視) でも、送らずに、同じ原因を伝える。
        var again = new AuthenticationExchange(Settings(null, memory: memory, attended: false), default);
        Assert.False(again.BeginPasswordMethod());
        var later = Assert.Throws<SftpAuthenticationException>(() => Run(again, new FakeSession(), AuthenticationResult.Success, Request("", ("Password: ", false))));
        Assert.Contains("前の接続でサーバーに拒否されています", later.Message);

        // コードの質問なら、これまでどおり「入力が必要」。
        var code = new AuthenticationExchange(Settings(null, memory: memory, attended: false), default);
        Assert.Throws<SftpInteractionRequiredException>(() => Run(code, new FakeSession(), AuthenticationResult.Success, Request("", ("Verification code: ", false))));
    }

    [Fact]
    public void 拒否の印は_設定のパスワードが別の値に変わったら消える()
    {
        var memory = new AuthenticationMemory();
        var first = new AuthenticationExchange(Settings(memory: memory), default);
        Assert.True(first.BeginPasswordMethod());
        first.Report(AuthenticationResult.Failure);
        Assert.False(new AuthenticationExchange(Settings(memory: memory), default).BeginPasswordMethod());

        // 利用者が設定のパスワードを直した。新しい値は送ってよい。
        var corrected = new AuthenticationExchange(Settings(password: "corrected-password", memory: memory), default);
        Assert.True(corrected.BeginPasswordMethod());
        corrected.Report(AuthenticationResult.Success);

        // 覚えているのは照合用の値だけで、パスワードそのものではない。
        Assert.DoesNotContain(Saved, memory.ToString());
    }

    [Fact]
    public void コードと一緒に送って失敗したときは_パスワードが拒否されたとは決めつけない()
    {
        var memory = new AuthenticationMemory();
        var first = new AuthenticationExchange(Settings(_ => "000000", memory: memory), default);
        Run(first, new FakeSession(), AuthenticationResult.Failure, Request("", ("Password: ", false), ("Verification code: ", false)));
        Assert.True(first.HumanAnswerRejected);

        // 次の接続では、パスワードはまた自動で答える (違っていたのはコードかもしれない)。
        var again = new AuthenticationExchange(Settings(_ => "123456", memory: memory), default);
        var request = Request("", ("Password: ", false), ("Verification code: ", false));
        Run(again, new FakeSession(), AuthenticationResult.Success, request);
        Assert.Equal(Saved, request.Prompts[0].Response);
    }

    // ---------------------------------------------------------------- 人の入力が得られないとき

    [Fact]
    public void 取り消しでは空の回答を送らず_残りの質問も尋ねない()
    {
        var calls = 0;
        var exchange = new AuthenticationExchange(Settings(_ => { calls++; return null; }, password: null), default);
        var request = Request("", ("Verification code: ", false), ("Second factor: ", false));

        var ex = Assert.Throws<SftpInteractionRequiredException>(() => Run(exchange, new FakeSession(), AuthenticationResult.Success, request));

        Assert.Equal(InteractionRequiredReason.Cancelled, ex.Reason);
        Assert.Equal("Verification code:", ex.Question);
        Assert.Equal(1, calls);
        Assert.All(request.Prompts, p => Assert.Null(p.Response));
    }

    [Fact]
    public void 無人のときは質問の受け口を呼ばず_保存値を先に送ってしまうこともない()
    {
        var calls = 0;
        var exchange = new AuthenticationExchange(Settings(_ => { calls++; return "x"; }, attended: false), default);
        var request = Request("", ("Password: ", false), ("Verification code: ", false));

        var ex = Assert.Throws<SftpInteractionRequiredException>(() => Run(exchange, new FakeSession(), AuthenticationResult.Success, request));

        Assert.Equal(InteractionRequiredReason.Unattended, ex.Reason);
        Assert.StartsWith("認証の入力が必要です", ex.Message);
        Assert.Equal(0, calls);

        // 例外で抜けたので、SSH.NET はこのまとまりの回答を送らない (2 問目が埋まっていない)。
        Assert.Null(request.Prompts[1].Response);
    }

    [Fact]
    public void 人が答えないまま期限が来たら_質問を取り下げて_入力が必要として止める()
    {
        var session = new FakeSession();
        CancellationToken seen = default;
        var settings = Settings(p => { seen = p.CancellationToken; p.CancellationToken.WaitHandle.WaitOne(TimeSpan.FromSeconds(30)); return null; }, password: null)
            with { InteractiveAnswerTimeout = TimeSpan.FromMilliseconds(300) };
        var exchange = new AuthenticationExchange(settings, default);
        var request = Request("", ("Verification code: ", false));

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var ex = Assert.Throws<SftpInteractionRequiredException>(() => Run(exchange, session, AuthenticationResult.Success, request));

        Assert.Equal(InteractionRequiredReason.TimedOut, ex.Reason);
        Assert.True(seen.IsCancellationRequested); // 質問画面を閉じる合図
        Assert.Null(request.Prompts[0].Response);
        Assert.InRange(watch.Elapsed.TotalSeconds, 0.2, 10);
        Assert.Equal(TimeSpan.FromSeconds(20), session.Timeout); // 他の方式の待ち時間を戻してある
    }

    [Fact]
    public async Task 入力を待つ間にサーバーが切ったら_入力が必要として止め_質問画面を閉じる()
    {
        var session = new FakeSession();
        CancellationToken seen = default;
        using var asking = new ManualResetEventSlim();
        var exchange = new AuthenticationExchange(
            Settings(p => { seen = p.CancellationToken; asking.Set(); p.CancellationToken.WaitHandle.WaitOne(TimeSpan.FromSeconds(30)); return null; }, password: null), default);
        var request = Request("", ("Verification code: ", false));

        // サーバー側の制限時間で切られた、の模擬: 質問を出した後、こちらが何もしないうちに接続が閉じる。
        var closer = Task.Run(() => { asking.Wait(); session.Closed.Set(); });
        var ex = Assert.Throws<SftpInteractionRequiredException>(() => Run(exchange, session, AuthenticationResult.Success, request));
        await closer;

        Assert.Equal(InteractionRequiredReason.ServerClosed, ex.Reason);
        Assert.True(seen.IsCancellationRequested);
    }

    [Fact]
    public void 答えの期限は質問のまとまりごとに1つで_2問目には残りの時間を渡す()
    {
        // 全体で 1.5 秒。1 問目で 1 秒使ったら、2 問目に渡る残りは 0.5 秒ほど (全時間に戻さない)。
        var asked = new List<InteractivePrompt>();
        var settings = Settings(p =>
        {
            asked.Add(p);
            if (asked.Count == 1)
            {
                Thread.Sleep(1000);
            }

            return "x";
        }, password: null) with { InteractiveAnswerTimeout = TimeSpan.FromMilliseconds(1500) };
        var exchange = new AuthenticationExchange(settings, default);
        var before = DateTimeOffset.UtcNow;

        Run(exchange, new FakeSession(), AuthenticationResult.Success,
            Request("", ("Verification code: ", false), ("Second factor: ", false)),
            Request("", ("Third: ", false)));

        Assert.Equal(3, asked.Count);
        Assert.InRange(asked[0].Timeout.TotalMilliseconds, 1400, 1500);
        Assert.InRange(asked[1].Timeout.TotalMilliseconds, 1, 520);

        // 期限 (時刻) は、まとまりの中で同じ。画面は、ここから残り時間を計算する。
        Assert.NotNull(asked[0].DeadlineUtc);
        Assert.InRange((asked[1].DeadlineUtc!.Value - asked[0].DeadlineUtc!.Value).TotalMilliseconds, -100, 100);
        Assert.InRange((asked[0].DeadlineUtc!.Value - before).TotalMilliseconds, 1400, 1700);

        // 次のまとまり (サーバーの次の質問) では、数え直す。
        Assert.InRange(asked[2].Timeout.TotalMilliseconds, 1400, 1500);
    }

    [Fact]
    public void 案内の後でサーバーが黙ったまま時間が過ぎたら_通信の問題ではなく_人の操作待ちとして止める()
    {
        // 「スマートフォンで承認してください」の後、誰も承認しない。再接続を繰り返すと、そのたびに通知が飛ぶ。
        var session = new FakeSession();
        var notices = new List<AuthenticationNotice>();
        var settings = Settings(_ => "x") with
        {
            ConnectTimeout = TimeSpan.FromMilliseconds(100),
            InteractiveAnswerTimeout = TimeSpan.FromMilliseconds(400),
            AuthenticationNoticeHandler = notices.Add,
        };
        var exchange = new AuthenticationExchange(settings, default);
        var password = Request("", ("Password: ", false));
        var approve = Request("スマートフォンに通知を送りました。承認してください。");

        var ex = Assert.Throws<SftpInteractionRequiredException>(
            () => exchange.RunInteractive(session, Server(exchange, session, AuthenticationResult.Success, silentAfter: 2, password, approve, Request("", ("x", false)))));

        Assert.Equal(InteractionRequiredReason.ApprovalTimedOut, ex.Reason);
        Assert.Contains("スマートフォンに通知を送りました", ex.Message);
        Assert.Contains("承認などの操作が要る", ex.Message);
        Assert.False(exchange.ServerWentSilent); // 「認証の途中の切断」には数えない (間隔を空けて再試行する対象にしない)
        Assert.Single(notices);                  // 待っている間、案内は画面へ渡してある
    }

    [Fact]
    public void 案内の後に長く待たされてから通ったら_人の操作を待っていたとみなす()
    {
        // 承認が要るサーバー: 案内の後、人が承認するまで (ここでは 0.4 秒) 認証が進まない。
        var slow = new AuthenticationExchange(Settings(), default) { ApprovalLikeWait = TimeSpan.FromMilliseconds(200) };
        var slowSession = new FakeSession();
        var approve = Request("スマートフォンで承認してください");
        Func<AuthenticationResult> approved = () =>
        {
            slow.OnPrompt(approve);
            Thread.Sleep(400);
            return AuthenticationResult.Success;
        };
        Assert.Equal(AuthenticationResult.Success, slow.RunInteractive(slowSession, approved));
        Assert.True(slow.HumanActionLikely);
        Assert.False(slow.UsedInteractiveInput); // 質問に答えたわけではない

        // ただのお知らせ: 次の応答がすぐに来る。
        var plain = new AuthenticationExchange(Settings(), default) { ApprovalLikeWait = TimeSpan.FromMilliseconds(200) };
        var request = Request("", ("Password: ", false));
        Run(plain, new FakeSession(), AuthenticationResult.Success, Request("Please read the code of conduct."), request);
        Assert.False(plain.HumanActionLikely);
        Assert.Equal(Saved, request.Prompts[0].Response);
    }

    // ---------------------------------------------------------------- 時間切れの種類の区別

    [Fact]
    public void 質問が届く前の無応答は_認証の失敗ではなく通信の問題として返す()
    {
        var session = new FakeSession();
        var settings = Settings(_ => "x") with { ConnectTimeout = TimeSpan.FromMilliseconds(100), InteractiveAnswerTimeout = TimeSpan.FromMilliseconds(400) };
        var exchange = new AuthenticationExchange(settings, default);

        // サーバーは質問を 1 つも送らずに黙る。
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var ex = Assert.Throws<SshOperationTimeoutException>(
            () => exchange.RunInteractive(session, Server(exchange, session, AuthenticationResult.Success, silentAfter: 0, Request("", ("Password: ", false)))));

        Assert.Contains("応答", ex.Message);
        Assert.True(exchange.ServerWentSilent); // 続いたら再試行をやめられるように、起きたことを知らせる
        Assert.True(watch.Elapsed >= TimeSpan.FromMilliseconds(300)); // 接続の待ち時間 (0.1 秒) では切らない (承認待ちのサーバーのため)
        Assert.Equal(1, session.Disconnects); // 待ちを起こすために接続を閉じた
        Assert.Equal([AuthenticationExchange.Backstop], session.TimeoutsSeen); // 対話の間は長くし、
        Assert.Equal(TimeSpan.FromSeconds(20), session.Timeout);              // 終わったら戻す
    }

    [Fact]
    public void 回答を送った後の無応答も_通信の問題として返す()
    {
        var session = new FakeSession();
        var settings = Settings(_ => "123456") with { ConnectTimeout = TimeSpan.FromMilliseconds(100), InteractiveAnswerTimeout = TimeSpan.FromMilliseconds(400) };
        var exchange = new AuthenticationExchange(settings, default);
        var first = Request("", ("Verification code: ", false));

        // 1 つ目の質問には人が答え、その後サーバーが黙る。
        Assert.Throws<SshOperationTimeoutException>(
            () => exchange.RunInteractive(session, Server(exchange, session, AuthenticationResult.Success, silentAfter: 1, first, Request("", ("x", false)))));

        Assert.Equal("123456", first.Prompts[0].Response);
        Assert.True(exchange.ServerWentSilent);
        Assert.False(exchange.HumanAnswerRejected); // 認証の失敗としては数えない
    }

    [Fact]
    public void 人が答えている間は_接続の待ち時間では打ち切らない()
    {
        var session = new FakeSession();
        var settings = Settings(_ => { Thread.Sleep(900); return "123456"; }, password: null) with { ConnectTimeout = TimeSpan.FromMilliseconds(200) };
        var exchange = new AuthenticationExchange(settings, default);

        // 接続の待ち時間 (0.2 秒) より長く考えても、答えは受け付けられる。
        Assert.Equal(AuthenticationResult.Success, Run(exchange, session, AuthenticationResult.Success, Request("", ("Verification code: ", false))));
        Assert.Equal(0, session.Disconnects);
    }

    // ---------------------------------------------------------------- 停止

    [Fact]
    public void 質問画面を開いている間の停止は_すぐに効き_質問を取り下げる()
    {
        using var stop = new CancellationTokenSource();
        var session = new FakeSession();
        CancellationToken seen = default;
        var exchange = new AuthenticationExchange(
            Settings(p => { seen = p.CancellationToken; stop.CancelAfter(100); p.CancellationToken.WaitHandle.WaitOne(TimeSpan.FromSeconds(30)); return null; }, password: null), stop.Token);

        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.ThrowsAny<OperationCanceledException>(() => Run(exchange, session, AuthenticationResult.Success, Request("", ("Verification code: ", false))));

        Assert.True(seen.IsCancellationRequested);
        Assert.InRange(watch.Elapsed.TotalSeconds, 0, 10);
    }

    [Fact]
    public void サーバーの応答を待つ間の停止も_接続を閉じてすぐに効く()
    {
        using var stop = new CancellationTokenSource();
        var session = new FakeSession();
        var exchange = new AuthenticationExchange(Settings(_ => "x"), stop.Token);
        stop.CancelAfter(150);

        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.ThrowsAny<OperationCanceledException>(
            () => exchange.RunInteractive(session, Server(exchange, session, AuthenticationResult.Success, silentAfter: 0, Request("", ("Password: ", false)))));

        Assert.InRange(watch.Elapsed.TotalSeconds, 0, 10); // 接続の待ち時間 (20 秒) を待たない
        Assert.Equal(1, session.Disconnects);
    }

    [Fact]
    public void 鍵とpassword方式の待ちも_停止で打ち切れる()
    {
        using var stop = new CancellationTokenSource();
        var session = new FakeSession();
        var exchange = new AuthenticationExchange(Settings(), stop.Token);
        stop.CancelAfter(150);

        Assert.ThrowsAny<OperationCanceledException>(() => exchange.RunGuarded(session, () =>
        {
            session.Closed.Wait(TimeSpan.FromSeconds(30));
            throw new SshConnectionException("Client not connected.");
        }));

        Assert.Equal(1, session.Disconnects);
        Assert.Equal(TimeSpan.FromSeconds(20), session.Timeout); // 待ち時間は変えない
    }

    // ---------------------------------------------------------------- 案内

    [Fact]
    public void 質問0件の説明とバナーは_案内として渡し_次の質問にも添える()
    {
        var notices = new List<AuthenticationNotice>();
        var asked = new List<InteractivePrompt>();
        var settings = Settings(p => { asked.Add(p); return "123456"; }) with { AuthenticationNoticeHandler = notices.Add };
        var exchange = new AuthenticationExchange(settings, default);
        exchange.OnBanner("  Authorized users only.\n");
        var notice = Request("スマートフォンで承認してください");
        var empty = Request("");
        var code = Request("", ("Verification code: ", false));

        Assert.Equal(AuthenticationResult.Success, Run(exchange, new FakeSession(), AuthenticationResult.Success, notice, empty, code));

        Assert.Equal([new AuthenticationNotice("Authorized users only.", true), new AuthenticationNotice("スマートフォンで承認してください", false)], notices);
        var prompt = Assert.Single(asked);
        Assert.Equal("スマートフォンで承認してください", prompt.Instruction);
        Assert.Equal("Authorized users only.", prompt.Banner);
        Assert.Equal("Verification code: ", prompt.Request); // 質問文は、説明やバナーと混ぜない
    }

    [Fact]
    public void 失敗の直前に届いた案内を_無害な1行にして覚えておく()
    {
        // OpenSSH は、PAM が拒む理由を、質問 0 件の要求として失敗の直前に送ってくる。
        var exchange = new AuthenticationExchange(Settings(), default);
        var password = Request("", ("Password: ", false));
        var reason = Request("Account locked due to 3 failed logins\n\u001b[31m(5 minutes left)");

        Assert.Equal(AuthenticationResult.Failure, Run(exchange, new FakeSession(), AuthenticationResult.Failure, password, reason));

        Assert.Equal("Account locked due to 3 failed logins [31m(5 minutes left)", exchange.LastNotice);
    }

    [Fact]
    public void 案内の受け口が例外を出しても_認証は続く()
    {
        var settings = Settings() with { AuthenticationNoticeHandler = _ => throw new InvalidOperationException("画面が閉じている") };
        var exchange = new AuthenticationExchange(settings, default);
        exchange.OnBanner("banner");
        var request = Request("", ("Password: ", false));

        Assert.Equal(AuthenticationResult.Success, Run(exchange, new FakeSession(), AuthenticationResult.Success, Request("承認してください"), request));
        Assert.Equal(Saved, request.Prompts[0].Response);
    }
}
