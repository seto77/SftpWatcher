using System.IO.Compression;
using System.Text;
using SftpWatcher.Core;
using SftpWatcher.Core.Sftp;
using SftpWatcher.Core.Tests;
using Xunit;

namespace SftpWatcher.WinForms.Tests;

/// <summary>
/// [ログをまとめる] の zip と、詳しいログ: 入るもの、保存先に届かないとき、秘密 (パスワード・答え・パスフレーズ・暗号化したパスワード) がどこにも無いこと。
/// zip は一時フォルダに作る (作者のデスクトップには作らない)。
/// </summary>
public sealed class LogBundleTests : IDisposable
{
    private readonly TempDirectory _dir = new();
    private readonly FakeRemote _files = new();

    public void Dispose() => _dir.Dispose();

    private string Logs => _dir.File("logs");

    private string Output => _dir.File("out");

    private static Dictionary<string, string> ReadZip(string path)
    {
        using var zip = ZipFile.OpenRead(path);
        return zip.Entries.ToDictionary(e => e.FullName, e =>
        {
            using var reader = new StreamReader(e.Open(), Encoding.UTF8);
            return reader.ReadToEnd();
        });
    }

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
    public async Task 監視と接続テストの後で_詳しいログとzipのどこにも_パスワードと答えとパスフレーズが無い()
    {
        var unique = Guid.NewGuid().ToString("N")[..10];
        var password = "Pw-" + unique;
        var answer = "Otp-" + unique;
        var phrase = "Phrase-" + unique;
        var settingsFile = _dir.File("settings.json");
        var settings = new AppSettings
        {
            Host = "fake", Port = 22, UserName = "u", RemotePath = "/data/run1", LocalDirectory = _dir.File("data"), LocalSubfolder = true,
            ScanIntervalSeconds = 1, StabilitySeconds = 0.1, SavePassword = true,
        };
        settings.SetPassword(password);
        settings.TrustFingerprint("SHA256:fakefingerprint");
        Assert.True(new SettingsStore(settingsFile).Commit(settings).Ok);
        var protectedPassword = settings.ProtectedPassword!;
        Assert.Contains(protectedPassword, File.ReadAllText(settingsFile));

        _files.Put("a.img", 100);
        var factory = new WrappingFactory(_files, (session, connection) => new AskingSession(session, connection));
        // 伏せる網を外して書かせる (網に頼らず、そもそも秘密を書いていないことを確かめる)。zip の側は、ふだんどおり伏せる。
        using var detail = DiagnosticLog.Open(Logs);
        detail.ScrubSecrets = false;
        AppDiagnostics.WriteStartup(detail, Logs, settingsFile);

        // 接続テスト (設定画面と同じ組み立て。パスフレーズも渡す)。
        var testLog = new CompositeLog(NullLog.Instance, detail);
        var prompter = new LoginPrompter(null, testLog) { ShowQuestion = _ => answer };
        var connection = SettingsRules.BuildConnection(settings, password, phrase, prompt => prompter.Ask(prompt, "u@fake:22"), notice => prompter.Notice(notice, "u@fake:22"));
        var outcome = await new ConnectionUi(factory, testLog, CancellationToken.None).TestAsync(SettingsRules.BuildOptions(settings, connection));
        Assert.True(outcome.Result.Ok);

        string? bundle = null;
        var revealed = new List<string>();
        Sta.Run(() =>
        {
            using var form = new MainForm(factory, new SettingsStore(settingsFile), new RunRecordStore(_dir.File("runtime.json")), Logs, detail);
            form.Prompter.ShowQuestion = _ => answer;
            form.ShowProblem = message => Assert.Fail(message);
            form.BundleDirectory = Output;
            form.RevealBundle = revealed.Add;

            // 監視して、1 件取得する。
            var start = form.StartAsync();
            Until(form, () => start.IsCompleted, "開始");
            Until(form, () => form.Controller?.GetStatus().Counts.Completed == 1, "取得");

            // 監視中に [ログをまとめる]。
            var task = form.CreateLogBundleAsync();
            Until(form, () => task.IsCompleted, "ログをまとめる");
            bundle = task.Result;

            var stopping = form.StopWatchingAsync();
            Until(form, () => stopping.IsCompleted, "停止");
        }, timeoutSeconds: 60);

        Assert.NotNull(bundle);
        Assert.Equal([bundle], revealed);
        Assert.Equal(Path.GetFullPath(Output), Path.GetDirectoryName(bundle));
        Assert.Matches(@"^SftpWatcher-ログ-\d{8}-\d{6}\.zip$", Path.GetFileName(bundle));
        Assert.False(File.Exists(bundle + ".part"));

        var entries = ReadZip(bundle!);
        Assert.Contains("MANIFEST.txt", entries.Keys);
        Assert.Contains("settings.redacted.json", entries.Keys);
        Assert.Contains("status.json", entries.Keys);
        Assert.Contains("handover.txt", entries.Keys);
        Assert.Contains("screen.txt", entries.Keys);
        Assert.Contains("runtime.json", entries.Keys);
        Assert.Contains("logs/sftpwatcher.log", entries.Keys);
        Assert.Contains("destination/summary.txt", entries.Keys);
        Assert.Contains("destination/state.txt", entries.Keys);
        Assert.Contains("destination/owner.json", entries.Keys);
        Assert.Contains(entries.Keys, k => k.StartsWith("destination/history-", StringComparison.Ordinal) && k.EndsWith(".tail.tsv", StringComparison.Ordinal));
        var detailEntry = Assert.Single(entries, e => e.Key.StartsWith("logs/detail-", StringComparison.Ordinal)).Value;

        // 詳しいログに、見出し・監視の開始・接続テスト・監視の記録が入っている。
        Assert.Contains("[起動] アプリ: ", detailEntry);
        Assert.Contains("[起動] 設定 ProtectedPassword = \"(除外)\"", detailEntry);
        Assert.Contains("[監視の開始] 指定 Connection.Password = あり", detailEntry);
        Assert.Contains("\tLoginPrompter.Ask\t-\t-\tサーバー (u@fake:22) の質問に答える画面を出します", detailEntry); // 接続テストの中の質問 (実行の外)
        Assert.Contains("\tWatcherController.RunConnectedAsync\tr", detailEntry);
        Assert.Contains("\"ProtectedPassword\": \"(除外)\"", entries["settings.redacted.json"]);
        Assert.Contains("\"SavePassword\": true", entries["settings.redacted.json"]);
        Assert.Contains("\"State\": \"Watching\"", entries["status.json"]);
        Assert.Contains("logs/detail-", entries["MANIFEST.txt"]);
        Assert.Matches(@"監視: している、直近の実行の番号 r\d+", entries["MANIFEST.txt"]);

        // 秘密は、ディスクの上のログ (伏せる網を通していない詳しいログ・お知らせのログ) にも、zip のどこにも無い。
        var raw = string.Join("\n", Directory.GetFiles(Logs).Select(ReadShared));
        Assert.DoesNotContain(DiagnosticSecrets.Mask, raw);
        foreach (var secret in new[] { password, answer, phrase, protectedPassword })
        {
            Assert.DoesNotContain(secret, raw);
            Assert.All(entries, e => Assert.DoesNotContain(secret, e.Value));
        }
    }

