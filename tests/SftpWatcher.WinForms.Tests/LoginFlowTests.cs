using System.Reflection;
using SftpWatcher.Core;
using SftpWatcher.Core.Sftp;
using SftpWatcher.Core.Tests;
using Xunit;

namespace SftpWatcher.WinForms.Tests;

/// <summary>
/// ログインに質問 (ワンタイムコードなど) が要るサーバーでの、小窓の流れを通しで確かめる:
/// パスワードも鍵も無しで始める、質問に答える、無人の再接続で入力待ちになる、[入力して再開]、接続テスト、覚えた質問の保存。
/// 質問の画面は出さずに、決めた答えを返すものに差し替える。
/// </summary>
public sealed class LoginFlowTests : IDisposable
{
    private const string Identity = "u@fake:22";
    private readonly TempDirectory _dir = new();
    private readonly FakeRemote _files = new();
    private readonly AskingRemote _remote;

    public LoginFlowTests()
    {
        _remote = new AskingRemote(_files);
    }

    public void Dispose() => _dir.Dispose();

    private string SettingsFile => _dir.File("settings.json");

    private string RecordFile => _dir.File("runtime.json");

    private AppSettings WriteSettings(string? password = null)
    {
        var settings = new AppSettings
        {
            Host = "fake", Port = 22, UserName = "u", RemotePath = "/data/run1", LocalDirectory = Path.Combine(_dir.Path, "data"), LocalSubfolder = true,
            ScanIntervalSeconds = 1, StabilitySeconds = 0.1, SavePassword = password is not null,
        };
        settings.SetPassword(password ?? string.Empty);
        settings.TrustFingerprint("SHA256:fakefingerprint");
        Assert.True(new SettingsStore(SettingsFile).Commit(settings).Ok);
        return settings;
    }

    /// <summary>小窓を、画面に出さずに作る。質問の画面とパスワードの入力は、決めた答えを返すものに差し替える。</summary>
    private sealed class Window : IDisposable
    {
        public Window(LoginFlowTests owner)
        {
            Store = new SettingsStore(owner.SettingsFile);
            Form = new MainForm(owner._remote, Store, new RunRecordStore(owner.RecordFile), owner._dir.File("logs"));
            Form.AskPassword = target =>
            {
                PasswordAsked.Add(target);
                return PasswordAnswer;
            };
            Form.ShowProblem = Problems.Add;
            Form.Prompter.ShowQuestion = question =>
            {
                Questions.Add(question);
                return Answer;
            };
        }

        public SettingsStore Store { get; }
        public MainForm Form { get; }
        public List<string> PasswordAsked { get; } = [];
        public string? PasswordAnswer { get; set; } = string.Empty;
        public List<LoginQuestion> Questions { get; } = [];
        public List<string> Problems { get; } = [];
        public string? Answer { get; set; } = "123456";

        public WatcherState? State => Form.Controller?.State;

        public void Until(Func<bool> condition, string what, int timeoutMs = 20000)
        {
            var deadline = Environment.TickCount64 + timeoutMs;
            while (true)
            {
                Application.DoEvents();
                Form.Tick();
                if (condition())
                {
                    return;
                }

                if (Environment.TickCount64 > deadline)
                {
                    Assert.Fail($"時間内に条件が成り立ちませんでした: {what} (状態 {State}、{Form.Controller?.GetStatus().Detail})");
                }

                Thread.Sleep(10);
            }
        }

        public void Start()
        {
            var task = Form.StartAsync();
            Until(() => task.IsCompleted, "開始の処理");
        }

        public void Dispose()
        {
            if (Form.Controller is { } controller)
            {
                var stopping = controller.StopAsync(force: true);
                var deadline = Environment.TickCount64 + 10000;
                while (!stopping.IsCompleted && Environment.TickCount64 < deadline)
                {
                    Application.DoEvents();
                    Thread.Sleep(10);
                }
            }

            Form.Dispose();
        }
    }

