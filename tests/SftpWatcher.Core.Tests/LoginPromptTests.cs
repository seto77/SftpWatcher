using SftpWatcher.Core.Sftp;

namespace SftpWatcher.Core.Tests;

/// <summary>質問文の見立て (どれを「通常のログインパスワード」とみなすか) と、認証の失敗の案内文。</summary>
public sealed class LoginPromptTests
{
    [Theory]
    // 通常のログインパスワード (文全体が、知っている形)
    [InlineData("Password:", "", PromptKind.LoginPassword)]
    [InlineData("Password: ", "", PromptKind.LoginPassword)]
    [InlineData("password", "", PromptKind.LoginPassword)]
    [InlineData("(user@host) Password:", "", PromptKind.LoginPassword)]
    [InlineData("Password for user@host:", "", PromptKind.LoginPassword)]
    [InlineData("Password for seto:", "", PromptKind.LoginPassword)]
    [InlineData("seto's Password:", "", PromptKind.LoginPassword)]
    [InlineData("seto@hpc01.example.jp's password:", "", PromptKind.LoginPassword)]
    [InlineData("LDAP Password:", "", PromptKind.LoginPassword)]
    [InlineData("Enter password:", "", PromptKind.LoginPassword)]
    [InlineData("Please enter your password:", "", PromptKind.LoginPassword)]
    [InlineData("Password for user@codehost:", "", PromptKind.LoginPassword)]   // 名前に code を含むだけ
    [InlineData("(user@pinhost) Password:", "", PromptKind.LoginPassword)]
    [InlineData("パスワード：", "", PromptKind.LoginPassword)]
    [InlineData("パスワードを入力してください。", "", PromptKind.LoginPassword)]
    [InlineData("Password:", "Password authentication", PromptKind.LoginPassword)]  // 説明があっても、コードを求めていなければよい
    // パスワードらしいが、知らない形 (自動では答えない。人が答えたら覚える)
    [InlineData("Cluster password:", "", PromptKind.PasswordLike)]
    [InlineData("施設のパスワード:", "", PromptKind.PasswordLike)]
    // ワンタイムコード
    [InlineData("Verification code:", "", PromptKind.OneTimeCode)]
    [InlineData("One-time password:", "", PromptKind.OneTimeCode)]
    [InlineData("OTP:", "", PromptKind.OneTimeCode)]
    [InlineData("Enter your token passcode", "", PromptKind.OneTimeCode)]
    [InlineData("ワンタイムパスワード:", "", PromptKind.OneTimeCode)]
    [InlineData("確認コード:", "", PromptKind.OneTimeCode)]
    [InlineData("Password:", "OTP を入力", PromptKind.OneTimeCode)]              // 説明文がコードを求めている
    [InlineData("Password:", "Enter the verification code", PromptKind.OneTimeCode)]
    // パスワードの変更
    [InlineData("New password:", "", PromptKind.PasswordChange)]
    [InlineData("Retype new password:", "", PromptKind.PasswordChange)]
    [InlineData("(current) UNIX password:", "", PromptKind.PasswordChange)]
    [InlineData("Current password:", "", PromptKind.PasswordChange)]
    [InlineData("Confirm password:", "", PromptKind.PasswordChange)]
    [InlineData("Enter password again:", "", PromptKind.PasswordChange)]
    [InlineData("新しいパスワード:", "", PromptKind.PasswordChange)]
    [InlineData("パスワードの再入力:", "", PromptKind.PasswordChange)]
    [InlineData("パスワードの確認:", "", PromptKind.PasswordChange)]
    // そのほか
    [InlineData("", "", PromptKind.Other)]
    [InlineData("合言葉:", "", PromptKind.Other)]
    [InlineData("What is your name?", "", PromptKind.Other)]
    public void 質問文の見立て(string request, string instruction, object expected)
    {
        Assert.Equal((PromptKind)expected, LoginPrompts.Classify(request, isEchoed: false, instruction));
    }

    [Theory]
    [InlineData("Password:", PromptKind.Other)]            // 入力が画面に見える質問は、パスワードとして扱わない
    [InlineData("Verification code:", PromptKind.OneTimeCode)]
    [InlineData("Username:", PromptKind.Other)]
    public void 入力が画面に見える質問は_パスワードとみなさない(string request, object expected)
    {
        Assert.Equal((PromptKind)expected, LoginPrompts.Classify(request, isEchoed: true, ""));
    }

