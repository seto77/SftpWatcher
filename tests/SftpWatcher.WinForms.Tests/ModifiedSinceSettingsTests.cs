using SftpWatcher.Core;
using SftpWatcher.Core.Tests;
using Xunit;

namespace SftpWatcher.WinForms.Tests;

/// <summary>「指定した日時以降のファイルだけ取得する」の、設定の画面・設定ファイル・Run の記録・小窓の表示。</summary>
public sealed class ModifiedSinceSettingsTests : IDisposable
{
    private readonly TempDirectory _dir = new();
    private readonly FakeRemote _remote = new();

    public void Dispose() => _dir.Dispose();

    private string SettingsFile => _dir.File("settings.json");

    private SettingsStore Store(DateTime? sinceUtc = null)
    {
        var store = new SettingsStore(SettingsFile);
        Assert.True(store.Commit(new AppSettings { Host = "h", UserName = "u", RemotePath = "/data/run1", LocalDirectory = @"D:\Data", ModifiedSinceUtc = sinceUtc }).Ok);
        return store;
    }

    private SettingsForm Open(SettingsStore store, bool watching = false) => new(store, new SessionSecrets(), _remote, NullLog.Instance, watching);

    [Fact]
    public void 既定はチェックなしで_日時の欄はチェックを入れたときだけ入力でき_その時点の日時が入る() => Sta.Run(() =>
    {
        using var form = Open(Store());
        var check = form.Find<CheckBox>("chkSince");
        var picker = form.Find<DateTimePicker>("dtpSince");
        Assert.False(check.Checked);
        Assert.False(picker.Enabled);
        Assert.Equal("tabFolders", check.Parent!.Name);
        Assert.Equal("指定した日時以降のファイルだけ取得する", check.Text);
        Assert.StartsWith("通常はチェックなし (", form.Find<Label>("lblSinceNote").Text, StringComparison.Ordinal);
        Assert.Null(form.ReadDraft(out _).ModifiedSinceUtc);

        var before = DateTime.Now;
        check.Checked = true;
        var after = DateTime.Now;
        Assert.True(picker.Enabled);
        Assert.Equal(0, picker.Value.Second);
        Assert.InRange(picker.Value, SettingsForm.SinceForPicker(before), after);
        Assert.True(form.IsDirty());

        check.Checked = false;
        Assert.False(picker.Enabled);
        Assert.Null(form.ReadDraft(out _).ModifiedSinceUtc);
        Assert.False(form.IsDirty());
    });

    [Fact]
    public void 画面ではPCの時刻で入れ_協定世界時で保存し_開き直すと同じ日時が出る() => Sta.Run(() =>
    {
        var store = Store();
        var typed = new DateTime(2026, 11, 27, 9, 30, 0);
        using (var form = Open(store))
        {
            form.Find<CheckBox>("chkSince").Checked = true;
            form.Find<DateTimePicker>("dtpSince").Value = typed;
            Assert.True(form.TrySave(out var problems)!.Ok);
            Assert.Empty(problems);
        }

        var expectedUtc = DateTime.SpecifyKind(typed, DateTimeKind.Local).ToUniversalTime();
        var saved = new SettingsStore(SettingsFile).Load().Settings;
        Assert.Equal(expectedUtc, saved.ModifiedSinceUtc);
        Assert.Equal(DateTimeKind.Utc, saved.ModifiedSinceUtc!.Value.Kind);
        Assert.Contains($"\"ModifiedSinceUtc\": \"{expectedUtc:yyyy-MM-ddTHH:mm:ss}Z\"", File.ReadAllText(SettingsFile));

        var reopened = new SettingsStore(SettingsFile);
        reopened.Load();
        using (var form = Open(reopened))
        {
            Assert.True(form.Find<CheckBox>("chkSince").Checked);
            Assert.True(form.Find<DateTimePicker>("dtpSince").Enabled);
            Assert.Equal(typed, form.Find<DateTimePicker>("dtpSince").Value);
            Assert.False(form.IsDirty());

            // 外して保存すると、指定なしに戻る。
            form.Find<CheckBox>("chkSince").Checked = false;
            Assert.True(form.TrySave(out _)!.Ok);
        }

        Assert.Null(new SettingsStore(SettingsFile).Load().Settings.ModifiedSinceUtc);
    });

