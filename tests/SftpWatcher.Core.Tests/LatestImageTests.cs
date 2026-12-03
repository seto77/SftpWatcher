using Microsoft.Extensions.Time.Testing;
using SftpWatcher.Core;
using Xunit;

namespace SftpWatcher.Core.Tests;

/// <summary>
/// [最新画像を開く] で開くファイルの選び方 (画像と実験情報のテキストを一緒に取得するとき、保存先から動かしたとき) と、
/// 異常終了の後に「取得済」に戻すものの範囲 (画面の説明「取得の履歴と保存先の画像を照合し…」の裏付け)。codex2 の点検、2026-11-27。
/// </summary>
public sealed class LatestImageTests : IDisposable
{
    private static readonly DateTime T0 = new(2026, 11, 27, 0, 0, 0, DateTimeKind.Utc);

    private readonly TempDirectory _dir = new();
    private readonly FakeTimeProvider _time = new();
    private LocalFileStore? _store;
    private long _scan = 1000;

    public void Dispose()
    {
        _store?.Dispose();
        _dir.Dispose();
    }

    private FileStateTracker Create(string pattern = "*.img;*.txt", long? expectedSize = null)
    {
        var options = new WatchOptions
        {
            Connection = new ConnectionSettings { Host = "h", UserName = "u", Password = "p" },
            RemoteDirectory = "/data",
            LocalDirectory = _dir.Path,
            FilePattern = pattern,
            ScanInterval = TimeSpan.FromSeconds(10),
            StabilityInterval = TimeSpan.FromSeconds(2),
            ExpectedFileSize = expectedSize,
        };
        _store = new LocalFileStore(_dir.Path, "id");
        _store.Initialize();
        return new FileStateTracker(options, _store, _time);
    }

    private static RemoteEntry Entry(string name, long size, int mtimeSeconds) =>
        new(name, size, T0.AddSeconds(mtimeSeconds), RemoteEntryKind.File);

    /// <summary>名前と更新日時の組を、見つけて・安定を待って・取得したことにする (保存先にも同じ名前のファイルを置く)。</summary>
    private void Fetch(FileStateTracker tracker, params (string Name, int Mtime)[] files)
    {
        foreach (var (name, mtime) in files)
        {
            tracker.Observe(Entry(name, 100, mtime), ++_scan);
        }

        _time.Advance(TimeSpan.FromSeconds(2));
        foreach (var (name, mtime) in files)
        {
            tracker.Observe(Entry(name, 100, mtime), ++_scan);
        }

        while (tracker.TryDequeue(out var file, out _, out _))
        {
            System.IO.File.WriteAllBytes(_dir.File(file.Name), new byte[100]);
            tracker.MarkCompleted(file, _dir.File(file.Name));
        }
    }

