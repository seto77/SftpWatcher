using Renci.SshNet;
using Renci.SshNet.Common;
using SftpWatcher.Core.Sftp;

namespace SftpWatcher.Core.Tests;

/// <summary>
/// 詳しいログの第 2 段 (取得の中核の各所の記録): 1 枚の画像の一生が名前で一続きに追えること、接続・走査の筋道が残ること、
/// 1 枚あたりの行数が増えすぎないこと、秘密 (パスワード・質問への答え・パスフレーズ) を書かないこと。
/// </summary>
public sealed class DetailLogTests : IDisposable
{
    private readonly TempDirectory _dir = new();

    public void Dispose() => _dir.Dispose();

    private string LogDirectory => _dir.File("logs");

    private string ReadAll() =>
        string.Join("\n", DiagnosticLog.ListFiles(LogDirectory).Reverse().Select(f =>
        {
            using var stream = new FileStream(f.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }));

    /// <summary>本文の列 (8 列目) だけを、書いた順に。</summary>
    private static List<string[]> Rows(string text) =>
        [.. text.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0 && !l.StartsWith('#')).Select(l => l.Split('\t')).Where(r => r.Length == 8)];

    private static async Task WaitUntil(Func<bool> condition, string what)
    {
        var deadline = Environment.TickCount64 + 15_000;
        while (!condition())
        {
            Assert.True(Environment.TickCount64 < deadline, "時間内に条件が成り立ちませんでした: " + what);
            await Task.Delay(20);
        }
    }

