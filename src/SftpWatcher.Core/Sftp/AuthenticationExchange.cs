using Renci.SshNet;
using Renci.SshNet.Common;

namespace SftpWatcher.Core.Sftp;

/// <summary>認証の待ちを見張るために使う、SSH のセッションの一部 (試験で差し替えられるように切り出してある)。</summary>
internal interface IAuthenticationSession
{
    /// <summary>SSH.NET が 1 回の待ちに使う時間。</summary>
    TimeSpan Timeout { get; set; }

    /// <summary>接続を閉じる。待っている認証の処理は、これで例外になって戻る。</summary>
    void Disconnect();
}

/// <summary>
/// 1 回の接続の認証で、「どの質問に何を答えるか」「どこまで待つか」を決める。SSH.NET の認証方式のクラスから呼ばれる。
/// </summary>
/// <remarks>
/// 守ること:
/// <list type="bullet">
/// <item>設定のパスワードを自動で答えるのは、通常のログインパスワードの質問 (まとまりの先頭の 1 問) と、
/// 利用者が以前に同じ値で答えた質問 (<see cref="AuthenticationMemory"/>) だけ。</item>
/// <item>送って失敗した値は、同じ接続の中でも、次の接続でも、自動では送り直さない (部分成功の後に、別の方式で使うのはよい)。
/// 利用者が同じ値を打ち直して通れば、また使う。</item>
/// <item>人の入力が要るのに得られないとき (無人・取り消し・時間切れ) は、空の回答を送らず、
/// <see cref="SftpInteractionRequiredException"/> で接続をやめる。</item>
/// <item>質問が届く前と、回答を送った後の無応答は、認証の失敗ではなく通信の問題として扱う
/// (<see cref="SshOperationTimeoutException"/> のまま流し、再接続の対象にする)。ただし、スマートフォンでの承認を
/// サーバーが黙って待っている場合もあるので、待つ時間は人の入力と同じ長さにし、起きたことは <see cref="ServerWentSilent"/> で知らせる
/// (続いたら、呼び出し側が再試行をやめられるように)。</item>
/// <item>停止の指示が来たら、待ちを打ち切る (SSH.NET の待ちは取り消しの合図を見ないので、接続を閉じて起こす)。</item>
/// </list>
/// </remarks>
internal sealed class AuthenticationExchange
{
    /// <summary>
    /// 対話の間、SSH.NET 自身の待ち時間に入れておく値。段階ごとの期限は自前の見張りが先に働くので、これは最後の保険。
    /// </summary>
    internal static readonly TimeSpan Backstop = TimeSpan.FromMinutes(30);

    private readonly ConnectionSettings _settings;
    private readonly CancellationToken _stop;
    private readonly object _gate = new();

    private string? _banner;
    private string? _pendingNotice;
    private Attempt? _attempt;
    private InteractiveRun? _run;
    private bool _savedPasswordFailed;
    private bool _savedPasswordWithheld;

    // 設定のパスワードを送った方式が、ほかの答え (利用者が入力した答え・覚えた答え) なしで拒否された: 通らなかったのはパスワードだと言える。
    // _savedPasswordFailed は、ほかの答えと一緒に拒否されたときも立つ (この接続では自動で送り直さないため)。画面で「設定のパスワードでは、
    // 通りませんでした」と言うのは、こちらだけ (r3-out.md A4)。
    private bool _savedPasswordRejectedAlone;

    // 前の接続で拒否された値なので送らなかった (_savedPasswordWithheld) とき、その拒否がパスワードだけを送ったときのものだったか。
    // false なら、前の接続では覚えた答えと一緒に送っていて、どちらが違っていたのかは分からない。送り直さない判断は同じだが、
    // 画面と終了の理由では、パスワードが違うとは言わない (r4-out.md A4: 「再送しなかった」と「その値だけが拒否された」を接続をまたいでも分ける)。
    private bool _savedPasswordWithheldAlone;

    // この接続で、設定のパスワードと覚えていた答え (利用者が以前に打った値) を、利用者の入力なしで一緒に送って拒否された。
    private bool _savedPasswordRejectedWithRemembered;
    private bool _passwordMethodFailed;
    private bool _humanAnswerRejected;
    private bool _rememberedAnswerRejected;
    private bool _usedInteractiveInput;

    // 利用者が入力した答えで、ログインできなかった質問の鍵 (この接続の分。監視の間は AuthenticationMemory にも覚える)。
    private readonly Dictionary<string, PreviousAnswer> _rejectedAnswerKeys = new(StringComparer.Ordinal);
    private int _humanPrompts;
    private string? _lastHumanQuestion;
    private int _humanActionLikely;
    private string? _lastNotice;
    private int _serverWentSilent;

    public AuthenticationExchange(ConnectionSettings settings, CancellationToken stop)
    {
        _settings = settings;
        _stop = stop;
        _log = settings.Log ?? (IWatcherLog?)DiagnosticLog.Shared ?? NullLog.Instance;
        settings.AuthenticationMemory?.BindTo(settings.Identity);
    }

    // 詳しいログ。書くのは、方式の名前と結果・サーバーが許す方式・質問の文と種類・誰が答えたかだけ。
    // パスワード・答え・答えの長さ・パスフレーズは、決して書かない。
    private readonly IWatcherLog _log;
    private long _authStartedAt;
    private long _authEndedAt;

    /// <summary>最初の認証の方式を始めた時刻と、最後の方式が終わった時刻 (Stopwatch の値。まだなら 0)。</summary>
    internal (long Started, long Ended) AuthenticationTimes => (Interlocked.Read(ref _authStartedAt), Interlocked.Read(ref _authEndedAt));

    /// <summary>認証の方式を 1 つ始める (詳しいログと時間の記録)。</summary>
    internal long BeginMethod(string method)
    {
        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        Interlocked.CompareExchange(ref _authStartedAt, now, 0);
        _log.Debug($"認証: {method} 方式を試します");
        return now;
    }

    /// <summary>認証の方式 1 回の結果を、詳しいログに書く (サーバーが次に許す方式を添える)。</summary>
    internal void NoteMethodResult(string method, long started, AuthenticationResult? result, IReadOnlyList<string>? allowed, Exception? failure = null)
    {
        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        Interlocked.Exchange(ref _authEndedAt, now);
        var took = DiagnosticText.Ms(System.Diagnostics.Stopwatch.GetElapsedTime(started, now));
        var next = allowed is { Count: > 0 } ? $"、サーバーが許す方式: {string.Join(", ", allowed)}" : string.Empty;
        _log.Debug(failure is null
            ? $"認証: {method} 方式の結果 {result} ({took}{next})"
            : $"認証: {method} 方式が例外で終わりました ({took}): {DiagnosticText.Kind(failure)}: {DiagnosticText.OneLine(LoginPrompts.Sanitize(failure.Message, 300))}");
    }