    [Fact]
    public void 認証の失敗の案内_方式が合わないときは足りないものを伝える()
    {
        static ConnectionSettings Settings(string? password = null, string? key = null) =>
            new() { Host = "h", UserName = "u", Password = password, PrivateKeyPath = key };
        const string head = "No suitable authentication method found to complete authentication (";

        // 鍵が要るのに、パスワードしか設定していない。
        var needKey = SshNetSftpSession.DescribeAuthenticationFailure(head + "publickey).", Settings(password: "p"));
        Assert.Contains("公開鍵が必要", needKey);
        Assert.Contains("Pageant", needKey);

        // 鍵は通ったが、パスワードも要る (部分成功の後)。
        Assert.Contains("鍵に加えて、パスワードも必要", SshNetSftpSession.DescribeAuthenticationFailure(head + "password).", Settings(key: "k")));

        // Kerberos だけを受け付けるサーバー。
        Assert.Contains("Kerberos", SshNetSftpSession.DescribeAuthenticationFailure(head + "gssapi-with-mic,gssapi-keyex).", Settings(password: "p")));

        // 方式は合っているのに通らなかった (ふつうの失敗)。
        Assert.Equal(
            "認証に失敗しました。ユーザー名とパスワード (または鍵) を確認してください。",
            SshNetSftpSession.DescribeAuthenticationFailure("Permission denied (password).", Settings(password: "p")));
    }

    [Theory]
    // OpenSSH (10.0 まで) は、PAM の案内文を質問文の前に改行でつないで送る。最後の行が質問の本体。
    [InlineData("Please read the code of conduct before typing.\nPassword: ", "", PromptKind.LoginPassword)]
    [InlineData("Welcome to the cluster.\r\nUse of this system is monitored.\r\n(seto@hpc) Password: ", "", PromptKind.LoginPassword)]
    [InlineData("Enter your one-time password from the app.\nPassword: ", "", PromptKind.OneTimeCode)]
    [InlineData("Duo two-factor login for seto\nPasscode or option (1-3): ", "", PromptKind.OneTimeCode)]
    // 説明文 (質問 0 件の案内を含む) は、コードを確かに求めている言い回しのときだけ効く。
    [InlineData("Password:", "Please read the code of conduct before typing.", PromptKind.LoginPassword)]
    [InlineData("Password:", "Your token of appreciation: a response is required for the pin-up challenge.", PromptKind.LoginPassword)]
    [InlineData("Password:", "スマートフォンに通知を送りました。承認してください。", PromptKind.LoginPassword)]
    [InlineData("Password:", "OTPを入力してください", PromptKind.OneTimeCode)]
    [InlineData("Password:", "Enter your verification code", PromptKind.OneTimeCode)]
    [InlineData("Password:", "認証コードを入力してください", PromptKind.OneTimeCode)]
    // 質問文そのものは、語の境界で見る。
    [InlineData("Shipping address:", "", PromptKind.Other)]
    [InlineData("PIN:", "", PromptKind.OneTimeCode)]
    [InlineData("Token:", "", PromptKind.OneTimeCode)]
    public void 前置きの案内と説明文の扱い(string request, string instruction, object expected)
    {
        Assert.Equal((PromptKind)expected, LoginPrompts.Classify(request, isEchoed: false, instruction));
    }

    [Fact]
    public void 覚える鍵は質問の本体で_案内がコードを求めているときだけ案内も含める()
    {
        // 前置きや説明が違っても (日によって変わる案内でも)、同じ質問として扱う。
        Assert.Equal("Cluster secret:", LoginPrompts.KeyOf("Notice 2026-11-26\nCluster secret: ", ""));
        Assert.Equal(LoginPrompts.KeyOf("Cluster secret:", ""), LoginPrompts.KeyOf("Notice 2026-11-27\nCluster secret: ", "maintenance on Friday"));

        // 「コードを入力」と添えられた同じ質問文は、別の質問として扱う。
        Assert.NotEqual(LoginPrompts.KeyOf("Password:", ""), LoginPrompts.KeyOf("Password:", "Enter your verification code"));
    }

    [Fact]
    public void 質問文をメッセージに入れるときは_制御文字を除いた短い1行にする()
    {
        Assert.Equal("Verification code:", AuthenticationExchange.Brief("  Verification \t  code:  "));
        Assert.Equal("Password:", AuthenticationExchange.Brief("Long notice...\r\nPassword: ")); // 前置きは入れず、質問の本体だけ
        Assert.Equal(81, AuthenticationExchange.Brief(new string('x', 200)).Length);

        // 端末を操作する ESC、文字の向きを変える制御文字、幅の無い文字を除く。
        Assert.Equal("[31mCode: evil", LoginPrompts.Sanitize("\u001b[31mCode:\u202e \u200bevil\u0007"));
    }
}