    [Fact]
    public void 止まっているときも押せて_保存先が見つからなくても_取れるものだけでzipを作る() => Sta.Run(() =>
    {
        var settingsFile = _dir.File("settings.json");
        Assert.True(new SettingsStore(settingsFile).Commit(new AppSettings { Host = "fake", UserName = "u", RemotePath = "/r", LocalDirectory = _dir.File("gone"), LocalSubfolder = false }).Ok);
        var revealed = new List<string>();
        using var form = new MainForm(_files, new SettingsStore(settingsFile), new RunRecordStore(_dir.File("runtime.json")), Logs)
        {
            BundleDirectory = Output,
            RevealBundle = revealed.Add,
        };
        form.Tick();
        var task = form.CreateLogBundleAsync();
        Until(form, () => task.IsCompleted, "ログをまとめる");
        var entries = ReadZip(Assert.Single(revealed));
        Assert.Contains("監視していません", entries["status.json"]);
        Assert.Contains("保存先のフォルダが見つかりません", entries["destination/summary.txt"]);
        Assert.Contains("詳しいログ: ", entries["MANIFEST.txt"]);
    });

    [Fact]
    public void 保存先の記録は_名前と大きさの一覧と末尾だけを入れ_画像の中身は入れない()
    {
        var local = _dir.File("data");
        var state = Path.Combine(local, LocalFileStore.StateDirectoryName);
        Directory.CreateDirectory(Path.Combine(state, "pending"));
        Directory.CreateDirectory(Path.Combine(state, "replaced"));
        File.WriteAllText(Path.Combine(local, "x_0001.img"), "IMAGE-CONTENT-MARKER-1");
        File.WriteAllText(Path.Combine(local, "x_0002.img"), "IMAGE-CONTENT-MARKER-2");
        File.WriteAllText(Path.Combine(state, "pending", "a.img"), "IMAGE-CONTENT-MARKER-3");
        File.WriteAllText(Path.Combine(state, "replaced", "b.img"), "IMAGE-CONTENT-MARKER-4");
        File.WriteAllText(Path.Combine(state, LocalFileStore.OwnerFileName), "{\"source\":\"u@fake:22:/r\"}");
        File.WriteAllText(Path.Combine(state, LocalFileStore.CorrectionsFileName), "訂正の行\n");
        File.WriteAllText(Path.Combine(state, "replace-0123.journal"), "replace v3\tjournal-line\n");
        File.WriteAllText(Path.Combine(state, "running"), "pid 1\n");
        File.WriteAllLines(Path.Combine(state, "history-abcdef.tsv"), Enumerable.Range(1, 6000).Select(i => $"C\tname_{i:00000}.img\t100"));

        // 詳しいログ: 4 日前のものは入れない。最新は必ず入れる。
        Directory.CreateDirectory(Logs);
        var old = Path.Combine(Logs, "detail-20200101-000000-1.log");
        File.WriteAllText(old, "古いログ");
        File.SetLastWriteTime(old, DateTime.Now.AddDays(-4));
        File.WriteAllText(Path.Combine(Logs, "detail-20261126-000000-2.log"), "新しいログ");
        File.WriteAllText(Path.Combine(Logs, "crash.log"), "落ちた記録");

        var path = LogBundle.Create(new LogBundleInput { LogDirectory = Logs, SettingsPath = _dir.File("none.json"), LocalDirectory = local, OutputDirectory = Output });
        var entries = ReadZip(path);
        Assert.DoesNotContain(entries.Values, v => v.Contains("IMAGE-CONTENT-MARKER", StringComparison.Ordinal));
        Assert.Contains("logs/detail-20261126-000000-2.log", entries.Keys);
        Assert.DoesNotContain("logs/detail-20200101-000000-1.log", entries.Keys);
        Assert.Contains("落ちた記録", entries["logs/crash.log"]);

        Assert.Contains("保存先の直下のファイル: 2 件、合計 44 バイト", entries["destination/summary.txt"]);
        Assert.Contains("a.img\t22\t", entries["destination/pending.txt"]);
        Assert.Contains("b.img\t22\t", entries["destination/replaced.txt"]);
        Assert.Contains("作業中の印 (running): あり", entries["destination/state.txt"]);
        Assert.Contains("journal-line", entries["destination/journals.txt"]);
        Assert.Contains("訂正の行", entries["destination/corrections.tsv"]);
        Assert.Contains("u@fake:22:/r", entries["destination/owner.json"]);

        var tail = entries["destination/history-abcdef.tail.tsv"];
        Assert.StartsWith("# history-abcdef.tsv: 全体 6,000 行", tail, StringComparison.Ordinal);
        Assert.Equal(5001, tail.TrimEnd('\n').Split('\n').Length);
        Assert.Contains("name_06000.img", tail);
        Assert.DoesNotContain("name_01000.img", tail);
        Assert.Contains("none.json はありません", entries["MANIFEST.txt"]);
    }

