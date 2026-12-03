using SftpWatcher.Core;
using SftpWatcher.Core.Sftp;
using SftpWatcher.Core.Tests;
using Xunit;

namespace SftpWatcher.WinForms.Tests;

/// <summary>
/// 画面の操作の記録: 利用者の操作・確認の画面・設定の変更・小窓の見出しの変化が詳しいログに残ること。
/// 秘密 (パスワード・答え・パスフレーズ) は、伏せる網を外した詳しいログにも、値も長さも出ないこと。
/// </summary>
public sealed class OperationLogTests : IDisposable
{
    private readonly TempDirectory _dir = new();
    private readonly FakeRemote _files = new();

    public void Dispose() => _dir.Dispose();

    private string Logs => _dir.File("logs");

    private static string ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    /// <summary>接続のたびに、ワンタイムコードを尋ねてくるサーバーの作り物。</summary>
    private sealed class AskingSession(ISftpSession inner, ConnectionSettings settings) : DelegatingSession(inner)
    {
        private bool _asked;

        public override bool UsedInteractiveInput => _asked;

        public override async Task ConnectAsync(CancellationToken cancellationToken)
        {
            await Inner.ConnectAsync(cancellationToken);
            await Task.Run(() =>
            {
                var prompt = new InteractivePrompt(string.Empty, "Verification code:", false)
                {
                    CancellationToken = cancellationToken,
                    Kind = InteractivePromptKind.OneTimeCode,
                    Timeout = settings.InteractiveAnswerTimeout,
                };
                if (settings.InteractivePromptHandler?.Invoke(prompt) is null)
                {
                    throw new SftpInteractionRequiredException("認証の入力が必要です。", InteractionRequiredReason.Cancelled, prompt.Request);
                }

                _asked = true;
            }, cancellationToken);
        }
    }

    [Fact]
    public void 画面の操作を詳しいログに残し_パスワードと答えとパスフレーズは値も長さも書かない()
    {
        var unique = Guid.NewGuid().ToString("N")[..10];
        var password = "Pw-" + unique;
        var newPassword = "NewPw-" + unique + "x";
        var answer = "Otp-" + unique + "yz";
        var phrase = "Phrase-" + unique + "abc";
        var settingsFile = _dir.File("settings.json");
        var settings = new AppSettings
        {
            Host = "fake", Port = 22, UserName = "u", RemotePath = "/data/run1", LocalDirectory = _dir.File("data"), LocalSubfolder = true,
            ScanIntervalSeconds = 1, StabilitySeconds = 0.1, SavePassword = true,
        };
        settings.SetPassword(password);
        settings.TrustFingerprint("SHA256:fakefingerprint");
        Assert.True(new SettingsStore(settingsFile).Commit(settings).Ok);

        _files.Put("a.img", 100);
        var factory = new WrappingFactory(_files, (session, connection) => new AskingSession(session, connection));
        using var detail = DiagnosticLog.Open(Logs);
        detail.ScrubSecrets = false; // 伏せる網に頼らず、そもそも書いていないことを確かめる

        Sta.Run(() =>
        {
            using var form = new MainForm(factory, new SettingsStore(settingsFile), new RunRecordStore(_dir.File("runtime.json")), Logs, detail);
            form.Prompter.ShowQuestion = _ => answer;
            form.ShowProblem = message => Assert.Fail(message);
            form.Tick();

            // 設定の画面: パスワードとパスフレーズを入れ直し、監視間隔と名前の予測を変えて保存する。
            using (var dialog = form.CreateSettingsDialog())
            {
                dialog.Find<TextBox>("txtPassword").Text = newPassword;
                dialog.Find<TextBox>("txtPassphrase").Text = phrase;
                dialog.Find<NumericUpDown>("numInterval").Value = 2;
                dialog.Find<CheckBox>("chkPredictNames").Checked = false;
                Assert.True(dialog.TrySave(out var problems)!.Ok);
                Assert.Empty(problems);
            }

            // 表示の切り替え・監視の開始 (質問に答える)・取り直しの指示・停止。
            form.ShowDetails(true);
            form.ShowDetails(false);
            var start = form.StartAsync();
            Until(form, () => start.IsCompleted, "開始");
            Until(form, () => form.Controller?.GetStatus().Counts.Completed == 1, "取得");
            Until(form, () => form.View.Headline == "監視中", "監視中の表示");
            form.RequestRefetch(["a.img", "b.img", "c.img", "d.img", "e.img", "f.img", "g.img"]);
            var stopping = form.StopWatchingAsync();
            Until(form, () => stopping.IsCompleted, "停止");
            form.Tick();
        }, timeoutSeconds: 60);

        Assert.True(detail.Flush(TimeSpan.FromSeconds(5)));
        var detailText = string.Join("\n", Directory.GetFiles(Logs, "detail-*.log").Select(ReadShared));
        var raw = string.Join("\n", Directory.GetFiles(Logs).Select(ReadShared));

        // 開発用: 環境変数で書き出す先を指定したときだけ、詳しいログの写しを残す (実例を見るため)。
        if (Environment.GetEnvironmentVariable("SFTPWATCHER_OPLOG_OUT") is { Length: > 0 } copy)
        {
            File.WriteAllText(copy, detailText);
        }

        // 操作の記録が残っている。
        Assert.Contains("設定を保存しました: 変わった項目 4 件", detailText);
        Assert.Contains("ScanIntervalSeconds: 1 → 2", detailText);
        Assert.Contains("PredictNamesWhenListingSlow: true → false", detailText);
        Assert.Contains("パスワードの欄: 変えました (値は書きません)", detailText);
        Assert.Contains("秘密鍵のパスフレーズの欄: 変えました (値は書きません。保存もしません)", detailText);
        Assert.Contains("利用者の操作: [詳細・ログ] — 表示を 通常表示 から 通常表示 + [詳細・ログ] に切り替えます。", detailText);
        Assert.Contains("利用者の操作: [監視開始]", detailText);
        Assert.Contains("監視を始めます (新しい Run): u@fake:22:/data/run1 → ", detailText);
        Assert.Contains("質問の画面を出しました: 「Verification code:」", detailText);
        Assert.Contains("質問「Verification code:」に、入力がありました (質問の画面を閉じました: 送信、", detailText);
        Assert.Contains("小窓の表示: (起動) → ■ 停止中", detailText);
        Assert.Contains("→ ● 監視中", detailText);
        Assert.Contains("利用者の操作で、取り直しを指示しました: 対象 7 件のうち 0 件を受け付けました (a.img, b.img, c.img, d.img, e.img ほか 2 件)。", detailText);
        Assert.Contains("利用者の操作で、監視を止めます。", detailText);
        Assert.Contains("監視が止まりました (停止の指示から ", detailText);

        // 秘密は、値も長さも無い (お知らせのログにも、詳しいログにも)。
        Assert.DoesNotContain(DiagnosticSecrets.Mask, raw);
        foreach (var secret in new[] { password, newPassword, answer, phrase })
        {
            Assert.DoesNotContain(secret, raw);
            Assert.DoesNotContain($"{secret.Length} 文字", raw);
            Assert.DoesNotContain($"長さ {secret.Length}", raw);
        }
    }

