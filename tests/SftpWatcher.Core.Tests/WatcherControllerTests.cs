using SftpWatcher.Core;
using SftpWatcher.Core.Sftp;

namespace SftpWatcher.Core.Tests;

/// <summary>メモリ上の偽リモートを相手に、監視全体の振る舞いを確かめる (SPEC 9.3 の受入試験に対応)。</summary>
public sealed class WatcherControllerTests : IDisposable
{
    private readonly TempDirectory _dir = new();
    private readonly FakeRemote _remote = new();
    private readonly ListLog _log = new();

    public void Dispose() => _dir.Dispose();

    private WatchOptions Options(Func<WatchOptions, WatchOptions>? configure = null)
    {
        var options = new WatchOptions
        {
            Connection = new ConnectionSettings { Host = "fake", UserName = "u", Password = "p" },
            RemoteDirectory = "/data/run1",
            LocalDirectory = _dir.Path,
            ScanInterval = TimeSpan.FromMilliseconds(100),
            StabilityInterval = TimeSpan.FromMilliseconds(150),
            MinimumFreeSpace = 0,
        };
        return configure?.Invoke(options) ?? options;
    }

    private WatcherController Start(Func<WatchOptions, WatchOptions>? configure = null)
    {
        var controller = new WatcherController(Options(configure), _remote, _log);
        controller.Start();
        return controller;
    }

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

    [Fact]
    public async Task 種別不明の対象も数え_既知の特殊ファイルは除く()
    {
        _remote.Put("unknown1.img", [1], kind: RemoteEntryKind.Unknown);
        _remote.Put("unknown2.img", [2], kind: RemoteEntryKind.Unknown);
        _remote.Put("device.img", [3], kind: RemoteEntryKind.Other);
        await using var controller = Start();
        await Until(() => controller.GetStatus().DirectoryState == RemoteDirectoryState.Ok, "最初の走査");
        Assert.Equal(2, controller.GetStatus().Counts.RemoteCountAtLastScan);
        Assert.True(_log.Contains("2 件"));
        Assert.Equal(0, _remote.Downloads);
    }

    private void AssertNoTempFiles()
    {
        Assert.Empty(Directory.GetFiles(Path.Combine(_dir.Path, LocalFileStore.StateDirectoryName, "tmp")));
        Assert.Empty(Directory.GetFiles(_dir.Path, "*.part"));
    }

    private void AssertDownloaded(string name, int size)
    {
        Assert.Equal(FakeRemote.ContentFor(name, size), File.ReadAllBytes(_dir.File(name)));
    }

    [Fact]
    public async Task T03_初回に対象を全件取得し_対象外は取らない()
    {
        for (var i = 0; i < 20; i++)
        {
            _remote.Put($"data_{i:000}.img", 1000 + i);
        }

        _remote.Put("notes.txt", 10);
        _remote.Put("sub.img", [], kind: RemoteEntryKind.Directory);

        // 対象の名前に合うシンボリックリンクは、既定で取得する (リンクの先の内容を、リンクの名前で保存する)。
        _remote.PutLink("link.img", [1, 2, 3, 4, 5]);

        // 取得するファイルを *.img に絞ったとき (既定はすべてのファイル。SubfolderTests の「既定では…」)。
        await using var controller = Start(o => o with { FilePattern = "*.img" });
        await Until(() => controller.GetStatus().Counts.Completed == 21, "通常ファイル 20 件とリンク 1 件の取得");

        for (var i = 0; i < 20; i++)
        {
            AssertDownloaded($"data_{i:000}.img", 1000 + i);
        }

        Assert.False(File.Exists(_dir.File("notes.txt")));
        Assert.False(File.Exists(_dir.File("sub.img")));
        // 名前が決まりに合うフォルダも、ファイルとしては取得しない。フォルダとして (空のまま) 写す。
        await Until(() => Directory.Exists(_dir.File("sub.img")), "フォルダを写す");
        Assert.Equal(new byte[] { 1, 2, 3, 4, 5 }, File.ReadAllBytes(_dir.File("link.img")));
        AssertNoTempFiles();
        Assert.Equal(0, controller.GetStatus().Errors);
    }

