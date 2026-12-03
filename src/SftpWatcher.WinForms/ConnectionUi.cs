using SftpWatcher.Core;
using SftpWatcher.Core.Sftp;

namespace SftpWatcher.WinForms;

/// <summary>
/// 接続の前に利用者とやり取りする処理 (ホスト鍵の照合、秘密鍵のパスフレーズ、接続テストとその結果表示)。
/// サーバーからの質問 (ワンタイムコードなど) は <see cref="LoginPrompter"/> が受け持つ。
/// 小窓と設定画面の両方が同じ手順を使うので、画面から分けて 1 か所に置く。設定の保存はしない
/// (照合した鍵をどこへ登録するかは、呼び出し側が決める: 設定画面なら編集中の写しへ、小窓なら確定済みの設定へ)。
/// </summary>
internal sealed class ConnectionUi
{
    private readonly ISftpSessionFactory _factory;
    private readonly IWatcherLog _log;
    private readonly CancellationToken _lifetime;

    public ConnectionUi(ISftpSessionFactory factory, IWatcherLog log, CancellationToken lifetime)
    {
        _factory = factory;
        _log = log;
        _lifetime = lifetime;
    }

    /// <summary>
    /// 秘密鍵がパスフレーズで保護されていれば、ここで尋ねる (保存はせず、起動している間だけ覚えておく)。
    /// </summary>
    /// <returns>鍵を使える状態になったら true。利用者がやめた・鍵を読めないなら false。</returns>
    public static bool EnsurePassphrase(IWin32Window owner, string? keyPath, ref string passphrase)
    {
        if (string.IsNullOrWhiteSpace(keyPath))
        {
            return true;
        }

        while (true)
        {
            var check = PrivateKeyCheck.Check(keyPath.Trim(), passphrase, out var keyProblem);
            if (check == PrivateKeyCheck.Result.Ok)
            {
                return true;
            }

            if (check == PrivateKeyCheck.Result.Unreadable)
            {
                MessageBox.Show(owner, keyProblem + "\r\n\r\n設定の「接続と認証」で、秘密鍵のファイルを確認してください。", "入力を確認してください", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return false;
            }

            var entered = InputDialog.Ask(
                owner,
                "秘密鍵のパスフレーズ",
                passphrase.Length == 0 ? "秘密鍵のパスフレーズを入力してください (保存されません)。" : "パスフレーズが違うようです。もう一度入力してください。",
                secret: true);
            if (entered is null)
            {
                return false;
            }

            passphrase = entered;
        }
    }

    /// <summary>
    /// このサーバーのホスト鍵がまだ登録されていなければ、提示された鍵を利用者に見せて確認を求める。
    /// </summary>
    /// <remarks>
    /// 確認のための接続は、ホスト鍵を受け取った時点でこちらから打ち切る。
    /// つまり、鍵を確認していないサーバーにパスワードを送ることはない。
    /// </remarks>
    /// <returns>
    /// Ok: 信頼済みの鍵がある状態になったか。Accepted: 今回、利用者が照合して受け入れた鍵 (登録は呼び出し側で行う。無ければ null)。
    /// </returns>
    public async Task<(bool Ok, HostKeyInfo? Accepted)> CheckHostKeyAsync(IWin32Window owner, ConnectionSettings connection)
    {
        if (connection.TrustedHostKeyFingerprints.Count > 0)
        {
            return (true, null);
        }

        var session = _factory.Create(connection with { UnknownHostKeyHandler = null });
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_lifetime);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            await session.ConnectAsync(timeout.Token);

            // ここへは来ないはず (未登録の鍵は必ず拒否される)。念のため、登録なしでは先へ進めない。
            MessageBox.Show(owner, "ホスト鍵を確認できませんでした。", "SftpWatcher", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return (false, null);
        }
        catch (SftpHostKeyException ex) when (!ex.IsMismatch)
        {
            var key = ex.Presented;
            _log.Info($"ホスト鍵の確認の画面を出します: {key.Host}:{key.Port} {key.Algorithm} {key.DisplaySha256} (まだ登録されていない鍵)");
            if (!ConfirmHostKey(owner, key))
            {
                _log.Info($"ホスト鍵の確認の画面で、[接続しない] が選ばれました (または閉じました): {key.Host}:{key.Port} {key.DisplaySha256}");
                return (false, null);
            }

            _log.Info($"ホスト鍵を照合して受け入れました: {key.Host}:{key.Port} {key.Algorithm} {key.DisplaySha256}");
            return (true, key);
        }
        catch (SftpHostKeyException ex)
        {
            _log.Warn($"ホスト鍵を確認できないので、接続しません: {ex.Message}");
            MessageBox.Show(owner, ex.Message, "ホスト鍵を確認できません", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return (false, null);
        }
        catch (SftpConfigurationException ex)
        {
            _log.Warn($"秘密鍵の指定に問題があるので、接続しません: {ex.Message}");
            MessageBox.Show(owner, ex.Message + "\r\n\r\n設定の「接続と認証」で、秘密鍵の指定を確認してください。", "設定を確認してください", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return (false, null);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
            // 画面を閉じようとしている。何も表示せずに終わる。
            _log.Debug("ホスト鍵の確認のための接続を打ち切りました (画面を閉じようとしています)。");
            return (false, null);
        }
        catch (Exception ex) when (ex is SftpWatcherException or OperationCanceledException or System.Net.Sockets.SocketException)
        {
            _log.Warn($"ホスト鍵の確認のために {connection.Host}:{connection.Port} へ接続できませんでした: {ex.Message}");
            MessageBox.Show(
                owner,
                $"サーバー {connection.Host}:{connection.Port} へ接続できません。\r\n\r\n{ex.Message}\r\n\r\nVPN または施設の LAN につながっているか確認してください。",
                "接続できません",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
            return (false, null);
        }
        finally
        {
            await session.DisposeAsync();
        }
    }

    internal static bool ConfirmHostKey(IWin32Window owner, HostKeyInfo key)
    {
        var accept = new TaskDialogButton("一致したので登録して接続する");
        var cancel = new TaskDialogButton("接続しない");
        var page = new TaskDialogPage
        {
            Caption = "SftpWatcher",
            Heading = "このサーバーのホスト鍵は、まだ登録されていません",
            Text = $"サーバー: {key.Host}:{key.Port}\r\n鍵の種類: {key.Algorithm} ({key.KeyLength} bit)\r\n\r\nフィンガープリント:\r\n{key.DisplaySha256}\r\n\r\n"
                   + "施設が案内している正規のフィンガープリントと、1 文字ずつ見比べて一致することを確認してください。\r\n"
                   + "一致しない場合や、正規の値が分からない場合は、接続しないでください (偽のサーバーにパスワードを渡してしまう恐れがあります)。",
            Icon = TaskDialogIcon.ShieldWarningYellowBar,
            Buttons = { accept, cancel },
            DefaultButton = cancel,
            Expander = new TaskDialogExpander($"MD5 形式: {key.FingerprintMd5}") { CollapsedButtonText = "MD5 形式で表示", ExpandedButtonText = "MD5 形式を隠す" },
        };

        return TaskDialog.ShowDialog(owner, page) == accept;
    }

    /// <summary>
    /// 接続テストの時間切れ。ふつうは 60 秒。質問に答える手段があるときは、Core がサーバーの応答を待つ時間
    /// (スマートフォンでの承認を、質問を出さずに待つサーバーがある) の分だけ延ばす。利用者が質問に答えている間は、数えない。
    /// </summary>
    internal static TimeSpan TestTimeout(ConnectionSettings connection) =>
        TimeSpan.FromSeconds(60) + (connection.InteractivePromptHandler is null ? TimeSpan.Zero : connection.InteractiveAnswerTimeout);

    /// <summary>接続テストを行い、結果を表示する。利用者に見せる失敗は、ここで表示まで済ませる。</summary>
    /// <param name="owner">結果の画面の持ち主。</param>
    /// <param name="options">試す内容 (質問に答える手段と、案内を受け取る先を含む)。</param>
    public async Task RunTestAsync(IWin32Window owner, WatchOptions options)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        _log.Info($"利用者の操作: [接続と保存先をテスト] ({options.Connection.Identity}、サーバー側のフォルダ {options.RemoteDirectory}、保存先 {options.LocalDirectory})");
        try
        {
            var outcome = await TestAsync(options);
            foreach (var step in outcome.Result.Steps)
            {
                _log.Write(step.Ok ? LogLevel.Info : LogLevel.Warning, $"接続テスト — {step.Name}: {step.Message}");
            }

            var (heading, _) = DescribeTest(options, outcome);
            _log.Info($"接続テストの結果: {heading} ({watch.Elapsed.TotalSeconds:F1} 秒。質問に答えた数 {outcome.QuestionsAnswered}、毎回の入力が要る {(outcome.NeedsInputEveryTime ? "はい" : "いいえ")})");
            ShowTest(owner, options, outcome);
            _log.Debug("接続テストの結果の画面を閉じました。");
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
            // 画面を閉じようとしている。
            _log.Debug("接続テストを打ち切りました (画面を閉じようとしています)。");
        }
        catch (OperationCanceledException)
        {
            _log.Warn($"接続テストが、時間内に終わりませんでした ({watch.Elapsed.TotalSeconds:F0} 秒)。");
            MessageBox.Show(owner, "時間内に終わりませんでした。ネットワークの状態を確認してください。", "接続テスト", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        catch (Exception ex) when (ex is SftpWatcherException)
        {
            _log.Warn($"接続テストを最後まで行えませんでした: {ex.Message}");
            MessageBox.Show(owner, ex.Message, "接続テスト", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    /// <summary>接続テストの結果を表示する。</summary>
    internal static void ShowTest(IWin32Window owner, WatchOptions options, TestOutcome outcome)
    {
        var (heading, text) = DescribeTest(options, outcome);
        TaskDialog.ShowDialog(owner, new TaskDialogPage
        {
            Caption = "接続と保存先のテスト",
            Heading = heading,
            Text = text,
            Icon = outcome.Result.Ok ? TaskDialogIcon.ShieldSuccessGreenBar : TaskDialogIcon.Warning,
            Buttons = { TaskDialogButton.OK },
            SizeToContent = true,
        });
    }

    /// <summary>接続テストの結果と、その間に起きたこと (質問に答えた回数、サーバーの案内)。</summary>
    /// <param name="Result">Core の接続テストの結果。</param>
    /// <param name="QuestionsAnswered">テストの間に、利用者が答えた質問の数。</param>
    /// <param name="NeedsInputEveryTime">答えた内容を、次の接続では使い回せないか (ワンタイムコードなど)。</param>
    /// <param name="Notices">テストの間に届いた、サーバーの案内 (ログイン前の表示は除く)。</param>
    internal sealed record TestOutcome(ConnectionTestResult Result, int QuestionsAnswered, bool NeedsInputEveryTime, IReadOnlyList<string> Notices);

    /// <summary>接続テストを行う (画面には何も出さない。質問の画面は、<paramref name="options"/> に入っている手段が出す)。</summary>
    internal async Task<TestOutcome> TestAsync(WatchOptions options)
    {
        var connection = options.Connection;
        var limit = TestTimeout(connection);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_lifetime);
        timeout.CancelAfter(limit);

        // 利用者が質問に答えている間は、時間切れを数えない (答えの期限は、Core が質問ごとに見張っている)。
        var answered = 0;
        var notices = new List<string>();
        var ask = connection.InteractivePromptHandler;
        var note = connection.AuthenticationNoticeHandler;
        connection = connection with
        {
            InteractivePromptHandler = ask is null ? null : prompt =>
            {
                Pause(timeout, Timeout.InfiniteTimeSpan);
                try
                {
                    var answer = ask(prompt);
                    if (answer is not null)
                    {
                        Interlocked.Increment(ref answered);
                    }

                    return answer;
                }
                finally
                {
                    Pause(timeout, limit);
                }
            },
            AuthenticationNoticeHandler = notice =>
            {
                if (!notice.IsBanner && ServerText.OneLine(notice.Text, 300) is { Length: > 0 } text)
                {
                    lock (notices)
                    {
                        notices.Add(text);
                    }
                }

                note?.Invoke(notice);
            },
        };

        // Core の接続テストは、作った接続を外へ返さない。「次の接続でも人の入力が要るか」を読むために、作られた接続を控えておく。
        var sessions = new RecordingFactory(_factory);
        var result = await ConnectionTester.RunAsync(options with { Connection = connection }, sessions, timeout.Token);
        string[] received;
        lock (notices)
        {
            received = [.. notices.Distinct()];
        }

        return new TestOutcome(result, Volatile.Read(ref answered), sessions.Created.Any(s => s.UsedInteractiveInput), received);

        static void Pause(CancellationTokenSource source, TimeSpan after)
        {
            try
            {
                source.CancelAfter(after);
            }
            catch (ObjectDisposedException)
            {
                // テストは既に終わっている (遅れて届いた質問)。
            }
        }
    }

    /// <summary>接続テストの結果を、利用者に見せる文にする (見出しと本文)。</summary>
    internal static (string Heading, string Text) DescribeTest(WatchOptions options, TestOutcome outcome)
    {
        var result = outcome.Result;
        var lines = result.Steps.Select(s => $"{(s.Ok ? "○" : "×")} {StepLabel(s.Name)}: {s.Message}").ToList();
        var login = result.Steps.FirstOrDefault(s => s.Name == "認証");
        if (login is { Ok: true })
        {
            // ログインできた。回線が切れたあと、人が居なくても再接続できるかを、一言で。
            lines.Add("再接続: " + LoginAdvice.Unattended(outcome.QuestionsAnswered, outcome.NeedsInputEveryTime));
        }
        else if (login is not null
            && LoginAdvice.ForFailure(login.Message, !string.IsNullOrEmpty(options.Connection.Password), !string.IsNullOrWhiteSpace(options.Connection.PrivateKeyPath)) is { } advice)
        {
            lines.Add(advice);
        }

        if (outcome.Notices.Count > 0)
        {
            lines.Add("サーバーからの案内: " + string.Join(" / ", outcome.Notices));
        }

        var text = string.Join("\r\n\r\n", lines);
        if (result.Steps.Any(s => s is { Name: "ホスト鍵", Ok: false }))
        {
            text += "\r\n\r\n登録済みのホスト鍵と違う鍵が提示されました。接続を中止しています。施設に確認してください。"
                    + "\r\n正規の鍵が変更されたと確認できた場合に限り、設定の「接続と認証」で登録済みの鍵を書き換えてください。";
        }

        // 見出しは 2 通り: 「つながりました。この設定で始められます」か、「つながりません: 理由」(つながったが、フォルダや保存先に
        // 問題があるときは、そのことを言う)。本文の最後に、直す所を書く。
        var failed = result.Steps.FirstOrDefault(s => !s.Ok);
        var (heading, fix) = failed?.Name switch
        {
            null => ("つながりました。この設定で始められます", string.Empty),
            "ホスト鍵" => ("つながりません: サーバーの身元 (ホスト鍵) を確かめられません", "直す所: 施設に確認してください (「接続と認証」の「サーバーの身元の確認」)。"),
            "認証" => ("つながりません: ログインできませんでした", "直す所: 「接続と認証」のユーザー名・パスワード (または秘密鍵)。"),
            "接続" => ("つながりません: サーバーに届きません", "直す所: 施設の LAN または VPN につながっているか。「接続と認証」のサーバーの名前とポート。"),
            // 「<フォルダ> がありません」(まだ無い) と「<フォルダ> を読む権限がありません」(読めない) を取り違えない。
            "リモートディレクトリ" when failed.Message.Contains(" がありません", StringComparison.Ordinal) && !failed.Message.Contains("権限", StringComparison.Ordinal)
                => ("つながりました。サーバー側のフォルダは、まだありません", "これから始まる Run のフォルダなら、このまま始められます (Run が始まれば現れ、取得が始まります)。指定が違うときは、「取得元と保存先」のサーバー側のフォルダを直してください。"),
            "リモートディレクトリ" => ("つながりましたが、サーバー側のフォルダを読めません", "直す所: 「取得元と保存先」のサーバー側のフォルダ ([サーバーを参照] で選び直せます)。"),
            "保存先" => ("つながりましたが、保存先に書き込めません", "直す所: 「取得元と保存先」の保存先 (ドライブがつながっているか、書き込めるフォルダか)。"),
            _ => ("確認が必要な項目があります", string.Empty),
        };
        return (heading, $"{options.Connection.Identity}\r\n\r\n{text}" + (fix.Length > 0 ? "\r\n\r\n" + fix : string.Empty));
    }

    /// <summary>
    /// 接続テストの段階の名前を、画面に出す言葉にする (Core の段階の名前「リモートディレクトリ」は、設定画面の言葉に合わせて
    /// 「サーバー側のフォルダ」と出す)。ログには、Core の名前のまま残す。
    /// </summary>
    internal static string StepLabel(string name) => name == "リモートディレクトリ" ? "サーバー側のフォルダ" : name;

    /// <summary>作った接続を控えておく (接続の作り方そのものは変えない)。</summary>
    private sealed class RecordingFactory(ISftpSessionFactory inner) : ISftpSessionFactory
    {
        private readonly List<ISftpSession> _created = [];

        public IReadOnlyList<ISftpSession> Created
        {
            get
            {
                lock (_created)
                {
                    return [.. _created];
                }
            }
        }

        public ISftpSession Create(ConnectionSettings settings)
        {
            var session = inner.Create(settings);
            lock (_created)
            {
                _created.Add(session);
            }

            return session;
        }
    }
}
