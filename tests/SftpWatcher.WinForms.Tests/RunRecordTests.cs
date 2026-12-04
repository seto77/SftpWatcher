using System.Reflection;
using SftpWatcher.Core;
using SftpWatcher.Core.Tests;
using Xunit;

namespace SftpWatcher.WinForms.Tests;

/// <summary>前回の Run の記録 (設定とは別のファイル) の読み書きを確かめる。</summary>
public sealed class RunRecordTests : IDisposable
{
    private static readonly DateTime T0 = new(2026, 11, 26, 7, 0, 0, DateTimeKind.Utc);
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);
    private readonly TempDirectory _dir = new();

    public void Dispose() => _dir.Dispose();

    private string RecordFile => _dir.File("runtime.json");

    private static AppSettings Settings() => new()
    {
        Host = "xhpcfep.hpc.spring8.or.jp", Port = 22, UserName = "tanaka",
        RemotePath = "/xustrg0/2026A8001/123456", LocalDirectory = @"D:\SACLA\Data", LocalSubfolder = true,
        FilePattern = "*.img;*.tif", FollowSymlinks = false, FollowFolderLinks = true, ScanIntervalSeconds = 7, StabilitySeconds = 3.5,
        ExpectedFileSize = 29495296, TreatEmptyAsIncomplete = false, UniformFileSize = false,
        TransferConcurrency = 4, TransferConnections = 2, TransferOrder = TransferOrder.OldestFirst, FastListing = false,
        PrivateKeyPath = @"C:\keys\SECRET-KEY-FILE", SavePassword = true, AutoRefetchChanged = false,
    };

    private static RunTarget Target() => RunTarget.FromSettings(Settings());

    private RunRecord Reload()
    {
        var load = new RunRecordStore(RecordFile).Load();
        Assert.Equal(RunRecordLoadKind.Loaded, load.Kind);
        return load.Record;
    }

    [Fact]
    public void 記録が無ければ_無いと分かる()
    {
        var load = new RunRecordStore(RecordFile).Load();
        Assert.Equal(RunRecordLoadKind.None, load.Kind);
        Assert.Null(load.Record.LastRun);
        Assert.Null(load.Record.Window);
        Assert.False(File.Exists(RecordFile));
    }

    [Fact]
    public void 開始した_Run_の対象と取得条件を書き_読み戻せる()
    {
        var store = new RunRecordStore(RecordFile);
        store.Load();
        var id = store.BeginRun(Target(), T0);
        store.SetWindow(new WindowInfo { Left = 100, Top = 200, Compact = true, DetailsOpen = true, NormalWidth = 640, CompactWidth = 400, DetailsHeight = 420, GraphMinutes = 20 });
        Assert.True(store.UpdateTimes(id, T0.AddMinutes(5), T0.AddMinutes(4)));
        Assert.True(store.Flush(Wait));
        Assert.Null(store.WriteProblem);

        var record = Reload();
        var run = record.LastRun!;
        Assert.Equal(id, run.RunId);
        Assert.Equal(RunEndState.Running, run.State);
        Assert.Equal(T0, run.StartedUtc);
        Assert.Equal(T0.AddMinutes(5), run.LastScanUtc);
        Assert.Equal(T0.AddMinutes(4), run.LastNewSaveUtc);
        Assert.Null(run.EndedUtc);

        var t = run.Target;
        Assert.Equal("tanaka@xhpcfep.hpc.spring8.or.jp:22", t.Identity);
        Assert.Equal("/xustrg0/2026A8001/123456", t.RemoteDirectory);
        Assert.Equal(@"D:\SACLA\Data\123456", t.LocalDirectory); // 実際の保存先 (フォルダ名で分けた後)
        Assert.Equal("*.img;*.tif", t.FilePattern);
        Assert.False(t.FollowSymlinks);
        Assert.True(t.FollowFolderLinks);
        Assert.Equal(7, t.ScanIntervalSeconds);
        Assert.Equal(3.5, t.StabilitySeconds);
        Assert.Equal(29495296, t.ExpectedFileSize);
        Assert.False(t.TreatEmptyAsIncomplete);
        Assert.False(t.UniformFileSize);
        Assert.Equal(4, t.TransferConcurrency);
        Assert.Equal(2, t.TransferConnections);
        Assert.Equal(TransferOrder.OldestFirst, t.TransferOrder);
        Assert.False(t.FastListing);
        Assert.False(t.AutoRefetchChanged);

        Assert.Equal((100, 200, true, true, 640, 400, 420), (record.Window!.Left, record.Window.Top, record.Window.Compact, record.Window.DetailsOpen, record.Window.NormalWidth, record.Window.CompactWidth, record.Window.DetailsHeight));
        Assert.Equal(20, record.Window.GraphMinutes);
        Assert.Equal(RunRecord.CurrentFormatVersion, record.FormatVersion);
        Assert.True(record.Generation >= 3);

        // 一時ファイルは残さない (書き終えてから置き換えている)。
        Assert.Equal(["runtime.json"], Directory.GetFiles(_dir.Path).Select(Path.GetFileName));
    }

    [Fact]
    public void 秘密は記録に入れない()
    {
        var settings = Settings();
        settings.SetPassword("SECRET-PASSWORD");
        Assert.NotNull(settings.ProtectedPassword);

        var store = new RunRecordStore(RecordFile);
        store.Load();
        var id = store.BeginRun(RunTarget.FromSettings(settings), T0);
        store.EndRun(id, RunEndState.Failed, T0.AddMinutes(1), "認証に失敗しました。");
        Assert.True(store.Flush(Wait));

        var text = File.ReadAllText(RecordFile);
        Assert.DoesNotContain("SECRET-PASSWORD", text);
        Assert.DoesNotContain(settings.ProtectedPassword!, text);
        Assert.DoesNotContain("SECRET-KEY-FILE", text);
        Assert.DoesNotContain("Password", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Passphrase", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("PrivateKey", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("TrustedHostKeys", text, StringComparison.OrdinalIgnoreCase);

        // 記録の型そのものに、秘密を入れる場所が無いこと (あとで項目を足したときに気付けるように)。
        foreach (var type in new[] { typeof(RunRecord), typeof(RunInfo), typeof(RunTarget), typeof(WindowInfo) })
        {
            foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                Assert.DoesNotMatch("(?i)password|passphrase|secret|key|credential|token", property.Name);
            }
        }
    }

    [Fact]
    public void 古い_Run_からの遅れた更新は_新しい_Run_の記録を変えない()
    {
        var store = new RunRecordStore(RecordFile);
        store.Load();
        var old = store.BeginRun(Target(), T0);
        store.UpdateTimes(old, T0.AddMinutes(1), null);

        var other = Target();
        other.RemoteDirectory = "/xustrg0/2026A8001/123457";
        var current = store.BeginRun(other, T0.AddHours(1));

        // 前の監視から、遅れて届いた更新。
        Assert.False(store.UpdateTimes(old, T0.AddHours(2), T0.AddHours(2)));
        Assert.False(store.EndRun(old, RunEndState.Failed, T0.AddHours(2), "遅れて届いた失敗"));
        Assert.True(store.Flush(Wait));

        var run = Reload().LastRun!;
        Assert.Equal(current, run.RunId);
        Assert.Equal("/xustrg0/2026A8001/123457", run.Target.RemoteDirectory);
        Assert.Equal(RunEndState.Running, run.State);
        Assert.Null(run.LastScanUtc);
        Assert.Null(run.LastNewSaveUtc);
    }

    [Fact]
    public void 停止した後の遅れた更新が_記録を監視中に戻さない()
    {
        var store = new RunRecordStore(RecordFile);
        store.Load();
        var id = store.BeginRun(Target(), T0);
        store.UpdateTimes(id, T0.AddMinutes(10), T0.AddMinutes(9));
        Assert.True(store.EndRun(id, RunEndState.UserStopped, T0.AddMinutes(11)));

        // 停止の記録の後に届いた、時刻の更新。時刻は入れてよいが、状態は「利用者が停止」のまま。
        Assert.True(store.UpdateTimes(id, T0.AddMinutes(12), null));

        // 古い時刻は入れない (後戻りさせない)。
        Assert.False(store.UpdateTimes(id, T0.AddMinutes(3), T0.AddMinutes(3)));

        // 利用者の停止として記録したものを、あとから別の終わり方で上書きしない。「監視中」へ戻すこともできない。
        Assert.False(store.EndRun(id, RunEndState.Failed, T0.AddMinutes(13), "あとから届いた失敗"));
        Assert.False(store.EndRun(id, RunEndState.Running, T0.AddMinutes(13)));
        Assert.True(store.Flush(Wait));

        var run = Reload().LastRun!;
        Assert.Equal(RunEndState.UserStopped, run.State);
        Assert.Equal(T0.AddMinutes(11), run.EndedUtc);
        Assert.Null(run.EndDetail);
        Assert.Equal(T0.AddMinutes(12), run.LastScanUtc);
        Assert.Equal(T0.AddMinutes(9), run.LastNewSaveUtc);
    }

    [Fact]
    public void 自動の取り直しの項目が無い古い記録は_有効として読む()
    {
        // 自動の取り直しが入る前の版が書いた記録。
        File.WriteAllText(RecordFile, """
            { "FormatVersion": 1, "Generation": 3, "LastRun": { "RunId": "old", "State": "Running",
              "Target": { "UserName": "u", "Host": "h", "Port": 22, "RemoteDirectory": "/data/run1", "LocalDirectory": "D:\\Data\\run1", "FilePattern": "*.img" } } }
            """);
        var target = Reload().LastRun!.Target;
        Assert.True(target.AutoRefetchChanged);
        Assert.True(target.ApplyTo(new AppSettings { AutoRefetchChanged = false }).AutoRefetchChanged);

        // 取得しないファイルの名前の項目も無い (0.3.3 まで)。外すものは無いとして読み、いまの既定の設定と同じ Run とみなす。
        Assert.Equal(string.Empty, target.ExcludePattern);
        Assert.DoesNotContain(target.Differences(RunTarget.FromSettings(target.ApplyTo(new AppSettings()))), d => d.Label == "取得しないファイルの名前");
    }

    [Theory]
    [InlineData("null")]
    [InlineData("\"\"")]
    public void 取得しないファイルの名前が空や_null_の記録は_外すものが無いとして読む(string value)
    {
        File.WriteAllText(RecordFile, $$"""
            { "FormatVersion": 1, "Generation": 3, "LastRun": { "RunId": "old", "State": "Running",
              "Target": { "UserName": "u", "Host": "h", "Port": 22, "RemoteDirectory": "/data/run1", "LocalDirectory": "D:\\Data\\run1", "FilePattern": "*", "ExcludePattern": {{value}} } } }
            """);
        var target = Reload().LastRun!.Target;
        Assert.Equal(string.Empty, target.ExcludePattern);
        Assert.Equal("*.tmp", target.ApplyTo(new AppSettings { ExcludePattern = "*.tmp" }).ExcludePattern); // 再開では、いまの設定の値
    }

    [Fact]
    public void 取得しないファイルの名前は記録するが_変えても同じ_Run_で_再開ではいまの設定の値を使う()
    {
        // 「要確認」に出ているファイルを、止めて除外に足し、同じ Run のまま再開できるように (2026-12-04 作者の依頼)。
        var settings = Settings();
        settings.ExcludePattern = " *.tmp;*.bak ";
        var target = RunTarget.FromSettings(settings);
        Assert.Equal("*.tmp;*.bak", target.ExcludePattern);

        var store = new RunRecordStore(RecordFile);
        store.Load();
        store.BeginRun(target, T0);
        Assert.True(store.Flush(Wait));
        var reloaded = Reload().LastRun!.Target;
        Assert.Equal("*.tmp;*.bak", reloaded.ExcludePattern);

        // 除外を変えても、別の Run とはみなさない (再開の確かめを出さない)。
        Assert.Empty(reloaded.Differences(Target()));
        Assert.True(reloaded.SameRunAs(Target()));

        // 再開のときは、記録の値ではなく、いまの設定の値を使う (外すものを足したのに、再開で戻らない)。
        var current = Settings();
        current.ExcludePattern = "*.log";
        var resumed = reloaded.ApplyTo(current);
        Assert.Equal("*.log", resumed.ExcludePattern);
        Assert.Equal("*.log", SettingsRules.BuildOptions(resumed, SettingsRules.BuildConnection(resumed, "pw", string.Empty, null)).ExcludePattern);
        Assert.Equal(string.Empty, reloaded.ApplyTo(Settings()).ExcludePattern);
    }

    [Fact]
    public void 停止の操作をしないまま終わった_Run_は_監視中のまま残る()
    {
        // 電源断・強制終了: 開始と途中の時刻だけが書かれていて、終わりの記録が無い。
        var store = new RunRecordStore(RecordFile);
        store.Load();
        var id = store.BeginRun(Target(), T0);
        store.UpdateTimes(id, T0.AddMinutes(30), T0.AddMinutes(29));
        Assert.True(store.Flush(Wait));

        var run = Reload().LastRun!;
        Assert.Equal(RunEndState.Running, run.State);
        Assert.Equal(T0.AddMinutes(30), run.LastScanUtc);
    }

    [Fact]
    public async Task 同時に届いた更新でも_最後に残るのは最も新しい内容()
    {
        var store = new RunRecordStore(RecordFile);
        store.Load();
        var id = store.BeginRun(Target(), T0);

        // いくつものスレッドから、順不同で時刻の更新が届く。
        var updates = Enumerable.Range(1, 200).Select(i => Task.Run(() => store.UpdateTimes(id, T0.AddSeconds(i), T0.AddSeconds(i - 1))));
        await Task.WhenAll(updates);
        Assert.True(store.Flush(Wait));

        var record = Reload();
        Assert.Equal(T0.AddSeconds(200), record.LastRun!.LastScanUtc);
        Assert.Equal(T0.AddSeconds(199), record.LastRun.LastNewSaveUtc);
        Assert.Equal(store.Snapshot().Generation, record.Generation);
    }

    [Theory]
    [InlineData("{ \"LastRun\": { \"RunId\": \"x\", ")]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("{ \"FormatVersion\": 99 }")]
    [InlineData("{ \"LastRun\": { \"RunId\": \"x\", \"Target\": null } }")]
    [InlineData("{ \"LastRun\": { \"RunId\": \"\", \"Target\": { \"Host\": \"h\" } } }")]
    [InlineData("{ \"LastRun\": { \"RunId\": \"x\", \"Target\": { \"Host\": \"h\", \"RemoteDirectory\": null } } }")]
    public void 壊れた記録は_読めないと分かり_元のファイルを残す(string content)
    {
        File.WriteAllText(RecordFile, content);
        var store = new RunRecordStore(RecordFile);
        var load = store.Load();

        Assert.Equal(RunRecordLoadKind.Broken, load.Kind);
        Assert.False(string.IsNullOrWhiteSpace(load.Problem));
        Assert.Null(load.Record.LastRun);
        Assert.Equal(content, File.ReadAllText(RecordFile));

        // 次に書くときは、読めなかった元のファイルを別名で残してから書く。
        store.BeginRun(Target(), T0);
        Assert.True(store.Flush(Wait));
        Assert.Null(store.WriteProblem);
        var kept = Assert.Single(Directory.GetFiles(_dir.Path, "runtime.json.unreadable-*"));
        Assert.Equal(content, File.ReadAllText(kept));
        Assert.NotNull(Reload().LastRun);
    }

    [Fact]
    public void 読めなかった記録の写しは_書き直しをくり返しても_1_つだけ()
    {
        File.WriteAllText(RecordFile, "{ broken");
        var store = new RunRecordStore(RecordFile);
        Assert.Equal(RunRecordLoadKind.Broken, store.Load().Kind);

        // 記録のファイルを、ほかのプログラムが開いたままにしている (読めるが、置き換えられない)。
        using (new FileStream(RecordFile, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            store.BeginRun(Target(), T0);
            Assert.True(store.Flush(Wait));
            Assert.NotNull(store.WriteProblem);

            // 書けない間、間を置いて書き直す。そのたびに写しを増やさない (写しの名前は秒まで。秒をまたいで確かめる)。
            for (var i = 0; i < 2; i++)
            {
                Thread.Sleep(1100);
                store.RetryWrite();
                Assert.True(store.Flush(Wait));
                Assert.NotNull(store.WriteProblem);
            }
        }

        store.RetryWrite();
        Assert.True(store.Flush(Wait));
        Assert.Null(store.WriteProblem);
        var kept = Assert.Single(Directory.GetFiles(_dir.Path, "runtime.json.unreadable-*"));
        Assert.Equal("{ broken", File.ReadAllText(kept));
        Assert.NotNull(Reload().LastRun);
    }

    [Fact]
    public async Task 一瞬だけ開けなくても_壊れた記録とは扱わない()
    {
        var store = new RunRecordStore(RecordFile);
        store.Load();
        store.BeginRun(Target(), T0);
        Assert.True(store.Flush(Wait));

        // ほかのプログラム (ウイルス対策・バックアップなど) が、読もうとした瞬間だけ、記録を開いている。
        using (var held = new FileStream(RecordFile, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var release = Task.Run(async () =>
            {
                await Task.Delay(150);
                held.Dispose();
            });
            var load = new RunRecordStore(RecordFile).Load();
            await release;

            Assert.Equal(RunRecordLoadKind.Loaded, load.Kind);
            Assert.NotNull(load.Record.LastRun);
        }

        // 読み直した後で書いても、「読めなかった記録」としての退避はしない。
        Assert.Empty(Directory.GetFiles(_dir.Path, "runtime.json.unreadable-*"));
    }

    [Fact]
    public void ずっと開けないときは_読めないと分かる()
    {
        var store = new RunRecordStore(RecordFile);
        store.Load();
        store.BeginRun(Target(), T0);
        Assert.True(store.Flush(Wait));

        using var held = new FileStream(RecordFile, FileMode.Open, FileAccess.Read, FileShare.None);
        var load = new RunRecordStore(RecordFile).Load();
        Assert.Equal(RunRecordLoadKind.Broken, load.Kind);
        Assert.StartsWith("開けません", load.Problem);
        Assert.Null(load.Record.LastRun);
    }

    [Fact]
    public void 書けなかったら理由が残り_書けるようになったら消える()
    {
        // 記録を置くはずのフォルダの名前で、ファイルが在る (フォルダを作れない)。
        var blocker = _dir.File("profile");
        File.WriteAllText(blocker, "x");
        var store = new RunRecordStore(Path.Combine(blocker, "runtime.json"));
        Assert.Equal(RunRecordLoadKind.None, store.Load().Kind);

        var id = store.BeginRun(Target(), T0);
        Assert.True(store.Flush(Wait));
        Assert.False(string.IsNullOrWhiteSpace(store.WriteProblem));

        // 覚えている内容は失っていない。原因が無くなれば、次の更新で最新の内容が書かれる。
        File.Delete(blocker);
        store.UpdateTimes(id, T0.AddMinutes(1), null);
        Assert.True(store.Flush(Wait));
        Assert.Null(store.WriteProblem);
        var run = new RunRecordStore(Path.Combine(blocker, "runtime.json")).Load().Record.LastRun!;
        Assert.Equal(id, run.RunId);
        Assert.Equal(T0.AddMinutes(1), run.LastScanUtc);
    }

    [Fact]
    public void 記録の置き場所は_設定ファイルごとに分かれる()
    {
        var a = RunRecordStore.DefaultPath(@"C:\Users\someone\AppData\Roaming\SftpWatcher\settings.json");
        var b = RunRecordStore.DefaultPath(@"D:\experiments\2026A8001\settings.json");
        Assert.NotEqual(a, b);
        Assert.EndsWith("runtime.json", a);
        Assert.Contains("profiles", a);

        // 同じファイルなら、書き方 (大文字小文字) が違っても同じ場所。
        Assert.Equal(b, RunRecordStore.DefaultPath(@"d:\EXPERIMENTS\2026a8001\Settings.json"));
    }

    // ---------------------------------------------------------------- 対象の比較と、再開のための設定

    [Fact]
    public void 同じ_Run_かどうかは_取得する対象で決める()
    {
        var previous = Target();
        var same = Target();
        same.ScanIntervalSeconds = 30;      // 監視間隔や同時転送数が違っても、同じ Run
        same.TransferConcurrency = 8;
        same.Host = "XHPCFEP.hpc.spring8.or.jp";
        same.RemoteDirectory += "/";
        same.LocalDirectory = same.LocalDirectory.ToLowerInvariant();
        Assert.True(previous.SameRunAs(same));
        Assert.Empty(previous.Differences(same));

        var other = Target();
        other.UserName = "Tanaka"; // ユーザー名は大文字小文字を区別する
        other.RemoteDirectory = "/xustrg0/2026A8001/123457";
        other.LocalDirectory = @"D:\SACLA\Data\123457";
        other.FilePattern = "*.img";
        other.FollowSymlinks = true;
        other.FollowFolderLinks = false;
        var differences = previous.Differences(other);
        Assert.Equal(["接続先", "取得元", "保存先", "取得するファイルの名前", "シンボリックリンク", "フォルダへのシンボリックリンク"], differences.Select(d => d.Label));
        Assert.Equal(("中も取得する", "中は取得しない"), (differences[5].This, differences[5].Other));
        Assert.Equal(("/xustrg0/2026A8001/123456", "/xustrg0/2026A8001/123457"), (differences[1].This, differences[1].Other));
        Assert.False(previous.SameRunAs(other));
    }

    [Fact]
    public void 前回の対象で再開するための設定は_前回と同じ監視の指定になる()
    {
        var original = Settings();
        var target = RunTarget.FromSettings(original);

        // いまの設定は、別の Run に変わっている。認証 (秘密鍵とホスト鍵の登録) は、いまの設定のものを使う。
        var current = Settings();
        current.RemotePath = "/xustrg0/2026A8001/999999";
        current.LocalDirectory = @"E:\Other";
        current.FilePattern = "*";
        current.ScanIntervalSeconds = 60;
        current.TrustedHostKeys["xhpcfep.hpc.spring8.or.jp:22"] = ["SHA256:abc"];

        var resumed = target.ApplyTo(current);
        var expected = SettingsRules.BuildOptions(original, SettingsRules.BuildConnection(original, "pw", string.Empty, null));
        var actual = SettingsRules.BuildOptions(resumed, SettingsRules.BuildConnection(resumed, "pw", string.Empty, null));

        Assert.Equal(expected.Connection.Identity, actual.Connection.Identity);
        Assert.Equal(expected.RemoteDirectory, actual.RemoteDirectory);
        Assert.Equal(@"D:\SACLA\Data\123456", actual.LocalDirectory); // フォルダ名を二重に足さない
        Assert.Equal(expected.LocalDirectory, actual.LocalDirectory);
        Assert.Equal(expected.FilePattern, actual.FilePattern);
        Assert.Equal(expected.FollowSymlinks, actual.FollowSymlinks);
        Assert.True(actual.FollowFolderSymlinks);
        Assert.Equal(expected.FollowFolderSymlinks, actual.FollowFolderSymlinks);
        Assert.Equal(expected.ScanInterval, actual.ScanInterval);
        Assert.Equal(expected.StabilityInterval, actual.StabilityInterval);
        Assert.Equal(expected.ExpectedFileSize, actual.ExpectedFileSize);
        Assert.Equal(expected.TreatEmptyAsIncomplete, actual.TreatEmptyAsIncomplete);
        Assert.Equal(expected.UnusualSizeStabilityFactor, actual.UnusualSizeStabilityFactor);
        Assert.Equal(expected.TransferConcurrency, actual.TransferConcurrency);
        Assert.Equal(expected.TransferConnections, actual.TransferConnections);
        Assert.Equal(expected.TransferOrder, actual.TransferOrder);
        Assert.Equal(expected.ListPipelineDepth, actual.ListPipelineDepth);
        Assert.False(actual.AutoRefetchChanged);
        Assert.Equal(expected.AutoRefetchChanged, actual.AutoRefetchChanged);
        Assert.Equal(["SHA256:abc"], actual.Connection.TrustedHostKeyFingerprints);
        Assert.True(target.SameRunAs(RunTarget.FromSettings(resumed)));

        // いまの設定そのものは、書き換えない。
        Assert.Equal("/xustrg0/2026A8001/999999", current.RemotePath);
    }

    // ---------------------------------------------------------------- 窓の位置

    [Fact]
    public void 窓の位置は_いまある画面の作業領域の中に収める()
    {
        var primary = new Rectangle(0, 0, 1920, 1040);
        var second = new Rectangle(1920, 0, 2560, 1400);
        var size = new Size(516, 235);

        // 画面の中なら、そのまま。
        Assert.Equal(new Point(300, 200), WindowPlacement.Fit(new Rectangle(new Point(300, 200), size), [primary, second]));
        Assert.Equal(new Point(2500, 900), WindowPlacement.Fit(new Rectangle(new Point(2500, 900), size), [primary, second]));

        // 2 台目のモニターを外した: 主画面の中へ収める。
        Assert.Equal(new Point(1920 - 516, 900 - 95), WindowPlacement.Fit(new Rectangle(new Point(2500, 900), size), [primary]));

        // 端からはみ出している: 画面の中へ寄せる。
        Assert.Equal(new Point(0, 0), WindowPlacement.Fit(new Rectangle(new Point(-200, -50), size), [primary]));
        Assert.Equal(new Point(1920 - 516, 1040 - 235), WindowPlacement.Fit(new Rectangle(new Point(1800, 1000), size), [primary]));

        // どの画面からも遠く離れている: 主画面へ。
        Assert.Equal(new Point(1920 - 516, 0), WindowPlacement.Fit(new Rectangle(new Point(9000, -4000), size), [primary, second]));

        // 窓が画面より大きいときは、左上を画面に合わせる (タイトルバーが見えるように)。
        Assert.Equal(new Point(0, 0), WindowPlacement.Fit(new Rectangle(100, 100, 3000, 2000), [primary]));
    }
}