    [Fact]
    public void 保存先が固まって応えなくても_待ちすぎずにzipを作る()
    {
        // 保存先を読む処理が戻らない状況の代わりに、保存先を読む時間の上限を 0 にする (応えなかった扱い)。
        var local = _dir.File("data");
        Directory.CreateDirectory(local);
        var path = LogBundle.Create(
            new LogBundleInput { LogDirectory = Logs, SettingsPath = _dir.File("none.json"), LocalDirectory = local, OutputDirectory = Output },
            destinationTimeout: TimeSpan.Zero);
        Assert.True(File.Exists(path));
        Assert.Contains("MANIFEST.txt", ReadZip(path).Keys);
    }

    [Fact]
    public void 設定の写しは_暗号化したパスワードなど秘密の項目を除き_覚えた質問文と指紋は残す()
    {
        const string json = """
            { "Host": "h", "SavePassword": true, "ProtectedPassword": "AQAAANCMnd8B-secret", "PasswordTarget": "u@h:22",
              "TrustedHostKeys": { "h:22": ["SHA256:abc"] },
              "LearnedPrompts": [ { "Identity": "u@h:22", "HostKey": "SHA256:abc", "Prompts": ["Password:"] } ],
              "Future": { "SomeAnswer": "a-secret", "Passphrase": "p-secret" } }
            """;
        var text = AppDiagnostics.RedactedSettingsText(json)!;
        Assert.DoesNotContain("secret", text);
        Assert.Contains("\"PasswordTarget\": \"u@h:22\"", text);
        Assert.Contains("SHA256:abc", text);
        Assert.Contains("Password:", text);
        Assert.Null(AppDiagnostics.RedactedSettingsText("{ 壊れている"));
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
