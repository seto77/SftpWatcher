using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace SftpWatcher.WinForms;

/// <summary>
/// サーバーが決めた文字列 (質問文・説明・バナー) を、画面に出してよい形にする。
/// </summary>
/// <remarks>
/// サーバーから来る文字列は、こちらでは選べない。制御文字 (画面の表示を乱す ESC など) や、文字の並ぶ向きを変える見えない文字
/// (質問文を別の文に見せかけられる) を除き、長すぎるものは切る。画面では、リンクにも書式にもせず、ただの文字として出す。
/// </remarks>
public static partial class ServerText
{
    // 端末の表示を操る並び (色や位置の指定: ESC [ ... 文字、ESC ] ... BEL、ESC + 1 文字)。ESC だけを除くと、残りが文字として見えてしまう。
    [GeneratedRegex(@"\u001b\[[0-?]*[ -/]*[@-~]|\u001b\][^\u0007\u001b]*(?:\u0007|\u001b\\)?|\u001b[@-Z\\^_]")]
    private static partial Regex TerminalSequences();

    private static string WithoutTerminalSequences(string? text) => TerminalSequences().Replace(text ?? string.Empty, string.Empty);

    /// <summary>切ったときに、最後に添える印。</summary>
    public const string Truncated = "… (長いので、ここまでを表示しています)";

    /// <summary>複数行のまま、無害な文字だけにする。改行は残す (質問文の前に、案内の行が付いていることがある)。</summary>
    /// <param name="text">サーバーから来た文字列。</param>
    /// <param name="maxLength">文字数の上限。</param>
    /// <param name="maxLines">行数の上限。</param>
    public static string Clean(string? text, int maxLength = 600, int maxLines = 12)
    {
        var lines = new List<string>();
        var line = new StringBuilder();
        var length = 0;
        var truncated = false;
        foreach (var rune in WithoutTerminalSequences(text).Replace("\r\n", "\n").Replace('\r', '\n').EnumerateRunes())
        {
            if (rune.Value == '\n' || Rune.GetUnicodeCategory(rune) is UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
            {
                EndLine();
                continue;
            }

            if (Rune.IsWhiteSpace(rune))
            {
                // タブや全角の空白以外の特殊な空白は、ふつうの空白 1 つにする (行頭の空白は捨てる)。
                if (line.Length > 0 && line[^1] != ' ')
                {
                    line.Append(rune.Value == '　' ? '　' : ' ');
                }

                continue;
            }

            if (IsHidden(rune))
            {
                continue;
            }

            if (length >= maxLength || lines.Count >= maxLines)
            {
                truncated = true;
                break;
            }

            line.Append(rune.ToString());
            length++;
        }

        EndLine();

        // 末尾の空行は要らない。
        while (lines.Count > 0 && lines[^1].Length == 0)
        {
            lines.RemoveAt(lines.Count - 1);
        }

        if (lines.Count > maxLines)
        {
            lines.RemoveRange(maxLines, lines.Count - maxLines);
            truncated = true;
        }

        var result = string.Join("\r\n", lines);
        return truncated ? result + Truncated : result;

        void EndLine()
        {
            var finished = line.ToString().TrimEnd();
            line.Clear();

            // 空行は、続けて 1 行まで (行頭の空行は捨てる)。
            if (finished.Length == 0 && (lines.Count == 0 || lines[^1].Length == 0))
            {
                return;
            }

            lines.Add(finished);
        }
    }

    /// <summary>無害な 1 行にする (知らせの行やログに入れるとき)。</summary>
    public static string OneLine(string? text, int maxLength = 160)
    {
        var builder = new StringBuilder();
        var count = 0;
        foreach (var rune in WithoutTerminalSequences(text).EnumerateRunes())
        {
            var space = Rune.IsWhiteSpace(rune) || Rune.GetUnicodeCategory(rune) is UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator;
            if (space)
            {
                if (builder.Length > 0 && builder[^1] != ' ')
                {
                    builder.Append(' ');
                }

                continue;
            }

            if (IsHidden(rune))
            {
                continue;
            }

            if (count >= maxLength)
            {
                return builder.ToString().TrimEnd() + "…";
            }

            builder.Append(rune.ToString());
            count++;
        }

        return builder.ToString().TrimEnd();
    }

    /// <summary>画面に見えない・表示を乱す文字か。</summary>
    private static bool IsHidden(Rune rune) =>
        Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.Surrogate
            or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned
        || rune.Value == 0xFFFD;
}

/// <summary>
/// ログインできなかったとき・できたときに、利用者が次に何をすればよいかを言う文。画面を持たない純粋な関数。
/// </summary>
/// <remarks>
/// 「パスワードが違います」と決め付けない。施設のログイン方法が、パスワードだけから、ワンタイムコードや鍵を使うものに
/// 変わっていることがある。そのときに、合っているパスワードを何度も打ち直させない。
/// 材料は、監視の本体 (Core) が返す失敗の理由の文。サーバーが受け付ける方式の一覧が入っていれば、それで出し分ける。
/// </remarks>
public static partial class LoginAdvice
{
    // Core の文: 「サーバーが求めている方式: publickey, keyboard-interactive。」「サーバーが求めている方式 (publickey) を、…」
    [GeneratedRegex(@"サーバーが求めている方式\s*[:：(（]\s*([a-z0-9@.\-]+(?:\s*,\s*[a-z0-9@.\-]+)*)", RegexOptions.CultureInvariant)]
    private static partial Regex MethodsPattern();

    /// <summary>失敗の理由の文から読み取った、サーバーが受け付ける方式 (読み取れなければ空)。</summary>
    public static IReadOnlyList<string> ServerMethods(string? detail)
    {
        var match = MethodsPattern().Match(detail ?? string.Empty);
        return match.Success
            ? [.. match.Groups[1].Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)]
            : [];
    }

