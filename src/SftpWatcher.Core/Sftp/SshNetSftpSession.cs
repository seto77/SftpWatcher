using System.Net.Sockets;
using System.Runtime.CompilerServices;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Messages.Transport;
using Renci.SshNet.Sftp;

namespace SftpWatcher.Core.Sftp;

/// <summary>SSH.NET による <see cref="ISftpSession"/> の実装。1 インスタンスは 1 回の接続にだけ使う。</summary>
public sealed partial class SshNetSftpSession : ISftpSession
{
    private readonly ConnectionSettings _settings;
    private SftpClient? _client;
    private PrivateKeyFile? _keyFile;
    private SftpHostKeyException? _hostKeyFailure;
    private SshNetInternals? _internals;
    private AuthenticationExchange? _exchange;
    private bool _pipelineDisabled;

    // 先行発行の一覧取得が最後まで成功したときの深さの最大と、それを超える深さで失敗した回数。
    private int _provenPipelineDepth;
    private int _unprovenPipelineFailures;

    // いま走っている一覧の数と、始めた一覧の通し番号 (サブフォルダを同時に読むとき、ほかの一覧と重なって失敗したかを見分ける)。
    private int _listingsInFlight;
    private long _listingStarts;
    private bool _used;
    private bool _disposed;

    public SshNetSftpSession(ConnectionSettings settings)
    {
        _settings = settings;
    }

    public bool IsConnected => _client is { IsConnected: true };

    public HostKeyInfo? HostKey { get; private set; }

    /// <summary>接続後に分かる、サーバーと合意した内容 (ログ・ベンチマーク用)。</summary>
    public string? NegotiatedSummary { get; private set; }

    public bool LastListingWasPipelined { get; private set; }

    public ListingMeasurement? LastListing { get; private set; }

    public string? InitialDirectory { get; private set; }

    public bool UsedInteractiveInput => _exchange is { UsedInteractiveInput: true };

    public bool HumanActionLikely => _exchange is { HumanActionLikely: true };

    /// <summary>この接続の認証で、利用者に尋ねた質問の数 (計測・試験用)。</summary>
    public int InteractivePromptsAsked => _exchange?.HumanPrompts ?? 0;

    /// <summary>この接続の認証で、最後に利用者に尋ねた質問文 (状態の表示用。尋ねていなければ null)。</summary>
    public string? LastInteractiveQuestion => _exchange?.LastHumanQuestion;