    [Fact]
    public void 日時の欄を変えずに保存し直すと_元の協定世界時をそのまま保ち_変えたときだけ組み立て直す() => Sta.Run(() =>
    {
        // 画面に出ない秒まで入った値 (夏時間の切り替わりで 2 回ある時刻のように、画面の地方時からは組み立て直せない値の代わり)。
        var original = new DateTime(2026, 11, 27, 0, 30, 17, DateTimeKind.Utc);
        var store = Store(original);
        using (var form = Open(store))
        {
            Assert.False(form.IsDirty());
            form.Find<TextBox>("txtPattern").Text = "*.img;*.tif";
            Assert.True(form.TrySave(out var problems)!.Ok);
            Assert.Empty(problems);
        }

        Assert.Equal(original, new SettingsStore(SettingsFile).Load().Settings.ModifiedSinceUtc);

        // 日時を変えたら、画面の地方時 (分まで) から組み立てる。
        var typed = new DateTime(2026, 11, 28, 8, 15, 0);
        var reopened = new SettingsStore(SettingsFile);
        reopened.Load();
        using (var form = Open(reopened))
        {
            form.Find<DateTimePicker>("dtpSince").Value = typed;
            Assert.True(form.TrySave(out _)!.Ok);
        }

        Assert.Equal(ModifiedSince.FromLocal(typed), new SettingsStore(SettingsFile).Load().Settings.ModifiedSinceUtc);

        // 外してから入れ直したら、その時点の日時 (元の値には戻さない)。
        var again = new SettingsStore(SettingsFile);
        again.Load();
        using (var form = Open(again))
        {
            form.Find<CheckBox>("chkSince").Checked = false;
            var before = DateTime.Now;
            form.Find<CheckBox>("chkSince").Checked = true;
            Assert.True(form.TrySave(out _)!.Ok);
            Assert.InRange(new SettingsStore(SettingsFile).Load().Settings.ModifiedSinceUtc!.Value, ModifiedSince.FromLocal(before), DateTime.UtcNow);
        }
    });

    [Fact]
    public void 夏時間が切り替わる時刻を見分け_日本の時刻では知らせを出さない() => Sta.Run(() =>
    {
        // 米国東部: 2026-03-08 02:30 は無い時刻、2026-11-01 01:30 は 2 回ある時刻。
        var eastern = TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time");
        Assert.True(SettingsForm.IsDaylightEdge(new DateTime(2026, 3, 8, 2, 30, 0), eastern));
        Assert.True(SettingsForm.IsDaylightEdge(new DateTime(2026, 11, 1, 1, 30, 0), eastern));
        Assert.False(SettingsForm.IsDaylightEdge(new DateTime(2026, 11, 1, 2, 30, 0), eastern));
        Assert.False(SettingsForm.IsDaylightEdge(new DateTime(2026, 11, 27, 9, 30, 0), eastern));

        var tokyo = TimeZoneInfo.FindSystemTimeZoneById("Tokyo Standard Time");
        Assert.False(SettingsForm.IsDaylightEdge(new DateTime(2026, 3, 8, 2, 30, 0), tokyo));
        Assert.False(SettingsForm.IsDaylightEdge(new DateTime(2026, 11, 1, 1, 30, 0), tokyo));

        Assert.Equal("夏時間が切り替わる時刻なので、1 時間ずれることがあります。  切り替わりの 1 時間を外して指定してください。", SettingsForm.SinceDaylightNote);

        using var form = Open(Store());
        form.CreateControl();
        var note = form.Find<Label>("lblSinceNote");
        var plain = note.Text;
        form.Find<CheckBox>("chkSince").Checked = true;
        form.Find<DateTimePicker>("dtpSince").Value = new DateTime(2026, 3, 8, 2, 30, 0);
        if (!SettingsForm.IsDaylightEdge(new DateTime(2026, 3, 8, 2, 30, 0), TimeZoneInfo.Local))
        {
            Assert.Equal(plain, note.Text);
        }

        // 知らせを足しても、下の [接続と保存先をテスト] と重ならない。
        note.Text = plain + "\r\n" + SettingsForm.SinceDaylightNote;
        var test = form.Find<Button>("btnTest");
        Assert.True(note.Bottom - 2 <= test.Top, $"日時の説明 {note.Bounds} が [接続と保存先をテスト] {test.Bounds} と重なります。");
        Assert.True(note.Right <= form.Find<TabControl>("tabControl").DisplayRectangle.Width);
    });