    [Fact]
    public async Task T04_欠番や順不同で後から現れたファイルも取得する()
    {
        _remote.Put("data_010.img", 100);
        await using var controller = Start();
        await Until(() => controller.GetStatus().Counts.Completed == 1, "最初の 1 件");

        // 番号の小さいもの・飛んだものが後から現れる。
        _remote.Put("data_003.img", 100);
        _remote.Put("data_500.img", 100);
        _remote.Put("data_007.img", 100);
        await Until(() => controller.GetStatus().Counts.Completed == 4, "後から現れた 3 件");

        AssertDownloaded("data_003.img", 100);
        AssertDownloaded("data_007.img", 100);
        AssertDownloaded("data_500.img", 100);
    }

    [Fact]
    public async Task T05_書き込み途中のファイルは確定せず_書き終わってから取得する()
    {
        await using var controller = Start(o => o with { StabilityInterval = TimeSpan.FromMilliseconds(400) });

        // 100 ms ごとに伸びていくファイル。安定待ちの時間 (400 ms) より短い間隔で変わり続ける。
        var content = FakeRemote.ContentFor("grow.img", 5000);
        for (var written = 1000; written <= 5000; written += 1000)
        {
            _remote.Put("grow.img", content[..written]);
            await Task.Delay(100);
            Assert.False(File.Exists(_dir.File("grow.img")), "書き込み途中のファイルが完成名で現れた");
        }

        await Until(() => controller.GetStatus().Counts.Completed == 1, "書き終わった後の取得");
        Assert.Equal(content, File.ReadAllBytes(_dir.File("grow.img")));
    }

    [Fact]
    public async Task T05b_転送中にリモートが変わったら確定せず_取り直す()
    {
        var final = FakeRemote.ContentFor("a.img", 4000);
        _remote.Put("a.img", final[..2000]);

        // 1 回目のダウンロードの最中に、リモートのファイルが伸びる。
        var changed = false;
        _remote.DuringDownload = name =>
        {
            if (!changed)
            {
                changed = true;
                _remote.Put(name, final, DateTime.UtcNow.AddSeconds(5));
            }
        };

        await using var controller = Start();
        await Until(() => controller.GetStatus().Counts.Completed == 1, "取り直しての取得");

        Assert.Equal(final, File.ReadAllBytes(_dir.File("a.img")));
        Assert.True(_remote.Downloads >= 2);
    }

    [Fact]
    public async Task T07_転送中に切断されても壊れた完成ファイルを残さず_復旧後に取得する()
    {
        _remote.Put("a.img", 4000);
        _remote.DropOnceAfterBytes = 1;

        await using var controller = Start();
        await Until(() => _log.Contains("再接続します"), "切断の検出");
        Assert.False(File.Exists(_dir.File("a.img")));

        await Until(() => controller.GetStatus().Counts.Completed == 1, "再接続後の取得", 15000);
        AssertDownloaded("a.img", 4000);
        AssertNoTempFiles();
        Assert.True(_remote.Connects >= 4); // 監視用 + 転送用を張り直している
    }

    [Fact]
    public async Task T08_再起動しても取得済みを再転送しない()
    {
        _remote.Put("a.img", 100);
        _remote.Put("b.img", 200);

        await using (var first = Start())
        {
            await Until(() => first.GetStatus().Counts.Completed == 2, "初回の取得");
            await first.StopAsync();
        }

        var before = _remote.Downloads;
        _remote.Put("c.img", 300);

        await using var second = Start();
        await Until(() => second.GetStatus().Counts.Completed == 3, "再起動後の取得");
        Assert.Equal(before + 1, _remote.Downloads);
        AssertDownloaded("c.img", 300);
    }

    [Fact]
    public async Task T08b_ローカルから消えたファイルは再起動後に取り直す()
    {
        _remote.Put("a.img", 100);
        await using (var first = Start())
        {
            await Until(() => first.GetStatus().Counts.Completed == 1, "初回の取得");
            await first.StopAsync();
        }

        File.Delete(_dir.File("a.img"));

        await using var second = Start();
        await Until(() => File.Exists(_dir.File("a.img")), "取り直し");
        AssertDownloaded("a.img", 100);
    }

    [Fact]
    public async Task T09_リモートから消えてもローカルの完成ファイルは消さない()
    {
        _remote.Put("a.img", 100);
        await using var controller = Start();
        await Until(() => controller.GetStatus().Counts.Completed == 1, "取得");

        _remote.Remove("a.img");
        var scans = controller.Metrics.ScanCount;
        await Until(() => controller.Metrics.ScanCount >= scans + 3, "その後の走査");

        AssertDownloaded("a.img", 100);
    }

