using SftpWatcher.Core;

namespace SftpWatcher.WinForms;

/// <summary>サーバーの質問 1 問ぶんを、画面に出すための材料。</summary>
/// <param name="Prompt">サーバーの質問 (Core から渡されたもの)。</param>
/// <param name="Identity">どの接続先の質問か (user@host:port)。</param>
/// <param name="DeadlineTick">答えの期限 (<see cref="Environment.TickCount64"/> の値)。期限が無ければ 0。</param>
/// <param name="Earlier">
/// 同じ回 (サーバーが 1 度に送ってきた質問のまとまり) の中で、先に済んだ質問と、どう答えたか (答えは含まない)。
/// Core (<see cref="InteractivePrompt.Earlier"/>) が回ごとに作るので、前の回・前の接続のものは入らない。
/// </param>
public sealed record LoginQuestion(InteractivePrompt Prompt, string Identity, long DeadlineTick, IReadOnlyList<EarlierPrompt> Earlier);

/// <summary>サーバーが、ログインの途中で出した案内 (答えの要らないもの)。</summary>
/// <param name="Text">案内の文 (無害な文字だけにしたもの)。</param>
/// <param name="IsBanner">ログイン前のバナー (利用の注意など) か。false なら、質問に添えない説明 (「スマートフォンで承認してください」など)。</param>
/// <param name="ReceivedUtc">届いた時刻。</param>
public sealed record ServerNotice(string Text, bool IsBanner, DateTime ReceivedUtc);

/// <summary>質問の画面が、どう終わったか。</summary>
public enum LoginPromptOutcome
{
    /// <summary>利用者が答えた。</summary>
    Answered,

    /// <summary>利用者が取り消した。</summary>
    Cancelled,

    /// <summary>残り時間が無くなった。</summary>
    TimedOut,

    /// <summary>サーバーや監視の側が、質問を取り下げた (切断・停止)。</summary>
    Withdrawn,
}

/// <summary>
/// サーバーの質問 (ワンタイムコードなど) を利用者に尋ね、サーバーの案内を受け取る窓口。小窓と設定画面が、同じ 1 つを使う。
/// </summary>
/// <remarks>
/// <para>
/// Core は、通信のスレッドから <see cref="Ask"/> と <see cref="Notice"/> を呼ぶ。<see cref="Ask"/> は、画面のスレッドに質問の画面を
/// 出してもらい、閉じるまで (または、Core が質問を取り下げるまで) 通信のスレッドで待つ。画面のスレッドを止めて待つ呼び方 (Invoke) は
/// 使わない: 画面のスレッドが監視の停止を待っているときに、互いに待ち合って固まるため。
/// </para>
/// <para>
/// 質問の画面は、同時に 1 つだけ出す (2 つの接続が同時に尋ねてきても、順番に)。答えは、どこにも残さない (ログにも出さない)。
/// </para>
/// </remarks>
public sealed class LoginPrompter
{
    private readonly SynchronizationContext? _ui;
    private readonly IWatcherLog _log;
    private readonly SemaphoreSlim _one = new(1, 1);
    private readonly object _gate = new();

    private long _groupStartedTick;
    private string? _groupIdentity;
    private string? _lastBannerLogged;
    private ServerNotice? _lastNotice;
    private int _asked;
    private int _open;

    /// <param name="ui">画面のスレッドへ処理を回す先 (画面のスレッドで作ったときの <see cref="SynchronizationContext.Current"/>)。</param>
    /// <param name="log">ログ (質問文と結果だけを残す。答えは残さない)。</param>
    public LoginPrompter(SynchronizationContext? ui, IWatcherLog log)
    {
        _ui = ui;
        _log = log;
    }

    /// <summary>
    /// 質問の画面を出して、答えを返す (画面のスレッドで呼ばれる)。取り消し・時間切れなら null。
    /// 既定は <see cref="AuthenticationPromptDialog"/>。試験では、画面を出さないものに差し替える。
    /// </summary>
    public Func<LoginQuestion, string?>? ShowQuestion { get; set; }

    /// <summary>質問の画面の持ち主にする窓 (いちばん手前の、操作できる窓)。画面のスレッドで呼ばれる。</summary>
    public Func<Form?>? Owner { get; set; }

    /// <summary>これまでに利用者に尋ねた質問の数。</summary>
    public int Asked => Volatile.Read(ref _asked);

    /// <summary>いま、質問の画面を出している (または、出す順番を待っている) か。</summary>
    public bool IsAsking => Volatile.Read(ref _open) > 0;