    private AuthenticationMemory? Memory => _settings.AuthenticationMemory;

    /// <summary>利用者が答え、覚える対象にもならなかった質問 (ワンタイムコード等) を使って認証が進んだ。次の接続でも人の入力が要る見込み。</summary>
    public bool UsedInteractiveInput
    {
        get
        {
            lock (_gate)
            {
                return _usedInteractiveInput;
            }
        }
    }

    /// <summary>
    /// サーバーが質問 0 件の案内を出した後、<see cref="ApprovalLikeWait"/> 以上待たされてから認証が進んだ。
    /// 案内が、ただのお知らせではなく、人の操作 (スマートフォンでの承認など) を求めるものだったと思われる。
    /// </summary>
    public bool HumanActionLikely => Volatile.Read(ref _humanActionLikely) != 0;

    /// <summary>
    /// 質問 0 件の案内の後、サーバーの次の応答までこれ以上かかったら、人の操作を待っていたとみなす。
    /// ただのお知らせ (PAM の案内文など) なら、次の応答はすぐに来る。人がスマートフォンを取り出して承認するには、数秒はかかる。
    /// </summary>
    internal TimeSpan ApprovalLikeWait { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>利用者に尋ねた質問の数。</summary>
    public int HumanPrompts => Volatile.Read(ref _humanPrompts);

    /// <summary>最後に利用者に尋ねた質問文 (無害な 1 行にしたもの)。尋ねていなければ null。</summary>
    public string? LastHumanQuestion => Volatile.Read(ref _lastHumanQuestion);

    /// <summary>
    /// 質問 0 件の要求で最後に届いた、サーバーの案内 (無害な 1 行にしたもの)。無ければ null。
    /// OpenSSH は、PAM が認証を拒むときの理由 (「アカウントがロックされています」など) を、失敗の直前にこの形で送ってくる。
    /// </summary>
    public string? LastNotice => Volatile.Read(ref _lastNotice);

    /// <summary>
    /// keyboard-interactive の途中で、サーバーの応答が途絶えた (質問が届く前、または回答を送った後)。
    /// 回線の不調のほか、サーバーがスマートフォンでの承認などを黙って待っていた場合にも起こる。
    /// </summary>
    public bool ServerWentSilent => Volatile.Read(ref _serverWentSilent) != 0;

    /// <summary>利用者が答えた内容を含む方式が、認証に失敗した。</summary>
    public bool HumanAnswerRejected
    {
        get
        {
            lock (_gate)
            {
                return _humanAnswerRejected;
            }
        }
    }

    /// <summary>覚えていた答え (利用者が以前に打った値) で認証に失敗した。その答えは忘れてある。</summary>
    public bool RememberedAnswerRejected
    {
        get
        {
            lock (_gate)
            {
                return _rememberedAnswerRejected;
            }
        }
    }

    /// <summary>設定のパスワードを、この接続で送って拒否された。</summary>
    public bool SavedPasswordFailed
    {
        get
        {
            lock (_gate)
            {
                return _savedPasswordFailed;
            }
        }
    }

    /// <summary>設定のパスワードは、前の接続で拒否されているので、この接続では送らなかった。</summary>
    public bool SavedPasswordWithheld
    {
        get
        {
            lock (_gate)
            {
                return _savedPasswordWithheld;
            }
        }
    }

    /// <summary>
    /// 設定のパスワードが拒否されたことについて、原因がパスワードだと言えるか: この接続で、ほかの答えなしで拒否された、
    /// または前の接続でそうして拒否されたので送らなかった。false なら、拒否されたときは覚えた答えと一緒に送っていた
    /// (どちらが違っていたのかは分からない)。設定のパスワードが拒否されていなければ false。
    /// </summary>
    public bool SavedPasswordRejectedAlone
    {
        get
        {
            lock (_gate)
            {
                return _savedPasswordRejectedAlone || (_savedPasswordWithheld && _savedPasswordWithheldAlone);
            }
        }
    }

    /// <summary>設定のパスワードが通らなかったことを、利用者が次に何をすればよいか分かる文にする。</summary>
    internal static string SavedPasswordRejectedMessage(bool inEarlierConnection) => inEarlierConnection
        ? "認証に失敗しました。保存してあるパスワードは、前の接続でサーバーに拒否されています (同じ値は送り直していません)。パスワードを確かめて入力し直してから、監視を始め直してください。"
        : "認証に失敗しました。保存してあるパスワードが通りませんでした (サーバーに拒否されました)。パスワードを確かめて入力し直してから、監視を始め直してください。";

    /// <summary>
    /// 設定のパスワードを、ほかの質問への答えと一緒に送って、ログインできなかったときの文。どれが違っていたのかは分からないので、
    /// パスワードが違うとは言わない (送り直さないことだけを伝える)。この接続の分は、無人のときにしか出ないので、
    /// 一緒に送ったのは、この監視の間だけ覚えていた答え。前の接続の分は、ほかの答えとだけ言う。
    /// </summary>
    internal static string SavedPasswordRejectedWithOthersMessage(bool inEarlierConnection) => inEarlierConnection
        ? "認証に失敗しました。前の接続で、保存してあるパスワードをほかの質問への答えと一緒に送りましたが、ログインできませんでした (どれが違っていたのかは分かりません)。"
            + "そのため、同じパスワードは自動では送り直していません。パスワードを確かめてから、監視を始め直してください。"
        : "認証に失敗しました。保存してあるパスワードと、この監視の間だけ覚えていた答えを一緒に送りましたが、ログインできませんでした (どちらが違っていたのかは分かりません)。"
            + "同じパスワードは自動では送り直しません。パスワードを確かめてから、監視を始め直してください。";

    /// <summary>この接続で設定のパスワードが拒否された (または前の接続で拒否されたので送らなかった) ときの、認証の失敗の文。</summary>
    internal string SavedPasswordFailureMessage()
    {
        bool failed, alone;
        lock (_gate)
        {
            failed = _savedPasswordFailed;
            alone = _savedPasswordRejectedAlone || (!failed && _savedPasswordWithheldAlone);
        }

        return alone ? SavedPasswordRejectedMessage(inEarlierConnection: !failed) : SavedPasswordRejectedWithOthersMessage(inEarlierConnection: !failed);
    }

    /// <summary>
    /// 覚えていた答え (利用者が以前に打った値) を自動で送って、ログインできなかったときの文 (人の入力が要る)。
    /// 同じ方式で設定のパスワードも送っていたら、どちらが違っていたのかは分からないので、そう伝える。
    /// </summary>
    internal string RememberedAnswerRejectedMessage()
    {
        bool withSavedPassword;
        lock (_gate)
        {
            withSavedPassword = _savedPasswordRejectedWithRemembered;
        }

        return withSavedPassword
            ? "認証の入力が必要です。保存してあるパスワードと、この監視の間だけ覚えていた答えを自動で送りましたが、認証できませんでした (どちらが違っていたのかは分かりません)。"
                + "覚えていた答えは忘れ、同じパスワードも自動では送り直しません。もう一度入力してください。"
            : "認証の入力が必要です。この監視の間だけ覚えていた答えでは、認証できませんでした (その答えは忘れました)。もう一度入力してください。";
    }

    /// <summary>認証の途中のバナーを受け取る。SSH.NET の受信スレッドから呼ばれるので、例外を外へ出さない。</summary>
    public void OnBanner(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return;
        }

        var text = message.Trim();
        lock (_gate)
        {
            _banner = text;
        }

        _log.Debug($"認証: サーバーのバナー ({text.Length:N0} 文字): 「{LoginPrompts.Sanitize(text, 160)}」");
        Notify(new AuthenticationNotice(text, IsBanner: true));
    }