    [Fact]
    public void パスワードも鍵も無い設定で開始でき_サーバーの質問に答えて監視が始まる() => Sta.Run(() =>
    {
        WriteSettings();
        _files.Put("a.img", 100);
        _remote.Questions = ["Verification code:"];
        using var window = new Window(this);

        // 止まっている間は、設定が足りないとは言わない (パスワードは、開始のときに尋ねる)。
        window.Form.Tick();
        Assert.Equal("停止中", window.Form.View.Headline);

        // 開始: パスワードを尋ねる画面で [パスワードなしで接続する] を選ぶ → そのまま接続に進み、サーバーの質問に答える。
        window.Start();
        window.Until(() => window.Form.Controller?.GetStatus().Counts.Completed == 1, "最初の取得");
        Assert.Empty(window.Problems);
        Assert.Equal(["u@fake:22"], window.PasswordAsked);
        var question = Assert.Single(window.Questions);
        Assert.Equal(Identity, question.Identity);
        Assert.Equal("Verification code:", question.Prompt.Request);
        Assert.Equal(["123456"], _remote.Answers);

        // 監視に渡した接続の指定: パスワードは空、質問に答える手段・案内の受け口・答えを覚える入れ物 (接続先ごとに 1 つ) がある。
        var used = _remote.Seen[^1];
        Assert.True(string.IsNullOrEmpty(used.Password));
        Assert.NotNull(used.InteractivePromptHandler);
        Assert.NotNull(used.AuthenticationNoticeHandler);
        Assert.Same(window.Form.Memories.For(Identity), used.AuthenticationMemory);

        // 質問に答えて入ったので、監視と転送は 1 本の接続 (2 本目を張ると、もう一度コードを求められる)。
        Assert.Equal(1, window.Form.Controller!.GetStatus().ConnectionCount);
        Assert.Contains("接続: 1 本", window.Form.View.Details);

        // 止めて、もう一度始める: パスワードは、もう尋ねない (この起動の間、選んだことを覚えている)。質問には、また答える。
        var stopping = window.Form.StopWatchingAsync();
        window.Until(() => stopping.IsCompleted, "停止");
        window.Start();
        window.Until(() => window.State == WatcherState.Watching, "再開");
        Assert.Single(window.PasswordAsked);
        Assert.Equal(2, window.Questions.Count);
    });

    [Fact]
    public void パスワードの入力をやめたら_開始しない() => Sta.Run(() =>
    {
        WriteSettings();
        using var window = new Window(this) { PasswordAnswer = null };
        window.Start();
        Assert.Null(window.Form.Controller);
        Assert.Empty(_remote.Seen);
        Assert.Empty(window.Problems);
    });

    [Fact]
    public void パスワードを保存している人には_開始のときに何も尋ねない() => Sta.Run(() =>
    {
        // ID + パスワードだけのサーバー: いままでと同じ手数 (ボタンを 1 回押すだけ)。
        WriteSettings("pw");
        _files.Put("a.img", 100);
        using var window = new Window(this);
        window.Start();
        window.Until(() => window.Form.Controller?.GetStatus().Counts.Completed == 1, "最初の取得");
        Assert.Empty(window.PasswordAsked);
        Assert.Empty(window.Questions);
        Assert.Equal("pw", _remote.Seen[^1].Password);
        Assert.False(window.Form.View.NeedsLogin);
    });