    [Fact]
    public void 監視中は_日時の指定も変えられない() => Sta.Run(() =>
    {
        using var form = Open(Store(new DateTime(2026, 11, 27, 0, 30, 0, DateTimeKind.Utc)), watching: true);
        Assert.True(form.Find<CheckBox>("chkSince").Checked);
        Assert.False(form.Find<CheckBox>("chkSince").Enabled);
        Assert.False(form.Find<DateTimePicker>("dtpSince").Enabled);
    });

    [Fact]
    public void 日時の指定の欄にはツールチップがある() => Sta.Run(() =>
    {
        using var form = Open(Store());
        var tip = (ToolTip)typeof(SettingsForm).GetField("toolTip", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(form)!;
        Assert.Contains("更新日時", tip.GetToolTip(form.Find<CheckBox>("chkSince")));
        Assert.Contains("この PC の時刻", tip.GetToolTip(form.Find<DateTimePicker>("dtpSince")));
    });

    [Fact]
    public void 項目の無い古い設定ファイルは指定なしとして読み_時差の印の無い日時は協定世界時とみなす()
    {
        Assert.Null(AppSettings.Parse("{ \"Host\": \"h\" }").ModifiedSinceUtc);
        Assert.Null(AppSettings.Parse("{ \"ModifiedSinceUtc\": null }").ModifiedSinceUtc);

        var bare = AppSettings.Parse("{ \"ModifiedSinceUtc\": \"2026-11-27T00:30:00\" }").ModifiedSinceUtc;
        Assert.Equal(new DateTime(2026, 11, 27, 0, 30, 0, DateTimeKind.Utc), bare);
        Assert.Equal(DateTimeKind.Utc, bare!.Value.Kind);

        var offset = AppSettings.Parse("{ \"ModifiedSinceUtc\": \"2026-11-27T09:30:00+09:00\" }").ModifiedSinceUtc;
        Assert.Equal(new DateTime(2026, 11, 27, 0, 30, 0, DateTimeKind.Utc), offset);
        Assert.Equal(DateTimeKind.Utc, offset!.Value.Kind);
    }

    [Fact]
    public void 設定から監視の指定を作ると_日時が渡る()
    {
        var since = new DateTime(2026, 11, 27, 0, 30, 0, DateTimeKind.Utc);
        var connection = new ConnectionSettings { Host = "h", UserName = "u" };
        Assert.Equal(since, SettingsRules.BuildOptions(new AppSettings { RemotePath = "/d", LocalDirectory = @"D:\x", ModifiedSinceUtc = since }, connection).ModifiedSinceUtc);
        Assert.Null(SettingsRules.BuildOptions(new AppSettings { RemotePath = "/d", LocalDirectory = @"D:\x" }, connection).ModifiedSinceUtc);
    }

    [Fact]
    public void Run_の記録は日時を引き継ぐが_変えても別の_Run_とはみなさない()
    {
        var since = new DateTime(2026, 11, 27, 0, 30, 0, DateTimeKind.Utc);
        var settings = new AppSettings { Host = "h", UserName = "u", RemotePath = "/data/run1", LocalDirectory = @"D:\Data", ModifiedSinceUtc = since };
        var target = RunTarget.FromSettings(settings);
        Assert.Equal(since, target.ModifiedSinceUtc);

        // 日時だけが違う設定は、同じ Run (取得済みの画像は、そのまま。以後は新しい日時で選ぶ)。
        var later = settings.Clone();
        later.ModifiedSinceUtc = since.AddHours(1);
        Assert.True(target.SameRunAs(RunTarget.FromSettings(later)));
        later.ModifiedSinceUtc = null;
        Assert.Empty(target.Differences(RunTarget.FromSettings(later)));

        // 前の Run を再開するときは、その Run の日時を使う (ほかの取得条件と同じ)。
        Assert.Equal(since, target.ApplyTo(later).ModifiedSinceUtc);
        Assert.Null(RunTarget.FromSettings(later).ApplyTo(settings).ModifiedSinceUtc);
    }

    [Fact]
    public void Run_の記録に日時を書いて読み戻せ_項目の無い古い記録は指定なしとして読む()
    {
        var file = _dir.File("runtime.json");
        var since = new DateTime(2026, 11, 27, 0, 30, 0, DateTimeKind.Utc);
        var store = new RunRecordStore(file);
        store.Load();
        store.BeginRun(RunTarget.FromSettings(new AppSettings { Host = "h", UserName = "u", RemotePath = "/data/run1", LocalDirectory = @"D:\Data", ModifiedSinceUtc = since }), since);
        Assert.True(store.Flush(TimeSpan.FromSeconds(10)));
        var target = new RunRecordStore(file).Load().Record.LastRun!.Target;
        Assert.Equal(since, target.ModifiedSinceUtc!.Value.ToUniversalTime());

        File.WriteAllText(file, """
            { "FormatVersion": 1, "Generation": 3, "LastRun": { "RunId": "old", "State": "Running",
              "Target": { "UserName": "u", "Host": "h", "Port": 22, "RemoteDirectory": "/data/run1", "LocalDirectory": "D:\\Data\\run1", "FilePattern": "*.img" } } }
            """);
        var old = new RunRecordStore(file).Load().Record.LastRun!.Target;
        Assert.Null(old.ModifiedSinceUtc);
        Assert.Null(old.ApplyTo(new AppSettings { ModifiedSinceUtc = since }).ModifiedSinceUtc);
    }

    // ---------------------------------------------------------------- 小窓

    private static readonly DateTime Now = new(2026, 11, 27, 7, 0, 0, DateTimeKind.Utc);

    private static StatusContext Context(DateTime? since) => new()
    {
        Host = "h",
        Identity = "u@h:22",
        RemoteDirectory = "/data/run1",
        LocalDirectory = @"D:\Data\run1",
        Options = new WatchOptions
        {
            Connection = new ConnectionSettings { Host = "h", UserName = "u" },
            RemoteDirectory = "/data/run1",
            LocalDirectory = @"D:\Data\run1",
            ModifiedSinceUtc = since,
        },
    };

    private static WatcherStatus Watching(TrackerCounts counts) => new()
    {
        State = WatcherState.Watching,
        DirectoryState = RemoteDirectoryState.Ok,
        Counts = counts,
        LastSuccessfulScan = Now.AddSeconds(-6).ToLocalTime(),
        LastSuccessfulScanUtc = Now.AddSeconds(-6),
        ScanSucceededThisConnection = true,
        StabilityInterval = TimeSpan.FromSeconds(2),
    };

    [Fact]
    public void 全部が指定の日時より前なら_見出しはまだありませんのまま_知らせの行で日時の指定のためと分かる()
    {
        var since = new DateTime(2026, 11, 27, 0, 30, 0, DateTimeKind.Utc);
        var view = StatusPresenter.Build(Watching(default(TrackerCounts) with { RemoteCountAtLastScan = 123, OlderThanSince = 123 }), Context(since), Now);
        Assert.Equal(StatusHelp.NothingYet.Shown, view.Headline);
        Assert.Equal(StatusKind.Waiting, view.Kind);
        Assert.Equal(StatusHelp.Join($"指定の日時 ({ModifiedSince.Text(since)}) より前のファイル 123 件は取得していません。", StatusHelp.OlderThanSince.Action), view.NoticeLine);
        Assert.False(view.NoticeWarning);
        Assert.Contains("[停止…]", view.NoticeLine);

        // [詳細・ログ] には、指定と、指定より前で対象外の件数を出す。
        Assert.Contains($"取得するファイル: すべてのファイル (更新日時が {ModifiedSince.Text(since)} 以降のものだけ)", view.Details);
        Assert.Contains("サーバー側の件数: 123 (指定の日時より前で対象外 123 件)", view.Details);

        // 中を読めないフォルダもあるときは、見出しと知らせの先頭はそれ。日時の知らせも続けて出す。「ほかに、」とは言わない (点検の指摘)。
        var both = StatusPresenter.Build(Watching(default(TrackerCounts) with { RemoteCountAtLastScan = 123, OlderThanSince = 123 }) with { UnreadableFolders = 1, UnreadableFolderExample = "100006" }, Context(since), Now);
        Assert.Equal((StatusKind.Waiting, "待機　読めないフォルダ 1 個"), (both.Kind, both.Headline));
        Assert.StartsWith("サーバー側のフォルダ 1 個 (100006)", both.Notices[0], StringComparison.Ordinal);
        Assert.StartsWith($"指定の日時 ({ModifiedSince.Text(since)}) より前のファイル 123 件は取得していません。", both.Notices[1], StringComparison.Ordinal);
        Assert.DoesNotContain(both.Notices, n => n.Contains("ほかに、", StringComparison.Ordinal));

        // 指定が無ければ、これまでどおり (日時の文は出ない)。
        var plain = StatusPresenter.Build(Watching(default(TrackerCounts) with { RemoteCountAtLastScan = 0 }), Context(null), Now);
        Assert.Equal(StatusHelp.NothingYet.Shown, plain.Headline);
        Assert.DoesNotContain("指定の日時", plain.NoticeLine);
        Assert.DoesNotContain("指定の日時", plain.Details);
        Assert.DoesNotContain("以降のものだけ", plain.Details);
    }

    [Fact]
    public void 取得しないファイルの名前があれば_まだありませんの知らせと詳細に_いまの条件として出す()
    {
        // 外すものがあると「すべてのファイル」ではないので、知らせの行に、いまの条件を添える (条件の間違いに気付けるように)。
        var context = Context(null);
        context = context with { Options = context.Options! with { ExcludePattern = "*.tmp;*.bak" } };
        var view = StatusPresenter.Build(Watching(default(TrackerCounts) with { RemoteCountAtLastScan = 0 }), context, Now);
        Assert.Equal(StatusHelp.NothingYet.Shown, view.Headline);
        Assert.Contains("(いまの条件: [すべてのファイル (*.tmp;*.bak を除く)])", view.NoticeLine);
        Assert.Contains("取得するファイル: すべてのファイル (*.tmp;*.bak を除く) / 監視間隔", view.Details);

        // 外すものが無ければ、これまでどおり (条件は添えない)。
        var plain = StatusPresenter.Build(Watching(default(TrackerCounts) with { RemoteCountAtLastScan = 0 }), Context(null), Now);
        Assert.DoesNotContain("いまの条件", plain.NoticeLine);
        Assert.Contains("取得するファイル: すべてのファイル / 監視間隔", plain.Details);
    }

    [Fact]
    public void 取得するものがあれば_日時の知らせは出さず_詳細にだけ件数を出す()
    {
        var since = new DateTime(2026, 11, 27, 0, 30, 0, DateTimeKind.Utc);
        var view = StatusPresenter.Build(Watching(default(TrackerCounts) with { Completed = 5, RemoteCountAtLastScan = 15, OlderThanSince = 10 }), Context(since), Now);
        Assert.Equal(StatusHelp.Watching.Shown, view.Headline);
        Assert.DoesNotContain(view.Notices, n => n.Contains("指定の日時", StringComparison.Ordinal));
        Assert.Contains("サーバー側の件数: 15 (指定の日時より前で対象外 10 件)", view.Details);
        Assert.Contains("取得済 5・未取得 0", view.Counts);
    }

    [Fact]
    public void 説明書の困ったときの表に_日時の指定の知らせがある()
    {
        Assert.Contains(StatusHelp.OlderThanSince, StatusHelp.All);
        Assert.Contains("指定の日時より前のファイル n 件は取得していません", StatusHelp.MarkdownTable());
    }
}
