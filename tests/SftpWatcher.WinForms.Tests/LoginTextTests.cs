using SftpWatcher.Core;
using Xunit;

namespace SftpWatcher.WinForms.Tests;

/// <summary>サーバーが決めた文字列の扱いと、ログインできなかったときの案内を、画面を出さずに確かめる。</summary>
public sealed class LoginTextTests
{
    [Fact]
    public void サーバーの文字列から_制御文字と見えない文字を除く()
    {
        // ESC (画面の表示を乱す)、文字の向きを変える見えない文字 (質問文を別の文に見せかけられる)、ゼロ幅の空白。
        Assert.Equal("Password:", ServerText.Clean("\u001b[31mPass\u202eword\u200b:\u0007\u001b[0m"));
        Assert.Equal("title Password:", ServerText.OneLine("\u001b]0;window\u0007title \u001b[1;31mPassword:\u001b[0m"));
        Assert.Equal("Verification code:", ServerText.OneLine("  Verification\tcode:\r\n"));

        // 改行は残す (質問文の前に、案内の行が付いていることがある)。空行は 1 行まで。
        Assert.Equal("利用上の注意\r\n\r\nPassword:", ServerText.Clean("利用上の注意\r\n\r\n\r\n\r\nPassword: "));
        Assert.Equal("利用上の注意 Password:", ServerText.OneLine("利用上の注意\r\n\r\nPassword: "));

        // 何も無ければ空。
        Assert.Equal(string.Empty, ServerText.Clean(null));
        Assert.Equal(string.Empty, ServerText.OneLine("\u0000\u0001"));

        // 漢字や絵文字 (2 つの符号で 1 文字になるもの) は、壊さずに残す。
        Assert.Equal("𠮷野家のコード🔑:", ServerText.Clean("𠮷野家のコード🔑:"));
    }

    [Fact]
    public void 長すぎる文字列は切って_切ったことを示す()
    {
        var longLine = new string('a', 5000);
        var cleaned = ServerText.Clean(longLine, maxLength: 100);
        Assert.StartsWith(new string('a', 100), cleaned);
        Assert.EndsWith(ServerText.Truncated, cleaned);
        Assert.Equal(100 + ServerText.Truncated.Length, cleaned.Length);

        var manyLines = string.Join("\n", Enumerable.Range(1, 200).Select(i => $"line {i}"));
        var limited = ServerText.Clean(manyLines, maxLength: 10000, maxLines: 5);
        Assert.Equal(5, limited.Split("\r\n").Length);
        Assert.EndsWith(ServerText.Truncated, limited);

        Assert.Equal(new string('a', 20) + "…", ServerText.OneLine(longLine, 20));
    }

    // Core が返す、失敗の理由の文 (文面は Core の SshNetSftpSession と AuthenticationExchange にある)。
    private const string Rejected = "認証に失敗しました。保存してあるパスワードが通りませんでした (サーバーに拒否されました)。パスワードを確かめて入力し直してから、監視を始め直してください。";
    private const string RejectedEarlier = "認証に失敗しました。保存してあるパスワードは、前の接続でサーバーに拒否されています (同じ値は送り直していません)。パスワードを確かめて入力し直してから、監視を始め直してください。";
    private const string KeyOnly = "認証に失敗しました。サーバーが求めている方式: publickey。公開鍵が必要です。秘密鍵のファイルを指定してください (ssh-agent や Pageant に入れた鍵は使えません。鍵のファイルを指定します)。";
    private const string KeyAndQuestions = "認証に失敗しました。サーバーが求めている方式 (publickey, keyboard-interactive) を、いまの設定では満たせませんでした。ユーザー名とパスワード (または鍵) を確認してください。";
    private const string Generic = "認証に失敗しました。ユーザー名とパスワード (または鍵) を確認してください。";

    [Fact]
    public void 失敗の理由の文から_サーバーが受け付ける方式を読み取る()
    {
        Assert.Equal(["publickey"], LoginAdvice.ServerMethods(KeyOnly));
        Assert.Equal(["publickey", "keyboard-interactive"], LoginAdvice.ServerMethods(KeyAndQuestions));
        Assert.Empty(LoginAdvice.ServerMethods(Rejected));
        Assert.Empty(LoginAdvice.ServerMethods(null));

        // ログインの失敗と、そのほかの失敗 (保存先に書けない、など) を見分ける。
        Assert.True(LoginAdvice.IsLoginFailure(Generic));
        Assert.True(LoginAdvice.IsLoginFailure("サーバーが認証を打ち切りました。入力内容を確認してから、もう一度接続してください。"));
        Assert.False(LoginAdvice.IsLoginFailure(@"保存先 D:\Data を使えません: アクセスが拒否されました。"));
        Assert.False(LoginAdvice.IsLoginFailure("xhpcfep へ接続しています"));
    }

