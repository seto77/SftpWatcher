using SftpWatcher.Core;

namespace SftpWatcher.Core.Tests;

/// <summary>
/// Run の再開で、保存先 ID (<c>owner.json</c>) を照合する。同じパスの別の媒体 (空の媒体・同じ取得元の別の媒体) には、
/// 作業用フォルダも排他のファイルも作らず、中身を何も変えずに止める。元の媒体なら続く。
/// </summary>
public sealed class ResumeDestinationTests : IDisposable
{
    private const string Source = "u@fake:22:/data/run1";
    private readonly TempDirectory _dir = new();
    private readonly FakeRemote _remote = new();
    private readonly ListLog _log = new();

    public void Dispose() => _dir.Dispose();

    private string Data => Path.Combine(_dir.Path, "data");

    /// <summary>保存先の中身の全部 (相対パスと内容)。作業用フォルダの中も含む。</summary>
    private static List<(string Path, string Hash)> Snapshot(string root) =>
        [.. Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories)
            .Select(path => (Path.GetRelativePath(root, path), File.Exists(path) ? Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path))) : "<dir>"))
            .Order()];

    /// <summary>保存先を使い始めて、保存先 ID を返す。</summary>
    private static string Prepare(string directory, string source = Source)
    {
        using var store = new LocalFileStore(directory, source);
        store.Initialize();
        return store.DestinationId!;
    }

    /// <summary>同じ取得元で使ったことのある、別の媒体 (保存先 ID が違う。画像・履歴・このアプリの一時ファイルがある)。</summary>
    private string OtherMedium()
    {
        var other = Path.Combine(_dir.Path, "other-usb");
        Prepare(other);
        File.WriteAllBytes(Path.Combine(other, "x.img"), [1, 2, 3]);
        File.WriteAllBytes(Path.Combine(other, LocalFileStore.StateDirectoryName, "tmp", new string('b', 32) + ".part"), [4, 5]);
        File.WriteAllText(Path.Combine(other, LocalFileStore.StateDirectoryName, $"probe-{Guid.NewGuid():N}.tmp"), "p");
        return other;
    }

    [Fact]
    public void 期待する保存先IDと違えば_同じパスの空の媒体にも_同じ取得元の別の媒体にも_何も書かずに止める()
    {
        var id = Prepare(Data);
        Directory.Move(Data, Data + ".away");

        // フォルダが無い (ドライブが外れている): 作らない。
        var missing = Assert.Throws<DestinationNotSameException>(() => new LocalFileStore(Data, Source) { ExpectedDestinationId = id }.Initialize());
        Assert.Equal("保存先のフォルダがありません", missing.Reason);
        Assert.False(Directory.Exists(Data));

        // 同じパスの空の媒体: 作業用フォルダも作らない。
        Directory.CreateDirectory(Data);
        var empty = Assert.Throws<DestinationNotSameException>(() => new LocalFileStore(Data, Source) { ExpectedDestinationId = id }.Initialize());
        Assert.Equal("保存先 ID の記録がありません", empty.Reason);
        Assert.Empty(Directory.GetFileSystemEntries(Data));
        Directory.Delete(Data);

        // 同じ取得元だが、保存先 ID の違う媒体: 中身 (画像・履歴・一時ファイル・持ち主の記録) を変えない。排他のファイルも作らない。
        var other = OtherMedium();
        Directory.Move(other, Data);
        var before = Snapshot(Data);
        var different = Assert.Throws<DestinationNotSameException>(() => new LocalFileStore(Data, Source) { ExpectedDestinationId = id }.Initialize());
        Assert.Equal("保存先 ID が違います", different.Reason);
        Assert.Contains("この Run の保存先ではありません", different.Message);
        Assert.Equal(Data, different.DestinationDirectory);
        Assert.Equal(before, Snapshot(Data));
        Directory.Move(Data, other);

        // 別の取得元の媒体: そのことを伝える (持ち主の確認と同じ扱い)。中身は変えない。
        var foreign = Path.Combine(_dir.Path, "foreign-usb");
        Prepare(foreign, "u@fake:22:/data/other-run");
        Directory.Move(foreign, Data);
        before = Snapshot(Data);
        var owned = Assert.Throws<DestinationOwnedByOtherException>(() => new LocalFileStore(Data, Source) { ExpectedDestinationId = id }.Initialize());
        Assert.Equal("u@fake:22:/data/other-run", owned.OtherSource);
        Assert.Equal(before, Snapshot(Data));
        Directory.Move(Data, foreign);

        // 元の媒体に戻せば、同じ保存先 ID で続く。
        Directory.Move(Data + ".away", Data);
        using var resumed = new LocalFileStore(Data, Source) { ExpectedDestinationId = id };
        resumed.Initialize();
        Assert.Equal(id, resumed.DestinationId);
    }

    private WatchOptions Options(string? expectedId) => new()
    {
        Connection = new ConnectionSettings { Host = "fake", UserName = "u", Password = "p" },
        RemoteDirectory = "/data/run1",
        LocalDirectory = Data,
        ScanInterval = TimeSpan.FromMilliseconds(100),
        StabilityInterval = TimeSpan.FromMilliseconds(100),
        MinimumFreeSpace = 0,
        ExpectedDestinationId = expectedId,
    };

    private static async Task Until(Func<bool> condition, string what)
    {
        var deadline = Environment.TickCount64 + 20000;
        while (!condition())
        {
            Assert.True(Environment.TickCount64 < deadline, "時間内に条件が成り立ちませんでした: " + what);
            await Task.Delay(20);
        }
    }

    [Fact]
    public async Task 監視の再開で保存先IDが違えば_接続もせずに止まり_理由を残す_元の媒体なら続きから取得する()
    {
        _remote.Put("a.img", FakeRemote.ContentFor("a.img", 500));
        string id;
        await using (var first = new WatcherController(Options(null), _remote, _log))
        {
            first.Start();
            await Until(() => first.GetStatus().Counts.Completed == 1, "最初の取得");
            id = first.DestinationId!;
            Assert.NotNull(id);
            await first.StopAsync();
        }

        // 同じパスに、同じ取得元で使った別の媒体。
        Directory.Move(Data, Data + ".away");
        Directory.Move(OtherMedium(), Data);
        var before = Snapshot(Data);
        _remote.Put("b.img", FakeRemote.ContentFor("b.img", 500));
        var connects = _remote.Connects;
        await using (var wrong = new WatcherController(Options(id), _remote, _log))
        {
            wrong.Start();
            await wrong.Completion.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Equal(WatcherState.Error, wrong.State);
            var rejection = Assert.IsType<DestinationNotSameException>(wrong.DestinationRejection);
            Assert.Equal("保存先 ID が違います", rejection.Reason);
            Assert.Null(wrong.DestinationId);
        }

        Assert.Equal(connects, _remote.Connects);
        Assert.Equal(before, Snapshot(Data));
        Assert.False(File.Exists(Path.Combine(Data, "b.img")));

        // 元の媒体に戻すと、続きから取得する (前に取った a.img は取り直さない)。
        Directory.Move(Data, Path.Combine(_dir.Path, "other-usb"));
        Directory.Move(Data + ".away", Data);
        var downloads = _remote.Downloads;
        await using var resumed = new WatcherController(Options(id), _remote, _log);
        resumed.Start();
        await Until(() => File.Exists(Path.Combine(Data, "b.img")), "続きの取得");
        Assert.Equal(id, resumed.DestinationId);
        Assert.Equal(downloads + 1, _remote.Downloads);
        Assert.Null(resumed.DestinationRejection);
    }
}