    [Fact]
    public void 無人の再接続で入力が要ると_入力待ちになり_入力して再開で続きから取得する() => Sta.Run(() =>
    {
        WriteSettings("pw");
        _files.Put("a.img", 100);
        _remote.Questions = ["Verification code:"];
        using var window = new Window(this);
        window.Start();
        window.Until(() => window.Form.Controller?.GetStatus().Counts.Completed == 1, "最初の取得");
        var controller = window.Form.Controller!;
        Assert.Single(window.Questions);

        // 回線が切れて、戻る。前の接続は人がコードを打って入ったので、無人では入れない。
        _files.Offline = true;
        window.Until(() => window.State == WatcherState.ReconnectWait, "切断の検出");
        _files.Offline = false;
        var before = DateTime.UtcNow;
        window.Until(() => window.State == WatcherState.AuthenticationRequired, "入力待ち");
        window.Form.Tick();

        // 小窓: 自動で直る「再接続待ち」とは違う印と言葉で、いつから取得が止まっているかを出す。
        var view = window.Form.View;
        Assert.Equal(StatusKind.Attention, view.Kind);
        Assert.Equal("！", view.Mark);
        Assert.Equal("要対応　ログイン操作が必要です", view.Headline);
        Assert.Equal("！ 要対応 run1 — SftpWatcher", view.Title);
        Assert.True(view.NeedsLogin);
        Assert.True(view.Running);
        Assert.True(view.NoticeWarning);
        Assert.Contains("から入力待ちです", view.NoticeLine);
        Assert.Contains(StatusHelp.LoginRequired.What, view.NoticeLine);
        var since = window.Form.Context.LoginWaitSinceUtc!.Value;
        Assert.InRange(since, before.AddSeconds(-1), DateTime.UtcNow);
        Assert.Contains("ログインの入力待ち: ", view.Details);

        // 人が居ない間は、質問の画面を出さない。接続も試みない。
        Assert.Single(window.Questions);
        var connects = _remote.Seen.Count;

        // 入力待ちの間の [この Run を再開] (開始) は、受け付けない (監視は生きている。2 つ目を始めない)。
        var ignored = window.Form.StartAsync();
        window.Until(() => ignored.IsCompleted, "開始の処理");
        Assert.Same(controller, window.Form.Controller);

        // 朝、人が来て [入力して再開] を押す。質問の画面を取り消したら、入力待ちに戻る (最初の時刻は、そのまま)。
        _files.Put("b.img", 100);
        window.Answer = null;
        Assert.True(window.Form.ResumeLogin());
        Assert.False(window.Form.ResumeLogin());
        Assert.False(window.Form.ResumeLogin());
        window.Until(() => window.Questions.Count == 2, "再開後の質問");
        window.Until(() => window.State == WatcherState.AuthenticationRequired, "取り消し後の入力待ち");
        window.Form.Tick();
        Assert.Equal(since, window.Form.Context.LoginWaitSinceUtc);
        Assert.Equal(connects + 1, _remote.Seen.Count);

        // もう一度押して、答える。同じ監視のまま、続きから取得する。
        window.Answer = "654321";
        window.Until(() => window.Form.ResumeLogin(), "もう一度の再開", timeoutMs: 8000);
        window.Until(() => controller.GetStatus().Counts.Completed == 2, "続きの取得");
        window.Form.Tick();
        Assert.Same(controller, window.Form.Controller);
        Assert.Equal(3, window.Questions.Count);
        Assert.False(window.Form.View.NeedsLogin);
        Assert.Null(window.Form.Context.LoginWaitSinceUtc);
        Assert.Equal("監視中", window.Form.View.Headline);
        Assert.Equal(["123456", "654321"], _remote.Answers);

        // 監視していないときの [入力して再開] は、何もしない。
        Assert.False(window.Form.ResumeLogin());
    });

    [Fact]
    public void 入力待ちのまま止められる() => Sta.Run(() =>
    {
        WriteSettings("pw");
        _remote.Questions = ["Verification code:"];
        using var window = new Window(this);
        window.Start();
        window.Until(() => window.State == WatcherState.Watching, "監視中");
        _files.Offline = true;
        window.Until(() => window.State == WatcherState.ReconnectWait, "切断の検出");
        _files.Offline = false;
        window.Until(() => window.State == WatcherState.AuthenticationRequired, "入力待ち");

        var stopping = window.Form.StopWatchingAsync();
        window.Until(() => stopping.IsCompleted, "停止");
        window.Form.Tick();
        Assert.Equal(WatcherState.Stopped, window.State);
        Assert.Equal("停止中　利用者が停止", window.Form.View.Headline);
        Assert.False(window.Form.View.NeedsLogin);
        Assert.Null(window.Form.Context.LoginWaitSinceUtc);
        Assert.False(window.Form.ResumeLogin());
    });

