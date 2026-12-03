using SftpWatcher.Core;
using SftpWatcher.Core.Tests;
using Xunit;

namespace SftpWatcher.WinForms.Tests;

/// <summary>
/// 保存先を使えないとき (別の取得元の画像が入っている、前回の保存先が見つからない) の、小窓の流れを確かめる。
/// 確認の画面は出さずに、尋ねられた内容を控えて、決めた答えを返す。
/// </summary>
public sealed class DestinationTests : IDisposable
{
    private readonly TempDirectory _dir = new();
    private readonly FakeRemote _remote = new();

    public void Dispose() => _dir.Dispose();

    private string SettingsFile => _dir.File("settings.json");

    private string Data => Path.Combine(_dir.Path, "data");

    private void WriteSettings(string remotePath, string? local = null)
    {
        var settings = new AppSettings
        {
            Host = "fake", Port = 22, UserName = "u", RemotePath = remotePath, LocalDirectory = local ?? Data, LocalSubfolder = false,
            ScanIntervalSeconds = 1, StabilitySeconds = 0.1, SavePassword = true,
        };
        settings.SetPassword("pw");
        settings.TrustFingerprint("SHA256:fakefingerprint");
        Assert.True(new SettingsStore(SettingsFile).Commit(settings).Ok);
    }

    private sealed class Window : IDisposable
    {
        public Window(DestinationTests owner, string recordName)
        {
            RecordFile = owner._dir.File(recordName);
            Form = new MainForm(owner._remote, new SettingsStore(owner.SettingsFile), new RunRecordStore(RecordFile), owner._dir.File("logs"));
            Form.AskDestinationRejected = question =>
            {
                Rejections.Add(question);
                return RejectionAnswer;
            };
            Form.AskStartInNewDestination = (missing, fresh) =>
            {
                Missing.Add((missing, fresh));
                return StartInNewDestination;
            };
            Form.AskRunChoice = _ => MainForm.RunChoice.Saved;
            Form.OpenFolder = Opened.Add;
            Form.ShowProblem = Problems.Add;
        }

        public string RecordFile { get; }
        public MainForm Form { get; }
        public List<MainForm.DestinationQuestion> Rejections { get; } = [];
        public MainForm.DestinationChoice RejectionAnswer { get; set; } = MainForm.DestinationChoice.Cancel;
        public List<(string Missing, string Fresh)> Missing { get; } = [];
        public bool StartInNewDestination { get; set; }
        public List<string> Opened { get; } = [];
        public List<string> Problems { get; } = [];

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

        public void Stop()
        {
            var task = Form.StopWatchingAsync();
            Until(() => task.IsCompleted, "停止");
        }

