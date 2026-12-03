using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Text.RegularExpressions;
using SftpWatcher.Core;
using SftpWatcher.Core.Tests;
using Xunit;

namespace SftpWatcher.WinForms.Tests;

/// <summary>
/// 再開・初回の保存先の確かめ: 保存先 ID の照合 (同じ窓・起動し直し × 同じパスの空の媒体・同じ取得元の別の媒体)、
/// 保存先 ID の無い古い記録、初めて使う保存先に画像があるとき、設定を変えて再開するとき (0 バイトのファイル)。
/// 確認の画面は出さずに、尋ねられた内容を控えて、決めた答えを返す。
/// </summary>
public sealed class ResumeDestinationFlowTests : IDisposable
{
    private readonly TempDirectory _dir = new();
    private readonly FakeRemote _remote = new();

    public void Dispose() => _dir.Dispose();

    private string SettingsFile => _dir.File("settings.json");

    private string Data => Path.Combine(_dir.Path, "data");

    private void WriteSettings(string remotePath, string? local = null, Action<AppSettings>? change = null)
    {
        var settings = new AppSettings
        {
            Host = "fake", Port = 22, UserName = "u", RemotePath = remotePath, LocalDirectory = local ?? Data, LocalSubfolder = false,
            ScanIntervalSeconds = 1, StabilitySeconds = 0.1, SavePassword = true,
        };
        settings.SetPassword("pw");
        settings.TrustFingerprint("SHA256:fakefingerprint");
        change?.Invoke(settings);
        Assert.True(new SettingsStore(SettingsFile).Commit(settings).Ok);
    }

    private sealed class Window : IDisposable
    {
        public Window(ResumeDestinationFlowTests owner, string recordName)
        {
            RecordFile = owner._dir.File(recordName);
            Form = new MainForm(owner._remote, new SettingsStore(owner.SettingsFile), new RunRecordStore(RecordFile), owner._dir.File("logs"));
            Form.AskDestinationRejected = question =>
            {
                Rejections.Add(question);
                return RejectionAnswer;
            };
            Form.AskStartInNewDestination = (_, _) => false;
            Form.AskRunChoice = question =>
            {
                RunChoices.Add(question);
                return RunChoiceAnswer;
            };
            Form.AskResumeWithoutDestinationId = directory =>
            {
                Unverified.Add(directory);
                return UnverifiedAnswer;
            };
            Form.AskExistingImages = question =>
            {
                Existing.Add(question);
                return ExistingAnswer;
            };
            Form.ShowProblem = _ => { };
            Form.ShowDestinationUnreadable = Unreadables.Add;
            Form.ExistingImagesRetryDelays = [TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10)];
        }

        public List<string> Unreadables { get; } = [];

        public string RecordFile { get; }
        public MainForm Form { get; }
        public List<MainForm.DestinationQuestion> Rejections { get; } = [];
        public MainForm.DestinationChoice RejectionAnswer { get; set; } = MainForm.DestinationChoice.Cancel;
        public List<MainForm.RunChoiceQuestion> RunChoices { get; } = [];
        public MainForm.RunChoice RunChoiceAnswer { get; set; } = MainForm.RunChoice.Shown;
        public List<string> Unverified { get; } = [];
        public MainForm.UnverifiedResumeChoice UnverifiedAnswer { get; set; } = MainForm.UnverifiedResumeChoice.Cancel;
        public List<MainForm.ExistingImagesQuestion> Existing { get; } = [];
        public MainForm.ExistingImagesChoice ExistingAnswer { get; set; } = MainForm.ExistingImagesChoice.Cancel;

        public WatcherState? State => Form.Controller?.State;

        public int Completed => Form.Controller?.GetStatus().Counts.Completed ?? 0;

        public void Until(Func<bool> condition, string what, int timeoutMs = 30000)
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

