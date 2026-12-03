using System.Security.Cryptography;
using SftpWatcher.Core;

namespace SftpWatcher.Core.Tests;

/// <summary>
/// 電源断から戻るための記録 (実行中の印・履歴・入れ替えの後の取得の行) の試験 (2026-11-27、codex2 r6 A6)。
/// </summary>
public sealed class RecordDurabilityTests : IDisposable
{
    private static readonly DateTime OldTime = new(2026, 11, 25, 1, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime NewTime = new(2026, 11, 25, 1, 0, 5, DateTimeKind.Utc);
    private static readonly byte[] OldContent = FakeRemote.ContentFor("old version", 3000);
    private static readonly byte[] NewContent = FakeRemote.ContentFor("new version", 4000);

    private readonly TempDirectory _dir = new();

    public void Dispose() => _dir.Dispose();

    private string MarkerPath => Path.Combine(_dir.Path, LocalFileStore.StateDirectoryName, "running");

    private static string Sha(byte[] content) => Convert.ToHexStringLower(SHA256.HashData(content));

    private static string WriteTemp(LocalFileStore store, byte[] content)
    {
        using var temp = store.CreateTemp(content.Length, out var path);
        temp.Write(content);
        return path;
    }

    [Fact]
    public void 実行中の印だけを書けなければ_準備を止め_排他も履歴も握ったままにしない()
    {
        using (var first = new LocalFileStore(_dir.Path, "id"))
        {
            first.Initialize();
            first.Commit(WriteTemp(first, OldContent), "a.img", OldContent.Length, OldTime, Sha(OldContent));
        }

        var before = File.ReadAllText(Path.Combine(_dir.Path, LocalFileStore.StateDirectoryName, HistoryFileName()));
        using (var blocked = new LocalFileStore(_dir.Path, "id") { RunningMarkerHook = () => throw new IOException("書き込みが拒否されました (試験)") })
        {
            var ex = Assert.Throws<IOException>(blocked.Initialize);
            Assert.Contains("監視中であることを示す小さな印のファイルを書けません (書き込みが拒否されました (試験))", ex.Message);
            Assert.Contains("この印を書けるまでは監視を始めません", ex.Message);
        }

        // 印も履歴も、何も増えていない (この実行は始まっていない)。
        Assert.False(File.Exists(MarkerPath));
        Assert.Equal(before, File.ReadAllText(Path.Combine(_dir.Path, LocalFileStore.StateDirectoryName, HistoryFileName())));

        // 印を書けるようになれば、前回は正常に終わったものとして始められる (排他を握ったままにしていない)。
        using var again = new LocalFileStore(_dir.Path, "id");
        again.Initialize();
        Assert.False(again.PreviousRunUnclean);
        Assert.True(again.TryGetCompleted("a.img", out _));
        Assert.True(File.Exists(MarkerPath));
    }

    private string HistoryFileName() =>
        Path.GetFileName(Directory.GetFiles(Path.Combine(_dir.Path, LocalFileStore.StateDirectoryName), "history-*.tsv").Single());

    [Theory]
    [InlineData(false)] // ディスクまで書き出せた
    [InlineData(true)] // 閉じた行を OS には渡せたが、ディスクまで書き出せなかった
    public void 正常に閉じるときは_履歴をディスクまで書き出せたときだけ_実行中の印を消す(bool failFlush)
    {
        var store = new LocalFileStore(_dir.Path, "id");
        store.Initialize();
        store.Commit(WriteTemp(store, OldContent), "a.img", OldContent.Length, OldTime, Sha(OldContent));
        var flushed = new List<string>();
        store.HistoryFlushToDiskHook = what =>
        {
            flushed.Add(what);
            if (failFlush)
            {
                throw new IOException("ディスクまで書き出せない (試験)");
            }
        };

        store.Dispose();
        Assert.Equal(["closed"], flushed);
        Assert.Equal(failFlush, File.Exists(MarkerPath));

        using var reopened = new LocalFileStore(_dir.Path, "id");
        reopened.Initialize();
        Assert.Equal(failFlush, reopened.PreviousRunUnclean);
    }

    [Fact]
    public void 変化の行をディスクまで書き出せなければ_書けたとせず_書けるようになってから書けたとする()
    {
        using var store = new LocalFileStore(_dir.Path, "id");
        store.Initialize();
        store.Commit(WriteTemp(store, OldContent), "a.img", OldContent.Length, OldTime, Sha(OldContent));
        store.HistoryFlushToDiskHook = what => throw new IOException("ディスクまで書き出せない (試験) " + what);

        Assert.False(store.RecordChanged("a.img", OldContent.Length, OldTime, contentOnly: false, NewContent.Length, NewTime));
        Assert.False(store.AllRecordsWritten);

        store.HistoryFlushToDiskHook = null;
        Assert.True(store.RecordChanged("a.img", OldContent.Length, OldTime, contentOnly: false, NewContent.Length, NewTime));
        Assert.True(store.TryGetUnresolvedChange("a.img", out _));
    }

    [Fact]
    public void 入れ替えの後の取得の行をディスクまで書き出せなければ_途中の跡を消さない()
    {
        // 入れ替えの後は、取得の履歴 (D) と訂正の一覧をディスクまで書いてから、途中の跡を消す。D を書き出せなければ、跡を残す
        // (次の起動で、要確認に出す)。
        using var store = new LocalFileStore(_dir.Path, "id");
        store.Initialize();
        store.Commit(WriteTemp(store, OldContent), "a.img", OldContent.Length, OldTime, Sha(OldContent));
        store.HistoryFlushToDiskHook = what =>
        {
            if (what == "D")
            {
                throw new IOException("ディスクまで書き出せない (試験)");
            }
        };

        var result = store.CommitRefetched(WriteTemp(store, NewContent), "a.img", NewContent.Length, NewTime, Sha(NewContent));
        Assert.Equal(RefetchPlacement.Replaced, result.Placement);
        Assert.Single(Directory.GetFiles(Path.Combine(_dir.Path, LocalFileStore.StateDirectoryName), "replace-*.journal"));
        Assert.False(store.AllRecordsWritten);
    }

    [Fact]
    public void 正常に終わっていない起動でも_変わったと記録してある名前は_照合待ちに戻さず_取り直しの経路に残す()
    {
        // 見本なしで取得した後、サーバー側が変わったと記録した。その直後に、強制終了した。
        var store = new LocalFileStore(_dir.Path, "id");
        store.Initialize();
        store.Commit(WriteTemp(store, OldContent), "a.img", OldContent.Length, OldTime, Sha(OldContent));
        Assert.True(store.RecordChanged("a.img", OldContent.Length, OldTime, contentOnly: false, NewContent.Length, NewTime));
        store.SimulateCrashOnDispose = true;
        store.Dispose();

        // 取得済みの版 (自分が取得した古い版) と、未解決の変化の両方を覚えている。追跡の側は、これを見て取り直す
        // (照合待ちに戻すと、サーバー側と大きさが違うので、取り直せずに「要確認」になってしまう)。
        using var reopened = new LocalFileStore(_dir.Path, "id");
        reopened.Initialize();
        Assert.True(reopened.PreviousRunUnclean);
        Assert.True(reopened.TryGetUnresolvedChange("a.img", out _));
        Assert.True(reopened.TryGetCompleted("a.img", out var record));
        Assert.Equal(new HistoryRecord(OldContent.Length, OldTime), record);
    }
}