    [Fact]
    public void 質問の画面の閉じ方を_送信_取り消し_として書き分ける()
    {
        var log = new ListLog();
        var prompter = new LoginPrompter(null, log) { ShowQuestion = _ => null };
        Assert.Null(prompter.Ask(new InteractivePrompt(string.Empty, "Password:", false) { Kind = InteractivePromptKind.Password }, "u@h:22"));
        Assert.True(log.Contains("質問「Password:」への入力は、ありませんでした (質問の画面を閉じました: 取り消し、"));

        prompter.ShowQuestion = _ => "Secret-Answer-123";
        Assert.Equal("Secret-Answer-123", prompter.Ask(new InteractivePrompt(string.Empty, "Code:", false), "u@h:22"));
        Assert.True(log.Contains("質問「Code:」に、入力がありました (質問の画面を閉じました: 送信、"));
        Assert.DoesNotContain(log.Entries, e => e.Message.Contains("Secret-Answer-123", StringComparison.Ordinal) || e.Message.Contains("17 文字", StringComparison.Ordinal));
    }

    [Fact]
    public void 設定の変更は_変わった項目と前後の値だけを挙げ_暗号化したパスワードと覚えた質問は比べない()
    {
        var before = new AppSettings { Host = "h", UserName = "u", SavePassword = true, ScanIntervalSeconds = 5, RemotePath = "/data/一" };
        before.SetPassword("secret-1");
        var after = before.Clone();
        after.SetPassword("secret-2");
        after.RemotePath = "/data/二";
        after.LearnedPrompts = [new LearnedPromptSet { Identity = "u@h:22", HostKey = "SHA256:x", Prompts = ["Password:"] }];
        var changes = UiLog.SettingsChanges(before, after);
        Assert.Equal(["RemotePath: \"/data/一\" → \"/data/二\""], changes);
        Assert.Empty(UiLog.SettingsChanges(before, before.Clone()));
    }

    private static void Until(MainForm form, Func<bool> condition, string what, int timeoutMs = 30000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            Application.DoEvents();
            form.Tick();
            Assert.True(Environment.TickCount64 < deadline, $"時間内に条件が成り立ちませんでした: {what}");
            Thread.Sleep(10);
        }
    }
}