    [Fact]
    public void パスワードが通らなかったときは_打ち間違いと決め付けず_両方の理由を挙げる()
    {
        foreach (var detail in new[] { Rejected, RejectedEarlier })
        {
            var advice = LoginAdvice.ForFailure(detail, hasPassword: true, hasKey: false)!;
            Assert.StartsWith("パスワードが通りませんでした。考えられる理由は 2 つあります。", advice);
            Assert.Contains("(a) パスワードの打ち間違い・変更", advice);
            Assert.Contains("(b) このサーバーのログインの方法が変わり、パスワードだけでは入れなくなった (ワンタイムコードや鍵が必要)", advice);
            Assert.Contains("アカウントがロックされることがあります", advice);
            Assert.DoesNotContain("パスワードが違います", advice);
        }
    }

    [Fact]
    public void サーバーが鍵だけを受け付けるときは_打ち間違いではないと言う()
    {
        var advice = LoginAdvice.ForFailure(KeyOnly, hasPassword: true, hasKey: false)!;
        Assert.StartsWith("このサーバーは、パスワードでは入れません (サーバーが受け付ける方式: 鍵 (秘密鍵のファイル))。パスワードの打ち間違いではありません。", advice);
        Assert.Contains("秘密鍵のファイルを指定してください", advice);

        // 鍵を指定しているのに通らないときは、鍵の方を確かめさせる。
        Assert.Contains("指定している秘密鍵が、このサーバーに登録したものかを確かめてください。", LoginAdvice.ForFailure(KeyOnly, hasPassword: false, hasKey: true));

        // 鍵と、パスワードなどの入力の両方が要る。
        var both = LoginAdvice.ForFailure(KeyAndQuestions, hasPassword: true, hasKey: false)!;
        Assert.StartsWith("このサーバーは、鍵と、パスワードなどの入力の両方を求めているようです", both);
        Assert.Contains("質問への入力 (パスワードやワンタイムコード)", both);
        Assert.Contains("パスワードの打ち間違いとは限りません。", both);
    }

    [Fact]
    public void 理由が分からない失敗でも_ログインの方法の変更に触れる()
    {
        var advice = LoginAdvice.ForFailure(Generic, hasPassword: true, hasKey: false)!;
        Assert.Contains("打ち間違いか、このサーバーのログインの方法が変わった (ワンタイムコードや鍵が必要になった) 可能性があります。", advice);

        // ログインの失敗でなければ、案内は無い。
        Assert.Null(LoginAdvice.ForFailure(@"保存先 D:\Data を使えません: アクセスが拒否されました。", true, false));
        Assert.Null(LoginAdvice.ForFailure(null, true, false));
    }

    [Fact]
    public void 接続テストの後で_無人で再接続できるかを一言で言う()
    {
        Assert.Contains("ログインのたびに、その場かぎりの入力 (ワンタイムコードなど) が要ります。", LoginAdvice.Unattended(1, needsInputEveryTime: true));
        Assert.Contains("再接続のたびに入力が必要です", LoginAdvice.Unattended(1, needsInputEveryTime: true));
        Assert.Contains("人が居なくても自動で再接続できます", LoginAdvice.Unattended(1, needsInputEveryTime: false));
        Assert.StartsWith("ログインに、その場での入力は要りませんでした。", LoginAdvice.Unattended(0, needsInputEveryTime: false));
    }

    [Fact]
    public void 続いている時間の書き方()
    {
        Assert.Equal("45 秒", StatusText.FormatDuration(TimeSpan.FromSeconds(45)));
        Assert.Equal("12 分", StatusText.FormatDuration(TimeSpan.FromSeconds(12 * 60 + 30)));
        Assert.Equal("4 時間 20 分", StatusText.FormatDuration(new TimeSpan(4, 20, 59)));
        Assert.Equal("2 日 3 時間", StatusText.FormatDuration(new TimeSpan(2, 3, 10, 0)));
        Assert.Equal("0 秒", StatusText.FormatDuration(TimeSpan.FromSeconds(-5)));
    }
}