    /// <summary>最後に届いた、サーバーの案内 (無ければ null)。</summary>
    public ServerNotice? LastNotice
    {
        get
        {
            lock (_gate)
            {
                return _lastNotice;
            }
        }
    }

    /// <summary>覚えている案内を消す (接続先を変えたとき、新しく接続を始めるとき)。</summary>
    public void ClearNotice()
    {
        lock (_gate)
        {
            _lastNotice = null;
        }
    }

    /// <summary>
    /// サーバーの質問を利用者に尋ねる。通信のスレッドから呼ばれる (<see cref="ConnectionSettings.InteractivePromptHandler"/>)。
    /// </summary>
    /// <returns>答え。取り消し・時間切れ・取り下げなら null (Core は、何も送らずに接続をやめる)。</returns>
    public string? Ask(InteractivePrompt prompt, string identity)
    {
        var token = prompt.CancellationToken;
        Interlocked.Increment(ref _open);
        try
        {
            // 同時に 2 つは出さない。待っている間に取り下げられたら、出さずに終わる。
            try
            {
                _one.Wait(token);
            }
            catch (OperationCanceledException)
            {
                return null;
            }

            var completion = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);

            // 次の質問を出してよくなるのは、画面の側が片付いてから (取り下げられた質問の画面が、まだ閉じている途中のことがある)。
            _ = completion.Task.ContinueWith(_ => _one.Release(), TaskScheduler.Default);

            var question = Describe(prompt, identity);
            var brief = ServerText.OneLine(prompt.Request, 80);
            _log.Info($"サーバー ({identity}) の質問に答える画面を出します: 「{brief}」{(prompt.Count > 1 ? $" ({prompt.Index} / {prompt.Count})" : string.Empty)}");
            Interlocked.Increment(ref _asked);

            var abandoned = 0;
            var outcome = LoginPromptOutcome.Withdrawn;
            var shownAt = 0L;
            void Show(object? state)
            {
                string? answer = null;
                try
                {
                    if (Volatile.Read(ref abandoned) == 0 && !token.IsCancellationRequested)
                    {
                        shownAt = Environment.TickCount64;
                        _log.Debug($"質問の画面を出しました: 「{brief}」 (文字を見せる欄: {(prompt.IsEchoed ? "はい" : "いいえ")}、種類 {prompt.Kind}、先に答えた質問 {question.Earlier.Count} 件)");
                        if (ShowQuestion is { } replaced)
                        {
                            answer = replaced(question);
                            outcome = answer is null ? LoginPromptOutcome.Cancelled : LoginPromptOutcome.Answered;
                        }
                        else
                        {
                            (answer, outcome) = ShowDialog(question);
                        }

                        DiagnosticSecrets.Register(answer); // 詳しいログとログの写しで、万一紛れても伏せる
                    }
                }
                catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException)
                {
                    // 画面を閉じている最中。答えは無いものとして扱う。
                    answer = null;
                    outcome = LoginPromptOutcome.Withdrawn;
                }
                finally
                {
                    completion.TrySetResult(answer);
                }
            }

            if (_ui is not null && ReferenceEquals(SynchronizationContext.Current, _ui))
            {
                // 画面のスレッドから呼ばれた (Core はそうしないが、念のため)。投稿して待つと、自分で自分を待って固まるので、その場で出す。
                Show(null);
            }
            else if (_ui is not null)
            {
                _ui.Post(Show, null);
            }
            else if (ShowQuestion is not null)
            {
                // 画面のスレッドが無い (試験)。差し替えた答えを、その場で使う。
                Show(null);
            }
            else
            {
                completion.TrySetResult(null);
            }

            string? result;
            try
            {
                completion.Task.Wait(token);
                result = completion.Task.Result;
            }
            catch (OperationCanceledException)
            {
                // Core が質問を取り下げた (時間切れ・停止・切断)。画面は、同じ合図で自分で閉じる。
                Volatile.Write(ref abandoned, 1);
                result = null;
            }


            // どう閉じたか (送信 / 取り消し / 時間切れ / 取り下げ)。答えは書かない (答えの長さも書かない)。
            if (result is null && outcome == LoginPromptOutcome.Answered)
            {
                outcome = LoginPromptOutcome.Withdrawn;
            }