        public RunInfo? LastRun()
        {
            RunRecordLoad? load = null;
            Until(() => (load = new RunRecordStore(RecordFile).Load()).Kind == RunRecordLoadKind.Loaded, "記録の読み込み");
            return load!.Record.LastRun;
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

    /// <summary>取得元 <paramref name="remotePath"/> の画像を、保存先 <paramref name="local"/> に取得して止める (今ある画像を全部)。</summary>
    private void FetchAll(string remotePath, string local, string recordName, int count)
    {
        WriteSettings(remotePath, local);
        using var window = new Window(this, recordName);
        window.Start();
        window.Until(() => window.Completed >= count, "取得");
        window.Stop();
    }

    private static string OwnerId(string directory) =>
        JsonDocument.Parse(File.ReadAllBytes(Path.Combine(directory, LocalFileStore.StateDirectoryName, LocalFileStore.OwnerFileName)))
            .RootElement.GetProperty("destinationId").GetString()!;

    /// <summary>保存先の中身の全部 (相対パスと内容)。作業用フォルダの中も含む。</summary>
    private static List<(string Path, string Hash)> Snapshot(string root) =>
        [.. Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories)
            .Select(path => (Path.GetRelativePath(root, path), File.Exists(path) ? Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path))) : "<dir>"))
            .Order()];

    // ---------------------------------------------------------------- 保存先 ID の照合

    [Fact]
    public void 起動し直して再開するとき_同じパスの別の媒体には何も書かず_元の媒体なら続く() => Sta.Run(() =>
    {
        _remote.Put("a.img", 100);
        FetchAll("/data/runA", Data, "recordA.json", 1);
        var id = OwnerId(Data);
        using (var check = new Window(this, "recordA.json"))
        {
            // 監視が確かめた保存先 ID を、Run の記録に残してある。
            Assert.Equal(id, check.LastRun()!.DestinationId);
        }

        Directory.Move(Data, Data + ".away");
        _remote.Put("b.img", 100);

        // 同じパスの、空の媒体。作業用フォルダも作らず、始めない。
        Directory.CreateDirectory(Data);
        using (var window = new Window(this, "recordA.json"))
        {
            window.Start();
            window.Until(() => window.Rejections.Count == 1, "前回の保存先ではないことの確認");
            var question = window.Rejections[0];
            Assert.Equal(Data, question.Directory);
            Assert.Equal("保存先 ID の記録がありません", question.NotSameReason);
            Assert.Null(question.NewDirectory);
            Assert.Equal(WatcherState.Error, window.State);
            Assert.Empty(Directory.GetFileSystemEntries(Data));

            // 小窓: 何が起きたかと、することを出す。
            window.Form.Tick();
            Assert.Equal("要対応　前回の Run の保存先ではありません", window.Form.View.Headline);
            Assert.Equal(
                "この保存先は、前回の Run を保存した媒体やフォルダではないので、始めていません (保存先 ID の記録がありません)。  元の媒体を戻してから [この Run を再開] を押してください。",
                window.Form.View.NoticeLine);
        }

        Directory.Delete(Data);

        // 同じ取得元で使った、別の媒体 (保存先 ID が違う)。中身を何も変えない。
        var other = Path.Combine(_dir.Path, "other");
        FetchAll("/data/runA", other, "recordOther.json", 2);
        WriteSettings("/data/runA");
        Directory.Move(other, Data);
        var before = Snapshot(Data);
        using (var window = new Window(this, "recordA.json"))
        {
            window.Start();
            window.Until(() => window.Rejections.Count == 1, "前回の保存先ではないことの確認");
            Assert.Equal("保存先 ID が違います", window.Rejections[0].NotSameReason);
            Assert.Empty(window.RunChoices);
        }

        Assert.Equal(before, Snapshot(Data));
        Directory.Move(Data, other);

        // 元の媒体を戻すと、続きから取得する (止まっていた開始の記録にも、照合する保存先 ID を引き継いである)。
        Directory.Move(Data + ".away", Data);
        _remote.Put("c.img", 100);
        using (var window = new Window(this, "recordA.json"))
        {
            Assert.Equal(id, window.LastRun()!.DestinationId);
            window.Start();
            window.Until(() => File.Exists(Path.Combine(Data, "b.img")) && File.Exists(Path.Combine(Data, "c.img")), "続きの取得");
            Assert.Empty(window.Rejections);
            Assert.Equal(id, window.Form.Controller!.DestinationId);
        }
    });

    [Fact]
    public void 同じ窓で再開するとき_同じパスの別の媒体には何も書かず_元の媒体なら続く() => Sta.Run(() =>
    {
        _remote.Put("a.img", 100);
        var other = Path.Combine(_dir.Path, "other");
        FetchAll("/data/runA", other, "recordOther.json", 1);
        WriteSettings("/data/runA");
        using var window = new Window(this, "recordA.json");
        window.Start();
        window.Until(() => window.Completed >= 1, "最初の取得");
        window.Stop();
        var id = OwnerId(Data);
        window.Until(() => window.LastRun()?.DestinationId == id, "保存先 ID の記録");

        // 止めている間に、同じドライブ文字へ別の媒体 (同じ取得元で使ったもの) を挿した。
        Directory.Move(Data, Data + ".away");
        Directory.Move(other, Data);
        var before = Snapshot(Data);
        _remote.Put("b.img", 100);
        window.Start();
        window.Until(() => window.Rejections.Count == 1, "前回の保存先ではないことの確認");
        Assert.Equal("保存先 ID が違います", window.Rejections[0].NotSameReason);
        Assert.True(window.Rejections[0].IsResume);
        Assert.Equal(before, Snapshot(Data));

        // もう一度押しても、同じように照合する (始まらなかった開始のやり直しでも、保存先 ID を引き継ぐ)。
        window.Start();
        window.Until(() => window.Rejections.Count == 2, "2 回目の確認");
        Assert.Equal(before, Snapshot(Data));

        // 元の媒体を戻すと、続きから取得する。
        Directory.Move(Data, other);
        Directory.Move(Data + ".away", Data);
        window.Start();
        window.Until(() => File.Exists(Path.Combine(Data, "b.img")), "続きの取得");
        Assert.Equal(2, window.Rejections.Count);
        Assert.Equal(id, window.Form.Controller!.DestinationId);
    });

    [Fact]
    public void 前回の保存先ではないときに_新しい_Run_として始めることを選べば_その保存先で始める() => Sta.Run(() =>
    {
        _remote.Put("a.img", 100);
        FetchAll("/data/runA", Data, "recordA.json", 1);
        var id = OwnerId(Data);
        Directory.Move(Data, Data + ".away");
        Directory.CreateDirectory(Data);

        using var window = new Window(this, "recordA.json") { RejectionAnswer = MainForm.DestinationChoice.NewRunHere };
        window.Start();
        window.Until(() => File.Exists(Path.Combine(Data, "a.img")), "新しい Run での取得");
        Assert.Single(window.Rejections);
        var fresh = OwnerId(Data);
        Assert.NotEqual(id, fresh);
        window.Until(() => window.LastRun()?.DestinationId == fresh, "新しい保存先 ID の記録");
    });

    [Fact]
    public void 保存先_ID_の無い古い記録の再開は_同じ保存先かを一度だけ確かめる() => Sta.Run(() =>
    {
        _remote.Put("a.img", 100);
        FetchAll("/data/runA", Data, "recordA.json", 1);
        var id = OwnerId(Data);

        // 前の版が書いた記録 (保存先 ID の項目が無い)。
        var record = _dir.File("recordA.json");
        File.WriteAllText(record, Regex.Replace(File.ReadAllText(record), "\\s*\"DestinationId\": \"[0-9a-f]+\",", string.Empty));
        Assert.DoesNotContain("DestinationId\": \"", File.ReadAllText(record));
        _remote.Put("b.img", 100);

        // やめる: 何も始めない。
        using (var window = new Window(this, "recordA.json"))
        {
            window.Start();
            Assert.Equal([Data], window.Unverified);
            Assert.Null(window.Form.Controller);
        }

        // 同じ保存先として再開する: 続きから取得し、この後は保存先 ID で照合する。
        using (var window = new Window(this, "recordA.json") { UnverifiedAnswer = MainForm.UnverifiedResumeChoice.Resume })
        {
            window.Start();
            window.Until(() => File.Exists(Path.Combine(Data, "b.img")), "続きの取得");
            Assert.Equal([Data], window.Unverified);
            Assert.Empty(window.Existing);
            window.Until(() => window.LastRun()?.DestinationId == id, "保存先 ID の記録");
            window.Stop();
        }

        using (var window = new Window(this, "recordA.json"))
        {
            window.Start();
            window.Until(() => window.State == WatcherState.Watching, "再開");
            Assert.Empty(window.Unverified);
        }
    });

    // ---------------------------------------------------------------- 初めて使う保存先に、画像が既にあるとき

    /// <summary>WinSCP などで同じ Run の画像を取った (a.img)、別の実験の画像もある (x.img)。このアプリの記録は無い。</summary>
    private void MixedFolder()
    {
        _remote.Put("a.img", 100);
        _remote.Put("b.img", 100);
        Directory.CreateDirectory(Data);
        File.WriteAllBytes(Path.Combine(Data, "a.img"), FakeRemote.ContentFor("a.img", 100));
        File.WriteAllBytes(Path.Combine(Data, "x.img"), [7, 7, 7]);
        File.WriteAllText(Path.Combine(Data, "memo.txt"), "対象の名前ではない");
        WriteSettings("/data/runA", change: s => s.FilePattern = "*.img"); // 名前で絞る設定 (0.2.0 までの既定) のときの確かめ
    }

    [Fact]
    public void 初めて使う保存先に画像があれば_同じ_Run_の画像かを尋ね_やめれば何も作らず_別なら新しいフォルダで始める() => Sta.Run(() =>
    {
        MixedFolder();
        var before = Snapshot(Data);
        using var window = new Window(this, "record.json");
        window.Start();

        // 尋ねる内容: 保存先、対象の名前の画像の枚数と例 (名前の順で最初と最後)、新しいフォルダの候補。
        var question = Assert.Single(window.Existing);
        Assert.Equal(Data, question.Directory);
        Assert.Equal(2, question.Count);
        Assert.Equal(["a.img", "x.img"], question.Examples);
        Assert.Equal(Data + "_2", question.NewDirectory);
        Assert.Equal("runA", question.RunName);

        // やめる: 始めず、保存先に何も作らない。
        Assert.Null(window.Form.Controller);
        Assert.Equal(before, Snapshot(Data));

        // 別の画像なので、新しいフォルダで始める。元のフォルダには触れない。
        window.ExistingAnswer = MainForm.ExistingImagesChoice.NewFolder;
        window.Start();
        window.Until(() => window.Completed >= 2, "新しいフォルダでの取得");
        Assert.Equal(2, window.Existing.Count);
        Assert.Equal(before, Snapshot(Data));
        Assert.Equal(FakeRemote.ContentFor("b.img", 100), File.ReadAllBytes(Path.Combine(Data + "_2", "b.img")));
        Assert.False(File.Exists(Path.Combine(Data + "_2", "x.img")));
        Assert.Equal(Data + "_2", window.Form.Context.LocalDirectory);
        window.Until(() => window.LastRun()?.Target.LocalDirectory == Data + "_2", "記録の保存先");
    });

    [Fact]
    public void 初めて使う保存先の画像が同じ_Run_のものなら_そこに続け_同じ名前は照合し_別の名前には触れない() => Sta.Run(() =>
    {
        MixedFolder();
        using var window = new Window(this, "record.json") { ExistingAnswer = MainForm.ExistingImagesChoice.SameRun };
        window.Start();
        window.Until(() => window.Completed >= 2 && File.Exists(Path.Combine(Data, "b.img")), "取得と照合");
        Assert.Single(window.Existing);
        Assert.Equal(FakeRemote.ContentFor("a.img", 100), File.ReadAllBytes(Path.Combine(Data, "a.img")));
        Assert.Equal([7, 7, 7], File.ReadAllBytes(Path.Combine(Data, "x.img")));
        Assert.False(Directory.Exists(Data + "_2"));
        window.Stop();

        // このアプリの記録ができたので、新しく始めるときも、もう尋ねない。
        using var next = new Window(this, "record2.json");
        next.Start();
        next.Until(() => next.State == WatcherState.Watching, "新しい開始");
        Assert.Empty(next.Existing);
    });

    [Fact]
    public void 対象の名前の画像が無い保存先や_記録のある保存先では_尋ねない() => Sta.Run(() =>
    {
        _remote.Put("a.img", 100);
        Directory.CreateDirectory(Data);
        File.WriteAllText(Path.Combine(Data, "memo.txt"), "対象の名前ではない");
        WriteSettings("/data/runA", change: s => s.FilePattern = "*.img"); // 名前で絞る設定 (0.2.0 までの既定) のときの確かめ
        using (var window = new Window(this, "record.json"))
        {
            window.Start();
            window.Until(() => window.Completed >= 1, "取得");
            Assert.Empty(window.Existing);
        }

        // 記録のある保存先に、手で画像を足しても、尋ねない (同じ名前・別の名前の扱いは、いままでどおり)。無いフォルダも尋ねない。
        File.WriteAllBytes(Path.Combine(Data, "y.img"), [1]);
        Assert.Equal(0, LocalFileStore.FindUnownedImages(Data, "*.img").Count);
        Assert.Equal(0, LocalFileStore.FindUnownedImages(Path.Combine(_dir.Path, "none"), "*.img").Count);
        using (var window = new Window(this, "record2.json"))
        {
            window.Start();
            window.Until(() => window.State == WatcherState.Watching, "新しい開始");
            Assert.Empty(window.Existing);
        }

        // 持ち主の記録が無くても、取得の履歴があれば (前の版で同じ取得元が使った保存先)、尋ねない。
        File.Delete(Path.Combine(Data, LocalFileStore.StateDirectoryName, LocalFileStore.OwnerFileName));
        Assert.Equal(0, LocalFileStore.FindUnownedImages(Data, "*.img").Count);
        Directory.Delete(Path.Combine(Data, LocalFileStore.StateDirectoryName), recursive: true);
        Assert.Equal(2, LocalFileStore.FindUnownedImages(Data, "*.IMG").Count);

        // すべてのファイルを取得するとき (既定の「*」) は、メモも数える。エクスプローラーが作るファイル (desktop.ini・Thumbs.db) は数えない。
        File.WriteAllText(Path.Combine(Data, "desktop.ini"), "[.ShellClassInfo]");
        File.WriteAllBytes(Path.Combine(Data, "Thumbs.db"), [1]);
        var all = LocalFileStore.FindUnownedImages(Data, "*");
        Assert.Equal(3, all.Count);
        Assert.Equal(["a.img", "y.img"], all.Examples);
    });

    /// <summary>このユーザーに、そのフォルダの権限 <paramref name="rights"/> を禁じる (共有フォルダにつながらない間の代わり)。破棄すると元に戻す。</summary>
    private sealed class Denied : IDisposable
    {
        private readonly DirectoryInfo _directory;
        private readonly FileSystemAccessRule _rule;
        private bool _disposed;

        public Denied(string directory, FileSystemRights rights)
        {
            _directory = new DirectoryInfo(directory);
            _rule = new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, rights, AccessControlType.Deny);
            var security = _directory.GetAccessControl();
            security.AddAccessRule(_rule);
            _directory.SetAccessControl(security);
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            var security = _directory.GetAccessControl();
            security.RemoveAccessRule(_rule);
            _directory.SetAccessControl(security);
        }
    }

    [Fact]
    public void 保存先の中を調べられないときは_0_枚とせず_無いフォルダとも区別する()
    {
        MixedFolder();

        // 中の一覧を読めない (フォルダは在る)。
        using (new Denied(Data, FileSystemRights.ListDirectory))
        {
            var found = LocalFileStore.FindUnownedImages(Data, "*.img");
            Assert.NotNull(found.Problem);
            Assert.Equal(0, found.Count);
        }

        // フォルダの属性も読めない (Directory.Exists は false を返す。共有フォルダにつながらないときと同じ)。
        using (new Denied(_dir.Path, FileSystemRights.ListDirectory))
        using (new Denied(Data, FileSystemRights.ReadAttributes | FileSystemRights.ListDirectory))
        {
            Assert.False(Directory.Exists(Data));
            Assert.NotNull(LocalFileStore.FindUnownedImages(Data, "*.img").Problem);
        }

        // 本当に無いフォルダ・読めるフォルダは、これまでどおり。
        Assert.Equal(UnownedImages.None, LocalFileStore.FindUnownedImages(Path.Combine(_dir.Path, "none"), "*.img"));
        var readable = LocalFileStore.FindUnownedImages(Data, "*.img");
        Assert.Null(readable.Problem);
        Assert.Equal(2, readable.Count);
    }

    [Fact]
    public void 初めて使う保存先の中を調べ直しても調べられなければ_始めず_保存先に何も作らない() => Sta.Run(() =>
    {
        MixedFolder();
        var before = Snapshot(Data);
        using var window = new Window(this, "record.json");
        var calls = 0;
        window.Form.FindUnownedImages = (directory, pattern) =>
        {
            calls++;
            return LocalFileStore.FindUnownedImages(directory, pattern);
        };
        using (new Denied(Data, FileSystemRights.ListDirectory))
        {
            window.Start();
        }

        // 最初の 1 回と、調べ直しの 2 回。それでも調べられないので、尋ねずに、分かる文で止める。
        Assert.Equal(3, calls);
        Assert.Empty(window.Existing);
        Assert.Equal(MainForm.DestinationUnreadableText(Data, "監視開始"), Assert.Single(window.Unreadables));
        Assert.Equal(
            $"保存先の中を確かめられないので、監視を始めていません。\r\n{Data}\r\n\r\nドライブが外れていないか、共有フォルダにつながっているかを確かめてから、もう一度 [監視開始] を押してください。",
            window.Unreadables[0]);
        Assert.Null(window.Form.Controller);
        Assert.Equal(before, Snapshot(Data));
        window.Form.Tick();
        var log = window.Form.Find<TextBox>("txtLog").Text;
        Assert.Contains($"保存先 {Data} の中を確かめられませんでした (", log);
        Assert.Contains($"保存先 {Data} の中を確かめられないので、監視を始めませんでした (", log);
    });

    [Fact]
    public void 初めて使う保存先の中を調べ直す間に調べられるようになれば_いつもどおり尋ねる() => Sta.Run(() =>
    {
        MixedFolder();
        using var window = new Window(this, "record.json");
        var denied = new Denied(Data, FileSystemRights.ListDirectory);
        try
        {
            // 1 回目は調べられない。その後に共有がつながった。
            window.Form.FindUnownedImages = (directory, pattern) =>
            {
                var found = LocalFileStore.FindUnownedImages(directory, pattern);
                denied.Dispose();
                return found;
            };
            window.Start();
        }
        finally
        {
            denied.Dispose();
        }

        Assert.Empty(window.Unreadables);
        var question = Assert.Single(window.Existing);
        Assert.Equal(2, question.Count);
        Assert.Null(window.Form.Controller); // 尋ねた答えは「やめる」
    });

    // ---------------------------------------------------------------- 設定を変えて再開 (0 バイトのファイル)

    [Fact]
    public void 期待サイズが無いときの_0_バイトの扱いを変えたら_別の_Run_として尋ね_再開では記録の扱いを使う() => Sta.Run(() =>
    {
        _remote.Put("a.img", 100);
        _remote.Put("empty.img", []);
        FetchAll("/data/runA", Data, "recordA.json", 1);
        Assert.False(File.Exists(Path.Combine(Data, "empty.img")));

        // 0 バイトも取得する設定に変えた。前回の Run (待つ) とは別の Run として尋ねる。再開を選べば、記録の扱い (待つ) で続ける。
        WriteSettings("/data/runA", change: s => s.TreatEmptyAsIncomplete = false);
        _remote.Put("b.img", 100);
        using (var window = new Window(this, "recordA.json"))
        {
            window.Start();
            var choice = Assert.Single(window.RunChoices);
            Assert.Equal(("空 (0 バイト) のファイル", "書き込み前とみなして待つ", "取得する"), Assert.Single(choice.Differences));
            window.Until(() => File.Exists(Path.Combine(Data, "b.img")), "再開後の取得");
            window.Until(() => window.Form.Controller!.GetStatus().LastSuccessfulScanUtc is not null, "サーバー確認");
            Assert.False(File.Exists(Path.Combine(Data, "empty.img")));
            window.Stop();
        }

        // 保存してある設定 (取得する) で始めれば、0 バイトのファイルも取得する。
        using (var window = new Window(this, "recordA.json") { RunChoiceAnswer = MainForm.RunChoice.Saved })
        {
            window.Start();
            Assert.Single(window.RunChoices);
            window.Until(() => File.Exists(Path.Combine(Data, "empty.img")), "0 バイトのファイルの取得");
            window.Stop();
        }

        // 逆向き (取得する → 待つ) も、別の Run として尋ねる。
        WriteSettings("/data/runA");
        using (var window = new Window(this, "recordA.json") { RunChoiceAnswer = MainForm.RunChoice.Cancel })
        {
            window.Start();
            var choice = Assert.Single(window.RunChoices);
            Assert.Equal(("空 (0 バイト) のファイル", "取得する", "書き込み前とみなして待つ"), Assert.Single(choice.Differences));
        }
    });

    [Fact]
    public void 期待サイズを指定しているときは_0_バイトの扱いが違っても同じ_Run()
    {
        var waiting = new RunTarget { ExpectedFileSize = null, TreatEmptyAsIncomplete = true };
        var taking = new RunTarget { ExpectedFileSize = null, TreatEmptyAsIncomplete = false };
        Assert.Equal(("空 (0 バイト) のファイル", "書き込み前とみなして待つ", "取得する"), Assert.Single(waiting.Differences(taking)));
        Assert.Equal(("空 (0 バイト) のファイル", "取得する", "書き込み前とみなして待つ"), Assert.Single(taking.Differences(waiting)));

        // 期待サイズを指定していれば、そのサイズだけを取得する (0 バイトの扱いは、取得する対象を変えない)。
        var sized = new RunTarget { ExpectedFileSize = 100, TreatEmptyAsIncomplete = true };
        var sizedTaking = new RunTarget { ExpectedFileSize = 100, TreatEmptyAsIncomplete = false };
        Assert.True(sized.SameRunAs(sizedTaking));
        Assert.True(sizedTaking.SameRunAs(sized));

        // 期待サイズが片方だけなら、期待サイズの違いとして 1 つだけ挙げる。
        Assert.Equal(["期待サイズ"], sized.Differences(taking).Select(d => d.Label));

        // 再開で使う設定は、記録の扱いを戻す。
        Assert.True(waiting.ApplyTo(new AppSettings { TreatEmptyAsIncomplete = false }).TreatEmptyAsIncomplete);
        Assert.False(taking.ApplyTo(new AppSettings { TreatEmptyAsIncomplete = true }).TreatEmptyAsIncomplete);
    }

    // ---------------------------------------------------------------- 設定を変えて再開 (指定した日時)

    [Fact]
    public void ほかの項目も違って尋ねるときは_指定した日時の違いも添え_前回の_Run_を選べば前回の日時で続ける() => Sta.Run(() =>
    {
        var now = DateTime.UtcNow;
        var since = new DateTime(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0, DateTimeKind.Utc).AddHours(-2);
        _remote.Put("a.img", 100, since.AddMinutes(30));
        WriteSettings("/data/runA", change: s => s.ModifiedSinceUtc = since);
        using (var window = new Window(this, "recordA.json"))
        {
            window.Start();
            window.Until(() => window.Completed >= 1, "取得");
            window.Stop();
        }

        // 日時を 1 時間後へ、名前の条件も変えた。名前の違いで尋ねるので、日時の違いも並べる (日時は Run の違いには数えない)。
        WriteSettings("/data/runA", change: s =>
        {
            s.ModifiedSinceUtc = since.AddHours(1);
            s.FilePattern = "*.img;*.tif";
        });
        using (var window = new Window(this, "recordA.json"))
        {
            window.Start();
            var question = Assert.Single(window.RunChoices);
            Assert.Equal(["取得するファイルの名前"], question.Differences.Select(d => d.Label));
            var expected = ($"{ModifiedSince.Text(since)} 以降", $"{ModifiedSince.Text(since.AddHours(1))} 以降");
            Assert.Equal(expected, question.SinceDifference);
            Assert.Equal(("取得するファイルの更新日時", expected.Item1, expected.Item2), MainForm.RunChoiceLines(question)[^1]);
            Assert.Equal(2, MainForm.RunChoiceLines(question).Count);

            // 前回の Run を選んだので、前回の日時で続ける。
            window.Until(() => window.State == WatcherState.Watching, "再開");
            Assert.Equal(since, window.Form.Context.Options!.ModifiedSinceUtc);
            window.Form.Tick();
            Assert.Contains("取得するファイルの更新日時 ", window.Form.Find<TextBox>("txtLog").Text);
            window.Stop();
        }

        // 日時だけが違うなら、これまでどおり尋ねずに、同じ Run に新しい日時を使う。
        WriteSettings("/data/runA", change: s => s.ModifiedSinceUtc = since.AddHours(1));
        using (var window = new Window(this, "recordA.json"))
        {
            window.Start();
            Assert.Empty(window.RunChoices);
            window.Until(() => window.State == WatcherState.Watching, "再開");
            Assert.Equal(since.AddHours(1), window.Form.Context.Options!.ModifiedSinceUtc);
        }
    });

    [Fact]
    public void 指定した日時の違いは_指定なしと日時と_同じ時刻の書き方の違いを見分ける()
    {
        var since = new DateTime(2026, 11, 27, 0, 30, 0, DateTimeKind.Utc);
        var none = new RunTarget();
        var set = new RunTarget { ModifiedSinceUtc = since };
        Assert.Null(none.SinceDifference(new RunTarget()));
        Assert.Null(set.SinceDifference(new RunTarget { ModifiedSinceUtc = since.ToLocalTime() })); // 記録から読むと地方時のことがある
        Assert.Equal(("指定なし", $"{ModifiedSince.Text(since)} 以降"), none.SinceDifference(set));
        Assert.Equal(($"{ModifiedSince.Text(since)} 以降", "指定なし"), set.SinceDifference(none));
        Assert.Empty(set.Differences(none));
    }
}
