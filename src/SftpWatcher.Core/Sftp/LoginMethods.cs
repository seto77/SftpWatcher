using Renci.SshNet;

namespace SftpWatcher.Core.Sftp;

// SSH.NET の認証方式に、このアプリの決まり (AuthenticationExchange) を挟むための薄い派生クラス。
// どれも 1 インスタンスを 1 回の接続にだけ使う。

/// <summary>SSH.NET の <see cref="Session"/> を、見張りが使う形で包む。</summary>
internal sealed class SshNetAuthenticationSession(Session session) : IAuthenticationSession
{
    public TimeSpan Timeout
    {
        get => session.ConnectionInfo.Timeout;
        set => session.ConnectionInfo.Timeout = value;
    }

    public void Disconnect() => session.Disconnect();
}

/// <summary>公開鍵。動作は SSH.NET のままで、停止の指示で待ちを打ち切れるようにしただけ。</summary>
internal sealed class GuardedPrivateKeyMethod : PrivateKeyAuthenticationMethod
{
    private readonly AuthenticationExchange _exchange;

    public GuardedPrivateKeyMethod(string userName, AuthenticationExchange exchange, params IPrivateKeySource[] keys)
        : base(userName, keys)
    {
        _exchange = exchange;
    }

    public override AuthenticationResult Authenticate(Session session) =>
        LoginMethodLog.Run(_exchange, "publickey", this, () => _exchange.RunGuarded(new SshNetAuthenticationSession(session), () => base.Authenticate(session)));
}

/// <summary>認証の方式 1 回ぶんの時間と結果を、詳しいログに残す (方式の名前・結果・サーバーが次に許す方式だけ。送った値は書かない)。</summary>
internal static class LoginMethodLog
{
    public static AuthenticationResult Run(AuthenticationExchange exchange, string name, AuthenticationMethod method, Func<AuthenticationResult> authenticate)
    {
        var started = exchange.BeginMethod(name);
        try
        {
            var result = authenticate();
            exchange.NoteMethodResult(name, started, result, method.AllowedAuthentications);
            return result;
        }
        catch (Exception ex)
        {
            exchange.NoteMethodResult(name, started, null, null, ex);
            throw;
        }
    }
}

/// <summary>password 方式。設定のパスワードを送ってよいときだけ送り、結果を <see cref="AuthenticationExchange"/> に知らせる。</summary>
internal sealed class LoginPasswordMethod : PasswordAuthenticationMethod
{
    private readonly AuthenticationExchange _exchange;

    public LoginPasswordMethod(string userName, string password, AuthenticationExchange exchange)
        : base(userName, password)
    {
        _exchange = exchange;

        // 期限切れのとき、SSH.NET は新しいパスワードを求めるイベントを出す。応じずにやめる (同じ値を送り直さない)。
        PasswordExpired += static (_, _) => throw new SftpAuthenticationException(
            "サーバーがパスワードの変更を求めています (期限切れ)。ssh や施設の案内に従ってパスワードを変更してから、接続し直してください。");
    }

    public override AuthenticationResult Authenticate(Session session)
    {
        if (!_exchange.BeginPasswordMethod())
        {
            // 送って失敗した値を送り直さない。何も送らずに、次の方式へ進ませる。
            return AuthenticationResult.Failure;
        }

        var result = LoginMethodLog.Run(_exchange, "password", this, () => _exchange.RunGuarded(new SshNetAuthenticationSession(session), () => base.Authenticate(session)));
        _exchange.Report(result);
        return result;
    }
}

/// <summary>keyboard-interactive。質問への答えと待ち時間を <see cref="AuthenticationExchange"/> が決める。</summary>
internal sealed class InteractiveLoginMethod : KeyboardInteractiveAuthenticationMethod
{
    private readonly AuthenticationExchange _exchange;

    public InteractiveLoginMethod(string userName, AuthenticationExchange exchange)
        : base(userName)
    {
        _exchange = exchange;
        AuthenticationPrompt += (_, e) => _exchange.OnPrompt(e);
    }

    public override AuthenticationResult Authenticate(Session session) =>
        LoginMethodLog.Run(_exchange, "keyboard-interactive", this, () => _exchange.RunInteractive(new SshNetAuthenticationSession(session), () => base.Authenticate(session)));
}