    /// <summary>方式の名前を、利用者に分かる言葉にする。</summary>
    public static string MethodName(string method) => method switch
    {
        "password" => "パスワード",
        "keyboard-interactive" => "質問への入力 (パスワードやワンタイムコード)",
        "publickey" => "鍵 (秘密鍵のファイル)",
        "hostbased" => "ホストベース (このアプリは対応していません)",
        _ when method.StartsWith("gssapi", StringComparison.Ordinal) => "Kerberos (このアプリは対応していません)",
        _ => method,
    };

    /// <summary>ログインの失敗か (接続できない・保存先に書けない、などではなく)。</summary>
    public static bool IsLoginFailure(string? detail) =>
        detail is { Length: > 0 }
        && (detail.Contains("認証に失敗しました", StringComparison.Ordinal)
            || detail.Contains("認証を打ち切りました", StringComparison.Ordinal)
            || detail.Contains("入力した内容での認証に", StringComparison.Ordinal));

    /// <summary>設定のパスワードを送って、サーバーに断られたか。</summary>
    public static bool PasswordWasRejected(string? detail) =>
        detail is { Length: > 0 }
        && (detail.Contains("パスワードが通りませんでした", StringComparison.Ordinal)
            || detail.Contains("サーバーに拒否されています", StringComparison.Ordinal));

    /// <summary>
    /// ログインできなかったときの案内。ログインの失敗でなければ null。
    /// </summary>
    /// <param name="detail">Core が返した失敗の理由の文。</param>
    /// <param name="hasPassword">パスワードを指定していたか。</param>
    /// <param name="hasKey">秘密鍵を指定していたか。</param>
    public static string? ForFailure(string? detail, bool hasPassword, bool hasKey)
    {
        if (!IsLoginFailure(detail))
        {
            return null;
        }

        const string lockout = "同じ内容で何度も試すと、アカウントがロックされることがあります。";
        var methods = ServerMethods(detail);
        if (methods.Count > 0)
        {
            var names = string.Join("、", methods.Select(MethodName));
            var acceptsTyped = methods.Contains("password") || methods.Contains("keyboard-interactive");
            var acceptsKey = methods.Contains("publickey");
            if (!acceptsTyped && acceptsKey)
            {
                // パスワードを打ち直しても通らない。
                return $"このサーバーは、パスワードでは入れません (サーバーが受け付ける方式: {names})。パスワードの打ち間違いではありません。"
                    + (hasKey
                        ? "指定している秘密鍵が、このサーバーに登録したものかを確かめてください。"
                        : "[設定] の「接続と認証」で、秘密鍵のファイルを指定してください (鍵の作り方と登録は、施設の案内に従います)。");
            }

            if (acceptsTyped && acceptsKey && !hasKey)
            {
                return $"このサーバーは、鍵と、パスワードなどの入力の両方を求めているようです (サーバーが受け付ける方式: {names})。"
                    + "パスワードの打ち間違いとは限りません。施設の案内を確かめて、[設定] の「接続と認証」で秘密鍵のファイルも指定してください。";
            }

            if (acceptsTyped && !hasPassword)
            {
                return $"このサーバーは、パスワードなどの入力を求めています (サーバーが受け付ける方式: {names})。"
                    + "[設定] の「接続と認証」でパスワードを入力するか、空のまま開始して、サーバーの質問に答えてください。";
            }

            return $"サーバーが受け付ける方式は、{names} です。"
                + "考えられる理由は 2 つあります。(a) パスワードの打ち間違い。(b) ログインの方法が変わり、ワンタイムコードや鍵が要るようになった。"
                + "施設の案内を確かめてください。" + lockout;
        }

        if (PasswordWasRejected(detail))
        {
            return "パスワードが通りませんでした。考えられる理由は 2 つあります。"
                + "(a) パスワードの打ち間違い・変更 — [設定] の「接続と認証」で入力し直してください (大文字と小文字、日本語入力の切り替えに注意)。"
                + "(b) このサーバーのログインの方法が変わり、パスワードだけでは入れなくなった (ワンタイムコードや鍵が必要) — 施設の案内を確かめてください。"
                + lockout;
        }

        return "ユーザー名・パスワード (または鍵) の打ち間違いか、このサーバーのログインの方法が変わった (ワンタイムコードや鍵が必要になった) 可能性があります。"
            + "施設の案内を確かめてください。" + lockout;
    }

    /// <summary>
    /// 接続テストでログインできたときの一言: 回線が切れたあと、人が居なくても再接続できるか。
    /// </summary>
    /// <param name="questionsAnswered">テストの間に、利用者が答えた質問の数。</param>
    /// <param name="needsInputEveryTime">答えた内容を、次の接続では使い回せないか (ワンタイムコードなど)。</param>
    public static string Unattended(int questionsAnswered, bool needsInputEveryTime)
    {
        if (needsInputEveryTime)
        {
            return "このサーバーは、ログインのたびに、その場かぎりの入力 (ワンタイムコードなど) が要ります。"
                + "監視中に回線が切れると、再接続のたびに入力が必要です (入力するまで、新しい画像は取得できません。小窓に「ログイン操作が必要です」と出ます)。";
        }

        return questionsAnswered > 0
            ? "サーバーの質問に答えた内容は、監視を止めるまで覚えておきます。回線が切れても、人が居なくても自動で再接続できます (監視を始め直すときは、もう一度尋ねることがあります)。"
            : "ログインに、その場での入力は要りませんでした。回線が切れても、人が居なくても自動で再接続できます。";
    }
}
