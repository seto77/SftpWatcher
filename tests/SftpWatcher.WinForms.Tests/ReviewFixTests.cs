using SftpWatcher.Core;
using SftpWatcher.Core.Tests;
using Xunit;

namespace SftpWatcher.WinForms.Tests;

/// <summary>
/// 通しの点検で挙がった、画面まわりの問題の再現と、直したことの確認
/// (小窓に出している Run と再開される Run の食い違い、開始を拒む設定、記録を書けないことの知らせ、など)。
/// </summary>
public sealed class ReviewFixTests : IDisposable
{
    private readonly TempDirectory _dir = new();
    private readonly FakeRemote _remote = new();

    public void Dispose() => _dir.Dispose();

    private string SettingsFile => _dir.File("settings.json");
    private string RecordFile => _dir.File("runtime.json");
    private string Local => Path.Combine(_dir.Path, "data");

    private AppSettings BaseSettings(string remotePath) => new()
    {
        Host = "fake", Port = 22, UserName = "u", RemotePath = remotePath, LocalDirectory = Local, LocalSubfolder = true,
        ScanIntervalSeconds = 1, StabilitySeconds = 0.1, SavePassword = true,
    };

    private void WriteSettings(string remotePath = "/data/runA", Action<AppSettings>? configure = null)
    {
        var settings = BaseSettings(remotePath);
        configure?.Invoke(settings);

        // パスワードとホスト鍵は登録済み (開始のときに、入力や照合の画面が出ない状態)。
        settings.SetPassword("pw");
        settings.TrustFingerprint("SHA256:fakefingerprint");
        Assert.True(new SettingsStore(SettingsFile).Commit(settings).Ok);
    }

    /// <summary>小窓を、画面に出さずに作る。確認の画面は、すべて記録して決めた答えを返すものに差し替える。</summary>
    private sealed class Window : IDisposable
    {
        public Window(ReviewFixTests owner, RunRecordStore? records = null)
        {
            Store = new SettingsStore(owner.SettingsFile);
            Form = new MainForm(owner._remote, Store, records ?? new RunRecordStore(owner.RecordFile), owner._dir.File("logs"));
            Form.AskRunChoice = question =>
            {
                Questions.Add(question);
                return NextChoice;
            };
            Form.AskStartInNewDestination = (_, _) => true;
            Form.AskStartWithoutRecord = _ => true;
            Form.ShowProblem = Problems.Add;
        }

        public SettingsStore Store { get; }
        public MainForm Form { get; }
        public List<MainForm.RunChoiceQuestion> Questions { get; } = [];
        public List<string> Problems { get; } = [];
        public MainForm.RunChoice NextChoice { get; set; } = MainForm.RunChoice.Cancel;

        public string? RunningRemote => Form.Controller is { } c && c.State is not (WatcherState.Stopped or WatcherState.Error) ? c.Options.RemoteDirectory : null;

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
                    Assert.Fail("時間内に条件が成り立ちませんでした: " + what);
                }