    [Fact]
    public void サーバーの案内を_接続の途中は小窓に出し_詳細に残す() => Sta.Run(() =>
    {
        WriteSettings("pw");
        _remote.Banner = "Authorized use only.";
        _remote.Notice = "スマートフォンで承認してください";
        _remote.Questions = ["Verification code:"];
        using var window = new Window(this);
        string? duringQuestion = null;
        window.Form.Prompter.ShowQuestion = _ =>
        {
            // 質問の画面が出ている間 (まだ接続の途中) の小窓。
            window.Form.Tick();
            duringQuestion = window.Form.View.NoticeLine;
            return "123456";
        };
        window.Start();
        window.Until(() => window.State == WatcherState.Watching, "監視中");
        window.Form.Tick();

        Assert.StartsWith("サーバーからの案内 (", duringQuestion);
        Assert.EndsWith("): スマートフォンで承認してください", duringQuestion);

        // ログインできた後は、知らせの行には出さない (詳細には残す)。
        Assert.DoesNotContain(window.Form.View.Notices, n => n.Contains("スマートフォンで承認", StringComparison.Ordinal));
        Assert.Contains("サーバーからの案内 [", window.Form.View.Details);
        Assert.Contains("スマートフォンで承認してください", window.Form.View.Details);
    });

    // ---------------------------------------------------------------- 接続テスト

    private WatchOptions TestOptions(LoginPrompter prompter, AuthenticationMemory? memory = null, string password = "pw")
    {
        var settings = WriteSettings(password);
        var connection = SettingsRules.BuildConnection(settings, password, string.Empty, prompt => prompter.Ask(prompt, Identity), notice => prompter.Notice(notice, Identity), memory);
        return SettingsRules.BuildOptions(settings, connection);
    }

    [Fact]
    public async Task 接続テストでも質問に答えられ_無人で再接続できるかを結果に出す()
    {
        _remote.Questions = ["Verification code:"];
        _remote.Notice = "スマートフォンで承認してください";
        var log = new ListLog();
        var prompter = new LoginPrompter(null, log) { ShowQuestion = _ => "123456" };
        var ui = new ConnectionUi(_remote, log, CancellationToken.None);
        var options = TestOptions(prompter);

        var outcome = await ui.TestAsync(options);
        Assert.True(outcome.Result.Ok);
        Assert.Equal(1, outcome.QuestionsAnswered);
        Assert.True(outcome.NeedsInputEveryTime);
        Assert.Equal(["スマートフォンで承認してください"], outcome.Notices);

        var (heading, text) = ConnectionUi.DescribeTest(options, outcome);
        Assert.Equal("つながりました。この設定で始められます", heading);
        Assert.Contains("再接続: このサーバーは、ログインのたびに、その場かぎりの入力 (ワンタイムコードなど) が要ります。", text);
        Assert.Contains("再接続のたびに入力が必要です", text);
        Assert.Contains("サーバーからの案内: スマートフォンで承認してください", text);

        // 質問の要らないサーバー。
        _remote.Questions = [];
        _remote.Notice = null;
        var plain = await ui.TestAsync(options);
        Assert.Equal(0, plain.QuestionsAnswered);
        Assert.False(plain.NeedsInputEveryTime);
        Assert.Contains("再接続: ログインに、その場での入力は要りませんでした。", ConnectionUi.DescribeTest(options, plain).Text);
    }