    private static string Sha256(byte[] content) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(content)).ToLowerInvariant();

    [Fact]
    public void すべてのファイルを取得するときは_画像でないものを最新画像にしない()
    {
        // 既定 (「*」) では、実験情報のテキストやログも取得する。最新画像には、画像の拡張子のものだけを選ぶ。
        var tracker = Create("*");
        Fetch(tracker, ("run.log", 5));
        Assert.Null(tracker.Latest);
        Fetch(tracker, ("det_0001.img", 10));
        Fetch(tracker, ("det_0001.txt", 11), ("notes", 12));
        Assert.Equal("det_0001.img", tracker.Latest?.Name);
    }

    [Fact]
    public void すべてのファイルを取得するときは_画像でない空のファイルを_1分変わらなければ空のまま取得する()
    {
        var tracker = Create("*");
        for (var seconds = 0; seconds <= 59; seconds++)
        {
            // 毎秒の走査でも (走査の回数ではなく) 1 分たつまでは取得しない。
            tracker.Observe(Entry("flag.txt", 0, 1), ++_scan);
            tracker.Observe(Entry("a.img", 0, 1), ++_scan);
            Assert.False(tracker.TryDequeue(out _, out _, out _), $"{seconds} 秒で取得した");
            _time.Advance(TimeSpan.FromSeconds(1));
        }

        _time.Advance(TimeSpan.FromSeconds(1));
        tracker.Observe(Entry("flag.txt", 0, 1), ++_scan);
        tracker.Observe(Entry("a.img", 0, 1), ++_scan);
        Assert.True(tracker.TryDequeue(out var file, out _, out _));
        Assert.Equal("flag.txt", file.Name);

        // 空の画像は、待ち続ける。
        _time.Advance(TimeSpan.FromMinutes(10));
        tracker.Observe(Entry("a.img", 0, 1), ++_scan);
        Assert.False(tracker.TryDequeue(out _, out _, out _));
    }

    [Fact]
    public void すべてのファイルを取得するときは_期待サイズを画像にだけ当てる()
    {
        // 期待サイズ (画像の大きさ) に合わないテキストも、取得する。画像は、期待サイズになるまで待つ。
        var tracker = Create("*", expectedSize: 200);
        Fetch(tracker, ("run.txt", 5), ("a.img", 6));
        Assert.True(System.IO.File.Exists(_dir.File("run.txt")));
        Assert.False(System.IO.File.Exists(_dir.File("a.img")));
    }

    [Fact]
    public void 画像の後に実験情報のテキストを保存しても_最新画像は画像のまま()
    {
        var tracker = Create();
        Fetch(tracker, ("det_0001.img", 10));
        Assert.Equal("det_0001.img", tracker.Latest?.Name);

        // 画像の後に、実験情報のテキストが書かれた (更新日時はテキストの方が新しい)。
        Fetch(tracker, ("det_0001.txt", 11));
        Assert.Equal("det_0001.img", tracker.Latest?.Name);
        Assert.Equal(_dir.File("det_0001.img"), tracker.Latest?.Path);

        // 次の画像が来れば、それが最新。その後のテキストでも、画像のまま。
        Fetch(tracker, ("det_0002.img", 20));
        Fetch(tracker, ("det_0002.txt", 21));
        Assert.Equal("det_0002.img", tracker.Latest?.Name);

        // 最新の画像がサーバー側で変わって外れたら、選び直しでも、テキストより前の画像を選ぶ。
        Assert.Equal(ObserveOutcome.ChangedAfterCompletion, tracker.Observe(Entry("det_0002.img", 250, 25), ++_scan));
        Assert.Equal("det_0001.img", tracker.Latest?.Name);
    }

    [Theory]
    [InlineData(new[] { "a.txt", "b.txt" }, "b.txt")]     // テキストだけを取得する使い方: これまでどおり、新しいもの
    [InlineData(new[] { "a.foo", "b.foo" }, "b.foo")]     // 独自の形式だけ: これまでどおり、新しいもの
    [InlineData(new[] { "a.foo", "b.txt" }, "a.foo")]     // 独自の形式とテキスト: 独自の形式を先に
    [InlineData(new[] { "a.img", "b.foo" }, "a.img")]     // 知っている画像と、知らない形式: 画像を先に
    [InlineData(new[] { "a.tif", "b.img" }, "b.img")]     // 画像どうし: 新しいもの
    [InlineData(new[] { "a.IMG", "b.Txt" }, "a.IMG")]     // 拡張子の大文字小文字は問わない
    [InlineData(new[] { "a.img", "b.csv", "c.json", "d.log", "e.xml", "f.ini" }, "a.img")]
    public void 種類の順位が上のものを先に_同じ順位なら更新日時の新しいものを最新画像にする(string[] names, string expected)
    {
        var tracker = Create();
        for (var i = 0; i < names.Length; i++)
        {
            Fetch(tracker, (names[i], 10 * (i + 1)));
        }

        Assert.Equal(expected, tracker.Latest?.Name);
    }

    [Fact]
    public void 順位の決まり()
    {
        Assert.Equal(0, LatestImageChoice.Rank("det.img"));
        Assert.Equal(0, LatestImageChoice.Rank("x.h5"));
        Assert.Equal(1, LatestImageChoice.Rank("x.foo"));
        Assert.Equal(1, LatestImageChoice.Rank("noextension"));
        Assert.Equal(2, LatestImageChoice.Rank("det.img.txt"));
        Assert.Equal(2, LatestImageChoice.Rank("info.CSV"));
    }

    [Fact]
    public void 最新画像を保存先から動かしたら_保存先にある次の画像を選び直し_取得済の数はそのまま()
    {
        var tracker = Create();
        Fetch(tracker, ("t10.img", 10), ("t20.img", 20), ("t30.img", 30));
        Fetch(tracker, ("t31.txt", 31));
        Assert.Equal("t30.img", tracker.Latest?.Name);

        // 利用者が、最新の画像とその前の画像を、保存先から別のフォルダへ動かした。
        System.IO.File.Delete(_dir.File("t30.img"));
        System.IO.File.Delete(_dir.File("t20.img"));
        var asked = new List<string>();
        var next = tracker.ReselectLatestPresent("t30.img", path =>
        {
            asked.Add(Path.GetFileName(path));
            return System.IO.File.Exists(path);
        });

        // 保存先にある中で新しい画像 (テキストよりも画像を先に)。動かした名前は、もう選ばない。
        Assert.Equal("t10.img", next?.Name);
        Assert.Equal("t10.img", tracker.Latest?.Name);
        Assert.Equal(["t20.img", "t10.img"], asked);

        // 監視中は、手元から動かしても、取得済みに数えたまま (次に監視を始めたときの照合で取り直す。下の試験)。
        Assert.Equal(4, tracker.GetCounts().Completed);

        // その後に新しい画像が届けば、それが最新。
        Fetch(tracker, ("t40.img", 40));
        Assert.Equal("t40.img", tracker.Latest?.Name);

        // 動かしたものも含め、画像がすべて無くなったら、テキストを選ぶ。それも無ければ、選ばない。
        System.IO.File.Delete(_dir.File("t40.img"));
        System.IO.File.Delete(_dir.File("t10.img"));
        Assert.Equal("t31.txt", tracker.ReselectLatestPresent("t40.img", System.IO.File.Exists)?.Name);
        System.IO.File.Delete(_dir.File("t31.txt"));
        Assert.Null(tracker.ReselectLatestPresent("t31.txt", System.IO.File.Exists));
        Assert.Null(tracker.Latest);
    }

    [Fact]
    public void 新しい方から_64_枚より多くまとめて動かしても_次の_64_件へ進んで_保存先に残る画像を選ぶ()
    {
        var tracker = Create();
        Fetch(tracker, [.. Enumerable.Range(1, 200).Select(i => ($"t{i:D3}.img", i))]);
        Fetch(tracker, ("t999.txt", 999));
        Assert.Equal("t200.img", tracker.Latest?.Name);

        // 新しい方から 66 枚を、まとめて解析用のフォルダへ動かした (上位 64 件の中には、保存先に残る画像が無い)。
        for (var i = 135; i <= 200; i++)
        {
            System.IO.File.Delete(_dir.File($"t{i:D3}.img"));
        }

        var asked = new List<string>();
        var next = tracker.ReselectLatestPresent("t200.img", path =>
        {
            asked.Add(Path.GetFileName(path));
            return System.IO.File.Exists(path);
        });

        // 保存先に残る中で最も新しい画像 (テキストより画像を先に)。尋ねたのは、動かした 65 枚と、見つけた 1 枚だけ。
        Assert.Equal("t134.img", next?.Name);
        Assert.Equal("t134.img", tracker.Latest?.Name);
        Assert.Equal(66, asked.Count);
        Assert.Equal("t134.img", asked[^1]);
        Assert.Equal(201, tracker.GetCounts().Completed);

        // 画像を全部動かしても、候補が尽きるまで進んで、テキストを選ぶ。それも無ければ、選ばない。
        for (var i = 1; i <= 134; i++)
        {
            System.IO.File.Delete(_dir.File($"t{i:D3}.img"));
        }

        Assert.Equal("t999.txt", tracker.ReselectLatestPresent("t134.img", System.IO.File.Exists)?.Name);
        System.IO.File.Delete(_dir.File("t999.txt"));
        Assert.Null(tracker.ReselectLatestPresent("t999.txt", System.IO.File.Exists));
    }

    [Fact]
    public void 動かした画像は_次に監視を始めたときの照合で_取得済みに戻さない()
    {
        var content = new byte[] { 1, 2, 3, 4 };
        using (var store = new LocalFileStore(_dir.Path, "id"))
        {
            store.Initialize();
            foreach (var name in new[] { "a.img", "b.img" })
            {
                var temp = WriteTemp(store, content);
                store.Commit(temp, name, content.Length, T0, Sha256(content), [new ContentSample(0, content.Length, Sha256(content))]);
            }

            store.SimulateCrashOnDispose = true; // 異常終了の後の照合
        }

        // 利用者が、取得済みの画像を 1 枚、保存先の外 (解析用のフォルダ) へ動かした。
        using var elsewhere = new TempDirectory();
        System.IO.File.Move(_dir.File("b.img"), elsewhere.File("b.img"));
        using var reopened = new LocalFileStore(_dir.Path, "id");
        reopened.Initialize();

        Assert.True(reopened.PreviousRunUnclean);
        Assert.True(reopened.TryGetCompleted("a.img", out _));
        Assert.False(reopened.TryGetCompleted("b.img", out _)); // 手元から消えたもの: 取り直しの対象
        Assert.Equal(1, reopened.HistoryEntriesWithoutLocalFile);
    }

    [Theory]
    [InlineData(true)]   // 書き換えて、更新日時も変わった
    [InlineData(false)]  // 書き換えたが、大きさも更新日時も取得したときのまま
    public void 異常終了の後の照合は_大きさと日時が履歴と合う画像を_中身を読まずに取得済みに戻す(bool timeChanged)
    {
        var content = new byte[] { 1, 2, 3, 4 };
        using (var store = new LocalFileStore(_dir.Path, "id"))
        {
            store.Initialize();
            store.Commit(WriteTemp(store, content), "a.img", content.Length, T0, Sha256(content), [new ContentSample(0, content.Length, Sha256(content))]);
            store.SimulateCrashOnDispose = true;
        }

        // 解析ソフトが、同じ大きさの別の内容で上書きした。
        System.IO.File.WriteAllBytes(_dir.File("a.img"), [9, 9, 9, 9]);
        System.IO.File.SetLastWriteTimeUtc(_dir.File("a.img"), timeChanged ? T0.AddHours(1) : T0);

        using var reopened = new LocalFileStore(_dir.Path, "id");
        reopened.Initialize();
        Assert.True(reopened.PreviousRunUnclean);
        if (timeChanged)
        {
            // 日時が食い違うものは、履歴の SHA-256 と見比べて見つける。取得済みにはしない。
            Assert.False(reopened.TryGetCompleted("a.img", out _));
            Assert.Equal(1, reopened.LocallyModified);
        }
        else
        {
            // 限界: 大きさと日時が合うものは、中身を読まずに取得済みに戻す (画面の説明は「大きさと日時が履歴と合う画像は、
            // そのまま「取得済」に数えます」。「サーバーと一致を確かめたものから」とは言わない)。
            Assert.True(reopened.TryGetCompleted("a.img", out _));
            Assert.Equal(0, reopened.LocallyModified);
        }
    }

    private static string WriteTemp(LocalFileStore store, byte[] content)
    {
        using var stream = store.CreateTemp(content.Length, out var path);
        stream.Write(content);
        return path;
    }
}
