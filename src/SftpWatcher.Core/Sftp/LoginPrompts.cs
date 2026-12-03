using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace SftpWatcher.Core.Sftp;

/// <summary>keyboard-interactive の質問の種類 (何を自動で答えてよいかを決めるための見立て)。</summary>
internal enum PromptKind
{
    /// <summary>通常のログインパスワードの質問 (文全体が、知っている形に一致した)。保存したパスワードを自動で答えてよい。</summary>
    LoginPassword,

    /// <summary>パスワードを尋ねているらしいが、知っている形ではない。自動では答えず、利用者が答えた内容を覚える対象にする。</summary>
    PasswordLike,

    /// <summary>新しいパスワード・確認の再入力・現在のパスワード (パスワードの変更の手続き)。このアプリでは行わない。</summary>
    PasswordChange,

    /// <summary>ワンタイムコード・確認コードなど、その場かぎりの値らしい。</summary>
    OneTimeCode,

    /// <summary>そのほか (入力が画面に見える質問を含む)。</summary>
    Other,
}

/// <summary>質問文の見立て。</summary>
/// <remarks>
/// OpenSSH (10.0 まで) は、PAM の案内文 (PAM_TEXT_INFO) を、次の質問文の前に改行でつないで送ってくる
/// (例: <c>"利用上の注意...\nPassword: "</c>)。それより後の版は、案内文を質問 0 件の要求として別に送る。
/// どちらでも同じに扱えるよう、質問文は「最後の行」が本体、その前の行は前置きの案内として分けて見る。
/// </remarks>
internal static partial class LoginPrompts
{
    private const string User = @"[\w.\\-]+";
    private const string UserAtHost = User + @"(?:@[\w.:%\[\]-]+)?";