    [Fact]
    public async Task 接続テストで質問を取り消したら_ログインの項目として知らせる()
    {
        _remote.Questions = ["Verification code:"];
        var prompter = new LoginPrompter(null, new ListLog()) { ShowQuestion = _ => null };
        var ui = new ConnectionUi(_remote, new ListLog(), CancellationToken.None);
        var options = TestOptions(prompter);

        var outcome = await ui.TestAsync(options);
        Assert.False(outcome.Result.Ok);
        Assert.Equal(0, outcome.QuestionsAnswered);
        var (heading, text) = ConnectionUi.DescribeTest(options, outcome);
        Assert.Equal("つながりません: ログインできませんでした", heading);
        Assert.Contains("× 認証: ", text);
        Assert.EndsWith("直す所: 「接続と認証」のユーザー名・パスワード (または秘密鍵)。", text);
        Assert.DoesNotContain("再接続: ", text);
    }

    [Fact]
    public void 接続テストでログインできなかったときは_考えられる理由を両方挙げる()
    {
        var prompter = new LoginPrompter(null, new ListLog());
        var options = TestOptions(prompter);
        var failed = new ConnectionTestResult(
            [
                new("ホスト鍵", true, "ssh-ed25519 SHA256:x"),
                new("認証", false, "認証に失敗しました。保存してあるパスワードが通りませんでした (サーバーに拒否されました)。パスワードを確かめて入力し直してから、監視を始め直してください。"),
            ],
            null);
        var (_, text) = ConnectionUi.DescribeTest(options, new ConnectionUi.TestOutcome(failed, 0, false, []));
        Assert.Contains("(a) パスワードの打ち間違い・変更", text);
        Assert.Contains("(b) このサーバーのログインの方法が変わり", text);
    }

    [Fact]
    public async Task 接続テストの結果の画面には_リモートディレクトリではなく_サーバー側のフォルダと出す()
    {
        var prompter = new LoginPrompter(null, new ListLog());
        var options = TestOptions(prompter);
        _remote.Questions = [];
        var outcome = await new ConnectionUi(_remote, new ListLog(), CancellationToken.None).TestAsync(options);

        // 実物の Core の結果 (段階の名前は「リモートディレクトリ」) で確かめる。
        Assert.Contains(outcome.Result.Steps, s => s.Name == "リモートディレクトリ");
        var (heading, text) = ConnectionUi.DescribeTest(options, outcome);
        Assert.DoesNotContain("リモートディレクトリ", heading + text);
        Assert.Contains("○ サーバー側のフォルダ: ", text);

        // 読めなかったとき (見出しと直す所も、同じ言葉)。
        var failed = new ConnectionTestResult(
            [new("ホスト鍵", true, "ssh-ed25519 SHA256:x"), new("認証", true, "u でログインできました。"), new("リモートディレクトリ", false, "/data/run1 を読む権限がありません。")],
            null);
        var (failedHeading, failedText) = ConnectionUi.DescribeTest(options, new ConnectionUi.TestOutcome(failed, 0, false, []));
        Assert.Equal("つながりましたが、サーバー側のフォルダを読めません", failedHeading);
        Assert.Contains("× サーバー側のフォルダ: /data/run1 を読む権限がありません。", failedText);
        Assert.DoesNotContain("リモートディレクトリ", failedText);

        // 「読む権限がありません」を「まだありません」と取り違えない。まだ無いときは、その見出し。
        var missing = failed with { Steps = [.. failed.Steps.Take(2), new("リモートディレクトリ", false, "/data/run1 がありません。Proposal と Run の番号を確認してください (Run の開始前なら、監視を始めれば現れるまで待ちます)。")] };
        Assert.Equal("つながりました。サーバー側のフォルダは、まだありません", ConnectionUi.DescribeTest(options, new ConnectionUi.TestOutcome(missing, 0, false, [])).Heading);
    }

    [Fact]
    public void 接続テストの時間切れは_質問に答える時間を見込む()
    {
        var prompter = new LoginPrompter(null, new ListLog());
        var withQuestions = TestOptions(prompter).Connection;
        Assert.Equal(TimeSpan.FromSeconds(60) + withQuestions.InteractiveAnswerTimeout, ConnectionUi.TestTimeout(withQuestions));
        Assert.Equal(TimeSpan.FromSeconds(60), ConnectionUi.TestTimeout(withQuestions with { InteractivePromptHandler = null }));
    }