    private void Notify(AuthenticationNotice notice)
    {
        try
        {
            _settings.AuthenticationNoticeHandler?.Invoke(notice);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 案内を表示できなくても、認証は続ける。
        }
    }

    // ---------------------------------------------------------------- 設定のパスワードを使ってよいか

    private bool CanUseSavedPassword()
    {
        if (string.IsNullOrEmpty(_settings.Password) || _savedPasswordFailed)
        {
            return false;
        }

        if (Memory is { } memory && memory.IsSavedPasswordRejected(_settings.Password, out var alone))
        {
            // 前の接続で拒否された値。利用者が打ち直して通るまで、自動では送らない。そのときに、ほかの答えなしで拒否されたのかも受け取る
            // (覚えた答えと一緒に拒否されたのなら、「設定のパスワードでは、通りませんでした」とは言わない)。
            _savedPasswordWithheld = true;
            _savedPasswordWithheldAlone |= alone;
            return false;
        }

        return true;
    }

    /// <summary>password 方式を始めてよいか。false なら、何も送らずに「この方式は失敗」として次の方式へ進む。</summary>
    public bool BeginPasswordMethod()
    {
        string? skipped = null;
        try
        {
            lock (_gate)
            {
                if (!CanUseSavedPassword() || Memory is { SkipPasswordMethod: true })
                {
                    skipped = string.IsNullOrEmpty(_settings.Password) ? "パスワードの設定が無い"
                        : _savedPasswordFailed ? "この接続で既に拒否された"
                        : _savedPasswordWithheld ? "前の接続で拒否された値なので送り直さない"
                        : "この監視では、password 方式は省く (対話の方式で通った)";
                    return false;
                }

                _attempt = new Attempt { IsPasswordMethod = true, SavedPasswordSent = true };
                return true;
            }
        }
        finally
        {
            _log.Debug(skipped is null ? "認証: password 方式で、設定のパスワードを送ります" : $"認証: password 方式では何も送らずに次へ ({skipped})");
        }
    }

    /// <summary>方式 1 回ぶんの結果を受け取り、「失敗した値を送り直さない」「成功した答えだけを覚える」を反映する。</summary>
    public void Report(AuthenticationResult result)
    {
        lock (_gate)
        {
            var attempt = _attempt;
            _attempt = null;
            if (attempt is null)
            {
                return;
            }

            if (result == AuthenticationResult.Failure)
            {
                if (attempt.SavedPasswordSent)
                {
                    _savedPasswordFailed = true;
                    _passwordMethodFailed |= attempt.IsPasswordMethod;

                    // 送ったのが設定のパスワードだけだったか (利用者の入力も、覚えていた別の答えも無い)。「前にこの質問で通った、
                    // 設定のパスワード」で答えた質問は、送った値が設定のパスワードなので、単独に数える。
                    var alone = !attempt.HumanAnswered && !attempt.TypedAnswerUsed;

                    // 次の接続でも送り直さないよう、監視の間覚える。ただし、同じ方式の中に利用者が打った答え (コードなど) も
                    // あったときは、どれが違っていたのか分からないので、パスワードが拒否されたとは決めつけない。
                    // 覚えていた答えと一緒に送っていたときは、送り直さないために覚えるが、単独ではなかったことも一緒に覚える
                    // (次の接続で「設定のパスワードでは、通りませんでした」と断定しないため。r4-out.md A4)。
                    if (!attempt.HumanAnswered)
                    {
                        Memory?.MarkSavedPasswordRejected(_settings.Password!, attempt.IsPasswordMethod, alone);
                    }

                    _savedPasswordRejectedAlone |= alone;
                    _savedPasswordRejectedWithRemembered |= !attempt.HumanAnswered && attempt.TypedAnswerUsed;
                }

                if (!attempt.HumanAnswered)
                {
                    foreach (var key in attempt.RememberedKeysUsed)
                    {
                        // 覚えていた答えが通らなかった。同じ答えを次の接続でも送らないよう、忘れる。
                        Memory?.Forget(key);
                    }

                    _rememberedAnswerRejected |= attempt.TypedAnswerUsed;
                }

                // 利用者が入力した答えのある質問は、「前に入力した答えでは通らなかった」と覚える (次に尋ねるとき、画面に添える)。
                // 同じ方式で自動の答え (設定のパスワード・覚えた答え) も返していたら、どれが違っていたのかは分からないので、
                // そのことも覚える (画面で、入力したコードだけが誤りと決めつけない)。自動の答えだけの失敗では、印を付けない。
                var how = attempt.SavedPasswordSent ? PreviousAnswer.RejectedWithSavedPassword
                    : attempt.RememberedKeysUsed.Count > 0 ? PreviousAnswer.RejectedWithAutomatic
                    : PreviousAnswer.Rejected;
                foreach (var key in attempt.HumanAnsweredKeys)
                {
                    _rejectedAnswerKeys[key] = how;
                    Memory?.MarkAnswerRejected(key, how);
                }

                // 同じ方式の中に利用者がその場で打った答え (コードなど) もあったときは、拒否されたのがどの答えか分からない。
                // コードの打ち間違い 1 回で、覚えたパスワードまで消さない (消すと、次からは無人で再接続できなくなる)。
                // 覚えた答えの方が違っていた場合は、打ち直しても通らないので、続けて 2 回で監視が止まる。
                _humanAnswerRejected |= attempt.HumanAnswered;
                return;
            }

            // 成功、または部分成功: この方式で出した答えは受け付けられた。自動で答えた質問の印も消す
            // (同じ質問に、後日、覚えた答えで自動で答えて通った場合に、古い「通らなかった」を残さない)。
            var memory = Memory;
            foreach (var key in attempt.HumanAnsweredKeys.Concat(attempt.AutoAnsweredKeys))
            {
                _rejectedAnswerKeys.Remove(key);
                memory?.ClearAnswerRejected(key);
            }

            if (memory is not null)
            {
                foreach (var (key, typed) in attempt.ToRemember)
                {
                    if (typed is null)
                    {
                        memory.RememberUsesSavedPassword(key);
                    }
                    else
                    {
                        memory.RememberTyped(key, typed);
                    }
                }

                if (!attempt.IsPasswordMethod && attempt.SavedPasswordValueAccepted)
                {
                    // 設定のパスワードと同じ値が、対話で通った (自動で答えたか、利用者が打ち直した)。拒否の印があれば消す。
                    // password 方式では拒否されていたのなら、その方式は以後試さない (接続のたびに失敗を 1 回増やさない)。
                    if (memory.ClearSavedPasswordRejection() || _passwordMethodFailed)
                    {
                        memory.MarkSkipPasswordMethod();
                    }
                }

                if (_savedPasswordFailed && attempt.TypedPasswordLearned && !string.IsNullOrEmpty(_settings.Password))
                {
                    // 設定の値は通らず、利用者が打った別の値で通った。設定の値は、以後の接続でも自動では送らない。
                    // 設定の値が単独で拒否されたのでなければ、それも引き継ぐ (別の値で通っただけでは、設定の値が違うとは言い切れない)。
                    memory.MarkSavedPasswordRejected(_settings.Password, _passwordMethodFailed, _savedPasswordRejectedAlone);
                }
            }

            // 覚えておく入れ物が無ければ、利用者が答えた質問は次の接続でもまた尋ねることになる。
            _usedInteractiveInput |= attempt.HumanAnsweredUnremembered || (memory is null && attempt.HumanAnswered);
        }
    }