    public async Task ConnectAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_used)
        {
            throw new InvalidOperationException("この接続は既に使われています。再接続するときは新しいセッションを作ってください。");
        }

        _used = true;
        _connectStartedAt = System.Diagnostics.Stopwatch.GetTimestamp();

        // 何を持って接続するか (あるか無いかだけ。値は書かない)。
        Log.Debug($"SSH: {_settings.Identity} へ接続します (鍵ファイル {(string.IsNullOrWhiteSpace(_settings.PrivateKeyPath) ? "なし" : "あり")}、"
            + $"パスワード {(string.IsNullOrEmpty(_settings.Password) ? "なし" : "あり")}、質問に答える手段 {(_settings.InteractivePromptHandler is null ? "なし" : "あり")}、"
            + $"覚えた質問 {_settings.AuthenticationMemory?.Count ?? 0} 件、利用者がその場にいる扱い {DiagnosticText.YesNo(_settings.Attended)}、"
            + $"登録済みのホスト鍵 {_settings.TrustedHostKeyFingerprints.Count} 件、接続の期限 {_settings.ConnectTimeout.TotalSeconds:0} 秒、"
            + $"応答待ち {_settings.OperationTimeout.TotalSeconds:0} 秒、keepalive {_settings.KeepAliveInterval.TotalSeconds:0} 秒)");
        var exchange = new AuthenticationExchange(_settings, cancellationToken);
        _exchange = exchange;
        ConnectionInfo connectionInfo;
        try
        {
            connectionInfo = BuildConnectionInfo(exchange);
        }
        catch (Exception ex)
        {
            Log.Debug($"SSH: 接続の準備に失敗しました: {DiagnosticText.Kind(ex)}: {DiagnosticText.OneLine(ex.Message)}");
            throw;
        }

        connectionInfo.AuthenticationBanner += (_, e) => exchange.OnBanner(e.BannerMessage);
        var client = new SftpClient(connectionInfo)
        {
            KeepAliveInterval = _settings.KeepAliveInterval,
            OperationTimeout = _settings.OperationTimeout,
        };

        // SSH.NET は、ハンドラを付けないとホスト鍵を無条件に信頼する。必ず付ける。
        client.HostKeyReceived += OnHostKeyReceived;
        client.ErrorOccurred += OnErrorOccurred;
        _client = client;

        try
        {
            // SSH.NET の認証は同期処理で、質問への答えを待つ間スレッドを止める。呼び出し側 (画面のスレッドのこともある) を
            // 止めないよう、必ず別のスレッドで進める (画面のスレッドが空いていないと、質問画面を開けない)。
            await Task.Run(() => client.ConnectAsync(cancellationToken), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Debug($"SSH: 接続に失敗しました ({DiagnosticText.Ms(System.Diagnostics.Stopwatch.GetElapsedTime(_connectStartedAt))}、"
                + $"ホスト鍵を受け取った {DiagnosticText.YesNo(_hostKeyAt != 0)}、認証が通った {DiagnosticText.YesNo(connectionInfo.IsAuthenticated)}、"
                + $"ホスト鍵の拒否 {DiagnosticText.YesNo(_hostKeyFailure is not null)}、停止の指示 {DiagnosticText.YesNo(cancellationToken.IsCancellationRequested)}): "
                + $"{DiagnosticText.Kind(ex)}: {DiagnosticText.OneLine(LoginPrompts.Sanitize(ex.Message, 300))}");

            // 停止の指示で打ち切ったときは、SSH.NET が例外を別の種類 (時間切れなど) に包み直していても、取り消しとして返す。
            cancellationToken.ThrowIfCancellationRequested();

            // ホスト鍵を拒否したときは、SSH.NET の例外の文面に頼らず、こちらで記録した理由を返す。
            if (_hostKeyFailure is not null)
            {
                throw _hostKeyFailure;
            }

            if (ex is SftpWatcherException)
            {
                // こちらで投げたもの (人の入力が必要、パスワードの変更が必要、など) は、そのまま返す。
                throw;
            }

            var duringAuthentication = HostKey is not null && !connectionInfo.IsAuthenticated;
            throw ex switch
            {
                SshConnectionException closed when IsAuthenticationDisconnect(closed, HostKey is not null, connectionInfo.IsAuthenticated)
                    => new SftpAuthenticationException("サーバーが認証を打ち切りました。入力内容を確認してから、もう一度接続してください。", ex),
                SshAuthenticationException failed => AuthenticationFailure(failed, exchange),
                SshPassPhraseNullOrEmptyException => new SftpConfigurationException("秘密鍵のパスフレーズが必要です。", ex),

                // 認証の途中でサーバーの側から切られた。回線の不調かもしれないので再接続の対象にするが、
                // 認証の失敗を黙って切るサーバーもあるので、続いたら止められるように印を付ける。
                SshConnectionException when duringAuthentication
                    => new SftpConnectionLostException($"接続: 認証の途中で接続が切れました ({LoginPrompts.Sanitize(ex.Message, 200)})。", ex) { DuringAuthentication = true },

                // 接続を受け付けた直後に、SSH の名乗りも無く閉じられた。OpenSSH は、同時接続の制限 (MaxStartups) や、
                // 認証を終えずに切れた接続・失敗が積もった相手の一時的な締め出し (9.8 以降の PerSourcePenalties。最長 10 分ほど)
                // のときに、この形で断る。断られた接続は罰点を増やさないので、ふつうの間隔で再接続を続けてよい。
                SshConnectionException when ex.Message.Contains("before a valid SSH identification string", StringComparison.Ordinal)
                    => new SftpConnectionLostException(
                        "接続: サーバーが接続を受け付けた直後に閉じました。接続の数の制限か、認証の失敗や打ち切りが続いた後の一時的な締め出し (長くて 10 分ほど) と思われます。しばらくするとつながります。",
                        ex),

                // 対話の途中でサーバーが黙った。これも再接続の対象だが、承認待ちのサーバーへ通知を送り続けないよう、同じ印を付ける。
                SshOperationTimeoutException when exchange.ServerWentSilent
                    => new SftpConnectionLostException($"接続: {ex.Message}", ex) { DuringAuthentication = true },
                _ => Translate(ex, "接続") ?? ex,
            };
        }

        // 内部メソッドの束縛は、ここで 1 回だけ行う。あとから遅延して行うと、最初の呼び出しが並行したときに
        // 片方だけ公開 API (REALPATH を挟み、リンクをたどりうる) へ戻ってしまい、属性取得の意味が揃わなくなる。
        _internals = SshNetInternals.TryCreate(client);

        try
        {
            InitialDirectory = client.WorkingDirectory;
        }
        catch (Exception ex) when (ex is SshException or InvalidOperationException)
        {
            // 分からなくても困らない (フォルダを選ぶ画面が "/" から始まるだけ)。
        }

        var ci = client.ConnectionInfo;
        NegotiatedSummary = $"{ci.ServerVersion}; kex={ci.CurrentKeyExchangeAlgorithm}; cipher={ci.CurrentServerEncryption}; compression={ci.CurrentServerCompressionAlgorithm}; sftp v{client.ProtocolVersion}";

        // 段階ごとの時間: TCP の接続と鍵交換 (ホスト鍵が届くまで) → 認証 (最初の方式から最後の方式まで。人の入力の待ちを含む) → SFTP の開始。
        var done = System.Diagnostics.Stopwatch.GetTimestamp();
        var (authStarted, authEnded) = exchange.AuthenticationTimes;
        string Between(long from, long to) => from == 0 || to == 0 || to < from ? "-" : DiagnosticText.Ms(System.Diagnostics.Stopwatch.GetElapsedTime(from, to));
        Log.Debug($"SSH: 接続しました: 鍵交換まで {Between(_connectStartedAt, _hostKeyAt)}、認証 {Between(authStarted, authEnded)}、SFTP の開始 {Between(authEnded, done)}、"
            + $"合計 {Between(_connectStartedAt, done)}。{NegotiatedSummary}、MAC {ci.CurrentServerHmacAlgorithm}、ホスト鍵の方式 {ci.CurrentHostKeyAlgorithm}、"
            + $"作業ディレクトリ {InitialDirectory ?? "(不明)"}、内部の一覧・属性の取得 {(_internals is null ? "使えない (公開の手段で代える)" : "使える")}、"
            + $"人に尋ねた質問 {exchange.HumanPrompts} 件、承認を待ったらしい {DiagnosticText.YesNo(exchange.HumanActionLikely)}");
    }

    private IWatcherLog Log => _settings.Log ?? (IWatcherLog?)DiagnosticLog.Shared ?? NullLog.Instance;

    private long _connectStartedAt;
    private long _hostKeyAt;

    /// <summary>SSH.NET が、受信のスレッドなどで起きた失敗を知らせた (切断・keepalive の失敗など)。例外を外へ出さない。</summary>
    private void OnErrorOccurred(object? sender, ExceptionEventArgs e)
    {
        try
        {
            Log.DetailWarn($"SSH: 通信の失敗の知らせ (接続 {DiagnosticText.YesNo(_client is { IsConnected: true })}): {DiagnosticText.Kind(e.Exception)}: {DiagnosticText.OneLine(LoginPrompts.Sanitize(e.Exception.Message, 300))}");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 記録できなくても、通信の処理は止めない。
        }
    }

    internal static bool IsAuthenticationDisconnect(SshConnectionException error, bool hostKeyAccepted, bool authenticated)
    {
        // ホスト鍵の確認後からユーザー認証成立までを見る。SFTP 開始時や転送中の切断は再接続の対象。
        // OpenSSH の回数超過は汎用の ProtocolError に理由文が付く。番号だけで通信障害まで止めない。
        return hostKeyAccepted && !authenticated
            && (error.DisconnectReason is DisconnectReason.NoMoreAuthenticationMethodsAvailable or DisconnectReason.IllegalUserName
                || error.Message.Contains("Too many authentication failures", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>認証の失敗を、利用者が次に何をすればよいか分かる文にする。</summary>
    private SftpWatcherException AuthenticationFailure(SshAuthenticationException ex, AuthenticationExchange exchange)
    {
        if (exchange.RememberedAnswerRejected)
        {
            // 設定のパスワードも一緒に自動で送っていたら、どちらが違っていたのかは分からないと伝える (r4-out.md A4)。
            return new SftpInteractionRequiredException(
                exchange.RememberedAnswerRejectedMessage(),
                InteractionRequiredReason.AnswerRejected,
                inner: ex);
        }

        if (exchange.HumanAnswerRejected)
        {
            return new SftpInteractionRequiredException(
                "認証の入力が必要です。入力した内容では認証できませんでした。パスワードやコードを確かめて、もう一度入力してください。",
                InteractionRequiredReason.AnswerRejected,
                inner: ex);
        }

        // サーバーが失敗の直前に理由を案内していたら (PAM の「アカウントがロックされています」など)、それも添える。
        var notice = exchange.LastNotice is { Length: > 0 } text ? $" サーバーからの案内: 「{text}」" : string.Empty;
        if (exchange.SavedPasswordFailed || exchange.SavedPasswordWithheld)
        {
            // 「ユーザー名とパスワード (または鍵) を確認」より踏み込んで、通らなかったのがパスワードだと伝える。ただし、前の接続で
            // ほかの答えと一緒に拒否されて送らなかったのなら、どれが違っていたのかは分からないと伝える (r4-out.md A4)。
            return new SftpAuthenticationException(exchange.SavedPasswordFailureMessage() + notice, ex);
        }

        return new SftpAuthenticationException(DescribeAuthenticationFailure(ex.Message, _settings) + notice, ex);
    }

    /// <summary>
    /// SSH.NET の認証失敗の文面から、サーバーが求めている方式を読み取り、設定で足りないものを案内する。
    /// 読み取れなければ、いつもの文にする。
    /// </summary>
    internal static string DescribeAuthenticationFailure(string sshNetMessage, ConnectionSettings settings)
    {
        const string generic = "認証に失敗しました。ユーザー名とパスワード (または鍵) を確認してください。";
        const string marker = "No suitable authentication method found to complete authentication (";
        var start = sshNetMessage.IndexOf(marker, StringComparison.Ordinal);
        var end = sshNetMessage.LastIndexOf(')');
        if (start < 0 || end <= start + marker.Length)
        {
            return generic;
        }

        // サーバーが受け付ける方式のうち、こちらの設定で試せるものが 1 つも無かった (または、試せるものは使い切った)。
        var allowed = sshNetMessage[(start + marker.Length)..end].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var hasKey = !string.IsNullOrWhiteSpace(settings.PrivateKeyPath);
        var hasPassword = !string.IsNullOrEmpty(settings.Password);
        var hints = new List<string>();
        if (allowed.Contains("publickey") && !hasKey)
        {
            hints.Add("公開鍵が必要です。秘密鍵のファイルを指定してください (ssh-agent や Pageant に入れた鍵は使えません。鍵のファイルを指定します)。");
        }

        if ((allowed.Contains("password") || allowed.Contains("keyboard-interactive")) && !hasPassword)
        {
            hints.Add(hasKey ? "鍵に加えて、パスワードも必要です。パスワードを入力してください。" : "パスワードが必要です。パスワードを入力してください。");
        }

        if (allowed.Any(m => m.StartsWith("gssapi", StringComparison.Ordinal)) && hints.Count == 0)
        {
            hints.Add("Kerberos (GSSAPI) の認証には対応していません。パスワードまたは公開鍵で入れるか、施設に確認してください。");
        }

        if (allowed.Contains("hostbased") && hints.Count == 0)
        {
            hints.Add("ホストベースの認証には対応していません。");
        }

        var list = string.Join(", ", allowed);
        return hints.Count > 0
            ? $"認証に失敗しました。サーバーが求めている方式: {list}。{string.Join(' ', hints)}"
            : $"認証に失敗しました。サーバーが求めている方式 ({list}) を、いまの設定では満たせませんでした。ユーザー名とパスワード (または鍵) を確認してください。";
    }

    private ConnectionInfo BuildConnectionInfo(AuthenticationExchange exchange)
    {
        var methods = new List<AuthenticationMethod>();

        if (!string.IsNullOrWhiteSpace(_settings.PrivateKeyPath))
        {
            try
            {
                _keyFile = PrivateKeyLoader.Load(_settings.PrivateKeyPath, _settings.PrivateKeyPassphrase);
            }
            catch (SshPassPhraseNullOrEmptyException ex)
            {
                throw new SftpConfigurationException("秘密鍵のパスフレーズが必要です。", ex);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // 鍵の形式が合わないときに出る例外は種類が多い (形式ごとに違う)。どれも「設定の誤り」として扱い、落ちないようにする。
                throw new SftpConfigurationException($"秘密鍵を読み込めません: {ex.Message}", ex);
            }

            methods.Add(new GuardedPrivateKeyMethod(_settings.UserName, exchange, new RsaSha2FirstKeySource(_keyFile)));
        }

        // 順序は、鍵 → password 方式 → keyboard-interactive (SSH.NET は渡した順に試す)。
        if (!string.IsNullOrEmpty(_settings.Password))
        {
            methods.Add(new LoginPasswordMethod(_settings.UserName, _settings.Password, exchange));
        }

        // サーバーによってはパスワードを keyboard-interactive でしか受け付けない。追加の入力 (ワンタイムコード等) にも使う。
        // パスワードも鍵も無く、質問に答える手段だけがある設定 (コードだけで入るサーバー) でも、この方式で接続を試みる。
        if (!string.IsNullOrEmpty(_settings.Password) || _settings.InteractivePromptHandler is not null || _settings.AuthenticationMemory is { Count: > 0 })
        {
            methods.Add(new InteractiveLoginMethod(_settings.UserName, exchange));
        }

        if (methods.Count == 0)
        {
            throw new SftpConfigurationException("認証方法が指定されていません。パスワードまたは秘密鍵を指定してください。");
        }

        return new ConnectionInfo(_settings.Host, _settings.Port, _settings.UserName, [.. methods])
        {
            Timeout = _settings.ConnectTimeout,
            RetryAttempts = 1,
        };
    }

    /// <summary>
    /// 通常のログインパスワードを尋ねているとみなせるか (設定のパスワードを自動で答えてよい質問か)。
    /// 入力が画面に表示される質問、ワンタイムコード・認証コードらしい質問、パスワードの変更の質問は対象にしない。
    /// </summary>
    internal static bool IsPlainPasswordPrompt(string request, bool isEchoed, string? instruction = null) =>
        LoginPrompts.Classify(request, isEchoed, instruction) == PromptKind.LoginPassword;

    private void OnHostKeyReceived(object? sender, HostKeyEventArgs e)
    {
        // 既定値が true なので、まず必ず false にしてから判断する。
        e.CanTrust = false;

        var presented = new HostKeyInfo(_settings.Host, _settings.Port, e.HostKeyName, e.KeyLength, e.FingerPrintSHA256, e.FingerPrintMD5);
        var rekey = Interlocked.CompareExchange(ref _hostKeyAt, System.Diagnostics.Stopwatch.GetTimestamp(), 0) != 0;
        var verdict = HostKeyVerifier.Verify(_settings.TrustedHostKeyFingerprints, presented);
        try
        {
            OnHostKeyVerdict(e, presented, verdict);
        }
        finally
        {
            // 接続の途中の鍵の再交換でも、もう一度届く (大量に転送すると、サーバーが求める)。2 回目からは細かい記録にする。
            Log.WriteDetail(rekey ? LogLevel.Debug : LogLevel.Info,
                $"SSH: 提示されたホスト鍵{(rekey ? " (鍵の再交換)" : string.Empty)} {presented.Algorithm} {presented.KeyLength} ビット {presented.DisplaySha256} (MD5 {presented.FingerprintMd5}) → "
                + $"{verdict}、{(e.CanTrust ? "信頼して続ける" : "拒否")} (登録済み {_settings.TrustedHostKeyFingerprints.Count} 件)",
                "SshNetSftpSession.OnHostKeyReceived");
        }
    }

    private void OnHostKeyVerdict(HostKeyEventArgs e, HostKeyInfo presented, HostKeyVerifier.Verdict verdict)
    {
        switch (verdict)
        {
            case HostKeyVerifier.Verdict.Trusted:
                e.CanTrust = true;
                break;

            case HostKeyVerifier.Verdict.Unknown:
                // 登録が無いときだけ利用者に確認する。確認の手段が無ければ拒否する。
                if (_settings.UnknownHostKeyHandler is { } ask && ask(presented))
                {
                    e.CanTrust = true;
                }
                else
                {
                    _hostKeyFailure = new SftpHostKeyException(
                        $"ホスト鍵が未登録のため接続を中止しました。提示された鍵: {presented.Algorithm} {presented.DisplaySha256}",
                        presented,
                        isMismatch: false);
                }

                break;

            default:
                _hostKeyFailure = new SftpHostKeyException(
                    $"ホスト鍵が登録済みのものと一致しません。接続を中止しました。提示された鍵: {presented.Algorithm} {presented.DisplaySha256}",
                    presented,
                    isMismatch: true);
                break;
        }

        if (e.CanTrust)
        {
            HostKey = presented;

            // 覚えた質問や答えは、確かめたホスト鍵の相手にしか使わない (鍵が違えば、ここで忘れる。認証はこの後に始まる)。
            _settings.AuthenticationMemory?.BindTo(_settings.Identity, presented.DisplaySha256);
        }
    }


    public async IAsyncEnumerable<RemoteEntry> ListDirectoryAsync(string path, int pipelineDepth, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var client = RequireClient();

        // 途中で失敗・中断した一覧の計測は残さない (前回の値を、今回のものと取り違えさせない)。
        LastListing = null;

        // 終わりの合図が届かない列挙 (同じ項目の繰り返し、空の応答の連続) を打ち切るための見張り。
        var guard = new ListingCycleGuard();

        if (pipelineDepth > 1 && !_pipelineDisabled && _internals is { } internals)
        {
            LastListingWasPipelined = true;

            // yield を含むメソッドでは try/catch で囲めないので、列挙子を手で回して例外だけを変換する。
            var timings = new ListingTimings();

            // ほかの一覧と重なっているか (始めたときに走っていた一覧がある、後から始まった一覧がある、または失敗したときに走っている一覧がある)。
            // 通し番号を先に取る (別のスレッドから同時に始めたときも、どちらかが重なりに気付くように。codex2 k11 B)。
            var startMark = Interlocked.Increment(ref _listingStarts);
            var together = Interlocked.Increment(ref _listingsInFlight) > 1;
            var batches = internals.ReadDirectoryAsync(path, pipelineDepth, cancellationToken, timings).GetAsyncEnumerator(cancellationToken);
            try
            {
                while (true)
                {
                    bool moved;
                    try
                    {
                        moved = await batches.MoveNextAsync().ConfigureAwait(false);
                    }
                    catch (Exception ex) when (Translate(ex, $"一覧取得 {path}") is { } translated)
                    {
                        if (translated is RemoteOperationException
                            && (together || Interlocked.Read(ref _listingStarts) != startMark || Volatile.Read(ref _listingsInFlight) > 1))
                        {
                            // ほかの一覧と同時に走っていた (サブフォルダを同時に読んでいる)。同時に開けるハンドルや要求の数に上限のあるサーバーかも
                            // しれないので、接続の一覧の方式は変えない (呼び出し側が、同時に読むのを休み、このフォルダを単独で読み直す。
                            // 単独でも失敗したら、下で扱う。codex2 k9・k10 B)。
                            Log.Debug($"SSH: 一覧 {path} が、ほかの一覧と同時に走っていてサーバーのエラーで失敗 (深さ {pipelineDepth}。接続の一覧の方式は変えない): {DiagnosticText.OneLine(translated.Message)}");
                        }
                        else if (translated is RemoteOperationException)
                        {
                            // サーバーが先行発行した READDIR を正常に処理できなかった可能性がある。
                            // この接続では以後、公開 API による逐次列挙に戻す (今回の走査は失敗として扱われ、部分結果は全件一覧にならない)。
                            // ただし、これまで成功していた深さより深くして初めて失敗したときは、先行発行そのものは止めない —
                            // 呼び出し側が、成功していた深さへ戻す。戻さずにもう一度失敗したら、逐次へ戻す。
                            // (サブフォルダの一覧は、同時にいくつも走ることがある。数え落とさないよう、足すのは Interlocked で。)
                            if (_provenPipelineDepth <= 1 || pipelineDepth <= _provenPipelineDepth || Interlocked.Increment(ref _unprovenPipelineFailures) > 1)
                            {
                                _pipelineDisabled = true;
                                Log.DetailInfo($"SSH: 先に出しておく一覧 (深さ {pipelineDepth}、これまで通った深さ {_provenPipelineDepth}) がサーバーのエラーで失敗したので、この接続では 1 件ずつの一覧に戻します: {DiagnosticText.OneLine(translated.Message)}");
                            }
                            else
                            {
                                Log.Debug($"SSH: 先に出しておく一覧が深さ {pipelineDepth} で失敗 (これまで通った深さ {_provenPipelineDepth}。呼び出し側が深さを戻す): {DiagnosticText.OneLine(translated.Message)}");
                            }
                        }

                        throw translated;
                    }

                    if (!moved)
                    {
                        if (timings.Completed)
                        {
                            _provenPipelineDepth = Math.Max(_provenPipelineDepth, pipelineDepth);
                            Interlocked.Exchange(ref _unprovenPipelineFailures, 0);
                            LastListing = new ListingMeasurement
                            {
                                Responses = timings.Responses,
                                Entries = timings.Entries,
                                LastResponseEntries = timings.LastResponseEntries,
                                OpenRoundTrip = timings.OpenRoundTrip,
                                FirstResponse = timings.FirstResponse,
                                Total = timings.Total,
                                Pipelined = true,
                                Depth = timings.MaxDepth,
                            };
                        }

                        break;
                    }

                    if (batches.Current.Length == 0 && guard.NoteEmptyResponse())
                    {
                        throw NeverEnding(path, guard, $"項目が 0 件の応答が {ListingCycleGuard.MaxEmptyResponses} 回続きました");
                    }

                    foreach (var file in batches.Current)
                    {
                        if (guard.Note(file.Key))
                        {
                            throw NeverEnding(path, guard, $"同じ項目 ({LoginPrompts.Sanitize(file.Key, 80)}) が繰り返し届いています");
                        }

                        yield return ToEntry(file.Key, file.Value);
                    }
                }
            }
            finally
            {
                try
                {
                    await batches.DisposeAsync().ConfigureAwait(false);
                }
                finally
                {
                    Interlocked.Decrement(ref _listingsInFlight);
                }
            }

            yield break;
        }

        LastListingWasPipelined = false;

        // 公開 API の列挙では、応答の区切りも OPENDIR の往復も見えない。項目数と時間だけを測る。
        var startedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        var listed = 0;
        TimeSpan? firstEntry = null;
        var enumerator = client.ListDirectoryAsync(path, cancellationToken).GetAsyncEnumerator(cancellationToken);
        try
        {
            while (true)
            {
                bool moved;
                try
                {
                    moved = await enumerator.MoveNextAsync().ConfigureAwait(false);
                }
                catch (Exception ex) when (Translate(ex, $"一覧取得 {path}") is { } translated)
                {
                    throw translated;
                }

                if (!moved)
                {
                    LastListing = new ListingMeasurement
                    {
                        Entries = listed,
                        FirstResponse = firstEntry,
                        Total = System.Diagnostics.Stopwatch.GetElapsedTime(startedAt),
                        Pipelined = false,
                        Depth = 1,
                    };
                    break;
                }

                listed++;
                firstEntry ??= System.Diagnostics.Stopwatch.GetElapsedTime(startedAt);
                if (guard.Note(enumerator.Current.Name))
                {
                    throw NeverEnding(path, guard, $"同じ項目 ({LoginPrompts.Sanitize(enumerator.Current.Name, 80)}) が繰り返し届いています");
                }

                yield return ToEntry(enumerator.Current.Name, enumerator.Current.Attributes);
            }
        }
        finally
        {
            try
            {
                await enumerator.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // 後始末 (ハンドルのクローズ) の失敗は、列挙の結果を左右しないので握りつぶす。
            }
        }
    }

    /// <summary>終わりの合図が届かない列挙を打ち切るときの例外 (この走査は失敗になり、次の走査でまた試す)。</summary>
    private static RemoteOperationException NeverEnding(string path, ListingCycleGuard guard, string evidence) =>
        new($"一覧取得 {path}: 一覧の終わりの合図が届きません ({evidence}。{guard.Count:N0} 件を受け取ったところで打ち切りました)。"
            + "サーバーの側の不具合と思われます。この一覧は、全件の一覧としては使いません。");

    public async Task<RemoteEntry?> GetAttributesAsync(string path, CancellationToken cancellationToken)
    {
        var client = RequireClient();
        try
        {
            // 内部メソッドが使えれば、指定したパスそのものへの LSTAT を 1 往復で行う (リンクをたどらない)。
            var attributes = _internals is { } internals
                ? await internals.LStatAsync(path, cancellationToken).ConfigureAwait(false)
                : await client.GetAttributesAsync(path, cancellationToken).ConfigureAwait(false);
            return ToEntry(NameOf(path), attributes);
        }
        catch (SftpPathNotFoundException)
        {
            return null;
        }
        catch (Exception ex) when (Translate(ex, $"属性取得 {path}") is { } translated)
        {
            throw translated;
        }
    }

    public async Task<RemoteEntry?> GetTargetAttributesAsync(string path, CancellationToken cancellationToken)
    {
        RequireClient();
        if (_internals is not { CanStat: true } internals)
        {
            // たどる問い合わせを使えないときは、たどらない問い合わせで代える。相手がリンクでなければ結果は同じなので、
            // 通常のファイルの確認はそのまま続けられる。リンクだったときだけ、先を調べられないと知らせる。
            var self = await GetAttributesAsync(path, cancellationToken).ConfigureAwait(false);
            if (self is not { Kind: RemoteEntryKind.Symlink })
            {
                return self;
            }

            throw new RemoteOperationException("この環境では、シンボリックリンクの先を調べられません (SSH ライブラリの内部が想定と違います)。");
        }

        try
        {
            var attributes = await internals.StatAsync(path, cancellationToken).ConfigureAwait(false);
            return ToEntry(NameOf(path), attributes);
        }
        catch (SftpPathNotFoundException)
        {
            return null;
        }
        catch (Exception ex) when (Translate(ex, $"属性取得 {path}") is { } translated)
        {
            throw translated;
        }
    }

    public async Task<string?> GetRealPathAsync(string path, CancellationToken cancellationToken)
    {
        RequireClient();
        if (_internals is not { CanRealPath: true } internals)
        {
            // 問い合わせを使えない。呼び出し側は「確かめられなかった」として扱う (フォルダを指すリンクの中へは入らない)。
            return null;
        }

        try
        {
            return await internals.RealPathAsync(path, cancellationToken).ConfigureAwait(false);
        }
        catch (SftpPathNotFoundException)
        {
            return null;
        }
        catch (Exception ex) when (Translate(ex, $"パスの問い合わせ {path}") is { } translated)
        {
            throw translated;
        }
    }

    public async Task DownloadAsync(string path, Stream output, CancellationToken cancellationToken)
    {
        var client = RequireClient();
        try
        {
            await client.DownloadFileAsync(path, output, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (Translate(ex, $"ダウンロード {path}") is { } translated)
        {
            throw translated;
        }
    }

    /// <remarks>
    /// 要求の数 (1 ファイルあたり): OPEN 1、FSTAT 1 (SSH.NET が開いた直後に出す)、範囲ごとに READ 1、CLOSE 1。
    /// 3 範囲なら 6 往復で、範囲は順に読む。末尾の範囲では、SSH.NET が続きを求める READ をもう 1 つ出す (終端の応答は待たない)。
    /// SSH.NET の READ は 1 回 32 KiB 前後を求めるので、4 KiB の範囲でも、ファイルの終わりまでの分 (最大 32 KiB 前後) が届く。
    /// </remarks>
    public async Task<byte[][]?> ReadRangesAsync(string path, IReadOnlyList<(long Offset, int Length)> ranges, CancellationToken cancellationToken)
    {
        var client = RequireClient();
        try
        {
            // 公開 API で、読み取り専用として開く (作成も切り詰めもしない)。
            var stream = await client.OpenAsync(path, FileMode.Open, FileAccess.Read, cancellationToken).ConfigureAwait(false);
            await using (stream.ConfigureAwait(false))
            {
                var results = new byte[ranges.Count][];
                for (var i = 0; i < ranges.Count; i++)
                {
                    var (offset, length) = ranges[i];
                    ArgumentOutOfRangeException.ThrowIfNegative(offset);
                    ArgumentOutOfRangeException.ThrowIfNegative(length);
                    if (stream.Position != offset)
                    {
                        if (!stream.CanSeek)
                        {
                            throw new RemoteOperationException($"読み出し {path}: このサーバーでは、ファイルの途中から読めません。");
                        }

                        stream.Seek(offset, SeekOrigin.Begin);
                    }

                    var buffer = new byte[length];
                    var read = 0;
                    while (read < length)
                    {
                        var count = await stream.ReadAsync(buffer.AsMemory(read), cancellationToken).ConfigureAwait(false);
                        if (count == 0)
                        {
                            break;
                        }

                        read += count;
                    }

                    results[i] = read == length ? buffer : buffer[..read];
                }

                return results;
            }
        }
        catch (SftpPathNotFoundException)
        {
            return null;
        }
        catch (Exception ex) when (Translate(ex, $"読み出し {path}") is { } translated)
        {
            throw translated;
        }
    }

    private SftpClient RequireClient()
    {
        var client = _client;
        if (client is null || !client.IsConnected)
        {
            throw new SftpConnectionLostException("SFTP 接続がありません。");
        }

        if (_internals is { Tainted: true })
        {
            // 前の一覧取得の後始末を確認できなかった。宙に浮いた要求やハンドルを抱えたまま使い続けない。
            throw new SftpConnectionLostException("前回の一覧取得の後始末を確認できなかったため、接続を張り直します。");
        }

        return client;
    }

    /// <summary>
    /// SSH.NET の例外を、このアプリの区別 (接続断 / 無い / 権限 / その他) に変換する。
    /// 変換の対象外 (キャンセル、ローカル側の入出力エラー等) は null を返し、元の例外をそのまま流す。
    /// </summary>
    private SftpWatcherException? Translate(Exception ex, string what)
    {
        switch (ex)
        {
            case OperationCanceledException:
            case SftpWatcherException:
                return null;
            case SftpPathNotFoundException:
                return new RemoteNotFoundException($"{what}: リモートのパスがありません。", ex);
            case SftpPermissionDeniedException:
                return new RemoteAccessDeniedException($"{what}: 読み取りの権限がありません。", ex);
            case SshOperationTimeoutException:
                return new SftpConnectionLostException($"{what}: サーバーの応答が時間内にありませんでした。", ex) { IsOperationTimeout = true };
            case SshConnectionException:
            case SocketException:
                return new SftpConnectionLostException($"{what}: 接続が切れました ({ex.Message})。", ex);
            case SftpException:
                return new RemoteOperationException($"{what}: サーバーがエラーを返しました ({ex.Message})。", ex);
            case SshException:
                // 接続が落ちた結果として出る SshException もある。接続の状態で見分ける。
                return _client is { IsConnected: true }
                    ? new RemoteOperationException($"{what}: {ex.Message}", ex)
                    : new SftpConnectionLostException($"{what}: 接続が切れました ({ex.Message})。", ex);
            default:
                // ローカル側のストリームの例外 (IOException、破棄済みなど) もここへ来る。
                // 接続が生きていればローカル側の問題としてそのまま流し、落ちていれば接続断として扱う。
                return _client is { IsConnected: true } ? null : new SftpConnectionLostException($"{what}: 接続が切れました ({ex.Message})。", ex);
        }
    }

    private static string NameOf(string path)
    {
        var index = path.LastIndexOf('/');
        return index < 0 ? path : path[(index + 1)..];
    }

    internal static RemoteEntry ToEntry(string name, SftpFileAttributes attributes)
    {
        // リンク自身のサイズと日時は完成判定に使わない。種類だけが返る一覧でも先を調べる。
        if (attributes.IsSymbolicLink)
        {
            return new RemoteEntry(name, attributes.Size, attributes.LastWriteTimeUtc, RemoteEntryKind.Symlink);
        }

        // 既知の特殊ファイルと、種別の分からないもの (サーバーが種別や属性を省いた) を分ける。
        // 通常のファイルと言えるのは、種別・大きさ・更新日時がそろっているときだけ。
        var kind = attributes.IsDirectory ? RemoteEntryKind.Directory
            : attributes.IsSocket || attributes.IsBlockDevice || attributes.IsCharacterDevice || attributes.IsNamedPipe ? RemoteEntryKind.Other
            : attributes.IsRegularFile && attributes.Size >= 0 && attributes.LastWriteTimeUtc != DateTime.MinValue ? RemoteEntryKind.File
            : RemoteEntryKind.Unknown;

        return new RemoteEntry(name, attributes.Size, attributes.LastWriteTimeUtc, kind);
    }

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        var client = _client;
        _client = null;
        var internals = _internals;
        _internals = null;
        var log = Log;
        await CloseInOrderAsync(
            internals is null ? null : async timeout =>
            {
                var drained = await internals.StopStatAsync(timeout).ConfigureAwait(false);
                if (!drained)
                {
                    log.Debug($"SSH: 閉じる前に、応答待ちの属性の問い合わせを {timeout.TotalSeconds:0} 秒待っても回収できませんでした (待たずに閉じます)");
                }

                return drained;
            },
            client is null ? null : () =>
            {
                client.HostKeyReceived -= OnHostKeyReceived;
                client.ErrorOccurred -= OnErrorOccurred;
                client.Dispose();
            },
            StatDrainTimeout,
            ex => log.DetailWarn($"SSH: 接続の後始末で例外 (無視して続けます): {DiagnosticText.Kind(ex)}: {DiagnosticText.OneLine(ex.Message)}")).ConfigureAwait(false);

        _keyFile?.Dispose();
        _keyFile = null;
    }

    /// <summary>接続を閉じる前に、応答待ちの STAT の回収を待つ上限。応答は往復 1 回で戻るので、数秒あれば足りる。</summary>
    internal static readonly TimeSpan StatDrainTimeout = TimeSpan.FromSeconds(3);

    /// <summary>
    /// 接続の後始末の順序: STAT の受付を止めて待機側を解放する → 応答待ちの STAT の回収を期限つきで待つ → 通信を閉じる。
    /// </summary>
    /// <remarks>
    /// 通信を閉じるのを「後」にする。SSH.NET (2026.0.1) は、閉じるときに応答待ちの同期要求を起こさない
    /// (イベントの購読を外してからチャネルを捨て、待機用のハンドルは合図せずに破棄する) ので、先に閉じると
    /// 応答待ちの STAT は OperationTimeout (既定 60 秒) まで戻らない。閉じる前なら、応答は往復 1 回で届く。
    /// 期限内に回収できなかった分 (応答の来ない接続) は待たずに閉じる。閉じた後は STAT 用スレッドを待たない —
    /// 待つと、停止・終了・張り直しがそのタイムアウトの間固まる。
    /// </remarks>
    internal static async Task CloseInOrderAsync(Func<TimeSpan, Task<bool>>? stopStat, Action? closeConnection, TimeSpan statDrainTimeout, Action<Exception>? closeFailed = null)
    {
        if (stopStat is not null)
        {
            await stopStat(statDrainTimeout).ConfigureAwait(false);
        }

        try
        {
            closeConnection?.Invoke();
        }
        catch (Exception ex)
        {
            // 切れた接続の後始末で出る例外は、呼び出し側にとって意味が無い (詳しいログにだけ残す)。
            try
            {
                closeFailed?.Invoke(ex);
            }
            catch (Exception ignored) when (ignored is not OutOfMemoryException)
            {
            }
        }
    }
}

/// <summary>SSH.NET のセッションを作る既定のファクトリ。</summary>
public sealed class SshNetSftpSessionFactory : ISftpSessionFactory
{
    public ISftpSession Create(ConnectionSettings settings) => new SshNetSftpSession(settings);
}