    // ---------------------------------------------------------------- 覚えた質問 (設定ファイルへの保存)

    private static readonly SavedPasswordPrompts Saved = new(Identity, "SHA256:fakefingerprint", ["Cluster password:", "合言葉:"]);

    [Fact]
    public void 覚えた質問は_質問文だけを接続先ごとに保存し_設定画面の保存で消えない()
    {
        WriteSettings("pw");
        var store = new SettingsStore(SettingsFile);
        store.Load();
        Assert.True(store.SetLearnedPrompts(Identity, Saved).Ok);

        // 設定ファイルに入るのは、接続先・ホスト鍵・質問文。パスワードは入らない。
        var json = File.ReadAllText(SettingsFile);
        Assert.Contains("Cluster password:", json);
        Assert.Contains("合言葉:", json);
        Assert.DoesNotContain("\"pw\"", json);
        var reloaded = new SettingsStore(SettingsFile);
        var entry = Assert.Single(reloaded.Load().Settings.LearnedPrompts);
        Assert.Equal((Identity, "SHA256:fakefingerprint"), (entry.Identity, entry.HostKey));
        Assert.Equal(["Cluster password:", "合言葉:"], entry.Prompts);

        // 設定画面は、開いた時点の設定の写しを編集して [保存] する。その間に覚えた質問を、古い内容で上書きしない。
        var draft = reloaded.Current.Clone();
        Assert.True(reloaded.SetLearnedPrompts("other@fake:22", new SavedPasswordPrompts("other@fake:22", "SHA256:x", ["Password for other:"])).Ok);
        draft.ScanIntervalSeconds = 7;
        draft.LearnedPrompts.Clear();
        Assert.True(reloaded.Commit(draft).Ok);
        Assert.Equal(7, reloaded.Current.ScanIntervalSeconds);
        Assert.Equal([Identity, "other@fake:22"], new SettingsStore(SettingsFile).Load().Settings.LearnedPrompts.Select(p => p.Identity));

        // 消す。
        Assert.True(reloaded.SetLearnedPrompts(Identity, null).Ok);
        Assert.Equal(["other@fake:22"], new SettingsStore(SettingsFile).Load().Settings.LearnedPrompts.Select(p => p.Identity));
    }

    [Fact]
    public void 今回だけ使う設定は_質問を覚えても保存されない()
    {
        var saved = WriteSettings("pw");
        var store = new SettingsStore(SettingsFile);
        store.Load();
        var once = saved.Clone();
        once.RemotePath = "/data/ONLY-THIS-TIME";
        store.UseWithoutSaving(once);

        Assert.True(store.SetLearnedPrompts(Identity, Saved).Ok);
        Assert.Equal("/data/ONLY-THIS-TIME", store.Current.RemotePath);
        Assert.False(store.CurrentIsSaved);
        Assert.Single(store.Current.LearnedPrompts);

        // ファイルには、質問文の一覧だけが足されている (「今回だけ」の設定は、入っていない)。
        var file = new SettingsStore(SettingsFile).Load().Settings;
        Assert.Equal("/data/run1", file.RemotePath);
        Assert.Single(file.LearnedPrompts);
    }