            var closed = outcome switch
            {
                LoginPromptOutcome.Answered => "送信",
                LoginPromptOutcome.Cancelled => "取り消し",
                LoginPromptOutcome.TimedOut => "時間切れ",
                _ => "取り下げ (接続が切れた・監視を止めた・期限が過ぎた)",
            };
            var open = shownAt == 0 ? "画面を出す前" : $"{(Environment.TickCount64 - shownAt) / 1000.0:F1} 秒";
            _log.Info(result is not null
                ? $"質問「{brief}」に、入力がありました (質問の画面を閉じました: {closed}、{open})。"
                : $"質問「{brief}」への入力は、ありませんでした (質問の画面を閉じました: {closed}、{open})。");
            return result;
        }
        finally
        {
            Interlocked.Decrement(ref _open);
        }
    }

    /// <summary>
    /// サーバーの案内を受け取る。通信のスレッドから呼ばれる (<see cref="ConnectionSettings.AuthenticationNoticeHandler"/>)。
    /// 待たずにすぐ戻る (閉じる操作を待つと、その間にサーバーが時間切れにする)。
    /// </summary>
    public void Notice(AuthenticationNotice notice, string identity)
    {
        var text = ServerText.Clean(notice.Text, maxLength: 1200, maxLines: 30);
        if (text.Length == 0)
        {
            return;
        }

        bool log;
        lock (_gate)
        {
            _lastNotice = new ServerNotice(text, notice.IsBanner, DateTime.UtcNow);

            // バナーは接続のたびに届く。同じ文面を、再接続のたびにログへ積まない。
            log = !notice.IsBanner || !string.Equals(_lastBannerLogged, text, StringComparison.Ordinal);
            if (notice.IsBanner)
            {
                _lastBannerLogged = text;
            }
        }

        if (log)
        {
            _log.Info($"サーバー ({identity}) からの{(notice.IsBanner ? "案内 (ログイン前の表示)" : "案内")}: {ServerText.OneLine(text, 600)}");
        }
    }

    /// <summary>試験用: 経過を測る時計 (<see cref="Environment.TickCount64"/> と同じ単位)。</summary>
    internal Func<long> Ticks { get; set; } = () => Environment.TickCount64;

    /// <summary>試験用: いまの時刻 (協定世界時)。</summary>
    internal Func<DateTimeOffset> UtcNow { get; set; } = () => DateTimeOffset.UtcNow;

    /// <summary>質問 1 問ぶんの、画面に出す材料を作る (答えの期限と、同じ回で先に済んだ質問)。</summary>
    internal LoginQuestion Describe(InteractivePrompt prompt, string identity)
    {
        lock (_gate)
        {
            var now = Ticks();
            if (prompt.Index <= 1 || !string.Equals(_groupIdentity, identity, StringComparison.Ordinal))
            {
                _groupStartedTick = now;
                _groupIdentity = identity;
            }

            long deadline;
            if (prompt.DeadlineUtc is { } until)
            {
                // Core の期限 (質問のまとまり全体で 1 つ)。2 問目でも 90 秒に戻らない。画面の時計に直して持つ
                // (過ぎていれば、いまを期限にする。0 は「期限なし」の意味なので使わない)。
                var left = (long)Math.Max(0, (until - UtcNow()).TotalMilliseconds);
                deadline = Math.Max(1, now + left);
            }
            else
            {
                // 期限の時刻が来ない呼び出し (試験など)。従来どおり、まとまりの 1 問目を出したときから数える。
                deadline = prompt.Timeout > TimeSpan.Zero ? _groupStartedTick + (long)prompt.Timeout.TotalMilliseconds : 0;
            }

            // 先に済んだ質問は、Core が回ごとに知らせるものだけを使う (この窓口で覚えて持ち越すと、1 問目を自動で答えた回に、
            // 前の接続で画面に答えた質問が「1 問目」として残ってしまう)。
            return new LoginQuestion(prompt, identity, deadline, prompt.Earlier);
        }
    }

    private (string? Answer, LoginPromptOutcome Outcome) ShowDialog(LoginQuestion question)
    {
        var owner = Owner?.Invoke();
        if (owner is { IsDisposed: true })
        {
            owner = null;
        }

        using var dialog = new AuthenticationPromptDialog(question);
        if (owner is null || !owner.Visible || owner.WindowState == FormWindowState.Minimized)
        {
            // 持ち主の窓が見えていない (最小化している)。質問の画面だけを、画面の中央に出す。
            dialog.StartPosition = FormStartPosition.CenterScreen;
            dialog.ShowInTaskbar = true;
            dialog.ShowDialog();
        }
        else
        {
            dialog.ShowDialog(owner);
        }

        return (dialog.Answer, dialog.Outcome);
    }
}