    [Fact]
    public async Task 一枚の画像の一生を_名前で一続きに追え_一枚あたりの行数は少ない()
    {
        var remote = new FakeRemote();
        remote.Put("old_0001.img", 4000);
        var options = new WatchOptions
        {
            Connection = new ConnectionSettings { Host = "fake", UserName = "u", Password = "p" },
            RemoteDirectory = "/data/run1",
            LocalDirectory = _dir.File("data"),
            ScanInterval = TimeSpan.FromMilliseconds(100),
            StabilityInterval = TimeSpan.FromMilliseconds(100),
            MinimumFreeSpace = 0,
        };
        var screen = new ListLog();
        using (var detail = DiagnosticLog.Open(LogDirectory))
        {
            await using (var controller = new WatcherController(options, remote, new CompositeLog(screen, detail)))
            {
                using (DiagnosticContext.EnterRun(DiagnosticContext.NewRun()))
                {
                    controller.Start();
                }

                await WaitUntil(() => controller.GetStatus().Counts.Completed == 1, "溜まっていた 1 枚");
                remote.Put("new_0002.img", 5000);
                await WaitUntil(() => controller.GetStatus().Counts.Completed == 2, "新しい 1 枚");
                await controller.StopAsync();
            }

            Assert.True(detail.Flush(TimeSpan.FromSeconds(10)));
        }

        var rows = Rows(ReadAll());

        // 名前で grep すると: 見つけた → 完成と判定 → 転送の開始 → Downloaded → 転送の終了 が、この順で一続きに並ぶ。
        var life = rows.Where(r => r[7].Contains("new_0002.img", StringComparison.Ordinal)).Select(r => r[7]).ToList();
        var order = new[] { "見つけた: new_0002.img", "完成と判定: new_0002.img", "転送の開始: new_0002.img", "Downloaded: new_0002.img", "転送の終了: new_0002.img" };
        var positions = order.Select(prefix => life.FindIndex(line => line.StartsWith(prefix, StringComparison.Ordinal))).ToList();
        Assert.All(positions, p => Assert.True(p >= 0, string.Join("\n", life)));
        Assert.Equal(positions.Order(), positions);
        Assert.True(life.Count <= 6, $"1 枚あたり {life.Count} 行:\n{string.Join("\n", life)}");
        Assert.Contains("SHA-256 ", life.Single(l => l.StartsWith("転送の終了", StringComparison.Ordinal)));
        Assert.Contains("、接続 転送用 1、", life.Single(l => l.StartsWith("転送の開始", StringComparison.Ordinal)));
        Assert.Contains("経路 ", life.Single(l => l.StartsWith("見つけた", StringComparison.Ordinal)));

        // 1 枚の一生の行は、同じ実行・同じ接続の番号で追える。
        var lifeRows = rows.Where(r => r[7].Contains("new_0002.img", StringComparison.Ordinal)).ToList();
        Assert.Single(lifeRows.Select(r => r[5]).Distinct());
        Assert.Single(lifeRows.Select(r => r[6]).Distinct());
        Assert.StartsWith("c", lifeRows[0][6], StringComparison.Ordinal);

        // 接続の始まりから走査まで: 接続を試みる → 接続 (張った) → 分け方 → 走査の要約。状態の移り変わりも残る。
        var texts = rows.Select(r => r[7]).ToList();
        int IndexOf(string prefix) => texts.FindIndex(t => t.StartsWith(prefix, StringComparison.Ordinal));
        Assert.True(IndexOf("接続を試みます: この監視で 1 回目") >= 0);
        Assert.True(IndexOf("接続を試みます") < IndexOf("接続 監視用: 張りました"));
        Assert.True(IndexOf("接続 監視用: 張りました") < IndexOf("接続の分け方: "));
        Assert.True(IndexOf("接続の分け方: ") < IndexOf("走査 #1: "));
        Assert.Contains(texts, t => t.StartsWith("状態: Connecting → Watching", StringComparison.Ordinal));
        Assert.Contains(texts, t => t.StartsWith("停止の指示を受けました (強制: いいえ", StringComparison.Ordinal));
        Assert.Contains(texts, t => t.StartsWith("保存先の準備: ", StringComparison.Ordinal));
        Assert.Contains(texts, t => t.StartsWith("接続の処理がすべて終わりました", StringComparison.Ordinal));
        var scan = texts.First(t => t.StartsWith("走査 #1: ", StringComparison.Ordinal));
        Assert.Contains("結果: 新規 ", scan);
        Assert.Contains("。次まで ", scan);

        // 走査の要約・状態の移り変わりは、詳しいログにだけ書く (画面のログには出ない)。
        Assert.DoesNotContain(screen.Entries, e => e.Message.StartsWith("走査 #", StringComparison.Ordinal) || e.Message.StartsWith("状態: ", StringComparison.Ordinal));
        Assert.Contains(screen.DetailEntries, e => e.Message.StartsWith("状態: ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task 秘密は_伏せる網を外しても_詳しいログに書かない()
    {
        var saved = "Saved-Pw-" + Guid.NewGuid().ToString("N")[..10];
        var code = "Otp-" + Guid.NewGuid().ToString("N")[..10];
        var typed = "Typed-Pw-" + Guid.NewGuid().ToString("N")[..10];
        var phrase = "Phrase-" + Guid.NewGuid().ToString("N")[..10];
        string text;
        using (var detail = DiagnosticLog.Open(LogDirectory))
        {
            detail.ScrubSecrets = false;
            var memory = new AuthenticationMemory();
            ConnectionSettings Settings(Func<InteractivePrompt, string?>? handler, bool attended = true) => new()
            {
                Host = "h",
                UserName = "user",
                Password = saved,
                PrivateKeyPassphrase = phrase,
                InteractivePromptHandler = handler,
                AuthenticationMemory = memory,
                Attended = attended,
                Log = detail,
            };

            // 1. 保存したパスワードを自動で答え、ワンタイムコードは利用者に尋ねる。
            var first = new AuthenticationExchange(Settings(_ => code), default);
            var request = Request("", ("Password: ", false), ("Verification code: ", false));
            Assert.Equal(AuthenticationResult.Success, first.RunInteractive(new FakeSession(), Answering(first, AuthenticationResult.Success, request)));

            // 2. 保存したパスワードが拒否され、利用者が別のパスワードを打って通る (この監視の間だけ覚える)。
            var second = new AuthenticationExchange(Settings(_ => typed), default);
            Assert.True(second.BeginPasswordMethod());
            second.Report(AuthenticationResult.Failure);
            var retype = Request("", ("Password: ", false));
            Assert.Equal(AuthenticationResult.Success, second.RunInteractive(new FakeSession(), Answering(second, AuthenticationResult.Success, retype)));

            // 3. 無人の再接続で、覚えた答えを自動で使う。
            var third = new AuthenticationExchange(Settings(null, attended: false), default);
            var again = Request("", ("Password: ", false));
            Assert.Equal(AuthenticationResult.Success, third.RunInteractive(new FakeSession(), Answering(third, AuthenticationResult.Success, again)));
            Assert.Equal(typed, again.Prompts[0].Response);

            // 4. SSH の接続そのもの (つながらない宛先へ)。接続の準備・失敗の記録にも、値は出ない。
            var session = new SshNetSftpSession(Settings(_ => code) with { Host = "127.0.0.1", Port = 1, ConnectTimeout = TimeSpan.FromSeconds(5) });
            await Assert.ThrowsAnyAsync<Exception>(() => session.ConnectAsync(CancellationToken.None));
            await session.DisposeAsync();

            Assert.True(detail.Flush(TimeSpan.FromSeconds(10)));
            text = ReadAll();
        }

        foreach (var secret in new[] { saved, code, typed, phrase })
        {
            Assert.DoesNotContain(secret, text);
        }

        // 書いてよいもの (質問の文・誰が答えたか・方式) は残っている。
        Assert.Contains("「Verification code:」", text);
        Assert.Contains("→ 利用者に尋ねます", text);
        Assert.Contains("→ 自動で答えます (設定のパスワード)", text);
        Assert.Contains("→ 自動で答えます (この監視の間だけ覚えていた、利用者の答え)", text);
        Assert.Contains("認証: password 方式で、設定のパスワードを送ります", text);
        Assert.Contains("SSH: user@127.0.0.1:1 へ接続します", text);
        Assert.Contains("パスワード あり", text);
        Assert.Contains("SSH: 接続に失敗しました", text);
    }

    private sealed class FakeSession : IAuthenticationSession
    {
        public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(20);

        public void Disconnect()
        {
        }
    }

    private static AuthenticationPromptEventArgs Request(string instruction, params (string Text, bool Echo)[] prompts) =>
        new("user", instruction, "", [.. prompts.Select((p, i) => new AuthenticationPrompt(i, p.Echo, p.Text))]);

    /// <summary>SSH.NET の keyboard-interactive の代わり: 質問を別のスレッドで答えさせ、全部に答えたら結果を返す。</summary>
    private static Func<AuthenticationResult> Answering(AuthenticationExchange exchange, AuthenticationResult result, AuthenticationPromptEventArgs request) => () =>
    {
        Task.Run(() => exchange.OnPrompt(request)).GetAwaiter().GetResult();
        if (request.Prompts.Any(p => p.Response is null))
        {
            throw new SshAuthenticationException("Response is null");
        }

        return result;
    };
}