    [Fact]
    public void 質問への答えを覚える入れ物は_接続先ごとに_1_つで_保存した質問文を引き継ぐ()
    {
        WriteSettings("pw");
        var store = new SettingsStore(SettingsFile);
        store.Load();
        store.SetLearnedPrompts(Identity, Saved);
        var memories = new AuthenticationMemories(store, null);

        var memory = memories.For(Identity);
        Assert.Same(memory, memories.For(Identity));
        Assert.NotSame(memory, memories.For("other@fake:22"));
        Assert.Equal(2, memory.Count);
        Assert.Equal(2, memories.SavedCount(Identity));
        Assert.Equal(0, memories.SavedCount("other@fake:22"));
        Assert.Equal(Saved.Prompts, memory.ExportPasswordPrompts()!.Prompts);

        // Core が「この質問には、設定のパスワードで答える」と覚えたら (通信のスレッドから知らせが来る)、設定ファイルへ保存する。
        Remember(memory, "New prompt:");
        Assert.Equal(["Cluster password:", "New prompt:", "合言葉:"], new SettingsStore(SettingsFile).Load().Settings.LearnedPrompts.Single().Prompts);
        Assert.Equal(3, memories.SavedCount(Identity));

        // [覚えた質問を消す]: 設定ファイルからも、入れ物からも消える。次の接続では、もう一度尋ねる。
        Assert.True(memories.Forget(Identity));
        Assert.Equal(0, memory.Count);
        Assert.Equal(0, memories.SavedCount(Identity));
        Assert.Empty(new SettingsStore(SettingsFile).Load().Settings.LearnedPrompts);

        // 起動し直しても、戻らない。
        var restarted = new SettingsStore(SettingsFile);
        restarted.Load();
        Assert.Equal(0, new AuthenticationMemories(restarted, null).For(Identity).Count);
    }

    [Fact]
    public void 接続先を_A_から_B_へ切り替えて_A_に戻ったら_A_の古い_前の答えは通らなかった_の印を見せない()
    {
        WriteSettings("pw");
        var store = new SettingsStore(SettingsFile);
        store.Load();
        store.SetLearnedPrompts(Identity, Saved);
        var memories = new AuthenticationMemories(store, null);
        var key = LoginPrompts.KeyOf("Verification code:", string.Empty);

        var a = memories.For(Identity);
        a.MarkAnswerRejected(key, PreviousAnswer.RejectedWithSavedPassword);
        Assert.Same(a, memories.For(Identity));   // 同じ接続先のまま (止めて再開した、など) は残す
        Assert.True(a.WasAnswerRejected(key));

        memories.For("other@fake:22");
        Assert.Same(a, memories.For(Identity));
        Assert.False(a.WasAnswerRejected(key));
        Assert.Equal(2, a.Count);   // 「設定のパスワードで答える」と覚えた質問文は残す
    }

    [Fact]
    public void 設定画面も_小窓と同じ入れ物と窓口を使う() => Sta.Run(() =>
    {
        WriteSettings("pw");
        using var window = new Window(this);
        using var dialog = window.Form.CreateSettingsDialog();
        var connection = dialog.PrepareConnection()!;
        Assert.Same(window.Form.Memories.For(Identity), connection.AuthenticationMemory);
        Assert.Equal("123456", connection.InteractivePromptHandler!(new InteractivePrompt(string.Empty, "Code:", false)));
        Assert.Single(window.Questions);
    });

    /// <summary>Core が、認証に成功した質問を「設定のパスワードで答える」と覚える動作を、試験から起こす (Core の内部の関数)。</summary>
    private static void Remember(AuthenticationMemory memory, string prompt)
    {
        var method = typeof(AuthenticationMemory).GetMethod("RememberUsesSavedPassword", BindingFlags.Instance | BindingFlags.NonPublic)!;
        method.Invoke(memory, [prompt]);
    }

    /// <summary>
    /// ログインのときに質問をしてくるサーバーの、作り物。中身のファイルは <see cref="FakeRemote"/> に任せる。
    /// 人が居ない接続 (<see cref="ConnectionSettings.Attended"/> が false) では、Core の実物と同じく、質問をせずに「入力が必要」で断る。
    /// </summary>
    private sealed class AskingRemote(FakeRemote inner) : ISftpSessionFactory
    {
        private readonly object _gate = new();
        private readonly List<ConnectionSettings> _seen = [];
        private readonly List<string> _answers = [];

        /// <summary>接続のたびに尋ねる質問 (空なら、尋ねない)。</summary>
        public IReadOnlyList<string> Questions { get; set; } = [];

