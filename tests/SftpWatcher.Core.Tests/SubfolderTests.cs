using SftpWatcher.Core;
using SftpWatcher.Core.Sftp;

namespace SftpWatcher.Core.Tests;

/// <summary>
/// 取得元の下を、サブフォルダも含めて監視し、フォルダ構造ごと保存先へ写す (2026-12-03)。
/// 実験では 取得元/〈Run 番号〉/*.img と増えていく。取得元には実験のフォルダ (Run のフォルダができる場所) を指定するのが標準の使い方。
/// </summary>
public class SubfolderTests : IDisposable
{
    private const string RootPath = "/xustrg0/2026A8001";
    private readonly TempDirectory _dir = new();
    private protected readonly FakeRemote _remote = new() { Root = RootPath };
    private protected readonly ListLog _log = new();
    private long _folderTick;

    /// <summary>
    /// 変わっていないフォルダの中を読まずに済ませる仕組みの調整。null なら、試験用サーバーはフォルダの更新日時を一覧のたびに変えるので、
    /// 省く仕組みは働かない (毎回、全部のフォルダを読む)。派生クラス <see cref="SubfolderFolderSkipTests"/> が、省く仕組みを最大に効かせて同じ試験を回す。
    /// </summary>
    internal virtual RemoteMonitor.FolderSkipTuning? FolderSkip => null;

    public SubfolderTests()
    {
        if (FolderSkip is not null)
        {
            // 本物のファイルシステムと同じく、フォルダの中に名前を作る・消すと、そのフォルダの更新日時が変わるようにする。
            // 触るたびに 1 秒進む時計にして、同じ秒に重ならないようにする (試験は 1 秒より短い間に進むため)。
            var origin = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
            _remote.FolderClock = () => origin.AddSeconds(Interlocked.Increment(ref _folderTick));
        }
    }

    public void Dispose() => _dir.Dispose();

    private protected static async Task Until(Func<bool> condition, string what, int timeoutMs = 10000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline)
            {
                Assert.Fail("時間内に条件が成り立ちませんでした: " + what);
            }

