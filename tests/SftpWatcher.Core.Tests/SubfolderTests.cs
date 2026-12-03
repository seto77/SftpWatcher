using SftpWatcher.Core;
using SftpWatcher.Core.Sftp;

namespace SftpWatcher.Core.Tests;

/// <summary>
/// 取得元の下を、サブフォルダも含めて監視し、フォルダ構造ごと保存先へ写す (2026-12-03)。
/// 実験では 取得元/〈Run 番号〉/*.img と増えていく。取得元には実験のフォルダ (Run のフォルダができる場所) を指定するのが標準の使い方。
/// </summary>
public sealed class SubfolderTests : IDisposable
{
    private const string RootPath = "/xustrg0/2026A8001";
    private readonly TempDirectory _dir = new();
    private readonly FakeRemote _remote = new() { Root = RootPath };
    private readonly ListLog _log = new();

    public void Dispose() => _dir.Dispose();

    private static async Task Until(Func<bool> condition, string what, int timeoutMs = 10000)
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

    private WatcherController Start(string pattern = "*.img", int stabilityMs = 150, DateTime? since = null)
    {
        var options = new WatchOptions
        {
            Connection = new ConnectionSettings { Host = "fake", UserName = "u", Password = "p" },
            RemoteDirectory = RootPath,
            LocalDirectory = _dir.Path,
            FilePattern = pattern,
            ScanInterval = TimeSpan.FromMilliseconds(100),
            StabilityInterval = TimeSpan.FromMilliseconds(stabilityMs),
            MinimumFreeSpace = 0,
            ModifiedSinceUtc = since,
        };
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
        Assert.True(_log.Contains("別の取得元の保存先"));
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
        Assert.True(_log.Contains("大文字小文字だけが違う名前のフォルダ"));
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
        Assert.True(_log.Contains("リンク (ジャンクションなど) になっている"));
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
        Assert.True(_log.Contains("別の取得元の保存先"));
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