    // ---------------------------------------------------------------- 待ちの見張り

    /// <summary>鍵・password 方式の 1 回ぶんを、停止の指示で打ち切れるようにして実行する。待ち時間は変えない。</summary>
    public AuthenticationResult RunGuarded(IAuthenticationSession session, Func<AuthenticationResult> authenticate)
    {
        _stop.ThrowIfCancellationRequested();
        var stopped = 0;
        using var registration = _stop.Register(() =>
        {
            Volatile.Write(ref stopped, 1);
            DisconnectInBackground(session);
        });

        try
        {
            var result = authenticate();
            if (Volatile.Read(ref stopped) != 0)
            {
                throw new OperationCanceledException(_stop);
            }

            return result;
        }
        catch (Exception ex) when (Volatile.Read(ref stopped) != 0 && ex is not OperationCanceledException)
        {
            throw new OperationCanceledException("停止の指示で認証を打ち切りました。", ex, _stop);
        }
    }

    /// <summary>
    /// keyboard-interactive の 1 回ぶんを実行する。サーバーの応答を待つ間 (質問が届く前、回答を送った後) も、
    /// 人が答えている間も、<see cref="ConnectionSettings.InteractiveAnswerTimeout"/> で見張る
    /// (どちらの期限かで、通信の問題か、人の入力が要るのかを分ける)。
    /// </summary>
    /// <remarks>
    /// サーバーの応答待ちを接続の待ち時間 (20 秒) にしないのは、質問を出さずにスマートフォンへ通知を送り、承認されるまで
    /// 黙って待つサーバーがあるため。短く切って再接続すると、そのたびに通知が飛ぶ。
    /// </remarks>
    public AuthenticationResult RunInteractive(IAuthenticationSession session, Func<AuthenticationResult> authenticate)
    {
        _stop.ThrowIfCancellationRequested();
        var previous = session.Timeout;
        var serverWait = _settings.InteractiveAnswerTimeout > _settings.ConnectTimeout ? _settings.InteractiveAnswerTimeout : _settings.ConnectTimeout;
        var run = new InteractiveRun(session, _stop, serverWait, _settings.InteractiveAnswerTimeout, ApprovalLikeWait);
        lock (_gate)
        {
            _attempt = new Attempt();
        }

        Volatile.Write(ref _run, run);
        try
        {
            // SSH.NET (2026.0.1) の keyboard-interactive は、対話の全体を 1 回の待ちで待つ。その待ち時間は長くしておき、
            // 段階ごとの期限は見張り (InteractiveRun) が接続を閉じて知らせる。
            session.Timeout = Backstop;
            AuthenticationResult result;
            try
            {
                result = authenticate();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                if (run.AbortException() is { } aborted)
                {
                    NoteSilence(aborted);
                    throw aborted;
                }

                if (ex is SshConnectionException && run.WaitingForHuman)
                {
                    throw new SftpInteractionRequiredException(
                        "認証の入力が必要です。入力を待っている間に、サーバーが接続を閉じました (サーバー側の制限時間と思われます)。",
                        InteractionRequiredReason.ServerClosed,
                        run.Question,
                        ex);
                }

                throw;
            }

            // 見張りが接続を閉じたのに、待ちが例外にならずに戻ることがある。結果を信用しない。
            if (run.AbortException() is { } late)
            {
                NoteSilence(late);
                throw late;
            }

            run.ServerResponded();
            if (result != AuthenticationResult.Failure && run.WaitedLongAfterNotice)
            {
                Volatile.Write(ref _humanActionLikely, 1);
            }

            Report(result);
            return result;
        }
        finally
        {
            run.Dispose();
            try
            {
                session.Timeout = previous;
            }
            catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException)
            {
                // 閉じた後のセッションでは戻せないことがある。もう使わないので構わない。
            }
        }
    }

    private void NoteSilence(Exception aborted)
    {
        if (aborted is SshOperationTimeoutException)
        {
            Volatile.Write(ref _serverWentSilent, 1);
        }
    }

    private static void DisconnectInBackground(IAuthenticationSession session)
    {
        // 取り消しの合図を出したスレッド (画面のスレッドのこともある) を、切断の完了待ちで止めない。
        _ = ThreadPool.UnsafeQueueUserWorkItem(
            static state =>
            {
                try
                {
                    state.Disconnect();
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    // 既に閉じている、など。待ちを起こすのが目的なので、失敗しても構わない。
                }
            },
            session,
            preferLocal: false);
    }

    // ---------------------------------------------------------------- 質問への回答

    /// <summary>サーバーの質問 1 まとまりに答える。SSH.NET のスレッドプールのスレッドから呼ばれる。例外を投げると、回答は送られない。</summary>
    public void OnPrompt(AuthenticationPromptEventArgs e)
    {
        var run = Volatile.Read(ref _run);
        if (run is null || run.IsDisposed)
        {
            // 対話は既に終わっている (時間切れや停止の後に、遅れて届いた質問)。答えない。
            throw new OperationCanceledException("認証の対話は終了しています。");
        }

        run.PromptArrived();
        try
        {
            Answer(e, run);
        }
        finally
        {
            run.AnswerReady();
        }
    }

    internal void Answer(AuthenticationPromptEventArgs e, InteractiveRun run)
    {
        run.ThrowIfAborted();
        var prompts = e.Prompts.OrderBy(p => p.Id).ToList();
        var instruction = (e.Instruction ?? string.Empty).Trim();
        if (prompts.Count == 0)
        {
            // 質問 0 件: 「スマートフォンで承認してください」のような説明だけ。SSH.NET が入力なしの応答を返す。
            // 閉じる操作は待たない (待つと、その間にサーバーが時間切れにする)。
            _log.Debug($"認証: サーバーの案内 (質問 0 件): 「{LoginPrompts.Sanitize(instruction, 200)}」");
            if (instruction.Length > 0)
            {
                lock (_gate)
                {
                    _pendingNotice = instruction;
                }

                Volatile.Write(ref _lastNotice, LoginPrompts.Sanitize(instruction, 200));
                run.NoticeShown(LoginPrompts.Sanitize(instruction, 120));
                Notify(new AuthenticationNotice(instruction, IsBanner: false));
            }

            return;
        }

        string? banner;
        string shown;
        lock (_gate)
        {
            banner = _banner;
            shown = _pendingNotice is { } notice && notice != instruction
                ? (instruction.Length > 0 ? notice + Environment.NewLine + Environment.NewLine + instruction : notice)
                : instruction;
            _pendingNotice = null;
        }

        // 同じ方式の、前の回までに答えた質問 (この回の中で答えたものは含めない。同じ回に同じ文面が 2 つあっても、もう一度とは言わない)。
        HashSet<string> previousRounds;
        lock (_gate)
        {
            previousRounds = _attempt is { } current
                ? new HashSet<string>(current.HumanAnsweredKeys.Concat(current.AutoAnsweredKeys), StringComparer.Ordinal)
                : new HashSet<string>(StringComparer.Ordinal);
        }

        // 同じ回の中で、先に済んだ質問 (画面で「1 問目は、設定のパスワードで自動で答えました」などと示す)。回ごとに作り直す。
        var earlier = new List<EarlierPrompt>(prompts.Count);
        for (var index = 0; index < prompts.Count; index++)
        {
            run.ThrowIfAborted();
            var prompt = prompts[index];
            var kind = LoginPrompts.Classify(prompt.Request, prompt.IsEchoed, shown);
            var key = LoginPrompts.KeyOf(prompt.Request, shown);
            if (kind == PromptKind.PasswordChange)
            {
                // このアプリからパスワードを変えさせない (確認の入力も、施設ごとの規則の案内も出せない)。何も送らずにやめる。
                throw new SftpAuthenticationException(
                    $"サーバーがパスワードの変更を求めています (質問「{Brief(prompt.Request)}」)。ssh や施設の案内に従ってパスワードを変更してから、接続し直してください。");
            }

            // 質問の文と種類は書く。答えそのもの・答えの長さは書かない。
            var about = $"認証: 質問 {index + 1}/{prompts.Count} (種類の見立て {kind}、入力の表示 {(prompt.IsEchoed ? "あり" : "伏せ字")}) 「{Brief(prompt.Request)}」"
                + (shown.Length > 0 ? $" 説明「{LoginPrompts.Sanitize(shown, 120)}」" : string.Empty);
            if (TryAnswerAutomatically(kind, prompt.IsEchoed, key, index, out var automatic, out var how, out var source))
            {
                _log.Debug($"{about} → 自動で答えます ({how})");
                prompt.Response = automatic;
                earlier.Add(new EarlierPrompt(Brief(prompt.Request), source));
                continue;
            }

            var rejectedBefore = PreviousAnswerOf(key, previousRounds);
            _log.Debug($"{about} → 利用者に尋ねます (その場にいる扱い {DiagnosticText.YesNo(_settings.Attended)}、尋ねる手段 {(_settings.InteractivePromptHandler is null ? "なし" : "あり")}"
                + (rejectedBefore != PreviousAnswer.None ? $"、前の答え {rejectedBefore}" : string.Empty) + ")");
            var asked = System.Diagnostics.Stopwatch.GetTimestamp();
            var answer = AskHuman(run, prompt.Request, prompt.IsEchoed, kind, key, shown, banner, index, prompts.Count, [.. earlier], rejectedBefore);
            prompt.Response = answer;
            NoteHumanAnswer(kind, prompt.IsEchoed, key, answer);
            earlier.Add(new EarlierPrompt(Brief(prompt.Request), EarlierAnswer.Typed));
            _log.Debug($"認証: 質問 {index + 1}/{prompts.Count} に、利用者が答えました ({DiagnosticText.Ms(System.Diagnostics.Stopwatch.GetElapsedTime(asked))})");
        }
    }

    /// <summary>
    /// この質問に前にも答えたか: 同じ方式の前の回で答えた質問をもう一度尋ねられた (<see cref="PreviousAnswer.AskedAgain"/>) か、
    /// 前の方式・前の接続で、利用者が入力した答えを返してログインできなかったか。
    /// </summary>
    private PreviousAnswer PreviousAnswerOf(string key, HashSet<string> previousRounds)
    {
        lock (_gate)
        {
            if (previousRounds.Contains(key))
            {
                return PreviousAnswer.AskedAgain;
            }

            if (_rejectedAnswerKeys.TryGetValue(key, out var how))
            {
                return how;
            }

            return Memory?.RejectionOf(key) ?? PreviousAnswer.None;
        }
    }

    /// <param name="how">自動で答えたときの、答えの出どころ (詳しいログ用。値そのものではない)。</param>
    /// <param name="source">自動で答えたときの、答えの出どころ (画面用)。</param>
    private bool TryAnswerAutomatically(PromptKind kind, bool isEchoed, string key, int index, out string answer, out string how, out EarlierAnswer source)
    {
        answer = string.Empty;
        how = string.Empty;
        source = EarlierAnswer.SavedPassword;
        lock (_gate)
        {
            var attempt = _attempt ??= new Attempt();
            var saved = _settings.Password;

            // 通常のログインパスワードの質問。まとまりの先頭の 1 問で、この方式の中でまだ送っていないときだけ。
            if (kind == PromptKind.LoginPassword && index == 0 && !attempt.SavedPasswordSent && CanUseSavedPassword())
            {
                attempt.SavedPasswordSent = true;
                attempt.SavedPasswordValueAccepted = true;
                attempt.AutoAnsweredKeys.Add(key);
                answer = saved!;
                how = "設定のパスワード";
                return true;
            }

            // 利用者が以前に答えた質問 (文面が完全に一致するもの)。同じ質問に、この方式の中で 2 回は答えない。
            // 種類の見立て (コードらしい、など) より、「この質問に、この値で答えて通った」という事実を優先する。
            if (!isEchoed && Memory is { } memory && memory.TryGet(key, out var typed) && !attempt.RememberedKeysUsed.Contains(key))
            {
                if (typed is null)
                {
                    if (attempt.SavedPasswordSent || !CanUseSavedPassword())
                    {
                        return false;
                    }

                    attempt.SavedPasswordSent = true;
                    attempt.SavedPasswordValueAccepted = true;
                    attempt.RememberedKeysUsed.Add(key);
                    attempt.AutoAnsweredKeys.Add(key);
                    answer = saved!;
                    how = "前にこの質問で通った、設定のパスワード";
                    return true;
                }

                attempt.RememberedKeysUsed.Add(key);
                attempt.AutoAnsweredKeys.Add(key);
                attempt.TypedAnswerUsed = true;
                answer = typed;
                how = "この監視の間だけ覚えていた、利用者の答え";
                source = EarlierAnswer.Remembered;
                return true;
            }

            return false;
        }
    }

    private string AskHuman(
        InteractiveRun run,
        string request,
        bool isEchoed,
        PromptKind kind,
        string key,
        string instruction,
        string? banner,
        int index,
        int count,
        IReadOnlyList<EarlierPrompt> earlier,
        PreviousAnswer previousAnswer)
    {
        var question = Brief(request);
        run.Question = question;
        var handler = _settings.InteractivePromptHandler;
        if (handler is null || !_settings.Attended)
        {
            // 人に尋ねられない。この質問が設定のパスワードを尋ねていて、その値が既に拒否されているのなら、
            // 「質問に答えられない」ではなく、原因 (パスワードが通らなかった) を伝えて止める。
            bool failed, withheld;
            lock (_gate)
            {
                var asksForSavedPassword = !isEchoed && (kind is PromptKind.LoginPassword or PromptKind.PasswordLike
                    || (Memory is { } memory && memory.TryGet(key, out var typed) && typed is null));
                failed = asksForSavedPassword && _savedPasswordFailed;
                withheld = asksForSavedPassword && _savedPasswordWithheld;
            }

            if (failed || withheld)
            {
                // パスワードだけが拒否されたと分かっているときだけ、パスワードが通らなかったと言う。覚えていた答えと一緒に
                // 拒否されたのなら、どちらが違っていたのかは分からないと伝える (r4-out.md A4)。
                throw new SftpAuthenticationException(SavedPasswordFailureMessage());
            }
        }

        if (handler is null)
        {
            throw new SftpInteractionRequiredException(
                $"認証の入力が必要です。サーバーの質問「{question}」に答える手段がありません。",
                InteractionRequiredReason.Unattended,
                question);
        }

        if (!_settings.Attended)
        {
            throw new SftpInteractionRequiredException(
                $"認証の入力が必要です。サーバーの質問「{question}」には、自動では答えられません。",
                InteractionRequiredReason.Unattended,
                question);
        }

        // 「設定のパスワードでは、通りませんでした」と添えるのは、原因がパスワードだと分かっているときだけ: この接続で、ほかの答えなしで拒否された、
        // または前の接続で拒否されたので送らなかった。入力した答えと一緒に拒否されたときは、どちらが違っていたのか分からないので添えない
        // (送り直さない判断は、_savedPasswordFailed で続ける)。前の接続で覚えていた答えと一緒に拒否されて送らなかったときも、
        // 断定はせず、送り直していないことと、どちらが違っていたのか分からないことだけを添える (r4-out.md A4)。
        // 送り直していないことを添えるのは、送り直していれば設定のパスワードで答えたはずの質問 (まとまりの先頭の通常のパスワードの質問、
        // または設定のパスワードで答えると覚えた質問) だけ。一緒に拒否された別の質問 (覚えていた答えは忘れた) には添えない。
        bool savedFailed, savedNotResent;
        lock (_gate)
        {
            savedFailed = _savedPasswordRejectedAlone || (_savedPasswordWithheld && _savedPasswordWithheldAlone);
            savedNotResent = !savedFailed && (_savedPasswordRejectedWithRemembered || _savedPasswordWithheld) && !isEchoed
                && ((kind == PromptKind.LoginPassword && index == 0) || (Memory is { } memory && memory.TryGet(key, out var typed) && typed is null));
        }

        var asksForPassword = kind is PromptKind.LoginPassword or PromptKind.PasswordLike;

        var prompt = new InteractivePrompt(instruction, request, isEchoed)
        {
            Banner = banner,
            CancellationToken = run.PromptToken,
            Index = index + 1,
            Count = count,
            Kind = kind switch
            {
                PromptKind.LoginPassword or PromptKind.PasswordLike => InteractivePromptKind.Password,
                PromptKind.OneTimeCode => InteractivePromptKind.OneTimeCode,
                _ => InteractivePromptKind.Other,
            },
            SavedPasswordWasRejected = savedFailed && asksForPassword,
            SavedPasswordNotResentAfterCombinedFailure = savedNotResent,
            PreviousAnswer = previousAnswer,
            Earlier = earlier,
        };

        // 答えの期限は、質問のまとまりごとに 1 つ (まとまりの最初の質問を渡すときに数え始める)。
        // 2 問目以降には、残りの時間を渡す (全時間を渡し直すと、画面の残り時間が戻って見える)。
        run.BeginHumanWait();
        var remaining = run.HumanRemaining;
        prompt = prompt with { Timeout = remaining, DeadlineUtc = DateTimeOffset.UtcNow + remaining };
        Interlocked.Increment(ref _humanPrompts);
        Volatile.Write(ref _lastHumanQuestion, question);
        string? answer;
        try
        {
            answer = handler(prompt);
        }
        catch (SftpWatcherException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            run.ThrowIfAborted();
            throw new SftpInteractionRequiredException(
                $"認証の入力が必要です。質問「{question}」への入力を受け取れませんでした ({ex.GetType().Name})。",
                InteractionRequiredReason.Cancelled,
                question,
                ex);
        }

        run.ThrowIfAborted();
        if (answer is null)
        {
            // 空の回答を送ると、認証の失敗が 1 回増える。何も送らずにやめる。
            throw new SftpInteractionRequiredException(
                $"認証の入力が必要です。質問「{question}」への入力が取り消されました。",
                InteractionRequiredReason.Cancelled,
                question);
        }

        return answer;
    }

    private void NoteHumanAnswer(PromptKind kind, bool isEchoed, string key, string answer)
    {
        lock (_gate)
        {
            var attempt = _attempt ??= new Attempt();
            attempt.HumanAnswered = true;
            attempt.HumanAnsweredKeys.Add(key);
            var saved = _settings.Password;
            var sameAsSaved = !string.IsNullOrEmpty(saved) && string.Equals(answer, saved, StringComparison.Ordinal);
            if (isEchoed || answer.Length == 0)
            {
                attempt.HumanAnsweredUnremembered = true;
                return;
            }

            if (sameAsSaved)
            {
                // 利用者が、入力の見えない質問に、設定のパスワードと同じ値で答えた。この認証が通れば、この質問は
                // (文面や説明がどうであれ、コードらしく見えても) パスワードを尋ねていたことになる。見立てより事実を優先して覚える。
                attempt.ToRemember.Add((key, null));
                attempt.SavedPasswordValueAccepted = true;
                return;
            }

            if (kind is PromptKind.LoginPassword or PromptKind.PasswordLike)
            {
                // パスワード欄を空にしたまま質問画面で打った、または設定の値が通らず打ち直した。監視の間だけ覚える。
                attempt.ToRemember.Add((key, answer));
                attempt.TypedPasswordLearned = true;
                return;
            }

            attempt.HumanAnsweredUnremembered = true;
        }
    }

    /// <summary>
    /// メッセージに入れるために、質問文を無害な 1 行の短い文にする (サーバーが決める文面なので、制御文字を除き、長さを抑える)。
    /// 前置きの案内が付いているときは、質問の本体 (最後の行) だけにする。
    /// </summary>
    internal static string Brief(string? request) => LoginPrompts.Sanitize(LoginPrompts.Split(request).Question);

    /// <summary>方式 1 回ぶんの間に出した答えの記録。</summary>
    private sealed class Attempt
    {
        public bool IsPasswordMethod { get; init; }

        /// <summary>設定のパスワードを、この方式で送った。</summary>
        public bool SavedPasswordSent { get; set; }

        /// <summary>設定のパスワードと同じ値が、この方式の答えに含まれている (自動でも、利用者が打ったのでも)。</summary>
        public bool SavedPasswordValueAccepted { get; set; }

        public bool HumanAnswered { get; set; }

        public bool HumanAnsweredUnremembered { get; set; }

        public bool TypedAnswerUsed { get; set; }

        public bool TypedPasswordLearned { get; set; }

        public HashSet<string> RememberedKeysUsed { get; } = new(StringComparer.Ordinal);

        /// <summary>利用者がこの方式の中で答えた質問の鍵 (同じ質問をもう一度尋ねられたら、前の答えは通らなかったとみる)。</summary>
        public HashSet<string> HumanAnsweredKeys { get; } = new(StringComparer.Ordinal);

        /// <summary>この方式の中で、自動で答えた質問の鍵 (通ったら、その質問の「通らなかった」の印も消す)。</summary>
        public HashSet<string> AutoAnsweredKeys { get; } = new(StringComparer.Ordinal);

        public List<(string Key, string? Typed)> ToRemember { get; } = [];
    }

    /// <summary>keyboard-interactive 1 回ぶんの待ちの見張り。</summary>
    internal sealed class InteractiveRun : IDisposable
    {
        private const int None = 0;
        private const int Stopped = 1;
        private const int ServerSilent = 2;
        private const int HumanTimedOut = 3;

        private readonly IAuthenticationSession _session;
        private readonly CancellationToken _stop;
        private readonly CancellationTokenSource _promptSource;
        private readonly Timer _serverTimer;
        private readonly Timer _humanTimer;
        private readonly TimeSpan _serverWait;
        private readonly TimeSpan _humanWait;
        private readonly CancellationTokenRegistration _stopRegistration;
        private int _abort;
        private int _waitingForHuman;
        private int _humanArmed;
        private readonly TimeSpan _approvalLikeWait;
        private long _humanStartedAt;
        private long _noticeAt;
        private string? _notice;
        private int _waitedLongAfterNotice;
        private int _disposed;

        public InteractiveRun(IAuthenticationSession session, CancellationToken stop, TimeSpan serverWait, TimeSpan humanWait, TimeSpan approvalLikeWait = default)
        {
            _approvalLikeWait = approvalLikeWait == default ? TimeSpan.FromSeconds(3) : approvalLikeWait;
            _session = session;
            _stop = stop;
            _serverWait = serverWait;
            _humanWait = humanWait;
            _promptSource = CancellationTokenSource.CreateLinkedTokenSource(stop);
            PromptToken = _promptSource.Token;

            // 最初の質問 (または結果) が届くまで、サーバーの応答を待つ。
            _serverTimer = new Timer(_ => Abort(ServerSilent), null, serverWait, System.Threading.Timeout.InfiniteTimeSpan);
            _humanTimer = new Timer(_ => Abort(HumanTimedOut), null, System.Threading.Timeout.InfiniteTimeSpan, System.Threading.Timeout.InfiniteTimeSpan);
            _stopRegistration = stop.Register(() => Abort(Stopped));
        }

        /// <summary>質問画面を閉じる合図。</summary>
        public CancellationToken PromptToken { get; }

        /// <summary>いま利用者に尋ねている (または最後に尋ねた) 質問文。</summary>
        public string? Question { get; set; }

        public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

        public bool WaitingForHuman => Volatile.Read(ref _waitingForHuman) != 0;

        /// <summary>質問 0 件の案内の後、長く待たされてからサーバーの次の応答が来た (人の操作を待っていたと思われる)。</summary>
        public bool WaitedLongAfterNotice => Volatile.Read(ref _waitedLongAfterNotice) != 0;

        /// <summary>答えの期限までの残り時間 (まだ数え始めていなければ、全時間)。</summary>
        public TimeSpan HumanRemaining
        {
            get
            {
                var startedAt = Interlocked.Read(ref _humanStartedAt);
                if (startedAt == 0)
                {
                    return _humanWait;
                }

                var remaining = _humanWait - System.Diagnostics.Stopwatch.GetElapsedTime(startedAt);
                return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
            }
        }

        /// <summary>サーバーの質問が届いた。サーバーの応答待ちの見張りを止める。</summary>
        public void PromptArrived()
        {
            Change(_serverTimer, System.Threading.Timeout.InfiniteTimeSpan);
            Volatile.Write(ref _humanArmed, 0);
            Interlocked.Exchange(ref _humanStartedAt, 0);
            ServerResponded();
        }

        /// <summary>質問 0 件の案内を受け取った。この後、サーバーの次の応答までの時間を測る。</summary>
        public void NoticeShown(string text)
        {
            Volatile.Write(ref _notice, text);
            Interlocked.Exchange(ref _noticeAt, System.Diagnostics.Stopwatch.GetTimestamp());
        }

        /// <summary>サーバーの次の応答 (質問、または認証の結果) が届いた。案内の後に長く待たされていたかを記録する。</summary>
        public void ServerResponded()
        {
            var noticeAt = Interlocked.Exchange(ref _noticeAt, 0);
            if (noticeAt != 0 && System.Diagnostics.Stopwatch.GetElapsedTime(noticeAt) >= _approvalLikeWait)
            {
                Volatile.Write(ref _waitedLongAfterNotice, 1);
            }
        }

        /// <summary>人に尋ね始める。質問 1 まとまりにつき 1 回だけ、答えの期限を数え始める。</summary>
        public void BeginHumanWait()
        {
            Volatile.Write(ref _waitingForHuman, 1);
            if (Interlocked.Exchange(ref _humanArmed, 1) == 0)
            {
                Interlocked.Exchange(ref _humanStartedAt, System.Diagnostics.Stopwatch.GetTimestamp());
                Change(_humanTimer, _humanWait);
            }
        }

        /// <summary>回答が決まった (または諦めた)。この後は、回答を送った後のサーバーの応答を待つ。</summary>
        public void AnswerReady()
        {
            Change(_humanTimer, System.Threading.Timeout.InfiniteTimeSpan);
            Volatile.Write(ref _waitingForHuman, 0);
            Change(_serverTimer, _serverWait);
        }

        public void ThrowIfAborted()
        {
            if (AbortException() is { } ex)
            {
                throw ex;
            }
        }

        /// <summary>見張りが対話を打ち切っていれば、その理由に応じた例外。打ち切っていなければ null。</summary>
        public Exception? AbortException()
        {
            if (_stop.IsCancellationRequested)
            {
                return new OperationCanceledException("停止の指示で認証を打ち切りました。", _stop);
            }

            return Volatile.Read(ref _abort) switch
            {
                Stopped => new OperationCanceledException("停止の指示で認証を打ち切りました。", _stop),

                // 質問が届く前、または回答を送った後に、サーバーが黙った。認証の失敗ではなく通信の問題なので、再接続の対象にする。
                // 質問 0 件の案内 (「スマートフォンで承認してください」など) の後で、サーバーが黙ったまま時間が過ぎた。
                // 回線の問題よりも、人の操作を待っていた見込みが高い。再接続を繰り返すと、そのたびに承認の通知が飛ぶので、
                // 通信の問題としては扱わず、人の入力待ちにする。
                ServerSilent when Interlocked.Read(ref _noticeAt) != 0 => new SftpInteractionRequiredException(
                    $"認証の入力が必要です。サーバーの案内「{Volatile.Read(ref _notice)}」の後、{_serverWait.TotalSeconds:F0} 秒待ちましたが、認証が進みませんでした。"
                        + "スマートフォンでの承認などの操作が要ると思われます。操作できるときに再開してください。",
                    InteractionRequiredReason.ApprovalTimedOut,
                    Volatile.Read(ref _notice)),
                ServerSilent => new SshOperationTimeoutException(
                    $"認証の途中で、サーバーの応答が {_serverWait.TotalSeconds:F0} 秒ありませんでした (回線の不調か、スマートフォンでの承認などをサーバーが待っている可能性があります)。"),
                HumanTimedOut => new SftpInteractionRequiredException(
                    $"認証の入力が必要です。質問{(Question is null ? string.Empty : $"「{Question}」")}への入力を {_humanWait.TotalSeconds:F0} 秒待ちましたが、ありませんでした。",
                    InteractionRequiredReason.TimedOut,
                    Question),
                _ => null,
            };
        }

        private void Abort(int reason)
        {
            if (IsDisposed || Interlocked.CompareExchange(ref _abort, reason, None) != None)
            {
                return;
            }

            try
            {
                // 開いている質問画面を閉じさせる。
                _promptSource.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            // SSH.NET の待ちは取り消しの合図を見ない。接続を閉じて起こす。
            DisconnectInBackground(_session);
        }

        private void Change(Timer timer, TimeSpan due)
        {
            try
            {
                timer.Change(due, System.Threading.Timeout.InfiniteTimeSpan);
            }
            catch (ObjectDisposedException)
            {
                // 対話が終わった後に、遅れて呼ばれた。
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            _stopRegistration.Dispose();
            _serverTimer.Dispose();
            _humanTimer.Dispose();
            try
            {
                // 質問画面が残っていれば閉じさせる (対話は終わった)。
                _promptSource.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            _promptSource.Dispose();
        }
    }
}
