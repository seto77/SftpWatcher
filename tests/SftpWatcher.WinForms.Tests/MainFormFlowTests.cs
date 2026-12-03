using SftpWatcher.Core;
using SftpWatcher.Core.Tests;
using Xunit;

namespace SftpWatcher.WinForms.Tests;

/// <summary>
/// 小窓の操作の流れ (開始・停止・前回の Run の再開) を、偽のサーバーと一時フォルダで確かめる。
/// 画面には出さず、ボタンの処理の本体を直接呼ぶ。確認の画面 (Windows の標準のダイアログ) は通らない経路だけを扱う。
/// </summary>
public sealed class MainFormFlowTests : IDisposable
{
    private readonly TempDirectory _dir = new();
    private readonly FakeRemote _remote = new();

    public void Dispose() => _dir.Dispose();

    private string SettingsFile => _dir.File("settings.json");
    private string RecordFile => _dir.File("runtime.json");
    private string Local => Path.Combine(_dir.Path, "data");

    private void WriteSettings(string remotePath = "/data/run1")
    {
        var settings = new AppSettings
        {
            Host = "fake", Port = 22, UserName = "u", RemotePath = remotePath, LocalDirectory = Local, LocalSubfolder = true,
            ScanIntervalSeconds = 1, StabilitySeconds = 0.1, SavePassword = true,
        };

        // パスワードとホスト鍵は登録済み (開始のときに、入力や照合の画面が出ない状態)。
        settings.SetPassword("pw");
        settings.TrustFingerprint("SHA256:fakefingerprint");
        Assert.True(new SettingsStore(SettingsFile).Commit(settings).Ok);
    }

    private MainForm Open() => new(_remote, new SettingsStore(SettingsFile), new RunRecordStore(RecordFile), _dir.File("logs"));

    private RunRecord Record()
    {
        var load = new RunRecordStore(RecordFile).Load();
        Assert.Equal(RunRecordLoadKind.Loaded, load.Kind);
        return load.Record;
    }