                Thread.Sleep(10);
            }
        }

        public void Wait(Task task, string what) => Until(() => task.IsCompleted, what);

        public void Start() => Wait(Form.StartAsync(), "開始の処理");

        public void Stop()
        {
            Wait(Form.StopWatchingAsync(), "停止");
            Assert.Equal(WatcherState.Stopped, Form.Controller!.State);
        }

        public void Dispose()
        {
            if (Form.Controller is { } controller)
            {
                controller.StopAsync(force: true).Wait(TimeSpan.FromSeconds(10));
            }

            Form.Dispose();
        }
    }

    private RunRecord Record()
    {
        var load = new RunRecordStore(RecordFile).Load();
        Assert.Equal(RunRecordLoadKind.Loaded, load.Kind);
        return load.Record;
    }

    /// <summary>前回の Run が A の記録を作る (A を始めて、停止の操作をしないまま終わる)。</summary>
    private void LeaveInterruptedRun(string remotePath)
    {
        WriteSettings(remotePath);
        using var first = new Window(this);
        first.Start();
        first.Until(() => File.Exists(RecordFile) && Record().LastRun?.LastScanUtc is not null, "記録への書き込み");
    }

    // ---------------------------------------------------------------- 1. 小窓に出している Run と、再開される Run

    [Fact]
    public void 前回の_Run_を再開して止めた後の再開は_黙って保存してある設定の_Run_を始めない() => Sta.Run(() =>
    {
        // 前回の Run は A。アプリを閉じている間に、保存してある設定は B になっていた。
        LeaveInterruptedRun("/data/runA");
        WriteSettings("/data/runB");

        using var window = new Window(this);
        window.Form.Tick();
        Assert.Equal("/data/runA", window.Form.Context.RemoteDirectory);

        // 起動時の選択で、前回の Run (A) を再開する。
        window.NextChoice = MainForm.RunChoice.Shown;
        window.Start();
        Assert.Equal("/data/runA", window.RunningRemote);
        Assert.Single(window.Questions);

        // 止める。小窓は A を表示したまま。
        window.Stop();
        window.Form.Tick();
        Assert.Equal("/data/runA", window.Form.Context.RemoteDirectory);
        Assert.Equal("この Run を再開", window.Form.StartButtonText);

        // 設定を触らずに [この Run を再開]。どちらで始めるかを確かめずに、B を始めてはいけない。
        window.NextChoice = MainForm.RunChoice.Cancel;
        window.Start();
        Assert.Null(window.RunningRemote);
        Assert.Equal(2, window.Questions.Count);
        Assert.False(window.Questions[1].FromRecord);
        Assert.Equal("/data/runA", window.Questions[1].Shown.RemoteDirectory);
        Assert.Equal("/data/runB", window.Questions[1].Saved.RemoteDirectory);

        // 「この Run」を選べば、表示していた A が再開される。
        window.NextChoice = MainForm.RunChoice.Shown;
        window.Start();
        Assert.Equal("/data/runA", window.RunningRemote);
        window.Until(() => Record().LastRun!.State == RunEndState.Running, "再開の記録");
        Assert.Equal("/data/runA", Record().LastRun!.Target.RemoteDirectory);

        // 「保存してある設定」を明示して選んだときだけ、B が始まる。小窓の表示も B になる。
        window.Stop();
        window.NextChoice = MainForm.RunChoice.Saved;
        window.Start();
        Assert.Equal("/data/runB", window.RunningRemote);
        window.Form.Tick();
        Assert.Equal("/data/runB", window.Form.Context.RemoteDirectory);

        // B を始めた後は、設定と同じ Run なので、止めて再開するのに確認は要らない。
        window.Stop();
        var asked = window.Questions.Count;
        window.Start();
        Assert.Equal("/data/runB", window.RunningRemote);
        Assert.Equal(asked, window.Questions.Count);
    });

    [Fact]
    public void 止まっている間は_保存してある設定が小窓の_Run_と違うことを知らせる() => Sta.Run(() =>
    {
        LeaveInterruptedRun("/data/runA");
        WriteSettings("/data/runB");
        using var window = new Window(this);
        window.NextChoice = MainForm.RunChoice.Shown;
        window.Start();
        window.Stop();
        window.Form.Tick();

        Assert.StartsWith("保存してある設定が、この Run と違っています。", window.Form.View.NoticeLine);
        Assert.True(window.Form.View.NoticeWarning);
    });

    [Fact]
    public void 取得の結果を変える条件だけが違うときも_どちらを使うかを尋ねる() => Sta.Run(() =>
    {
        // 前回の Run と、取得元・保存先は同じ。期待サイズと自動の取り直しだけが違う。
        LeaveInterruptedRun("/data/runA");
        WriteSettings("/data/runA", s =>
        {
            s.ExpectedFileSize = 29495296;
            s.AutoRefetchChanged = false;
        });

        using var window = new Window(this);
        window.Form.Tick();
        Assert.StartsWith("保存してある設定が、前回の Run と違っています。", window.Form.View.NoticeLine);

        window.NextChoice = MainForm.RunChoice.Shown;
        window.Start();
        var question = Assert.Single(window.Questions);
        Assert.Equal(["期待サイズ", "取得後に変わった画像の自動の取り直し"], question.Differences.Select(d => d.Label));
        Assert.Equal(("指定なし", "29,495,296 バイト"), (question.Differences[0].This, question.Differences[0].Other));
        Assert.Equal(("する", "しない"), (question.Differences[1].This, question.Differences[1].Other));

        // 前回の Run の条件で始まっている。
        Assert.Null(window.Form.Controller!.Options.ExpectedFileSize);
        Assert.True(window.Form.Controller.Options.AutoRefetchChanged);
    });

    [Fact]
    public void 止めた後に設定を変えて保存したら_新しい設定の_Run_を表示して始める() => Sta.Run(() =>
    {
        WriteSettings("/data/runA");
        using var window = new Window(this);
        window.Start();
        window.Stop();

        // 表示だけを変えて保存しても、止めた Run の表示は変わらない。
        var before = RunTarget.FromSettings(window.Store.Current);
        var display = window.Store.Current.Clone();
        display.AlwaysOnTop = true;
        Assert.True(window.Store.Commit(display).Ok);
        window.Wait(window.Form.OnSettingsSavedAsync(before), "設定の反映");
        window.Form.Tick();
        Assert.Equal("/data/runA", window.Form.Context.RemoteDirectory);
        Assert.Equal("この Run を再開", window.Form.StartButtonText);

        // 取得元を変えて保存した (利用者が、いま、別の Run を指定した)。小窓は新しい設定の Run を表示し、[監視開始] で始まる。
        before = RunTarget.FromSettings(window.Store.Current);
        var changed = window.Store.Current.Clone();
        changed.RemotePath = "/data/runB";
        Assert.True(window.Store.Commit(changed).Ok);
        window.Wait(window.Form.OnSettingsSavedAsync(before), "設定の反映");
        window.Form.Tick();
        Assert.Null(window.Form.Controller);
        Assert.Equal("/data/runB", window.Form.Context.RemoteDirectory);
        Assert.Equal("監視開始", window.Form.StartButtonText);

        window.Start();
        Assert.Equal("/data/runB", window.RunningRemote);
        Assert.Empty(window.Questions);
    });

    [Fact]
    public void 監視中に開く設定画面は_いま動いている_Run_を表示する() => Sta.Run(() =>
    {
        LeaveInterruptedRun("/data/runA");
        WriteSettings("/data/runB", s => s.FilePattern = "*.tif");
        using var window = new Window(this);
        window.NextChoice = MainForm.RunChoice.Shown;
        window.Start();
        Assert.Equal("/data/runA", window.RunningRemote);

        using var dialog = window.Form.CreateSettingsDialog();

        // 接続・取得元・保存先・取得条件は、動いている Run (A) のもの。読み取り専用。
        var remote = dialog.Find<TextBox>("txtRemote");
        Assert.Equal("/data/runA", remote.Text);
        Assert.True(remote.ReadOnly);
        Assert.Equal("*.img", dialog.Find<TextBox>("txtPattern").Text);
        Assert.Equal(Path.Combine(Local, "runA"), dialog.Find<TextBox>("txtEffective").Text);
        Assert.Contains("保存してある設定とは違います", dialog.Find<Label>("lblBanner").Text);

        // 「表示」を変えて保存しても、保存してある設定 (B) のほかの項目は書き換えない。
        dialog.Find<CheckBox>("chkAlwaysOnTop").Checked = true;
        Assert.True(dialog.TrySave(out _)!.Ok);
        var saved = new SettingsStore(SettingsFile).Load().Settings;
        Assert.True(saved.AlwaysOnTop);
        Assert.Equal("/data/runB", saved.RemotePath);
        Assert.Equal("*.tif", saved.FilePattern);
    });

    // ---------------------------------------------------------------- 4. 画像ビューアが見つからないだけで、開始を拒まない

    [Fact]
    public void 画像を開くアプリが見つからなくても_監視は始められる() => Sta.Run(() =>
    {
        // 昨日まで在ったビューアが、移動されて無くなっている。
        WriteSettings("/data/runA", s => s.ViewerPath = _dir.File("moved-viewer.exe"));
        using var window = new Window(this);
        window.Start();

        Assert.Empty(window.Problems);
        Assert.Equal("/data/runA", window.RunningRemote);

        // ビューアが無いことは、[最新画像を開く] を押したときに知らせる。
        Assert.Contains("見つかりません", window.Form.ViewerProblem());
    });

    // ---------------------------------------------------------------- 5. 記録を書けないことを、監視中も出す

    [Fact]
    public void 前回の_Run_の記録を書けないことを_監視中も知らせる() => Sta.Run(() =>
    {
        WriteSettings("/data/runA");

        // 記録を置くはずのフォルダの名前で、ファイルが在る (書けない)。
        var blocker = _dir.File("profile");
        File.WriteAllText(blocker, "x");
        var records = new RunRecordStore(Path.Combine(blocker, "runtime.json"));
        using var window = new Window(this, records);
        window.Start();
        window.Until(() => records.WriteProblem is not null, "記録の書き込みの失敗");
        window.Form.Tick();

        Assert.True(window.Form.View.Running);
        Assert.Contains(window.Form.View.Notices, n => n.StartsWith("前回の Run の記録を保存できません", StringComparison.Ordinal));
        Assert.Contains("まだ 1 度も保存できていません", string.Join("\n", window.Form.View.Notices));
        Assert.False(records.IsPersisted);

        // 書けるようになれば、知らせは消える。
        File.Delete(blocker);
        records.RetryWrite();
        window.Until(() => records.IsPersisted, "記録の書き込み");
        window.Form.Tick();
        Assert.DoesNotContain(window.Form.View.Notices, n => n.StartsWith("前回の Run の記録を保存できません", StringComparison.Ordinal));
        Assert.NotNull(records.LastWrittenUtc);
    });

    [Fact]
    public void 止めた後に書けなかった記録は_書けるようになったら_終了を待たずに書く() => Sta.Run(() =>
    {
        WriteSettings("/data/runA");
        _remote.Put("a.img", 100);
        var folder = _dir.File("profile");
        var records = new RunRecordStore(Path.Combine(folder, "runtime.json"));
        using var window = new Window(this, records);
        window.Start();
        window.Until(() => records.IsPersisted && records.LastWrittenUtc is not null, "開始の記録");

        // 止める直前から、記録を書けなくなる (記録のファイルを、ほかのプログラムが開いたままにしている)。
        string recordFile = records.Path;
        using (new FileStream(recordFile, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            window.Stop();
            window.Until(() => records.WriteProblem is not null, "記録の書き込みの失敗");
            window.Form.Tick();
            Assert.Contains(window.Form.View.Notices, n => n.StartsWith("前回の Run の記録を保存できません", StringComparison.Ordinal));
        }

        // 書けるようになった。止まっている間は、時刻の更新による次の書き込みが来ないが、間を置いて書き直す
        // (書けないままだと、終了の前に電源が落ちたときに、次の起動で「利用者が停止」ではなく「中断」と出る)。
        window.Until(() => records.IsPersisted, "記録の書き直し", timeoutMs: 15000);
        window.Form.Tick();
        Assert.DoesNotContain(window.Form.View.Notices, n => n.StartsWith("前回の Run の記録を保存できません", StringComparison.Ordinal));
        var load = new RunRecordStore(recordFile).Load();
        Assert.Equal(RunRecordLoadKind.Loaded, load.Kind);
        Assert.Equal(RunEndState.UserStopped, load.Record.LastRun!.State);
    });

    // ---------------------------------------------------------------- 6. 「今回だけ」の設定を、ホスト鍵の登録で保存しない

    [Fact]
    public void 今回だけ使う設定は_ホスト鍵を登録しても保存されない()
    {
        WriteSettings("/data/runA");
        var store = new SettingsStore(SettingsFile);
        store.Load();

        // 保存に失敗して、「保存せずに、今回だけこの設定を使う」を選んだ。
        File.SetAttributes(SettingsFile, FileAttributes.ReadOnly);
        var draft = store.Current.Clone();
        draft.RemotePath = "/data/only-this-time";
        draft.SavePassword = false;
        draft.SetPassword(string.Empty);
        Assert.False(store.Commit(draft).Ok);
        store.UseWithoutSaving(draft);
        File.SetAttributes(SettingsFile, FileAttributes.Normal);

        // そのあと、監視開始のときに初めてのホスト鍵を照合して登録した (設定ファイルは、また書けるようになっている)。
        Assert.True(store.TrustHostKey("other:22", "SHA256:new").Ok);

        // ファイルに足されるのは、その鍵だけ。「今回だけ」の内容は保存されない。
        var saved = new SettingsStore(SettingsFile).Load().Settings;
        Assert.Equal(["SHA256:new"], saved.TrustedHostKeys["other:22"]);
        Assert.Equal("/data/runA", saved.RemotePath);
        Assert.True(saved.SavePassword);
        Assert.Equal("pw", saved.GetPassword());

        // この起動の間は、「今回だけ」の設定に鍵が足された状態で動く。保存していないことも覚えている。
        Assert.Equal("/data/only-this-time", store.Current.RemotePath);
        Assert.Equal(["SHA256:new"], store.Current.TrustedHostKeys["other:22"]);
        Assert.False(store.CurrentIsSaved);
    }
}