        public string? Banner { get; set; }

        public string? Notice { get; set; }

        public IReadOnlyList<ConnectionSettings> Seen
        {
            get
            {
                lock (_gate)
                {
                    return [.. _seen];
                }
            }
        }

        public IReadOnlyList<string> Answers
        {
            get
            {
                lock (_gate)
                {
                    return [.. _answers];
                }
            }
        }

        public ISftpSession Create(ConnectionSettings settings)
        {
            lock (_gate)
            {
                _seen.Add(settings);
            }

            return new Session(this, settings, inner.Create(settings));
        }

        private sealed class Session(AskingRemote owner, ConnectionSettings settings, ISftpSession inner) : ISftpSession
        {
            private bool _asked;

            public bool IsConnected => inner.IsConnected;

            public HostKeyInfo? HostKey => inner.HostKey;

            public string? InitialDirectory => inner.InitialDirectory;

            public bool LastListingWasPipelined => inner.LastListingWasPipelined;

            public ListingMeasurement? LastListing => inner.LastListing;

            public bool UsedInteractiveInput => _asked;

            public async Task ConnectAsync(CancellationToken cancellationToken)
            {
                await inner.ConnectAsync(cancellationToken);

                // Core の実物と同じく、質問は通信のスレッド (画面のスレッドではない) から尋ねる。
                await Task.Run(
                    () =>
                    {
                        if (owner.Banner is { } banner)
                        {
                            settings.AuthenticationNoticeHandler?.Invoke(new AuthenticationNotice(banner, IsBanner: true));
                        }

                        if (owner.Notice is { } notice)
                        {
                            settings.AuthenticationNoticeHandler?.Invoke(new AuthenticationNotice(notice, IsBanner: false));
                        }

                        var questions = owner.Questions;
                        for (var i = 0; i < questions.Count; i++)
                        {
                            if (settings.InteractivePromptHandler is not { } ask || !settings.Attended)
                            {
                                throw new SftpInteractionRequiredException($"認証の入力が必要です。サーバーの質問「{questions[i]}」には、自動では答えられません。", InteractionRequiredReason.Unattended, questions[i]);
                            }

                            var prompt = new InteractivePrompt(string.Empty, questions[i], false)
                            {
                                CancellationToken = cancellationToken,
                                Index = i + 1,
                                Count = questions.Count,
                                Kind = InteractivePromptKind.OneTimeCode,
                                Timeout = settings.InteractiveAnswerTimeout,
                            };
                            if (ask(prompt) is not { } answer)
                            {
                                throw new SftpInteractionRequiredException($"認証の入力が必要です。質問「{questions[i]}」への入力が取り消されました。", InteractionRequiredReason.Cancelled, questions[i]);
                            }

                            _asked = true;
                            lock (owner._gate)
                            {
                                owner._answers.Add(answer);
                            }
                        }
                    },
                    cancellationToken);
            }

            public IAsyncEnumerable<RemoteEntry> ListDirectoryAsync(string path, int pipelineDepth, CancellationToken cancellationToken) =>
                inner.ListDirectoryAsync(path, pipelineDepth, cancellationToken);

            public Task<RemoteEntry?> GetAttributesAsync(string path, CancellationToken cancellationToken) => inner.GetAttributesAsync(path, cancellationToken);

            public Task<RemoteEntry?> GetTargetAttributesAsync(string path, CancellationToken cancellationToken) => inner.GetTargetAttributesAsync(path, cancellationToken);

            public Task DownloadAsync(string path, Stream output, CancellationToken cancellationToken) => inner.DownloadAsync(path, output, cancellationToken);

            public Task<byte[][]?> ReadRangesAsync(string path, IReadOnlyList<(long Offset, int Length)> ranges, CancellationToken cancellationToken) =>
                inner.ReadRangesAsync(path, ranges, cancellationToken);

            public ValueTask DisposeAsync() => inner.DisposeAsync();
        }
    }
}