    /// <summary>画面のスレッドの処理を進めながら、条件が成り立つのを待つ。</summary>
    private static void Until(MainForm form, Func<bool> condition, string what, int timeoutMs = 20000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (true)
        {
            Application.DoEvents();
            form.Tick();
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

    private static void Wait(MainForm form, Task task, string what) => Until(form, () => task.IsCompleted, what);

    private static void Shutdown(MainForm form)
    {
        if (form.Controller is { } controller)
        {
            controller.StopAsync(force: true).Wait(TimeSpan.FromSeconds(10));
        }

        form.Dispose();
    }

    [Fact]
    public void 起動した直後は_設定の対象を表示して止まっている() => Sta.Run(() =>
    {
        WriteSettings();
        using var form = Open();
        form.Tick();

        Assert.Null(form.Controller);
        Assert.Equal(StatusKind.Stopped, form.View.Kind);
        Assert.Equal("停止中", form.View.Headline);
        Assert.Equal("run1", form.View.RunName);
        Assert.Equal("取得元", form.View.SourceCaption);
        Assert.Equal("/data/run1", form.Context.RemoteDirectory);
        Assert.Equal(Path.Combine(Local, "run1"), form.Context.LocalDirectory);
        Assert.Equal("監視開始", form.StartButtonText);

        // 表示するだけでは、記録も設定も書かない。
        Assert.False(File.Exists(RecordFile));
    });

    [Fact]
    public void 詳細を開いたときのログの欄は_ログをまとめる行を足す前と同じ高さ() => Sta.Run(() =>
    {
        WriteSettings();
        using var form = Open();
        form.CreateControl();
        form.ShowDetails(true);
        form.PerformLayout();
        var log = form.Find<TextBox>("txtLog");
        var scale = form.DeviceDpi / 96f;

        // 前の既定 (詳細 380、[ログをまとめる] の行なし) では、ログの欄は 380 - 余白 12 - 詳しい内容 196 - ボタンの行 32 = 140 だった。
        Assert.InRange(log.Height, (int)(140 * scale) - 3, (int)(140 * scale) + 3);
        Assert.Equal(380 + MainForm.LogBarHeight, MainForm.DefaultDetailsHeight);
        Assert.Equal(260 + MainForm.LogBarHeight, MainForm.MinimumDetailsHeight);

        // 前の版の記録 (配置の版なし) の高さには、行の分を足して戻す。いまの版の記録は、そのまま。
        Assert.Equal(380 + MainForm.LogBarHeight, MainForm.RestoredDetailsHeight(new WindowInfo { DetailsHeight = 380 }));
        Assert.Equal(500, MainForm.RestoredDetailsHeight(new WindowInfo { DetailsHeight = 500, DetailsLayout = WindowInfo.CurrentDetailsLayout }));
        Assert.Equal(MainForm.DefaultDetailsHeight, MainForm.RestoredDetailsHeight(new WindowInfo()));
        Assert.Equal(MainForm.MinimumDetailsHeight, MainForm.RestoredDetailsHeight(new WindowInfo { DetailsHeight = 100, DetailsLayout = WindowInfo.CurrentDetailsLayout }));
    });

    [Fact]
    public void WinSCP_に戻すための情報のボタンは_平易な言葉で_文字が収まり_ほかのボタンと重ならない() => Sta.Run(() =>
    {
        WriteSettings();
        using var form = Open();
        form.CreateControl();
        form.ShowDetails(true);
        form.PerformLayout();

        var copy = form.Find<Button>("btnCopyHandover");
        Assert.Equal("WinSCP に戻すための情報をコピー", copy.Text);
        Assert.True(TextRenderer.MeasureText(copy.Text, copy.Font).Width <= copy.Width - 6, "ボタンの文字が切れます。");
        var bar = new[] { copy, form.Find<Button>("btnCorrections"), form.Find<Button>("btnOpenReplaced") };
        for (var i = 1; i < bar.Length; i++)
        {
            Assert.True(bar[i - 1].Right <= bar[i].Left, $"{bar[i - 1].Name} と {bar[i].Name} が重なっています。");
        }

        Assert.True(bar[^1].Right <= copy.Parent!.ClientSize.Width);

        // 下の行: [ログをまとめる] [説明書を開く] [このソフトについて] と版の表示。
        var bottom = new Control[] { form.Find<Button>("btnBundleLogs"), form.Find<Button>("btnManual"), form.Find<Button>("btnAbout"), form.Find<Label>("lblBundle") };
        for (var i = 1; i < bottom.Length; i++)
        {
            Assert.True(bottom[i - 1].Right <= bottom[i].Left, $"{bottom[i - 1].Name} と {bottom[i].Name} が重なっています。");
        }

        foreach (var button in bottom.OfType<Button>())
        {
            Assert.True(TextRenderer.MeasureText(button.Text, button.Font).Width <= button.Width - 6, $"{button.Name} の文字が切れます。");
        }

        Assert.True(bottom[^1].Right <= bottom[0].Parent!.ClientSize.Width);

        // 利用者が読む所 (画面の部品の文字、状態と対処の一覧) には「切り戻し」を出さない。
        foreach (var control in All(form))
        {
            Assert.DoesNotContain("切り戻し", control.Text, StringComparison.Ordinal);
        }

        Assert.DoesNotContain("切り戻し", StatusHelp.MarkdownTable(), StringComparison.Ordinal);

        static IEnumerable<Control> All(Control root)
        {
            foreach (Control child in root.Controls)
            {
                yield return child;
                foreach (var grandchild in All(child))
                {
                    yield return grandchild;
                }
            }
        }
    });

    [Fact]
    public void 開始を連打しても_監視は_1_つしか始まらない() => Sta.Run(() =>
    {
        WriteSettings();
        _remote.Put("a.img", 100);
        var settingsBefore = File.ReadAllBytes(SettingsFile);
        var form = Open();
        try
        {
            // 1 回目の準備が終わる前に、2 回目・3 回目が届く。
            var first = form.StartAsync();
            var second = form.StartAsync();
            var third = form.StartAsync();
            Wait(form, Task.WhenAll(first, second, third), "開始の処理");
            var controller = form.Controller;
            Assert.NotNull(controller);
            Until(form, () => controller!.GetStatus().Counts.Completed == 1, "最初の取得");

            // 監視中にもう一度押しても、作り直さない。
            Wait(form, form.StartAsync(), "監視中の開始");
            Assert.Same(controller, form.Controller);

            // 接続は、監視用 1 本 + 転送用 1 本だけ。
            Assert.Equal(2, _remote.Connects);
            Assert.Equal(StatusKind.Watching, form.View.Kind);
            Assert.Equal("この Run を再開", form.StartButtonText);

            // 開始が受理された時点で、この Run が記録されている。秘密は入っていない。
            Until(form, () => File.Exists(RecordFile) && Record().LastRun?.LastScanUtc is not null, "記録への書き込み");
            var run = Record().LastRun!;
            Assert.Equal(RunEndState.Running, run.State);
            Assert.Equal("u@fake:22", run.Target.Identity);
            Assert.Equal("/data/run1", run.Target.RemoteDirectory);
            Assert.Equal(Path.Combine(Local, "run1"), run.Target.LocalDirectory);
            Assert.DoesNotContain("\"pw\"", File.ReadAllText(RecordFile));

            // 開始しても、設定ファイルは書き換えない。
            Assert.Equal(settingsBefore, File.ReadAllBytes(SettingsFile));
        }
        finally
        {
            Shutdown(form);
        }
    });

    [Fact]
    public void 保存先に書けずに待機している間は_監視中にも停止にも化けず_停止を押せる() => Sta.Run(() =>
    {
        WriteSettings();
        using var form = Open();
        var options = new WatchOptions
        {
            Connection = new ConnectionSettings { Host = "fake", UserName = "u", Password = "pw" },
            RemoteDirectory = "/data/run1",
            LocalDirectory = Path.Combine(Local, "run1"),
        };
        var status = new WatcherStatus
        {
            State = WatcherState.DestinationUnavailable,
            Detail = "保存先 E:\\data に書けません (デバイスの準備ができていません)",
            DirectoryState = RemoteDirectoryState.Ok,
            Counts = default(TrackerCounts) with { Completed = 120, Queued = 3, Tracked = 123 },
            LastSuccessfulScanUtc = DateTime.UtcNow.AddSeconds(-30),
            ScanSucceededThisConnection = true,
        };
        form.ShowDemo(status, options, compact: false, details: false);
        form.Tick();

        var view = form.View;
        Assert.Equal(StatusKind.Attention, view.Kind);
        Assert.Equal("要対応　保存先に書き込めません", view.Headline);
        Assert.StartsWith("！ 要対応 run1", view.Title);
        Assert.StartsWith("保存先に書き込めないので、取得を待っています。  元の保存先に書き込めるようになると、自動で取得を再開します。", view.NoticeLine);
        Assert.EndsWith("理由: 保存先 E:\\data に書けません (デバイスの準備ができていません)。", view.NoticeLine);
        Assert.True(view.Running);      // [停止…] を出す (止まってはいない)
        Assert.False(view.Stopping);
        Assert.Equal(string.Empty, view.CalmLine);
        Assert.Contains("状態: 保存先に書けないので待機中", StatusPresenter.Handover(status, form.Context, DateTime.UtcNow));
        Assert.Equal("この Run を再開", form.StartButtonText);
    });

    [Fact]
    public void まだ取得していない画像の名前は_詳細を開いたときとコピーのときだけ読む() => Sta.Run(() =>
    {
        WriteSettings();
        _remote.Put("a.img", 100);
        var form = Open();
        try
        {
            form.ShowDetails(false);
            Wait(form, form.StartAsync(), "開始");
            var controller = form.Controller!;
            Until(form, () => controller.GetStatus().Counts.Completed == 1, "最初の取得");

            // 画面の更新 (0.5 秒ごと) では読まない。
            for (var i = 0; i < 10; i++)
            {
                form.Tick();
            }

            Assert.Equal(0, form.NotFetchedReads);

            // [詳細・ログ] を開くと 1 回だけ読む。開いている間の更新では読み直さない。
            form.ShowDetails(true);
            for (var i = 0; i < 10; i++)
            {
                form.Tick();
            }

            Assert.Equal(1, form.NotFetchedReads);
            Assert.Contains("まだ取得していない画像: なし", form.View.Details);

            // コピーは、押した時点で読み直す。
            Assert.Contains("まだ取得していない画像: なし", form.HandoverText());
            Assert.Equal(2, form.NotFetchedReads);

            // 閉じて開き直すと、読み直す。
            form.ShowDetails(false);
            form.Tick();
            form.ShowDetails(true);
            form.Tick();
            form.Tick();
            Assert.Equal(3, form.NotFetchedReads);
        }
        finally
        {
            Shutdown(form);
        }
    });

    [Fact]
    public void 停止処理の途中の開始は受け付けず_止まった後は続きから再開できる() => Sta.Run(() =>
    {
        WriteSettings();
        _remote.Put("a.img", 100);
        _remote.Put("b.img", 100);
        var form = Open();
        try
        {
            Wait(form, form.StartAsync(), "開始");
            var first = form.Controller!;
            Until(form, () => first.GetStatus().Counts.Completed == 2, "最初の取得");
            var firstRun = Record().LastRun!.RunId;

            // 停止を始めた直後 (止まり切る前) に、開始が押される。
            // 転送中のものが無いと、停止は StopWatchingAsync の中 (状況を読む待ちの間) に終わってしまうことがある。
            // そのときは「止まり切る前」ではないので、開始は押さない (押せば、正しく新しい監視が始まる)。
            var stopping = form.StopWatchingAsync();
            var ignored = stopping.IsCompleted ? Task.CompletedTask : form.StartAsync();
            Wait(form, Task.WhenAll(stopping, ignored), "停止");
            Assert.Same(first, form.Controller);
            Assert.Equal(WatcherState.Stopped, first.State);

            // 表示は、次の更新 (0.5 秒ごと) で読み直す。状況を読む待ちの間 (STA のスレッドの待ちは、画面の知らせを処理する) に
            // 停止の続きが割り込むと、その回の表示は、読み始めた時点の「停止処理中」になることがある (次の更新で直る)。
            form.Tick();
            Assert.Equal("停止中　利用者が停止", form.View.Headline);

            // 利用者が止めたことと、最後の時刻が記録に残る。
            Until(form, () => Record().LastRun!.State == RunEndState.UserStopped, "停止の記録");
            var stopped = Record().LastRun!;
            Assert.Equal(firstRun, stopped.RunId);
            Assert.NotNull(stopped.EndedUtc);
            Assert.NotNull(stopped.LastScanUtc);

            // 止まった後の [この Run を再開]: 新しい監視が始まり、取得済みの画像は取り直さない。
            var downloads = _remote.Downloads;
            _remote.Put("c.img", 100);
            Wait(form, form.StartAsync(), "再開");
            var second = form.Controller!;
            Assert.NotSame(first, second);
            Until(form, () => second.GetStatus().Counts.Completed == 3, "続きの取得");
            Assert.Equal(downloads + 1, _remote.Downloads);

            Until(form, () => Record().LastRun!.State == RunEndState.Running, "再開の記録");
            Assert.NotEqual(firstRun, Record().LastRun!.RunId);
        }
        finally
        {
            Shutdown(form);
        }
    });

    [Fact]
    public void 中断された_Run_は_次の起動で前回と明記して表示し_1_回の操作で再開できる() => Sta.Run(() =>
    {
        WriteSettings();
        _remote.Put("a.img", 100);
        _remote.Put("b.img", 100);

        // 1 回目の起動: 監視中に、停止の操作をしないまま終わる (電源断・強制終了)。
        var crashed = Open();
        Wait(crashed, crashed.StartAsync(), "開始");
        Until(crashed, () => crashed.Controller!.GetStatus().Counts.Completed == 2, "最初の取得");
        Until(crashed, () => File.Exists(RecordFile) && Record().LastRun?.LastScanUtc is not null, "記録への書き込み");
        Shutdown(crashed);
        var interrupted = Record().LastRun!;
        Assert.Equal(RunEndState.Running, interrupted.State);

        // 2 回目の起動: 自動では再開しない。前回の対象と、最後の正常走査の時刻を「前回」と明記して見せる。
        var downloads = _remote.Downloads;
        var connects = _remote.Connects;
        var form = Open();
        try
        {
            form.Tick();
            Assert.Null(form.Controller);
            Assert.Equal(connects, _remote.Connects);
            Assert.Equal(StatusKind.Stopped, form.View.Kind);
            Assert.Equal("停止中　前回は中断", form.View.Headline);
            Assert.Equal("前回の取得元", form.View.SourceCaption);
            Assert.Equal("前回の保存先", form.View.DestCaption);
            Assert.StartsWith("前回のサーバー確認 ", form.View.ScanClock);
            Assert.EndsWith("(記録時点)", form.View.ScanClock);
            Assert.Equal("/data/run1", form.Context.RemoteDirectory);
            Assert.Equal(Path.Combine(Local, "run1"), form.Context.LocalDirectory);
            Assert.Contains("停止の操作をしないまま終わっています", form.View.NoticeLine);
            Assert.Equal("この Run を再開", form.StartButtonText);

            // [この Run を再開] の 1 操作で再開する。取得済みの画像は取り直さず、止まっていた間に増えた画像を取得する。
            _remote.Put("c.img", 100);
            Wait(form, form.StartAsync(), "再開");
            Until(form, () => form.Controller?.GetStatus().Counts.Completed == 3, "続きの取得");
            Assert.Equal(downloads + 1, _remote.Downloads);
            Assert.Equal("取得元", form.View.SourceCaption);

            Until(form, () => Record().LastRun!.RunId != interrupted.RunId, "再開の記録");
            Assert.Equal(RunEndState.Running, Record().LastRun!.State);
        }
        finally
        {
            Shutdown(form);
        }
    });

    [Fact]
    public void 利用者が止めた_Run_は_次の起動でそう表示する() => Sta.Run(() =>
    {
        WriteSettings();
        _remote.Put("a.img", 100);
        var first = Open();
        Wait(first, first.StartAsync(), "開始");
        Until(first, () => first.Controller!.GetStatus().Counts.Completed == 1, "最初の取得");
        Wait(first, first.StopWatchingAsync(), "停止");
        Until(first, () => Record().LastRun!.State == RunEndState.UserStopped, "停止の記録");
        Shutdown(first);

        using var form = Open();
        form.Tick();
        Assert.Equal("停止中　前回は利用者が停止", form.View.Headline);
        Assert.False(form.View.NoticeWarning);
        Assert.Contains("[この Run を再開] で、前回の続きから取得します", form.View.NoticeLine);
    });

    [Fact]
    public void 保存してある設定が前回の_Run_と違うときは_そのことを知らせる() => Sta.Run(() =>
    {
        WriteSettings("/data/run1");
        var first = Open();
        Wait(first, first.StartAsync(), "開始");
        Until(first, () => File.Exists(RecordFile) && Record().LastRun?.LastScanUtc is not null, "記録への書き込み");
        Shutdown(first);

        // アプリを閉じている間に、設定ファイルだけが別の Run に変わっていた。
        WriteSettings("/data/run2");
        using var form = Open();
        form.Tick();

        // 表示するのは前回の Run (黙って、いまの設定の対象に切り替えない)。違っていることを、いちばん先に知らせる。
        Assert.Equal("/data/run1", form.Context.RemoteDirectory);
        Assert.True(form.Context.IsPrevious);
        Assert.StartsWith("保存してある設定が、前回の Run と違っています。", form.View.NoticeLine);
        Assert.True(form.View.NoticeWarning);
        Assert.Null(form.Controller);
    });

    [Fact]
    public void 前回の記録が壊れていたら_取得を始める前に知らせる() => Sta.Run(() =>
    {
        WriteSettings();
        File.WriteAllText(RecordFile, "{ broken");
        using var form = Open();
        form.Tick();

        Assert.Equal("停止中", form.View.Headline);
        Assert.False(form.Context.IsPrevious);
        Assert.Contains("前回の Run の記録を読めませんでした。", form.View.NoticeLine);
        Assert.Equal("監視開始", form.StartButtonText);
        Assert.Equal("{ broken", File.ReadAllText(RecordFile));
    });

    [Fact]
    public void 保存先を開くは_その保存先だけを開き_無いときに黙って上のフォルダを開かない() => Sta.Run(() =>
    {
        WriteSettings();
        var form = Open();
        try
        {
            form.Tick();
            var opened = new List<string>();
            var asked = new List<(string Directory, string? Parent)>();
            var openParent = false;
            form.OpenFolder = opened.Add;
            form.AskOpenParent = (directory, parent) =>
            {
                asked.Add((directory, parent));
                return openParent;
            };

            // まだ監視を始めていない: Run ごとのフォルダは、まだ無い。上のフォルダ (ほかの Run も入る) を、黙って開かない。
            var destination = Path.Combine(Local, "run1");
            Directory.CreateDirectory(Local);
            Wait(form, form.OpenDestinationAsync(), "保存先を開く");
            Assert.Empty(opened);
            Assert.Equal([(destination, Local)], asked);

            // 上のフォルダを開くのは、場所を見せたうえで、利用者が選んだときだけ。
            openParent = true;
            Wait(form, form.OpenDestinationAsync(), "保存先を開く");
            Assert.Equal([Local], opened);

            // 在るときは、そのフォルダそのものを開く (尋ねない)。
            Directory.CreateDirectory(destination);
            opened.Clear();
            asked.Clear();
            Wait(form, form.OpenDestinationAsync(), "保存先を開く");
            Assert.Equal([destination], opened);
            Assert.Empty(asked);
        }
        finally
        {
            Shutdown(form);
        }
    });

    [Fact]
    public void 取り直しを指示したら_結果が出るまで_確認中と表示する() => Sta.Run(() =>
    {
        // 自動の取り直しを止めた設定 (取得後に変わった画像は、利用者の指示を待つ)。
        var settings = new AppSettings
        {
            Host = "fake", Port = 22, UserName = "u", RemotePath = "/data/run1", LocalDirectory = Local, LocalSubfolder = true,
            ScanIntervalSeconds = 1, StabilitySeconds = 0.1, SavePassword = true, AutoRefetchChanged = false,
        };
        settings.SetPassword("pw");
        settings.TrustFingerprint("SHA256:fakefingerprint");
        Assert.True(new SettingsStore(SettingsFile).Commit(settings).Ok);
        _remote.Put("a.img", 100);
        var form = Open();
        try
        {
            Wait(form, form.StartAsync(), "開始");
            var controller = form.Controller!;
            Until(form, () => controller.GetStatus().Counts.Completed == 1, "最初の取得");

            // 取得した後で、サーバー側が変わった。
            _remote.Put("a.img", 300, DateTime.UtcNow.AddSeconds(5));
            Until(form, () => controller.GetChangedAfterCompletion().Count == 1, "変化の検出");
            Assert.Equal(0, form.Context.ManualRefetchPending);

            // [取り直す] を押した直後: 置き換わるまで 30 秒以上かかる。その間、確認中であることを先頭に出す。
            Assert.Equal(1, form.RequestRefetch(["a.img"]));
            form.Tick();
            Assert.Equal(1, form.Context.ManualRefetchPending);
            Assert.StartsWith("取り直しを指示した 1 件は、サーバー側の書き込みが落ち着いてから取得します", form.View.NoticeLine);
            Assert.False(form.View.NoticeWarning);

            // 対象にならなかった名前は、数えない。
            Assert.Equal(0, form.RequestRefetch(["no-such.img"]));
            form.Tick();
            Assert.Equal(1, form.Context.ManualRefetchPending);

            // 監視を止めたら、確認中の表示は残さない。
            Wait(form, form.StopWatchingAsync(), "停止");
            form.Tick();
            Assert.Equal(0, form.Context.ManualRefetchPending);
            Assert.DoesNotContain(form.View.Notices, n => n.Contains("確認中", StringComparison.Ordinal));
        }
        finally
        {
            Shutdown(form);
        }
    });

    // ---------------------------------------------------------------- 監視中は PC をスリープさせない

    private const uint Prevent = SleepGuard.Continuous | SleepGuard.SystemRequired;
    private const uint Release = SleepGuard.Continuous;

    /// <summary>Windows を呼ぶ代わりに、呼ばれた値を控える。</summary>
    private static (SleepGuard Guard, List<uint> Calls) FakeSleepGuard()
    {
        var calls = new List<uint>();
        return (new SleepGuard(flags =>
        {
            calls.Add(flags);
            return 0;
        }), calls);
    }

    [Fact]
    public void スリープの抑止は_変わったときだけ呼び_画面の消灯は妨げない()
    {
        var (guard, calls) = FakeSleepGuard();
        Assert.False(guard.Active);
        guard.Release();
        Assert.Empty(calls);

        Assert.True(guard.Update(true));
        Assert.False(guard.Update(true));
        Assert.True(guard.Active);

        // システムを動かし続ける指定だけ (画面を点けたままにする指定 0x2 は付けない)。
        Assert.Equal([0x80000001u], calls);

        guard.Release();
        guard.Release();
        Assert.False(guard.Active);
        Assert.Equal([0x80000001u, 0x80000000u], calls);
    }

    [Fact]
    public void 受信の速さは監視中だけ記録し_止めたら記録を止め_新しい監視で消す() => Sta.Run(() =>
    {
        WriteSettings();
        _remote.Put("a.img", 100);
        var form = Open();
        try
        {
            form.CreateControl();

            // 止まっている間は、記録しない。数字の欄は「-」、グラフには、監視を始めると描くことを出す。
            form.Tick();
            Assert.Equal(0, form.Speed.Count);
            Assert.Equal("受信 -", form.SpeedLine);
            Assert.Equal(MainForm.SpeedEmptyText, form.Find<SpeedGraph>("speedGraph").EmptyText);
            Assert.Equal(MainForm.SpeedHelp, form.Find<Label>("lblSpeedHelp").Text);

            Wait(form, form.StartAsync(), "開始");
            Until(form, () => form.Controller!.GetStatus().Counts.Completed == 1, "最初の取得");
            form.Tick();
            Assert.True(form.Speed.Count > 0);
            Assert.Matches(@"^受信 [0-9.]+ (KB|MB)/s$", form.SpeedLine);

            // 範囲を切り替えても、記録は消えない。
            var recorded = form.Speed.Count;
            foreach (var range in new[] { SpeedRange.TwentyMinutes, SpeedRange.OneMinute, SpeedRange.FiveMinutes })
            {
                form.SelectSpeedRange(range);
                Assert.Equal(range, form.ShownSpeedRange);
                Assert.Equal(range, form.Find<SpeedGraph>("speedGraph").Range);
                Assert.True(form.Speed.Count >= recorded, "範囲を切り替えたら、記録が消えました。");
            }

            Wait(form, form.StopWatchingAsync(), "停止");
            form.Tick();
            var stopped = form.Speed.Count;
            form.Tick();
            form.Tick();
            Assert.Equal(stopped, form.Speed.Count);
            Assert.Equal("受信 -", form.SpeedLine);

            // もう一度始めたら、前の監視の記録は消してから記録し直す。
            var restarted = Environment.TickCount64;
            Wait(form, form.StartAsync(), "再開");
            form.Tick();
            Assert.True(form.Speed.Count > 0);
            for (var i = 0; i < form.Speed.Count; i++)
            {
                Assert.True(form.Speed[i].At >= restarted, "前の監視の記録が残っています。");
            }
        }
        finally
        {
            Shutdown(form);
        }
    });

    [Fact]
    public void 受信の速さのグラフは状態の行の下_ボタンの上にあり_重ならない() => Sta.Run(() =>
    {
        WriteSettings();
        using var form = Open();
        form.CreateControl();
        form.Tick();
        form.PerformLayout();

        var notice = form.Find<Label>("lblNotice");
        var speed = form.Find<Label>("lblSpeed");
        var help = form.Find<Label>("lblSpeedHelp");
        var graph = form.Find<SpeedGraph>("speedGraph");
        var buttons = form.Find<FlowLayoutPanel>("flowButtons");
        var stop = form.Find<Button>("btnStop");
        Assert.True(notice.Bottom <= speed.Top, "知らせの行と、受信の速さの行が重なっています。");
        Assert.True(speed.Right <= help.Left, "受信の速さの数字と説明が重なっています。");
        Assert.True(Math.Max(speed.Bottom, help.Bottom) <= graph.Top, $"受信の速さの行と、グラフが重なっています ({speed.Bounds} {help.Bounds} {graph.Bounds} DPI {form.DeviceDpi})。");
        Assert.True(graph.Bottom <= buttons.Top && graph.Bottom <= stop.Top, "グラフと、ボタンの列が重なっています。");
        Assert.True(graph.Right <= graph.Parent!.ClientSize.Width && help.Right <= help.Parent!.ClientSize.Width);
        Assert.True(TextRenderer.MeasureText(MainForm.SpeedHelp, help.Font).Width <= help.Width, "説明の文が切れます。");

        // 範囲の切り替えは、グラフの右上 (説明の右、グラフの上)。3 つが左右に並び、文字が収まる。
        var ranges = form.Find<Panel>("pnlSpeedRange");
        Assert.True(help.Right <= ranges.Left, $"説明と範囲の切り替えが重なっています ({help.Bounds} {ranges.Bounds})。");
        Assert.True(notice.Bottom <= ranges.Top && ranges.Bottom <= graph.Top, $"範囲の切り替えが、上下の行と重なっています ({ranges.Bounds} {graph.Bounds})。");
        Assert.True(ranges.Right <= graph.Right + 1 && ranges.Right >= graph.Right - 2, "範囲の切り替えが、グラフの右端にそろっていません。");
        var buttons3 = new[] { form.Find<RadioButton>("rdoSpeed20"), form.Find<RadioButton>("rdoSpeed5"), form.Find<RadioButton>("rdoSpeed1") };
        Assert.Equal(["20 分", "5 分", "1 分"], buttons3.Select(b => b.Text));
        Assert.Equal([false, true, false], buttons3.Select(b => b.Checked));   // 既定は 5 分
        foreach (var b in buttons3)
        {
            Assert.True(TextRenderer.MeasureText(b.Text, b.Font).Width <= b.Width - 4, $"{b.Name} の文字が切れます。");
            Assert.True(TextRenderer.MeasureText(b.Text, b.Font).Height <= b.Height, $"{b.Name} の文字の高さが収まりません。");
            Assert.True(b.Right <= ranges.ClientSize.Width);
        }

        for (var i = 1; i < buttons3.Length; i++)
        {
            Assert.True(buttons3[i - 1].Right <= buttons3[i].Left + 1, $"{buttons3[i - 1].Name} と {buttons3[i].Name} が重なっています。");
        }
    });

    [Fact]
    public void 範囲の切り替えにはツールチップがあり_グラフのツールチップは選んだ範囲に合わせる() => Sta.Run(() =>
    {
        WriteSettings();
        using var form = Open();
        form.CreateControl();
        var tip = form.ToolTipForTest;
        Assert.Equal("直近 20 分の受信の速さを描きます。", tip.GetToolTip(form.Find<RadioButton>("rdoSpeed20")));
        Assert.Equal("直近 5 分の受信の速さを描きます。", tip.GetToolTip(form.Find<RadioButton>("rdoSpeed5")));
        Assert.Equal("直近 1 分の受信の速さを描きます。", tip.GetToolTip(form.Find<RadioButton>("rdoSpeed1")));
        Assert.Equal("直近 5 分の受信の速さです (監視を止めている間は記録しません)。", tip.GetToolTip(form.Find<SpeedGraph>("speedGraph")));

        // ボタンを押したのと同じ (キーボードの矢印でも、選ばれたボタンの Checked が変わる)。
        form.Find<RadioButton>("rdoSpeed1").Checked = true;
        Assert.Equal(SpeedRange.OneMinute, form.ShownSpeedRange);
        Assert.Equal("直近 1 分の受信の速さです (監視を止めている間は記録しません)。", tip.GetToolTip(form.Find<SpeedGraph>("speedGraph")));
        Assert.Equal(tip.GetToolTip(form.Find<SpeedGraph>("speedGraph")), tip.GetToolTip(form.Find<Label>("lblSpeed")));
        Assert.False(form.Find<RadioButton>("rdoSpeed5").Checked);
    });

    [Fact]
    public void 選んだ範囲は覚えて_次の起動でも使い_古い記録では5分() => Sta.Run(() =>
    {
        WriteSettings();

        // 範囲を覚える前の記録 (窓の位置だけ): 5 分。
        var old = new RunRecordStore(RecordFile);
        old.Load();
        old.SetWindow(new WindowInfo { Left = 10, Top = 10, DetailsLayout = WindowInfo.CurrentDetailsLayout });
        Assert.True(old.Flush(TimeSpan.FromSeconds(10)));
        File.WriteAllText(RecordFile, System.Text.RegularExpressions.Regex.Replace(File.ReadAllText(RecordFile), @",\s*""GraphMinutes""\s*:\s*0", string.Empty));
        Assert.DoesNotContain("GraphMinutes", File.ReadAllText(RecordFile));

        var records = new RunRecordStore(RecordFile);
        using (var form = new MainForm(_remote, new SettingsStore(SettingsFile), records, _dir.File("logs")))
        {
            _ = form.Handle;
            Assert.Equal(SpeedRange.FiveMinutes, form.ShownSpeedRange);

            // 20 分を選ぶと、記録に書く。
            form.Find<RadioButton>("rdoSpeed20").Checked = true;
            Assert.True(records.Flush(TimeSpan.FromSeconds(10)));
        }

        Assert.Equal(20, Record().Window!.GraphMinutes);
        using var again = Open();
        again.CreateControl();
        Assert.Equal(SpeedRange.TwentyMinutes, again.ShownSpeedRange);
        Assert.True(again.Find<RadioButton>("rdoSpeed20").Checked);
        Assert.Equal(SpeedRange.TwentyMinutes, again.Find<SpeedGraph>("speedGraph").Range);
    });

    [Fact]
    public void 監視を始めたらスリープを防ぎ_止めたら解除する() => Sta.Run(() =>
    {
        WriteSettings();
        _remote.Put("a.img", 100);
        var form = Open();
        var (guard, calls) = FakeSleepGuard();
        form.SleepGuard = guard;
        try
        {
            // 止まっている間は、防がない。
            form.Tick();
            Assert.Empty(calls);

            Wait(form, form.StartAsync(), "開始");
            Until(form, () => form.Controller!.GetStatus().Counts.Completed == 1, "最初の取得");
            Assert.Equal([Prevent], calls);

            // 回線が切れて再接続を待っている間も、防ぎ続ける (人が戻るまで、待っているので)。
            _remote.Offline = true;
            Until(form, () => form.Controller!.State == WatcherState.ReconnectWait, "切断の検出");
            form.Tick();
            Assert.Equal([Prevent], calls);
            _remote.Offline = false;

            Wait(form, form.StopWatchingAsync(), "停止");
            form.Tick();
            Assert.Equal([Prevent, Release], calls);
            Assert.False(guard.Active);

            // もう一度始めれば、また防ぐ。
            Wait(form, form.StartAsync(), "再開");
            Until(form, () => guard.Active, "再開後の抑止");
            Assert.Equal([Prevent, Release, Prevent], calls);
        }
        finally
        {
            Shutdown(form);
        }

        // 窓を片付けたら (どの経路でも)、必ず解除されている。
        Assert.False(guard.Active);
        Assert.Equal(Release, calls[^1]);
        Assert.Equal(calls.Count(c => c == Prevent), calls.Count(c => c == Release));
    });

    [Fact]
    public void エラーで止まったときも_スリープの抑止を残さない() => Sta.Run(() =>
    {
        WriteSettings();
        _remote.ConnectFailure = new SftpWatcher.Core.Sftp.SftpAuthenticationException("認証に失敗しました。ユーザー名とパスワード (または鍵) を確認してください。");
        var form = Open();
        var (guard, calls) = FakeSleepGuard();
        form.SleepGuard = guard;
        try
        {
            Wait(form, form.StartAsync(), "開始");
            Until(form, () => form.Controller!.State == WatcherState.Error, "エラーでの停止");
            form.Tick();
            Assert.False(guard.Active);
            Assert.Equal(calls.Count(c => c == Prevent), calls.Count(c => c == Release));
        }
        finally
        {
            Shutdown(form);
        }
    });

    [Fact]
    public void 監視中のまま窓が破棄されても_スリープの抑止を解除する() => Sta.Run(() =>
    {
        WriteSettings();
        var form = Open();
        var (guard, calls) = FakeSleepGuard();
        form.SleepGuard = guard;
        WatcherController? controller = null;
        try
        {
            Wait(form, form.StartAsync(), "開始");
            controller = form.Controller!;
            Until(form, () => guard.Active, "抑止");
        }
        finally
        {
            form.Dispose();
            controller?.StopAsync(force: true).Wait(TimeSpan.FromSeconds(10));
        }

        Assert.False(guard.Active);
        Assert.Equal([Prevent, Release], calls);
    });

    [Fact]
    public void スリープを防がない設定では_呼ばずに_そのことを小窓に出す() => Sta.Run(() =>
    {
        WriteSettings();
        var store = new SettingsStore(SettingsFile);
        var settings = store.Load().Settings.Clone();
        settings.PreventSleep = false;
        Assert.True(store.Commit(settings).Ok);
        var form = Open();
        var (guard, calls) = FakeSleepGuard();
        form.SleepGuard = guard;
        try
        {
            Wait(form, form.StartAsync(), "開始");
            Until(form, () => form.Controller!.State == WatcherState.Watching, "監視中");
            form.Tick();
            Assert.Empty(calls);
            Assert.Contains(form.View.Notices, n => n.StartsWith("この PC がスリープすると、取得は止まります", StringComparison.Ordinal));
        }
        finally
        {
            Shutdown(form);
        }

        // 既定は、防ぐ。
        Assert.True(new AppSettings().PreventSleep);
    });

    [Fact]
    public void スリープから戻ったら_いつからいつまで取得していなかったかを知らせ_記録に残す() => Sta.Run(() =>
    {
        WriteSettings();
        _remote.Put("a.img", 100);
        var form = Open();
        form.SleepGuard = FakeSleepGuard().Guard;
        try
        {
            // 監視していないときのスリープは、知らせない。
            var slept = new DateTime(2026, 11, 26, 16, 12, 0, DateTimeKind.Utc);
            form.OnPowerMode(Microsoft.Win32.PowerModes.Suspend, slept.AddHours(-1));
            form.OnPowerMode(Microsoft.Win32.PowerModes.Resume, slept.AddMinutes(-30));
            form.Tick();
            Assert.DoesNotContain(form.View.Notices, n => n.Contains("スリープ", StringComparison.Ordinal));

            Wait(form, form.StartAsync(), "開始");
            Until(form, () => form.Controller!.GetStatus().Counts.Completed == 1, "最初の取得");
            var runId = Record().LastRun!.RunId;

            // ふたを閉じた、など (自動のスリープは防いでいるが、それでもスリープすることがある)。
            var resumed = slept.AddHours(6).AddMinutes(28);
            form.OnPowerMode(Microsoft.Win32.PowerModes.Suspend, slept);
            form.OnPowerMode(Microsoft.Win32.PowerModes.Resume, resumed);
            form.Tick();

            var expected = StatusPresenter.SleepNotice(slept, resumed);
            Assert.StartsWith(expected, form.View.NoticeLine);
            Assert.True(form.View.NoticeWarning);
            Until(form, () => Record().LastRun!.LastSleepEndUtc == resumed, "記録への書き込み");
            Assert.Equal(runId, Record().LastRun!.RunId);
            Assert.Equal(slept, Record().LastRun!.LastSleepStartUtc);

            // 確かめたら (知らせの行を押したら) 消える。
            form.DismissSleepNotice();
            form.Tick();
            Assert.DoesNotContain(form.View.Notices, n => n.Contains("スリープしていました", StringComparison.Ordinal));
        }
        finally
        {
            Shutdown(form);
        }
    });

    [Fact]
    public void スリープの知らせの文()
    {
        var from = new DateTime(2026, 11, 26, 16, 12, 0, DateTimeKind.Utc);
        var to = from.AddHours(6).AddMinutes(28);
        var text = StatusPresenter.SleepNotice(from, to);
        Assert.StartsWith("PC は ", text);
        Assert.Contains($" から {to.ToLocalTime():HH:mm:ss} までスリープしていて、その間は画像を取得していません。{StatusHelp.Gap}", text);
        Assert.EndsWith(StatusHelp.SleptResume, text);

        // 状態と対処の一覧にも、同じ内容がある。
        Assert.Contains(StatusHelp.SleptResume, StatusHelp.Slept.Action);
        Assert.Contains(StatusHelp.Slept, StatusHelp.All);
        Assert.Contains(StatusHelp.Interrupted, StatusHelp.All);
        Assert.Contains("停止の操作をしないまま終わっています", StatusHelp.Interrupted.What);
    }

    [Fact]
    public void 保存先の記録とホスト鍵が違うという知らせは_小窓にも_1_度出す() => Sta.Run(() =>
    {
        WriteSettings();
        var form = Open();
        form.SleepGuard = FakeSleepGuard().Guard;
        try
        {
            Wait(form, form.StartAsync(), "開始");
            Until(form, () => form.Controller!.State == WatcherState.Watching, "監視中");

            // Core が、開始のときにログへ 1 行出す (この保存先を前に使ったときと、登録の鍵が違う)。
            form.NoteLogEntry(new LogEntry(DateTime.Now, LogLevel.Info, "登録されているサーバーのホスト鍵 (SHA256:new) が、この保存先に記録してある鍵 (SHA256:old) と違います。ホストとポートが同じなので、同じ取得元として続けます (鍵の確認は、接続のときに行います)。"));
            form.Tick();
            Assert.Contains(form.View.Notices, n => n.StartsWith(StatusHelp.HostKeyChanged, StringComparison.Ordinal));

            // 別の書き方を同じ取得元と判定した、という知らせは、ログだけでよい。
            form.NoteLogEntry(new LogEntry(DateTime.Now, LogLevel.Info, "この保存先は、取得元 u@fake:22:/data/run1 として使い始めたものです。今回の接続先 (u@FAKE:22:/data/run1) は書き方が違いますが、サーバーのホスト鍵が同じ (同じサーバーの同じフォルダ) なので、同じ取得元として続けます。"));
            form.Tick();
            Assert.Single(form.View.Notices, n => n.Contains("ホスト鍵", StringComparison.Ordinal));

            // 確かめたら (知らせの行を押したら) 消える。
            form.DismissSleepNotice();
            form.Tick();
            Assert.DoesNotContain(form.View.Notices, n => n.Contains("ホスト鍵", StringComparison.Ordinal));
        }
        finally
        {
            Shutdown(form);
        }
    });
}