            await Task.Delay(20);
        }
    }

    /// <summary>
    /// この後の走査が何回か終わるまで待つ (「起きていないこと」を確かめる前に使う。時間だけで待つと、混んだ機械では走査が 1 回も回らず、
    /// 壊れていても通ってしまう)。
    /// </summary>
    private protected static async Task ScansAfter(WatcherController controller, int count = 3)
    {
        var scans = controller.Metrics.ScanCount;
        await Until(() => controller.Metrics.ScanCount >= scans + count, "その後の走査");
    }

    /// <param name="pattern">取得するファイルの名前の決まり。null なら指定しない (既定のまま)。</param>
    /// <param name="folderLinks">フォルダを指すシンボリックリンクの中も取得する (既定はオフ)。</param>
    /// <param name="fileLinks">ファイルを指すシンボリックリンクも取得する (既定はオン)。</param>
    /// <param name="exclude">取得しないファイルの名前の決まり (既定は外さない)。</param>
    private protected WatcherController Start(
        string? pattern = "*.img", int stabilityMs = 150, DateTime? since = null, TimeSpan? emptyGrace = null, bool folderLinks = false, bool fileLinks = true,
        string exclude = "")
    {
        var options = new WatchOptions
        {
            Connection = new ConnectionSettings { Host = "fake", UserName = "u", Password = "p" },
            RemoteDirectory = RootPath,
            LocalDirectory = _dir.Path,
            ScanInterval = TimeSpan.FromMilliseconds(100),
            StabilityInterval = TimeSpan.FromMilliseconds(stabilityMs),
            MinimumFreeSpace = 0,
            ModifiedSinceUtc = since,
            FolderSkip = FolderSkip,
            FollowFolderSymlinks = folderLinks,
            FollowSymlinks = fileLinks,
            ExcludePattern = exclude,
        };
        if (pattern is not null)
        {
            options = options with { FilePattern = pattern };
        }

        if (emptyGrace is { } grace)
        {
            options = options with { EmptyFileGrace = grace };
        }

        if (FolderSkip is not null)
        {
            // 取得した後の内容の読み直し (10 秒後・60 秒後) を待っている間は、そのフォルダを毎回読む。試験の間に省く仕組みが働くよう、読み直しは無しにする。
            options = options with { ContentRecheckDelays = [] };
        }

        var controller = new WatcherController(options, _remote, _log);
        controller.Start();
        return controller;
    }

    private string Local(string relative) => Path.Combine(_dir.Path, relative.Replace('/', Path.DirectorySeparatorChar));

    private void AssertFetched(string relative, int size)
    {
        var path = Local(relative);
        Assert.True(File.Exists(path), "保存先に無い: " + path);
        Assert.Equal(FakeRemote.ContentFor(relative, size), File.ReadAllBytes(path));
    }

    [Fact]
    public async Task Runのフォルダごと_フォルダ構造のまま取得し_新しいRunのフォルダも追う()
    {
        _remote.Put("123456/data_000001.img", 100);
        _remote.Put("123456/data_000002.img", 120);
        _remote.Put("123457/data_000001.img", 140);
        _remote.Put("top.img", 50);
        await using var controller = Start();

        await Until(() => controller.GetStatus().Counts.Completed == 4, "最初の 4 件");
        AssertFetched("123456/data_000001.img", 100);
        AssertFetched("123456/data_000002.img", 120);
        AssertFetched("123457/data_000001.img", 140);
        AssertFetched("top.img", 50);

        // 実験が進み、新しい Run のフォルダができて画像が増える。
        _remote.Put("123458/data_000001.img", 160);
        _remote.Put("123457/data_000002.img", 180);
        await Until(() => controller.GetStatus().Counts.Completed == 6, "新しい Run のフォルダの画像");
        AssertFetched("123458/data_000001.img", 160);
        AssertFetched("123457/data_000002.img", 180);
        Assert.Equal(WatcherState.Watching, controller.GetStatus().State);
        Assert.True(_log.Contains("サブフォルダ"), "最初の走査の行に、サブフォルダの数が出る");
    }

    [Fact]
    public async Task 指定した日時より前の画像は_サブフォルダの中でも取らない()
    {
        // 親フォルダに切り替えたとき、前の Run を取り直したくなければ「指定した日時以降のファイルだけ取得する」を使う。
        var since = DateTime.UtcNow.AddHours(-1);
        _remote.Put("123456/data_000001.img", FakeRemote.ContentFor("123456/data_000001.img", 100), since.AddDays(-1));
        _remote.Put("123457/data_000001.img", FakeRemote.ContentFor("123457/data_000001.img", 100), since.AddMinutes(10));
        await using var controller = Start(since: since);
        await Until(() => controller.GetStatus().Counts.Completed == 1, "指定の日時以降の 1 件");
        await Task.Delay(400);
        Assert.Equal(1, controller.GetStatus().Counts.Completed);
        AssertFetched("123457/data_000001.img", 100);
        Assert.False(File.Exists(Local("123456/data_000001.img")));
    }

    [Fact]
    public async Task 深い階層もそのまま写す()
    {
        _remote.Put("a/b/c/deep.img", 70);
        _remote.Put("a/shallow.img", 30);
        await using var controller = Start();
        await Until(() => controller.GetStatus().Counts.Completed == 2, "2 件");
        AssertFetched("a/b/c/deep.img", 70);
        AssertFetched("a/shallow.img", 30);
    }

    [Fact]
    public async Task 名前の条件はファイル名だけに当てる_フォルダの名前は問わない()
    {
        _remote.Put("123456/data_000001.img", 100);
        _remote.Put("123456/notes.txt", 10);
        _remote.Put("analysis.img/result.txt", 10); // フォルダの名前が条件に合っても、中のファイルは名前で選ぶ
        _remote.Put("analysis.img/inner.img", 20);
        await using var controller = Start();
        await Until(() => controller.GetStatus().Counts.Completed == 2, "条件に合う 2 件");
        await Task.Delay(400);
        Assert.Equal(2, controller.GetStatus().Counts.Completed);
        AssertFetched("123456/data_000001.img", 100);
        AssertFetched("analysis.img/inner.img", 20);
        Assert.False(File.Exists(Local("123456/notes.txt")));
        Assert.False(File.Exists(Local("analysis.img/result.txt")));
    }

    [Fact]
    public async Task 読めないサブフォルダは知らせて飛ばし_読めるようになったら取る()
    {
        _remote.Put("123456/data_000001.img", 100);
        _remote.Put("secret/data_000001.img", 100);
        _remote.SetFolderUnreadable("secret", true);
        await using var controller = Start();
        await Until(() => controller.GetStatus().Counts.Completed == 1, "読めるフォルダの画像");
        await Until(() => _log.Contains("サブフォルダ /xustrg0/2026A8001/secret を読めませんでした"), "読めないことの知らせ");
        Assert.Equal(WatcherState.Watching, controller.GetStatus().State);

        // 知らせは 1 回だけ。
        await Task.Delay(400);
        Assert.Single(_log.Entries, e => e.Message.Contains("secret を読めませんでした", StringComparison.Ordinal));

        _remote.SetFolderUnreadable("secret", false);
        await Until(() => controller.GetStatus().Counts.Completed == 2, "読めるようになったフォルダの画像");
        AssertFetched("secret/data_000001.img", 100);
        Assert.True(_log.Contains("secret を読めるようになりました"));
    }

    [Fact]
    public async Task 読めないサブフォルダの中の取得待ちを_消えたとはみなさない()
    {
        // 安定待ちのあいだにフォルダが読めなくなっても、追跡をやめない (読めるようになったら、そのまま取る)。
        // 安定待ちを長くして、読めない走査が何回か続く間、取得待ちのままにする。
        _remote.Put("123456/data_000001.img", 100);
        await using var controller = Start(stabilityMs: 3000);
        await Until(() => controller.GetStatus().Counts.Tracked >= 1, "見つける");
        _remote.SetFolderUnreadable("123456", true);
        await Until(() => _log.Contains("123456 を読めませんでした"), "読めないことの知らせ");
        await Task.Delay(500);
        Assert.Equal(0, controller.GetStatus().Counts.Completed);
        Assert.Equal(1, controller.GetStatus().Counts.Tracked);
        Assert.False(_log.Contains("追跡をやめました"), "読めないだけのフォルダの名前を、消えたものとして外さない");
        _remote.SetFolderUnreadable("123456", false);
        await Until(() => controller.GetStatus().Counts.Completed == 1, "取得");
        AssertFetched("123456/data_000001.img", 100);
    }

    [Fact]
    public async Task 監視をやめて始め直しても_取得済みのものは取り直さない()
    {
        _remote.Put("123456/data_000001.img", 100);
        _remote.Put("123457/data_000001.img", 100);
        await using (var first = Start())
        {
            await Until(() => first.GetStatus().Counts.Completed == 2, "最初の監視");
            await first.StopAsync(force: false);
        }

        var downloads = _remote.Downloads;
        _remote.Put("123457/data_000002.img", 100);
        await using var second = Start();
        await Until(() => second.GetStatus().Counts.Completed == 3, "始め直した監視");
        Assert.Equal(downloads + 1, _remote.Downloads);
    }

    [Fact]
    public async Task 名前で絞っていた保存先で_すべてのファイルに変えて始め直しても_取得済みの画像は取り直さない()
    {
        // 0.2.0 までの設定 (*.img) で取得していた保存先で、「取得するファイルの名前」を「*」に変えて始め直す。
        _remote.Put("123456/data_000001.img", 100);
        _remote.Put("123456/run.txt", 10);
        await using (var first = Start(pattern: "*.img"))
        {
            await Until(() => first.GetStatus().Counts.Completed == 1, "画像だけの監視");
            await first.StopAsync(force: false);
        }

        Assert.False(File.Exists(Local("123456/run.txt")));
        var downloads = _remote.Downloads;
        await using var second = Start(pattern: "*");
        await Until(() => second.GetStatus().Counts.Completed == 2, "すべてのファイルの監視");
        AssertFetched("123456/run.txt", 10);
        Assert.Equal(downloads + 1, _remote.Downloads);
        Assert.Equal(0, second.GetStatus().Counts.NeedsAttention);
    }

    [Fact]
    public async Task 種別を省くサーバーでも_サブフォルダの中へ入る()
    {
        _remote.FolderKind = RemoteEntryKind.Unknown;
        _remote.Put("123456/data_000001.img", 100);
        // 種別の分からないファイル: フォルダとして開けず、ファイルとみなす。
        _remote.Put("readme", FakeRemote.ContentFor("readme", 10), null, RemoteEntryKind.Unknown);
        await using var controller = Start();
        await Until(() => controller.GetStatus().Counts.Completed == 1, "種別の分からないフォルダの中の画像");
        AssertFetched("123456/data_000001.img", 100);
    }

    [Fact]
    public async Task 種別を省くサーバーで_名前が条件に合うフォルダの中へも入る()
    {
        // 名前の条件が「*」だと、Run のフォルダの名前も条件に合う。一覧で種別が分からなくても、LSTAT でフォルダと分かれば中へ入る (codex2 s1 A2)。
        _remote.FolderKind = RemoteEntryKind.Unknown;
        _remote.Put("123456/data_000001.img", 100);
        await using var controller = Start(pattern: "*");
        await Until(() => controller.GetStatus().Counts.Completed == 1, "名前が条件に合う、種別の分からないフォルダの中の画像");
        AssertFetched("123456/data_000001.img", 100);
        await Task.Delay(300);
        Assert.Equal(1, controller.GetStatus().Counts.Completed);
        Assert.Equal(0, controller.GetStatus().Counts.NeedsAttention);
    }

    [Fact]
    public async Task 種別を省くサーバーで_一度読めたフォルダが読めなくなっても_取得待ちを失わない()
    {
        // 一度中を読めたフォルダは覚えておき、読めないときは「読めないフォルダ」として扱う (ファイルとみなして、中の取得待ちを外さない。codex2 s1 A3)。
        _remote.FolderKind = RemoteEntryKind.Unknown;
        _remote.Put("123456/data_000001.img", 100);
        await using var controller = Start(stabilityMs: 3000);
        await Until(() => controller.GetStatus().Counts.Tracked >= 1, "見つける");
        _remote.SetFolderUnreadable("123456", true);
        await Until(() => _log.Contains("123456 を読めませんでした"), "読めないことの知らせ");
        await Task.Delay(500);
        Assert.Equal(1, controller.GetStatus().Counts.Tracked);
        Assert.False(_log.Contains("追跡をやめました"), "読めないだけのフォルダの名前を、消えたものとして外さない");
        _remote.SetFolderUnreadable("123456", false);
        await Until(() => controller.GetStatus().Counts.Completed == 1, "取得");
        AssertFetched("123456/data_000001.img", 100);
    }

    [Fact]
    public async Task 別の取得元の保存先になっているフォルダには_置かない()
    {
        // 0.1.0 で Run のフォルダを取得元にし、その保存先を、いまの保存先の中の同じ名前のフォルダにしていた (作業用フォルダが残っている。codex2 s1 A5)。
        Directory.CreateDirectory(Local("123456/" + LocalFileStore.StateDirectoryName));
        _remote.Put("123456/data_000001.img", 100);
        _remote.Put("123457/data_000001.img", 100);
        await using var controller = Start();
        await Until(() => controller.GetStatus().Counts.Completed == 1 && controller.GetStatus().Counts.NeedsAttention == 1, "1 件は取得、1 件は要確認");
        Assert.False(File.Exists(Local("123456/data_000001.img")));
        AssertFetched("123457/data_000001.img", 100);
        await Until(() => _log.Contains("別の取得元の保存先"), "別の取得元の保存先の知らせ");
    }

    [Fact]
    public async Task 大文字小文字だけが違うフォルダの画像を_同じフォルダに混ぜない()
    {
        // Windows では RunA と runa は同じフォルダになる。先に作った方だけを使い、もう一方は要確認にする (codex2 s1 A4)。
        _remote.Put("RunA/a.img", 100);
        _remote.Put("runa/b.img", 100);
        await using var controller = Start();
        await Until(() => controller.GetStatus().Counts.Completed + controller.GetStatus().Counts.NeedsAttention == 2, "1 件は取得、1 件は要確認");
        Assert.Equal(1, controller.GetStatus().Counts.Completed);

        // 要確認にした直後にログへ書くので、少し待つ (混んでいると、件数が揃った瞬間には、まだ書かれていないことがある)。
        await Until(() => _log.Contains("大文字小文字だけが違う名前のフォルダ"), "大文字小文字だけが違うフォルダの知らせ");
        Assert.Single(Directory.GetDirectories(_dir.Path), d => !d.EndsWith(LocalFileStore.StateDirectoryName, StringComparison.Ordinal));
    }

    [Fact]
    public async Task 保存先の中のフォルダがリンクなら_そこへは置かない()
    {
        using var elsewhere = new TempDirectory();
        if (!MakeJunction(Local("123456"), elsewhere.Path))
        {
            return; // ジャンクションを作れない環境では確かめられない
        }

        _remote.Put("123456/data_000001.img", 100);
        await using var controller = Start();
        await Until(() => controller.GetStatus().Counts.NeedsAttention == 1, "要確認");
        Assert.Empty(Directory.GetFileSystemEntries(elsewhere.Path));
        await Until(() => _log.Contains("リンク (ジャンクションなど) になっている"), "リンクのフォルダの知らせ");
    }

    [Fact]
    public void 取り直しで_保存先の中のフォルダがリンクに変わっていたら_入れ替えない()
    {
        // 取得した後で、利用者が Run のフォルダを別の場所へ動かし、元の場所にリンクを置いた (動かした先には同じ画像がある)。
        // リンクの先 (保存先の外) の画像を入れ替えない (codex2 s1 A1)。
        var old = FakeRemote.ContentFor("old", 100);
        var fresh = FakeRemote.ContentFor("new", 100);
        var time = new DateTime(2026, 12, 3, 0, 0, 0, DateTimeKind.Utc);
        using var elsewhere = new TempDirectory();
        using var store = new LocalFileStore(_dir.Path, "id");
        store.Initialize();
        store.Commit(WriteTemp(store, old), "123456/a.img", old.Length, time, Sha(old));
        var moved = Path.Combine(elsewhere.Path, "123456");
        Directory.Move(Local("123456"), moved);
        if (!MakeJunction(Local("123456"), moved))
        {
            return;
        }

        var result = store.CommitRefetched(WriteTemp(store, fresh), "123456/a.img", fresh.Length, time.AddSeconds(5), Sha(fresh));
        Assert.Equal(RefetchPlacement.Withdrawn, result.Placement);
        Assert.Contains("リンク", result.Note);
        Assert.Equal(old, File.ReadAllBytes(Path.Combine(moved, "a.img")));

        // 確かめた新しい版は消さずに残し、場所を知らせる (サーバー側がまた変わっても失わない。codex2 s2 A5)。
        var marker = "新しい版: ";
        var at = result.Note!.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(at >= 0, "新しい版の場所が知らせに出る: " + result.Note);
        var kept = result.Note[(at + marker.Length)..].Split("  ")[0];
        Assert.Equal(fresh, File.ReadAllBytes(kept));
    }

    [Fact]
    public void 保存先の中のフォルダがリンクに変わっていたら_手元の版と同じとはみなさない()
    {
        // 取り直しで、サーバーの内容が取得したときに戻っていても、リンクの先のファイルを手元の版とはみなさない
        // (取り直しの確定へ進み、そこで手を引いて、確かめた版を残す。codex2 s3 A4)。
        var old = FakeRemote.ContentFor("old", 100);
        var time = new DateTime(2026, 12, 3, 0, 0, 0, DateTimeKind.Utc);
        using var elsewhere = new TempDirectory();
        using var store = new LocalFileStore(_dir.Path, "id");
        store.Initialize();
        store.Commit(WriteTemp(store, old), "123456/a.img", old.Length, time, Sha(old));
        Assert.True(store.HasDownloadedContent("123456/a.img", Sha(old)));
        var moved = Path.Combine(elsewhere.Path, "123456");
        Directory.Move(Local("123456"), moved);
        if (!MakeJunction(Local("123456"), moved))
        {
            return;
        }

        Assert.False(store.HasDownloadedContent("123456/a.img", Sha(old)));
    }

    [Fact]
    public async Task 別の取得元の保存先にある同じ内容の画像を_取得済みとして採用しない()
    {
        // 0.1.0 の保存先 (作業用フォルダが残る) に、サーバーと同じ内容の画像がある。それを今の保存先の取得済みとはみなさない
        // (その保存先が動かされると、今の実験の写しが無くなる。codex2 s2 A2)。
        Directory.CreateDirectory(Local("123456/" + LocalFileStore.StateDirectoryName));
        var content = FakeRemote.ContentFor("123456/data_000001.img", 100);
        File.WriteAllBytes(Local("123456/data_000001.img"), content);
        _remote.Put("123456/data_000001.img", content);
        _remote.Put("123457/data_000001.img", 100);
        await using var controller = Start();
        await Until(() => controller.GetStatus().Counts.Completed == 1 && controller.GetStatus().Counts.NeedsAttention == 1, "1 件は取得、1 件は要確認");
        AssertFetched("123457/data_000001.img", 100);
        Assert.Equal(content, File.ReadAllBytes(Local("123456/data_000001.img")));
        await Until(() => _log.Contains("別の取得元の保存先"), "別の取得元の保存先の知らせ");
    }

    [Fact]
    public void 別の取得元の保存先の画像は_保存先の画像として数えない()
    {
        Directory.CreateDirectory(Local("123456/" + LocalFileStore.StateDirectoryName));
        File.WriteAllBytes(Local("123456/a.img"), [1]);
        File.WriteAllBytes(Local("b.img"), [1]);
        Assert.Equal(["b.img"], LocalFileStore.EnumerateLocalFiles(_dir.Path, out _).Select(f => f.Name));
    }

    [Fact]
    public async Task 種別を省くサーバーで_フォルダか確かめられない項目が多くても_後ろの新しいRunへ届く()
    {
        // 名前順で前にある 300 個の項目が、毎回 LSTAT に失敗する。確かめる数の上限 (256) を同じ項目が使い切り続けると、
        // 後ろの Run のフォルダへいつまでも届かない。確かめられなかった項目は少し後に回す (codex2 s2 A4)。
        _remote.FolderKind = RemoteEntryKind.Unknown;
        for (var i = 0; i < 300; i++)
        {
            var name = $"0000_{i:D3}";
            _remote.Put(name, FakeRemote.ContentFor(name, 10), null, RemoteEntryKind.Unknown);
            _remote.SetAttributesUnreadable(name, true);
        }

        _remote.Put("123456/data_000001.img", 100);
        await using var controller = Start();
        await Until(() => controller.GetStatus().Counts.Completed == 1, "後ろの Run のフォルダの画像");
        AssertFetched("123456/data_000001.img", 100);

        // フォルダか確かめられなかった項目は、読めないフォルダとして小窓に出し続ける (フォルダなら、その中は取得できていない。codex2 m2 B)。
        // 理由は、初めの 1 回だけ警告としてログに残す。
        await Until(() => controller.GetStatus().UnreadableFolders == 300, "確かめられなかった項目を数える");
        Assert.Equal(1, _log.Entries.Count(e => e.Level == LogLevel.Warning && e.Message.Contains("フォルダか確かめられませんでした", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task 一覧の種別が途中から省かれても_読めたフォルダの取得待ちを失わない()
    {
        // 最初は種別つきの一覧で Run のフォルダを読んだ。その後、一覧が種別を省き、確かめる数の上限より前に項目が並んでも、
        // 読めたフォルダには入り続ける (中の取得待ちを、消えたとはみなさない。codex2 s2 A4)。
        _remote.Put("123456/data_000001.img", 100);
        await using var controller = Start(stabilityMs: 3000);
        await Until(() => controller.GetStatus().Counts.Tracked >= 1, "見つける");
        await Task.Delay(300);
        for (var i = 0; i < 300; i++)
        {
            var name = $"0000_{i:D3}";
            _remote.Put(name, FakeRemote.ContentFor(name, 10), null, RemoteEntryKind.Unknown);
        }

        _remote.FolderKind = RemoteEntryKind.Unknown;
        await Task.Delay(600);
        Assert.Equal(1, controller.GetStatus().Counts.Tracked);
        Assert.False(_log.Contains("追跡をやめました"), "読めたフォルダの名前を、消えたものとして外さない");
        await Until(() => controller.GetStatus().Counts.Completed == 1, "取得");
        AssertFetched("123456/data_000001.img", 100);
    }

    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public void 保存先の中の読めないフォルダがあれば_画像が無いとは言わない()
    {
        // 画像のあるフォルダだけ読めないとき、「0 枚」として初めての保存先の確認を通さない (codex2 s1 B3)。
        var locked = Directory.CreateDirectory(Local("123456"));
        File.WriteAllBytes(Local("123456/a.img"), [1]);
        var me = System.Security.Principal.WindowsIdentity.GetCurrent().User!;
        var deny = new System.Security.AccessControl.FileSystemAccessRule(me, System.Security.AccessControl.FileSystemRights.ListDirectory, System.Security.AccessControl.AccessControlType.Deny);
        var security = locked.GetAccessControl();
        security.AddAccessRule(deny);
        locked.SetAccessControl(security);
        try
        {
            var found = LocalFileStore.FindUnownedImages(_dir.Path, "*.img");
            Assert.NotNull(found.Problem);
            Assert.Equal(Local("123456"), found.UnreadableFolder);
        }
        finally
        {
            security.RemoveAccessRule(deny);
            locked.SetAccessControl(security);
        }
    }

    [Fact]
    public async Task 手元だけの名前に_対象外のファイルは数えない()
    {
        // Run のフォルダの中のメモなど、名前の条件に合わないファイルは、「サーバーに無い、手元だけの名前」に数えない (codex2 s1 C1)。
        Directory.CreateDirectory(Local("123456"));
        File.WriteAllBytes(Local("123456/notes.txt"), [1]);
        _remote.Put("123456/data_000001.img", 100);
        _remote.Put("123456/notes.txt", 10);
        await using var controller = Start();
        await Until(() => controller.GetStatus().Counts.Completed == 1, "取得");
        Assert.Equal(0, controller.GetStatus().Counts.LocalOnlyFiles);
    }

    private static string WriteTemp(LocalFileStore store, byte[] content)
    {
        using var stream = store.CreateTemp(content.Length, out var path);
        stream.Write(content);
        return path;
    }

    private static string Sha(byte[] content) => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(content));

    /// <summary>ジャンクション (権限なしで作れるフォルダのリンク) を作る。作れなければ false。</summary>
    private static bool MakeJunction(string link, string target)
    {
        var info = new System.Diagnostics.ProcessStartInfo("cmd.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in new[] { "/c", "mklink", "/J", link, target })
        {
            info.ArgumentList.Add(argument);
        }

        using var process = System.Diagnostics.Process.Start(info)!;
        process.WaitForExit();
        return process.ExitCode == 0 && Directory.Exists(link);
    }

    [Fact]
    public async Task サブフォルダの無い取得元は_これまでどおり()
    {
        _remote.Put("data_000001.img", 100);
        _remote.Put("data_000002.img", 100);
        await using var controller = Start();
        await Until(() => controller.GetStatus().Counts.Completed == 2, "2 件");
        Assert.Equal([RootPath], _remote.ListedPaths.Distinct());
        Assert.False(_log.Contains("サブフォルダ"));
    }

    [Theory]
    [InlineData("123456/data_000001.img", null)]
    [InlineData("a/b/c/d.img", null)]
    [InlineData("../x.img", "特殊")]
    [InlineData("a/../x.img", "特殊")]
    [InlineData("a//x.img", "特殊")]
    [InlineData("/x.img", "特殊")]
    [InlineData("a/", "特殊")]
    [InlineData(".sftpwatcher/x.img", "作業用フォルダ")]
    [InlineData("a/.sftpwatcher/x.img", "作業用フォルダ")]
    [InlineData("a/.SftpWatcher/x.img", "作業用フォルダ")]
    [InlineData("a\\b.img", "使えない文字")]
    [InlineData("a:b/x.img", "使えない文字")]
    [InlineData("CON/x.img", "")]
    public void 相対パスの名前を_1つずつ確かめる(string name, string? problem)
    {
        using var store = new LocalFileStore(_dir.Path, "test");
        var result = store.ValidateName(name);
        if (problem is null)
        {
            Assert.Null(result);
            Assert.Equal(Path.Combine(_dir.Path, name.Replace('/', Path.DirectorySeparatorChar)), store.GetFinalPath(name));
        }
        else
        {
            Assert.NotNull(result);
            Assert.Contains(problem, result, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("*.img", "123456/data.img", true)]
    [InlineData("*.img", "123456.img/data.txt", false)]
    [InlineData("data_*", "data_x/other.img", false)]
    [InlineData("*", "a/b", true)]
    public void 名前の条件は最後の部分だけに当てる(string pattern, string name, bool expected) =>
        Assert.Equal(expected, new FileNameFilter(pattern).IsMatch(name));

    [Fact]
    public async Task 既定では_どんなファイルも_空のフォルダも_フォルダ構造のまま写す()
    {
        _remote.Put("123456/data_000001.img", 1000);
        _remote.Put("123456/run.txt", 10);
        _remote.Put("notes", 3);                 // 拡張子の無いファイル
        _remote.Put(".hidden", 4);               // 点で始まるファイル
        _remote.Put("empty.dat", []);            // 空のファイル (画像でないものは、しばらく空のままなら空のまま取得する)
        _remote.PutFolder("123457");             // 空の Run のフォルダ
        _remote.PutFolder("123458/sub/deep");    // 空のフォルダの入れ子

        await using var controller = Start(pattern: null, emptyGrace: TimeSpan.FromSeconds(3));
        await Until(() => controller.GetStatus().Counts.Completed >= 4, "空でない 4 件の取得");
        AssertFetched("123456/data_000001.img", 1000);
        AssertFetched("123456/run.txt", 10);
        AssertFetched("notes", 3);
        AssertFetched(".hidden", 4);
        await Until(() => Directory.Exists(Local("123457")) && Directory.Exists(Local("123458/sub/deep")), "空のフォルダを保存先にも作る");

        // 画像でない空のファイルは、空のまま EmptyFileGrace (既定 1 分。ここでは 3 秒) 変わらなければ、空のまま取得する。
        await Until(() => controller.GetStatus().Counts.Completed == 5, "空のファイルの取得", timeoutMs: 30000);
        Assert.Empty(File.ReadAllBytes(Local("empty.dat")));
        Assert.Equal(0, controller.GetStatus().Errors);
        Assert.Equal(0, controller.GetStatus().Counts.NeedsAttention);
    }

    // ---- 取得しないファイルの名前 (2026-12-04 作者の依頼。ワイルドカード、欄は 1 つ) ----

    [Fact]
    public async Task 取得しないファイルの名前に合うファイルは_サブフォルダの中でも_後から増えても取得しない()
    {
        _remote.Put("123456/data_000001.img", 100);
        _remote.Put("123456/data_000001.tmp", 10);
        _remote.Put("123456/Notes.TMP", 11); // 大文字小文字は区別しない
        _remote.Put("123456/run.bak", 12);
        _remote.Put("top.tmp", 13);
        _remote.Put("top.txt", 14);
        await using var controller = Start(pattern: null, exclude: "*.tmp;*.bak");
        await Until(() => controller.GetStatus().Counts.Completed == 2, "外さない 2 件");
        AssertFetched("123456/data_000001.img", 100);
        AssertFetched("top.txt", 14);

        _remote.Put("123457/data_000001.img", 120);
        _remote.Put("123457/data_000002.tmp", 15);
        _remote.Put("123456/data_000003.bak", 16);
        await Until(() => controller.GetStatus().Counts.Completed == 3, "新しい Run のフォルダの画像");
        AssertFetched("123457/data_000001.img", 120);
        await ScansAfter(controller);

        // 外したファイルは、取得しないだけでなく、監視もしない (件数にも、要確認にも入らない)。
        var status = controller.GetStatus();
        Assert.Equal(3, status.Counts.Completed);
        Assert.Equal(3, status.Counts.Tracked);
        Assert.Equal(0, status.Counts.NeedsAttention);
        Assert.Equal(0, status.Errors);
        foreach (var name in new[] { "123456/data_000001.tmp", "123456/Notes.TMP", "123456/run.bak", "top.tmp", "123457/data_000002.tmp", "123456/data_000003.bak" })
        {
            Assert.False(File.Exists(Local(name)), "外すファイルを取得した: " + name);
        }

        Assert.Contains(_log.Entries, e => e.Message.Contains("(対象 すべてのファイル (*.tmp;*.bak を除く)", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(RemoteEntryKind.Directory)]
    [InlineData(RemoteEntryKind.Unknown)] // 種別を省くサーバー: 名前で外したものは「フォルダかもしれない」として開いて確かめる
    public async Task 取得しないファイルの名前に合う名前のフォルダでも_中へ入る(RemoteEntryKind folderKind)
    {
        _remote.FolderKind = folderKind;
        _remote.Put("run.tmp/data_000001.img", 100);
        _remote.Put("run.tmp/x.tmp", 10);
        _remote.Put("readme.tmp", 11);
        _remote.Put("notes.tmp", FakeRemote.ContentFor("notes.tmp", 12), null, RemoteEntryKind.Unknown); // 種別の分からないファイル
        await using var controller = Start(pattern: null, exclude: "*.tmp");
        await Until(() => controller.GetStatus().Counts.Completed == 1, "外す名前のフォルダの中の画像");
        AssertFetched("run.tmp/data_000001.img", 100);
        await ScansAfter(controller);
        Assert.False(File.Exists(Local("run.tmp/x.tmp")));
        Assert.False(File.Exists(Local("readme.tmp")));
        Assert.False(Path.Exists(Local("notes.tmp")));
        var status = controller.GetStatus();
        Assert.Equal(1, status.Counts.Tracked);
        Assert.Equal(0, status.Counts.NeedsAttention);
        Assert.Equal(0, status.Errors);
    }

    [Fact]
    public async Task 取得しないファイルの名前に合うファイルのリンクは取得せず_フォルダのリンクは中へ入る()
    {
        _remote.PutLink("keep.img", FakeRemote.ContentFor("keep.img", 30));
        _remote.PutLink("skip.tmp", FakeRemote.ContentFor("skip.tmp", 31));
        _remote.Put(Elsewhere + "/run7/b.img", 110);
        _remote.PutFolderLink("latest.tmp", Elsewhere + "/run7");
        await using var controller = Start(pattern: null, exclude: "*.tmp", folderLinks: true);
        await Until(() => controller.GetStatus().Counts.Completed == 2, "ファイルのリンク 1 件と、フォルダのリンクの先の 1 件");
        Assert.True(File.Exists(Local("keep.img")));
        AssertFetchedFrom("latest.tmp/b.img", Elsewhere + "/run7/b.img", 110);
        await ScansAfter(controller);
        Assert.False(File.Exists(Local("skip.tmp")));
        var status = controller.GetStatus();
        Assert.Equal(2, status.Counts.Tracked);
        Assert.Equal(0, status.UnresolvedSymlinks);
        Assert.Equal(0, status.Counts.NeedsAttention);
    }

    [Fact]
    public async Task 指定した日時より前の空のフォルダは_作らない()
    {
        var since = DateTime.UtcNow.AddHours(-1);
        _remote.PutFolder("123456");
        _remote.SetFolderModified("123456", since.AddDays(-1));
        _remote.PutFolder("123457");
        _remote.SetFolderModified("123457", since.AddMinutes(10));
        await using var controller = Start(since: since);
        await Until(() => Directory.Exists(Local("123457")), "指定の日時以降の空のフォルダ");
        await Task.Delay(400);
        Assert.False(Directory.Exists(Local("123456")));
        Assert.Equal(0, controller.GetStatus().Errors);
    }

    [Fact]
    public async Task 大文字小文字だけが違う空のフォルダは_どちらも作らない()
    {
        // Windows では RunB と runb は同じフォルダになる。どちらの中身か分からなくなるので、空のフォルダとしても作らない。
        _remote.PutFolder("RunB/x");
        _remote.PutFolder("runb");
        _remote.PutFolder("123456");
        await using var controller = Start();
        await Until(() => Directory.Exists(Local("123456")), "ほかの空のフォルダ");
        await Task.Delay(400);
        Assert.False(Directory.Exists(Local("RunB")));
        Assert.Equal(0, controller.GetStatus().Errors);
    }

    [Fact]
    public async Task 大文字小文字だけが違う組の片方が読めなくても_もう片方の空のフォルダを作らない()
    {
        // runb が一時的に読めないあいだに RunB だけを作ると、後で runb の中の画像を置けなくなる (codex2 p1 B1)。
        _remote.PutFolder("RunB");
        _remote.PutFolder("runb/x");
        _remote.SetFolderUnreadable("runb", true);
        _remote.PutFolder("123456");
        await using var controller = Start();
        await Until(() => Directory.Exists(Local("123456")), "ほかの空のフォルダ");
        await Task.Delay(400);
        Assert.False(Directory.Exists(Local("RunB")));
    }

    [Fact]
    public async Task 空のフォルダを作るときに保存先を閉じていたら_握りつぶさずに走査の外へ知らせる()
    {
        // 保存先に届かないと分かって公開を閉じた後は、フォルダも作らず、保存先の待機 (同じ保存先かの照合) へ回す (codex2 p1 A1)。
        _remote.PutFolder("123456");
        var time = TimeProvider.System;
        var options = new WatchOptions
        {
            Connection = new ConnectionSettings { Host = "fake", UserName = "u", Password = "p" },
            RemoteDirectory = RootPath,
            LocalDirectory = _dir.Path,
            MinimumFreeSpace = 0,
        };
        using var store = new LocalFileStore(_dir.Path, "id");
        store.Initialize();
        var tracker = new FileStateTracker(options, store, time);
        var monitor = new RemoteMonitor(options, tracker, new WatcherMetrics(time), _log, time, store);
        await using var session = _remote.Create(options.Connection);
        await session.ConnectAsync(default);
        store.ClosePublishing();
        await Assert.ThrowsAsync<LocalDestinationUnavailableException>(() => monitor.ScanOnceAsync(session, default));
        Assert.False(Directory.Exists(Local("123456")));
    }

    [Fact]
    public async Task 空のフォルダも_置けない場所には作らず_知らせて取得は続ける()
    {
        // 保存先の中に、リンク (ジャンクション) のフォルダ・別の取得元の保存先・大文字小文字だけが違う名前のフォルダがある。
        using var elsewhere = new TempDirectory();
        var junction = MakeJunction(Local("123456"), elsewhere.Path);
        Directory.CreateDirectory(Local("123457/" + LocalFileStore.StateDirectoryName));
        Directory.CreateDirectory(Local("RUNC"));
        _remote.PutFolder("123456/sub");
        _remote.PutFolder("123457/sub");
        _remote.PutFolder("RunC/sub");
        _remote.PutFolder("123458/sub");
        _remote.Put("top.img", 50);
        await using var controller = Start();
        await Until(() => Directory.Exists(Local("123458/sub")) && controller.GetStatus().Counts.Completed == 1, "置ける方の空のフォルダと、ファイルの取得");
        await Until(() => _log.Contains("サーバー側のフォルダを、保存先に作れませんでした"), "作れないことの知らせ");
        if (junction)
        {
            Assert.Empty(Directory.GetFileSystemEntries(elsewhere.Path));
        }

        Assert.False(Directory.Exists(Local("123457/sub")));
        Assert.False(Directory.Exists(Local("RUNC/sub")));
        Assert.True(_log.Contains("別の取得元の保存先"));
        Assert.True(_log.Contains("大文字小文字だけが違う名前のフォルダ"));
        Assert.Equal(0, controller.GetStatus().Errors);
        Assert.Equal(0, controller.GetStatus().Counts.NeedsAttention);
    }

    [Fact]
    public async Task フォルダを指すリンクは_中へ入らず_読めないリンクとも数えず_問い合わせを繰り返さない()
    {
        // 「*」では、latest -> 123456 のようなリンクの名前も決まりに合う。リンクの先を一度確かめてフォルダと分かれば、しばらく問い合わせない。
        _remote.Put("123456/data_000001.img", 100);
        _remote.PutFolderLink("latest");
        await using var controller = Start(pattern: "*");
        await Until(() => controller.GetStatus().Counts.Completed == 1 && _log.Contains("フォルダを指すシンボリックリンクがあります"), "取得と、リンクの知らせ");
        var lookups = _remote.TargetLookups;
        await ScansAfter(controller);
        Assert.Equal(lookups, _remote.TargetLookups);
        var status = controller.GetStatus();
        Assert.Equal(0, status.UnresolvedSymlinks);
        Assert.Equal(1, status.Counts.Completed);
        Assert.Equal(0, status.Counts.NeedsAttention);
        Assert.Equal(0, status.Errors);
        Assert.False(Path.Exists(Local("latest")));
    }

    [Fact]
    public async Task 種別を省くサーバーで_LSTATでも種別が分からないフォルダの中へも入る()
    {
        // 一覧でも LSTAT でも種別が分からない。名前が「*」に合っても、フォルダとして開いてみる (Run のフォルダへ入れなくならないように)。
        _remote.FolderKind = RemoteEntryKind.Unknown;
        _remote.FolderAttributesUnknown = true;
        _remote.Put("123456/data_000001.img", 100);
        await using var controller = Start(pattern: "*");
        await Until(() => controller.GetStatus().Counts.Completed == 1, "種別の分からないフォルダの中の画像");
        AssertFetched("123456/data_000001.img", 100);
        Assert.True(Directory.Exists(Local("123456")));
        Assert.Equal(0, controller.GetStatus().Counts.NeedsAttention);
    }

    // ---- フォルダを指すシンボリックリンクの中も取得する設定 (2026-12-03 作者の決定: オプション、既定はオフ) ----

    /// <summary>取得元の外の場所 (リンクの先を置く)。</summary>
    private const string Elsewhere = "/xustrg1/shared";

    /// <summary>リンクの先から取得したファイル。保存先での名前はリンクの名前の下、中身はリンクの先のファイルのもの。</summary>
    private void AssertFetchedFrom(string relative, string remoteName, int size)
    {
        var path = Local(relative);
        Assert.True(File.Exists(path), "保存先に無い: " + path);
        Assert.Equal(FakeRemote.ContentFor(remoteName, size), File.ReadAllBytes(path));
    }

    private int Logged(string text) => _log.Entries.Count(e => e.Message.Contains(text, StringComparison.Ordinal));

    [Theory]
    [InlineData("*")]     // リンクの名前が決まりに合う: ファイルのリンクとして先を調べたときに、フォルダと分かる
    [InlineData("*.img")] // 合わない: サブフォルダを歩く中で、先を調べる
    public async Task フォルダのリンクの中も取得する設定なら_取得元の外を指すリンクの中を_リンクの名前のフォルダに取得する(string pattern)
    {
        _remote.Put("123456/data_000001.img", 100);
        _remote.Put(Elsewhere + "/run7/b.img", 110);
        _remote.Put(Elsewhere + "/run7/sub/c.img", 120);
        _remote.PutFolderLink("latest", Elsewhere + "/run7");
        await using var controller = Start(pattern, folderLinks: true);
        await Until(() => controller.GetStatus().Counts.Completed == 3, "取得元の 1 件と、リンクの先の 2 件");
        AssertFetched("123456/data_000001.img", 100);
        AssertFetchedFrom("latest/b.img", Elsewhere + "/run7/b.img", 110);
        AssertFetchedFrom("latest/sub/c.img", Elsewhere + "/run7/sub/c.img", 120);
        Assert.Equal(1, Logged("の中も取得します"));
        Assert.False(_log.Contains("リンクの中へは入りません"));

        // リンクの先で増えたファイルも、その下のフォルダで増えたファイルも見つける。フォルダの更新日時が変わらなくても見つける
        // (リンクと、その先の下のフォルダは、変わっていないフォルダとして省かずに、毎回読む)。
        _remote.PutPreservingFolderTime(Elsewhere + "/run7/d.img", 130);
        _remote.PutPreservingFolderTime(Elsewhere + "/run7/sub/e.img", 140);
        await Until(() => controller.GetStatus().Counts.Completed == 5, "リンクの先で増えた 2 件");
        AssertFetchedFrom("latest/d.img", Elsewhere + "/run7/d.img", 130);
        AssertFetchedFrom("latest/sub/e.img", Elsewhere + "/run7/sub/e.img", 140);
        var status = controller.GetStatus();
        Assert.Equal(0, status.UnresolvedSymlinks);
        Assert.Equal(0, status.Counts.NeedsAttention);
        Assert.Equal(0, status.Errors);
        Assert.Equal(1, Logged("の中も取得します")); // 知らせは 1 回だけ
    }

    [Theory]
    [InlineData("*")]
    [InlineData("*.img")]
    public async Task 中へ入ったリンクの先が_ファイルだけのフォルダでも_毎回読み_後から増えたファイルを見つける(string pattern)
    {
        _remote.Put("123456/data_000001.img", 100);
        _remote.Put(Elsewhere + "/run7/b.img", 110);
        _remote.PutFolderLink("latest", Elsewhere + "/run7");
        await using var controller = Start(pattern, folderLinks: true);
        await Until(() => controller.GetStatus().Counts.Completed == 2, "取得元の 1 件と、リンクの先の 1 件");

        // リンクの中は、変わっていなくても走査のたびに読む (親の一覧に載っている日時は、リンクそのもののもの。先の中身が変わっても、変わらない)。
        // 変わっていないフォルダとして覚えると、ここで読まなくなる。
        var before = _remote.ListingsOf("latest");
        await Until(() => _remote.ListingsOf("latest") >= before + 6, "リンクの中を、走査のたびに読む");

        _remote.PutPreservingFolderTime(Elsewhere + "/run7/d.img", 130);
        await Until(() => controller.GetStatus().Counts.Completed == 3, "リンクの先で増えた 1 件");
        AssertFetchedFrom("latest/d.img", Elsewhere + "/run7/d.img", 130);
        Assert.Equal(0, controller.GetStatus().Errors);
    }

    [Fact]
    public async Task 既定では_取得元の外を指すフォルダのリンクの中へは入らない()
    {
        _remote.Put("123456/data_000001.img", 100);
        _remote.Put(Elsewhere + "/run7/b.img", 110);
        _remote.PutFolderLink("latest", Elsewhere + "/run7");
        await using var controller = Start(pattern: "*");
        await Until(() => controller.GetStatus().Counts.Completed == 1 && _log.Contains("リンクの中へは入りません"), "取得と、リンクの知らせ");
        await ScansAfter(controller);
        Assert.Equal(0, _remote.ListingsOf("latest"));
        Assert.Empty(_remote.RealPathLookups);
        Assert.False(Path.Exists(Local("latest")));
        Assert.Equal(1, controller.GetStatus().Counts.Completed);
    }

    [Fact]
    public async Task フォルダのリンクの中も取得する設定でも_取得元と重なる場所を指すリンクには入らない()
    {
        _remote.Put("123456/data_000001.img", 100);
        _remote.PutFolderLink("latest", RootPath + "/123456"); // 取得元の中
        _remote.PutFolderLink("self", RootPath);               // 取得元そのもの
        _remote.PutFolderLink("up", "/xustrg0");               // 取得元の上の階層
        _remote.PutFolderLink("top", "/");
        await using var controller = Start(pattern: "*", folderLinks: true);
        await Until(() => controller.GetStatus().Counts.Completed == 1 && Logged("取得元のフォルダと重なっています") == 4, "取得と、4 つのリンクの知らせ");
        await ScansAfter(controller);
        foreach (var link in new[] { "latest", "self", "up", "top" })
        {
            Assert.Equal(0, _remote.ListingsOf(link));
            Assert.False(Path.Exists(Local(link)));
        }

        var status = controller.GetStatus();
        Assert.Equal(1, status.Counts.Completed); // 同じファイルを、リンクの名前でもう 1 回取得しない
        Assert.Equal(0, status.UnresolvedSymlinks);
        Assert.Equal(0, status.Counts.NeedsAttention);
        Assert.Equal(0, status.Errors);
        Assert.Equal(4, Logged("取得元のフォルダと重なっています")); // 知らせは、リンクごとに 1 回
    }

    [Theory]
    [InlineData("*")]
    [InlineData("*.img")]
    public async Task リンクの先のフォルダの中のリンクには入らず_輪になったリンクがあっても走査が終わる(string pattern)
    {
        _remote.Put(Elsewhere + "/run7/b.img", 110);
        _remote.PutFolderLink("latest", Elsewhere + "/run7");
        _remote.PutFolderLink(Elsewhere + "/run7/loop", Elsewhere + "/run7"); // 自分のいるフォルダを指す (輪)
        _remote.Put("/xustrg2/other/x.img", 90);
        _remote.PutFolderLink(Elsewhere + "/run7/other", "/xustrg2/other");   // さらに別の場所
        await using var controller = Start(pattern, folderLinks: true);
        await Until(() => controller.GetStatus().Counts.Completed == 1, "リンクの先の 1 件");
        if (pattern == "*")
        {
            // 名前が決まりに合うリンクは、先がフォルダと分かるので、入らないことを知らせる。
            await Until(() => _log.Contains("その中へは入りません"), "リンクの中のリンクの知らせ");
        }

        // 走査は回り続ける (輪で止まらない)。リンクの中のリンクは、一度も読まない。
        _remote.Put(Elsewhere + "/run7/c.img", 120);
        await Until(() => controller.GetStatus().Counts.Completed == 2, "後から増えた 1 件");
        Assert.Equal(0, _remote.ListingsOf("latest/loop"));
        Assert.Equal(0, _remote.ListingsOf("latest/other"));
        Assert.False(Path.Exists(Local("latest/loop")));
        Assert.False(Path.Exists(Local("latest/other")));
        Assert.Equal(0, controller.GetStatus().Errors);
    }

    [Theory]
    [InlineData(0)] // 渡したパスを、そのまま答える (リンクをたどった先を答えないサーバー)
    [InlineData(1)] // 答えない (問い合わせを使えない)
    [InlineData(2)] // 失敗する
    public async Task リンクの先の場所をサーバーに確かめられないなら_中へは入らない(int mode)
    {
        _remote.Put("123456/data_000001.img", 100);
        _remote.Put(Elsewhere + "/run7/b.img", 110);
        _remote.PutFolderLink("latest", Elsewhere + "/run7");
        _remote.RealPathAnswer = mode switch
        {
            0 => path => path,
            1 => _ => null,
            _ => _ => throw new RemoteOperationException("operation unsupported"),
        };
        await using var controller = Start(pattern: "*", folderLinks: true);
        await Until(() => controller.GetStatus().Counts.Completed == 1 && _log.Contains("サーバーに確かめられませんでした"), "取得と、確かめられない知らせ");
        await ScansAfter(controller);
        Assert.Equal(0, _remote.ListingsOf("latest"));
        Assert.False(Path.Exists(Local("latest")));
        Assert.Equal(1, Logged("サーバーに確かめられませんでした")); // 走査のたびには知らせない
        Assert.Equal(1, controller.GetStatus().Counts.Completed);
        Assert.Equal(0, controller.GetStatus().Counts.NeedsAttention);
    }

    [Fact]
    public async Task リンクの先が付け替えられたら_新しい先の中を取得し_取得元の中を指すようになったら入らない()
    {
        _remote.Put("123456/data_000001.img", 100);
        _remote.Put(Elsewhere + "/run7/b.img", 110);
        _remote.Put(Elsewhere + "/run8/c.img", 120);
        _remote.PutFolderLink("latest", Elsewhere + "/run7");
        await using var controller = Start(pattern: "*", folderLinks: true);
        await Until(() => controller.GetStatus().Counts.Completed == 2, "取得元の 1 件と、リンクの先の 1 件");

        _remote.PutFolderLink("latest", Elsewhere + "/run8");
        await Until(() => File.Exists(Local("latest/c.img")), "付け替えた先のファイル");
        AssertFetchedFrom("latest/c.img", Elsewhere + "/run8/c.img", 120);
        AssertFetchedFrom("latest/b.img", Elsewhere + "/run7/b.img", 110); // 取得済みのファイルは、保存先に残る
        Assert.Equal(1, Logged("の中も取得します"));
        Assert.Equal(1, Logged("run7 から " + Elsewhere + "/run8 に変わりました")); // 先が変わったことと、前の先のファイルが残ることを知らせる

        _remote.PutFolderLink("latest", RootPath + "/123456");
        await Until(() => _log.Contains("取得元のフォルダと重なっています"), "取得元の中を指すようになった知らせ");
        var listings = _remote.ListingsOf("latest");
        await ScansAfter(controller);
        Assert.Equal(listings, _remote.ListingsOf("latest"));
        Assert.False(File.Exists(Local("latest/data_000001.img")));
        Assert.Equal(0, controller.GetStatus().Counts.NeedsAttention);
        Assert.Equal(0, controller.GetStatus().Errors);
    }

    [Theory]
    [InlineData("*")]
    [InlineData("*.img")]
    public async Task 種別を省くサーバーでも_フォルダのリンクの中も取得する設定なら_リンクの中へ入る(string pattern)
    {
        _remote.FolderKind = RemoteEntryKind.Unknown;
        _remote.ListingEntries = list => list.Select(e => e with { Kind = RemoteEntryKind.Unknown });
        _remote.Put("123456/data_000001.img", 100);
        _remote.Put(Elsewhere + "/run7/b.img", 110);
        _remote.PutFolderLink("latest", Elsewhere + "/run7");
        await using var controller = Start(pattern, folderLinks: true);
        await Until(() => controller.GetStatus().Counts.Completed == 2, "取得元の 1 件と、リンクの先の 1 件");
        AssertFetchedFrom("latest/b.img", Elsewhere + "/run7/b.img", 110);
        Assert.Equal(0, controller.GetStatus().Counts.NeedsAttention);
    }

    [Fact]
    public async Task ファイルのリンクを取得しない設定でも_フォルダのリンクの中は取得する()
    {
        _remote.Put(Elsewhere + "/run7/b.img", 110);
        _remote.PutFolderLink("latest", Elsewhere + "/run7");
        _remote.PutLink("alias.img", FakeRemote.ContentFor("alias", 50));
        await using var controller = Start(pattern: "*", folderLinks: true, fileLinks: false);
        await Until(() => File.Exists(Local("latest/b.img")), "リンクの先のファイル");
        AssertFetchedFrom("latest/b.img", Elsewhere + "/run7/b.img", 110);
        var lookups = _remote.TargetLookupNames.Count(n => n == "alias.img");
        await ScansAfter(controller);
        Assert.False(File.Exists(Local("alias.img")));                                         // ファイルのリンクは、設定どおり取得しない
        Assert.Equal(lookups, _remote.TargetLookupNames.Count(n => n == "alias.img"));       // フォルダでないと分かったリンクを、毎回は調べ直さない
        Assert.True(lookups <= 1);
    }

    [Fact]
    public async Task リンクの先が空のフォルダでも_リンクの名前のフォルダを保存先に作る()
    {
        _remote.PutFolder(Elsewhere + "/empty");
        _remote.PutFolderLink("e", Elsewhere + "/empty");
        await using var controller = Start(pattern: "*", folderLinks: true);
        await Until(() => Directory.Exists(Local("e")), "リンクの名前の空のフォルダ");
        Assert.Equal(0, controller.GetStatus().Errors);
    }

    [Fact]
    public async Task フォルダでないリンクが多くても_確かめる数の上限の後ろにあるフォルダのリンクへ届く()
    {
        // 名前が決まりに合わないリンクは、サブフォルダを歩く中で先を調べる (1 回の走査で 256 個まで。残りは次の走査で)。
        // フォルダでないと分かったリンクは、しばらく調べ直さないので、後ろのリンクの番が来る。
        for (var i = 0; i < 300; i++)
        {
            _remote.PutLink($"l{i:000}.dat", [1, 2, 3]);
        }

        _remote.Put(Elsewhere + "/run7/b.img", 110);
        _remote.PutFolderLink("zzz", Elsewhere + "/run7"); // 読む順で最後
        await using var controller = Start(pattern: "*.img", folderLinks: true);
        await Until(() => File.Exists(Local("zzz/b.img")), "上限の後ろにあるフォルダのリンクの中のファイル");
        AssertFetchedFrom("zzz/b.img", Elsewhere + "/run7/b.img", 110);
        await ScansAfter(controller);
        Assert.Equal(300, _remote.TargetLookupNames.Count(n => n.EndsWith(".dat", StringComparison.Ordinal))); // 1 個につき 1 回だけ
        Assert.Equal(0, controller.GetStatus().Errors);
    }

    [Fact]
    public async Task 先の無いリンクには入らず_走査は続く()
    {
        _remote.Put("123456/data_000001.img", 100);
        _remote.PutFolderLink("gone", "/xustrg9/nowhere");
        await using var controller = Start(pattern: "*.img", folderLinks: true);
        await Until(() => controller.GetStatus().Counts.Completed == 1, "最初の 1 件");
        _remote.Put("123456/data_000002.img", 100);
        await Until(() => controller.GetStatus().Counts.Completed == 2, "後から増えた 1 件");
        Assert.Equal(0, _remote.ListingsOf("gone"));
        Assert.False(Path.Exists(Local("gone")));
        Assert.True(_remote.TargetLookupNames.Count(n => n == "gone") <= 1); // しばらくは調べ直さない
        Assert.Equal(0, controller.GetStatus().Errors);
    }

    [Fact]
    public void 保存先の中の画像を_サブフォルダも含めて数える()
    {
        Directory.CreateDirectory(Local("123456"));
        File.WriteAllBytes(Local("123456/a.img"), [1]);
        File.WriteAllBytes(Local("b.img"), [1]);
        File.WriteAllBytes(Local("123456/c.txt"), [1]);
        var found = LocalFileStore.FindUnownedImages(_dir.Path, "*.img");
        Assert.Equal(2, found.Count);
    }
}