        public RunRecord Record()
        {
            RunRecordLoad? load = null;
            Until(() => (load = new RunRecordStore(RecordFile).Load()).Kind == RunRecordLoadKind.Loaded, "記録の読み込み");
            return load!.Record;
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

    /// <summary>取得元 <paramref name="remotePath"/> の画像を、保存先 <paramref name="local"/> に 1 枚取得して止める。</summary>
    private void FetchOnce(string remotePath, string local, string recordName)
    {
        WriteSettings(remotePath, local);
        using var window = new Window(this, recordName);
        window.Start();
        window.Until(() => window.Form.Controller?.GetStatus().Counts.Completed >= 1, "最初の取得");
        window.Stop();
    }

    [Fact]
    public void 新しく始めるとき_保存先に別の取得元の画像があれば_新しいフォルダを勧めて_そこで始める() => Sta.Run(() =>
    {
        _remote.Put("a.img", 100);
        FetchOnce("/data/runA", Data, "recordA.json");
        var before = Directory.GetFiles(Data).Select(Path.GetFileName).Order().ToList();

        // 別の Run を、同じ保存先のまま始めてしまった (保存先の変え忘れ)。
        WriteSettings("/data/runB");
        _remote.Put("b.img", 100);
        using var window = new Window(this, "recordB.json") { RejectionAnswer = MainForm.DestinationChoice.NewFolder };
        window.Start();
        window.Until(() => window.Rejections.Count == 1, "保存先を使えないことの確認");

        // 尋ねる内容: どの保存先に、どの取得元の画像が入っているか。代わりの新しいフォルダ (空であることを確かめたもの)。
        var question = window.Rejections[0];
        Assert.Equal(Data, question.Directory);
        Assert.Contains("/data/runA", question.OtherSource);
        Assert.Null(question.Reason);
        Assert.Equal(Data + "_2", question.NewDirectory);
        Assert.False(question.IsResume);

        // [新しいフォルダで始める]: そのフォルダで監視が始まり、元の保存先には触れない。
        window.Until(() => window.State == WatcherState.Watching && window.Form.Controller!.GetStatus().Counts.Completed >= 2, "新しいフォルダでの取得", 30000);
        window.Form.Tick();
        Assert.Single(window.Rejections);
        Assert.Equal(before, Directory.GetFiles(Data).Select(Path.GetFileName).Order().ToList());
        Assert.True(File.Exists(Path.Combine(Data + "_2", "b.img")));

        // 決まった実際の保存先が、小窓・[保存先を開く]・前回の Run の記録で、同じ。
        Assert.Equal(Data + "_2", window.Form.Context.LocalDirectory);
        var opening = window.Form.OpenDestinationAsync();
        window.Until(() => opening.IsCompleted, "保存先を開く");
        Assert.Equal([Data + "_2"], window.Opened);
        window.Until(() => window.Record().LastRun?.Target.LocalDirectory == Data + "_2", "記録の保存先");
        Assert.Equal("/data/runB", window.Record().LastRun!.Target.RemoteDirectory);
    });

    [Fact]
    public void 保存先を使えないとき_やめたら_始めず_理由と次にすることを小窓に出す() => Sta.Run(() =>
    {
        _remote.Put("a.img", 100);
        FetchOnce("/data/runA", Data, "recordA.json");
        WriteSettings("/data/runB");
        using var window = new Window(this, "recordB.json");
        window.Start();
        window.Until(() => window.Rejections.Count == 1, "保存先を使えないことの確認");
        window.Form.Tick();

        Assert.Equal(WatcherState.Error, window.State);
        Assert.False(Directory.Exists(Data + "_2"));
        var view = window.Form.View;
        Assert.Equal(StatusKind.Attention, view.Kind);
        Assert.Equal("要対応　この保存先は使えません", view.Headline);
        Assert.StartsWith("この保存先には、別の取得元 (", view.NoticeLine);
        Assert.Contains("/data/runA) の画像が入っているので、始めていません。", view.NoticeLine);
        Assert.EndsWith("[この Run を再開] を押すと、新しいフォルダで始めるか、保存先を選び直すかを選べます。", view.NoticeLine);

        // 同じ監視について、2 回は尋ねない (0.5 秒ごとの更新のたびに、確認の画面を出さない)。
        for (var i = 0; i < 5; i++)
        {
            window.Form.Tick();
            Application.DoEvents();
        }

        Assert.Single(window.Rejections);

        // もう一度押すと、同じように尋ねる (始まらなかった開始のやり直しは、再開とは扱わない。新しいフォルダを勧める)。
        window.Start();
        window.Until(() => window.Rejections.Count == 2, "もう一度の確認");
        Assert.False(window.Rejections[1].IsResume);
        Assert.Equal(Data + "_2", window.Rejections[1].NewDirectory);
    });

    [Fact]
    public void 前回の_Run_の再開では_新しいフォルダを作らない() => Sta.Run(() =>
    {
        // 前回の Run A は data に取得していた。その後、data の中身が、別の取得元 (Run B) のものに入れ替わっている
        // (同じドライブ文字に、別の媒体が来た、など)。
        _remote.Put("a.img", 100);
        var other = Path.Combine(_dir.Path, "other");
        FetchOnce("/data/runA", Data, "recordA.json");
        FetchOnce("/data/runB", other, "recordB.json");
        Directory.Move(Data, Data + ".away");
        Directory.Move(other, Data);

        WriteSettings("/data/runA");
        using var window = new Window(this, "recordA.json");
        window.Form.Tick();
        Assert.Equal("この Run を再開", window.Form.StartButtonText);
        window.Start();
        window.Until(() => window.Rejections.Count == 1, "保存先を使えないことの確認");

        var question = window.Rejections[0];
        Assert.True(question.IsResume);
        Assert.Null(question.NewDirectory);
        Assert.Contains("/data/runB", question.OtherSource);
        Assert.False(Directory.Exists(Data + "_2"));
    });

    [Fact]
    public void 前回の保存先が見つからないときは_作って再開せず_新しい保存先での開始は別の入口にする() => Sta.Run(() =>
    {
        _remote.Put("a.img", 100);
        FetchOnce("/data/runA", Data, "recordA.json");
        Directory.Move(Data, Data + ".unplugged");

        // [この Run を再開]: 保存先が無い。既定 (やめる) では、何も作らず、何も始めない。
        using var window = new Window(this, "recordA.json");
        window.Start();
        Assert.Equal([(Data, Data)], window.Missing);
        Assert.Null(window.Form.Controller);
        Assert.False(Directory.Exists(Data));

        // [新しい保存先で開始]: 前の続きではなく、新しい Run として、設定の保存先に最初から取得する。
        window.StartInNewDestination = true;
        window.Start();
        window.Until(() => window.Form.Controller?.GetStatus().Counts.Completed >= 1, "新しい保存先での取得");
        Assert.True(File.Exists(Path.Combine(Data, "a.img")));
        Assert.Empty(window.Rejections);
    });

    [Fact]
    public void 代わりのフォルダは_まだ無いか_空のものだけを選ぶ()
    {
        var target = Path.Combine(_dir.Path, "123456");
        Assert.Equal(target + "_2", MainForm.NextFreeDirectory(target));
        Assert.Equal(target + "_2", MainForm.NextFreeDirectory(target + Path.DirectorySeparatorChar));

        // 空のフォルダは使える。
        Directory.CreateDirectory(target + "_2");
        Assert.Equal(target + "_2", MainForm.NextFreeDirectory(target));

        // 中身があれば、次の番号。同じ名前のファイルがあっても、次の番号。
        File.WriteAllText(Path.Combine(target + "_2", "x.img"), "x");
        File.WriteAllText(target + "_3", "not a folder");
        Assert.Equal(target + "_4", MainForm.NextFreeDirectory(target));
    }
}