    [Fact]
    public async Task T11_保存先の既存ファイルを黙って上書きしない()
    {
        File.WriteAllBytes(_dir.File("a.img"), [1, 2, 3]);
        _remote.Put("a.img", 100);
        _remote.Put("b.img", 100);

        await using var controller = Start();
        await Until(() => controller.GetStatus().Counts is { Completed: 1, NeedsAttention: 1 }, "b の取得と a の要確認");

        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(_dir.File("a.img")));
        Assert.Equal("a.img", Assert.Single(controller.GetAttentionList()).Name);
    }

    [Fact]
    public async Task T12_停止すると進行中の転送を終えてから止まり_途中のファイルを残さない()
    {
        for (var i = 0; i < 50; i++)
        {
            _remote.Put($"f{i:00}.img", 2000);
        }

        await using var controller = Start();
        await Until(() => controller.GetStatus().Counts.Completed >= 1, "1 件目");
        await controller.StopAsync();

        Assert.Equal(WatcherState.Stopped, controller.State);
        AssertNoTempFiles();

        // 完成名で存在するものは、すべて中身が正しい。
        foreach (var path in Directory.GetFiles(_dir.Path, "*.img"))
        {
            AssertDownloaded(Path.GetFileName(path), 2000);
        }
    }

    [Fact]
    public async Task 認証の失敗は自動で再試行せず_エラーで止まる()
    {
        _remote.ConnectFailure = new SftpAuthenticationException("認証に失敗しました。");
        await using var controller = Start();
        await controller.Completion.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(WatcherState.Error, controller.State);
        Assert.Equal(1, _remote.Connects);
    }

    [Fact]
    public async Task ホスト鍵の不一致は自動で再試行せず_エラーで止まる()
    {
        var presented = new HostKeyInfo("fake", 22, "ssh-ed25519", 256, "xxxx", "00");
        _remote.ConnectFailure = new SftpHostKeyException("ホスト鍵が一致しません。", presented, isMismatch: true);
        await using var controller = Start();
        await controller.Completion.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(WatcherState.Error, controller.State);
        Assert.Equal(1, _remote.Connects);
        Assert.Contains("ホスト鍵", controller.GetStatus().Detail);
    }

    [Fact]
    public async Task リモートディレクトリがまだ無いときは_現れるまで待つ()
    {
        _remote.DirectoryExists = false;
        _remote.Put("a.img", 100);

        await using var controller = Start();
        await Until(() => controller.GetStatus().DirectoryState == RemoteDirectoryState.Missing, "ディレクトリなしの検出");
        Assert.Equal(WatcherState.Watching, controller.State);

        _remote.DirectoryExists = true;
        await Until(() => controller.GetStatus().Counts.Completed == 1, "現れた後の取得");
        Assert.Equal(RemoteDirectoryState.Ok, controller.GetStatus().DirectoryState);
    }

    [Fact]
    public async Task 接続できない間は間隔を空けて再接続を繰り返す()
    {
        _remote.Offline = true;
        _remote.Put("a.img", 100);

        await using var controller = Start();
        await Until(() => controller.State == WatcherState.ReconnectWait, "再接続待ち");

        _remote.Offline = false;
        await Until(() => controller.GetStatus().Counts.Completed == 1, "復旧後の取得", 15000);
    }

    [Fact]
    public async Task 並列に転送しても同じファイルを二重に取らない()
    {
        for (var i = 0; i < 200; i++)
        {
            _remote.Put($"f{i:000}.img", 500);
        }

        await using var controller = Start(o => o with { TransferConcurrency = 8, TransferConnections = 2 });
        await Until(() => controller.GetStatus().Counts.Completed == 200, "200 件の取得");

        Assert.Equal(200, _remote.DownloadedNames.Distinct().Count());
        Assert.Equal(200, _remote.DownloadedNames.Count);
    }

    [Fact]
    public async Task 接続テストは各項目の成否を返す()
    {
        _remote.Put("a.img", 100);
        var ok = await ConnectionTester.RunAsync(Options(), _remote, CancellationToken.None);
        Assert.True(ok.Ok);

        _remote.DirectoryExists = false;
        var missing = await ConnectionTester.RunAsync(Options(), _remote, CancellationToken.None);
        Assert.False(missing.Ok);
        Assert.Contains(missing.Steps, s => s is { Name: "リモートディレクトリ", Ok: false });
        Assert.Contains(missing.Steps, s => s is { Name: "認証", Ok: true });
    }
}