    // 文全体が一致したときだけ「通常のログインパスワード」とみなす。部分一致にすると
    // 「New password:」「One-time password:」のような別の質問まで拾ってしまう。
    [GeneratedRegex(
        @"\A(?:"
        + @"(?:(?:please\s+)?enter\s+)?(?:your\s+|the\s+)?(?:(?:login|ssh|unix|ldap|kerberos|krb5|system|account|user|domain|windows|ad)\s+)?password(?:\s+for\s+(?:user\s+)?" + UserAtHost + @")?"
        + @"|\(" + UserAtHost + @"\)\s+password"
        + @"|" + UserAtHost + @"'s\s+password"
        + @"|(?:ログイン)?パスワード(?:を入力してください)?"
        + @")\s*[:：。]?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LoginPasswordPattern();

    // 質問文そのものが、その場かぎりのコードを尋ねていると分かる語。語の境界で照合する
    // (「typing」の pin や「codehost」の code に釣られないように)。境界は「前後が英数字でない」で見る
    // (正規表現の単語境界だと、「OTPを入力」のように日本語が続くときに境界にならない)。
    [GeneratedRegex(
        @"(?<![A-Za-z0-9])(?:one[- ]?time|otp|totp|verification|code|token|passcode|pin|2fa|mfa|two[- ]factor|two[- ]step|authenticator|securid|duo|yubikey|challenge|response)(?![A-Za-z0-9])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex QuestionCodeWords();

    private static readonly string[] QuestionCodeWordsJa = ["ワンタイム", "認証コード", "確認コード", "コード", "トークン", "暗証", "二段階", "二要素", "多要素"];

    // 説明文や前置きの案内が、コードを求めていると確かに分かる言い回しだけ。案内文には利用規約 (code of conduct) や
    // 注意書きが入ることがあるので、単独の code・pin・token・response などでは判断しない。
    [GeneratedRegex(
        @"(?<![A-Za-z0-9])(?:one[- ]?time\s+(?:password|passcode|code|pin)|otp|totp|verification\s+code|authentication\s+code|security\s+code|passcode|2fa|mfa|two[- ]factor|two[- ]step|authenticator|securid|duo)(?![A-Za-z0-9])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ContextCodePhrases();

    private static readonly string[] ContextCodePhrasesJa = ["ワンタイム", "認証コード", "確認コード", "二段階", "二要素", "多要素"];

    // パスワードの変更の手続きだと、それだけで分かる言い回し。
    private static readonly string[] ChangeWords =
    [
        "new password", "new unix password", "current password", "(current)", "old password", "retype", "re-type",
        "新しいパスワード", "新パスワード", "現在のパスワード", "古いパスワード", "旧パスワード",
    ];

    // 「パスワード」の語と一緒に現れたときだけ、変更の手続きとみなす言い回し (「確認コード」などと取り違えないため)。
    private static readonly string[] ChangeHints = ["confirm", "again", "re-enter", "reenter", "new ", "確認", "再入力", "もう一度", "新しい"];

    /// <summary>質問文を、本体 (最後の行) と、その前に付いた案内 (無ければ空) に分ける。</summary>
    public static (string Question, string Preamble) Split(string? request)
    {
        var lines = (request ?? string.Empty).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return lines.Length switch
        {
            0 => (string.Empty, string.Empty),
            1 => (lines[0], string.Empty),
            _ => (lines[^1], string.Join('\n', lines[..^1])),
        };
    }

    /// <summary>説明文・前置きの案内が、その場かぎりのコードを求めていると確かに言えるか。</summary>
    public static bool ContextAsksForCode(string? context)
    {
        if (string.IsNullOrWhiteSpace(context))
        {
            return false;
        }

        return ContextCodePhrases().IsMatch(context) || ContainsAny(context, ContextCodePhrasesJa);
    }

    /// <summary>質問の種類を見立てる。</summary>
    /// <param name="request">質問文 (前置きの案内が付いていてもよい)。</param>
    /// <param name="isEchoed">入力を画面に見せる質問か。</param>
    /// <param name="instruction">質問に添えられた説明 (直前に届いた質問 0 件の案内を含む。無ければ空)。</param>
    public static PromptKind Classify(string request, bool isEchoed, string? instruction)
    {
        var (text, preamble) = Split(request);
        if (ContainsAny(text, ChangeWords))
        {
            return PromptKind.PasswordChange;
        }

        var mentionsCode = QuestionCodeWords().IsMatch(text) || ContainsAny(text, QuestionCodeWordsJa);
        if (isEchoed)
        {
            // 入力が画面に見える質問に、秘密を自動で答えることはない。
            return mentionsCode ? PromptKind.OneTimeCode : PromptKind.Other;
        }

        // 説明文や前置きがコードを求めているときは、質問文が「Password:」でもパスワードとはみなさない。
        var contextAsksCode = ContextAsksForCode(instruction) || ContextAsksForCode(preamble);

        // 文全体の一致を先に見る (「Password for user@codehost:」のような名前に釣られないように)。
        if (LoginPasswordPattern().IsMatch(text))
        {
            return contextAsksCode ? PromptKind.OneTimeCode : PromptKind.LoginPassword;
        }

        if (mentionsCode)
        {
            return PromptKind.OneTimeCode;
        }

        if (MentionsPassword(text))
        {
            if (ContainsAny(text, ChangeHints))
            {
                return PromptKind.PasswordChange;
            }

            return contextAsksCode ? PromptKind.OneTimeCode : PromptKind.PasswordLike;
        }

        return PromptKind.Other;
    }

    /// <summary>
    /// 覚えた質問を見分ける鍵。質問文の本体 (最後の行) の完全一致。前置きの案内や説明文は、日によって変わることがあるので
    /// ふつうは含めない。ただし、案内がコードを求めているときは、その案内も含めた完全一致にする
    /// (「Password:」を覚えていても、「コードを入力」と添えられた「Password:」には答えない)。
    /// </summary>
    public static string KeyOf(string? request, string? instruction)
    {
        var (question, preamble) = Split(request);
        var context = string.Join('\n', new[] { (instruction ?? string.Empty).Trim(), preamble }.Where(s => s.Length > 0));
        return ContextAsksForCode(context) ? question + "\u0001" + context : question;
    }

    /// <summary>
    /// ログや状態の文に入れるために、サーバーが決めた文面を無害な 1 行にする: 制御文字 (ESC など) と、文字の向きを変える
    /// 制御文字などの見えない文字を除き、空白をまとめ、長さを切る。
    /// </summary>
    public static string Sanitize(string? text, int maxLength = 80)
    {
        var builder = new StringBuilder();
        var pendingSpace = false;
        foreach (var c in text ?? string.Empty)
        {
            var category = char.GetUnicodeCategory(c);
            var drop = category is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.Surrogate or UnicodeCategory.PrivateUse
                or UnicodeCategory.OtherNotAssigned or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator;
            if (drop || char.IsWhiteSpace(c))
            {
                // 改行やタブは空白 1 つにする。見えない制御文字は、単に取り除く。
                pendingSpace |= char.IsWhiteSpace(c) || category is UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator;
                continue;
            }

            if (pendingSpace && builder.Length > 0)
            {
                builder.Append(' ');
            }

            pendingSpace = false;
            builder.Append(c);
            if (builder.Length > maxLength)
            {
                builder.Length = maxLength;
                builder.Append('…');
                break;
            }
        }

        return builder.ToString();
    }

    private static bool MentionsPassword(string text) =>
        text.Contains("password", StringComparison.OrdinalIgnoreCase) || text.Contains("パスワード", StringComparison.Ordinal)
        || text.Contains("passphrase", StringComparison.OrdinalIgnoreCase);

    private static bool ContainsAny(string text, string[] words)
    {
        foreach (var word in words)
        {
            if (text.Contains(word, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
