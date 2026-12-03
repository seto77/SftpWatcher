namespace SftpWatcher.Core.Sftp;

/// <summary>このアプリが区別する SFTP まわりの失敗の基底。</summary>
public abstract class SftpWatcherException : Exception
{
    protected SftpWatcherException(string message, Exception? inner = null) : base(message, inner) { }
}

/// <summary>認証に失敗した。自動で再試行しても直らないので、利用者に知らせて止める。</summary>
public sealed class SftpAuthenticationException : SftpWatcherException
{
    public SftpAuthenticationException(string message, Exception? inner = null) : base(message, inner) { }
}

/// <summary>ホスト鍵を信頼できなかった (不一致、または未登録で承認されなかった)。自動で再試行しない。</summary>
public sealed class SftpHostKeyException : SftpWatcherException
{
    public SftpHostKeyException(string message, HostKeyInfo presented, bool isMismatch) : base(message)
    {
        Presented = presented;
        IsMismatch = isMismatch;
    }

    /// <summary>サーバーが提示した鍵。</summary>
    public HostKeyInfo Presented { get; }

    /// <summary>登録済みのフィンガープリントと食い違った場合は true、未登録で承認されなかった場合は false。</summary>
    public bool IsMismatch { get; }
}

/// <summary>接続設定そのものの誤り (秘密鍵が読めない等)。自動で再試行しない。</summary>
public sealed class SftpConfigurationException : SftpWatcherException
{
    public SftpConfigurationException(string message, Exception? inner = null) : base(message, inner) { }
}

/// <summary>通信が切れた、または応答が無い。再接続で回復しうる。</summary>
public sealed class SftpConnectionLostException : SftpWatcherException
{
    public SftpConnectionLostException(string message, Exception? inner = null) : base(message, inner) { }

    /// <summary>
    /// ホスト鍵を確かめた後、認証が成立する前に、サーバーの側から接続が閉じられた。または、質問と回答のやりとりの途中で
    /// サーバーの応答が途絶えた。回線の不調でも起こるが、認証の失敗を理由にサーバーが黙って切る場合や、スマートフォンでの承認を
    /// サーバーが待っていた場合もある (見分けられない)。続けて起きたら、アカウントのロックや通知の連発を避けるため、自動の再試行をやめる。
    /// </summary>
    public bool DuringAuthentication { get; init; }

    /// <summary>
    /// 接続は生きているように見えるが、要求への応答が期限 (<see cref="ConnectionSettings.OperationTimeout"/>) までに届かなかった。
    /// 回線が切れた場合のほか、遅い回線で、先に出した要求のデータが流れきらないうちに期限が来た場合にも起こる。
    /// </summary>
    public bool IsOperationTimeout { get; init; }
}

/// <summary>人の入力が要る理由。</summary>
public enum InteractionRequiredReason
{
    /// <summary>無人の再接続で、自動では答えられない質問が来た (または、質問に答える手段が無い)。</summary>
    Unattended,

    /// <summary>利用者が質問画面を取り消した。</summary>
    Cancelled,

    /// <summary>答えを待つ時間が過ぎた。</summary>
    TimedOut,

    /// <summary>答えを待っている間に、サーバーが接続を閉じた (サーバー側の制限時間など)。</summary>
    ServerClosed,

    /// <summary>入力した答え (または、この監視の間だけ覚えていた答え) で認証できなかった。</summary>
    AnswerRejected,

    /// <summary>
    /// サーバーが質問 0 件の案内 (「スマートフォンで承認してください」など) を出した後、応答が無いまま時間が過ぎた。
    /// 人の操作 (承認) を待っていたと思われる。
    /// </summary>
    ApprovalTimedOut,
}

/// <summary>
/// 認証を進めるのに人の入力が要る (ワンタイムコードなど)。何も送らずに (空の回答で失敗を増やさずに) 接続をやめた。
/// 自動で再試行しても直らないが、設定の誤りでもない。利用者が入力できるときに、接続をやり直す。
/// </summary>
public sealed class SftpInteractionRequiredException : SftpWatcherException
{
    public SftpInteractionRequiredException(string message, InteractionRequiredReason reason, string? question = null, Exception? inner = null)
        : base(message, inner)
    {
        Reason = reason;
        Question = question;
    }

    public InteractionRequiredReason Reason { get; }

    /// <summary>答えられなかった質問文 (秘密は含まない)。分からなければ null。</summary>
    public string? Question { get; }
}

/// <summary>指定したリモートのパスが無い。</summary>
public sealed class RemoteNotFoundException : SftpWatcherException
{
    public RemoteNotFoundException(string message, Exception? inner = null) : base(message, inner) { }
}

/// <summary>リモートのパスを読む権限が無い。</summary>
public sealed class RemoteAccessDeniedException : SftpWatcherException
{
    public RemoteAccessDeniedException(string message, Exception? inner = null) : base(message, inner) { }
}

/// <summary>接続は生きているが、サーバーが操作を失敗として返した。</summary>
public sealed class RemoteOperationException : SftpWatcherException
{
    public RemoteOperationException(string message, Exception? inner = null) : base(message, inner) { }
}
