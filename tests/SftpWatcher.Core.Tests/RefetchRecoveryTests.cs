using System.Security.Cryptography;
using SftpWatcher.Core;

namespace SftpWatcher.Core.Tests;

/// <summary>
/// 取り直しの置き換え (OS の 1 回の置き換えで、古い方を退避・新しい方を完成名へ) と、その記録 (履歴・訂正の一覧・途中の跡)。
/// 保存先の扱いだけの試験 (サーバーは使わない)。不変条件の試験は <see cref="RefetchSimpleTests"/>。
/// </summary>
public sealed class RefetchRecoveryTests : IDisposable
{
    private static readonly DateTime OldTime = new(2026, 11, 25, 1, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime NewTime = new(2026, 11, 25, 1, 0, 5, DateTimeKind.Utc);
    private static readonly byte[] OldContent = FakeRemote.ContentFor("old version", 3000);
    private static readonly byte[] NewContent = FakeRemote.ContentFor("new version", 4000);

    private readonly TempDirectory _dir = new();
    private LocalFileStore? _store;

    public void Dispose()
    {
        _store?.Dispose();
        _dir.Dispose();
    }

    private static string Sha(byte[] content) => Convert.ToHexStringLower(SHA256.HashData(content));

    private string StateDirectory => Path.Combine(_dir.Path, LocalFileStore.StateDirectoryName);

    private string[] Replaced => Directory.Exists(Path.Combine(StateDirectory, "replaced"))
        ? Directory.GetFiles(Path.Combine(StateDirectory, "replaced"))
        : [];

    private string[] Journals => Directory.GetFiles(StateDirectory, "replace-*.journal");

    private string[] TempFiles => Directory.GetFiles(Path.Combine(StateDirectory, "tmp"));

    private LocalFileStore Open(string source = "id")
    {
        _store?.Dispose();
        _store = new LocalFileStore(_dir.Path, source);
        _store.Initialize();
        return _store;
    }

    private static string WriteTemp(LocalFileStore store, byte[] content)
    {
        using var temp = store.CreateTemp(content.Length, out var path);
        temp.Write(content);
        temp.Flush();
        return path;
    }

    /// <summary>最初の取得 (古い版) を済ませた保存先。</summary>
    private LocalFileStore OpenWithOldVersion()
    {
        var store = Open();
        store.Commit(WriteTemp(store, OldContent), "a.img", OldContent.Length, OldTime, Sha(OldContent));
        return store;
    }

    private static string Refetch(LocalFileStore store, out bool replaced, out string? oldMovedTo)
    {
        var result = store.CommitRefetched(WriteTemp(store, NewContent), "a.img", NewContent.Length, NewTime, Sha(NewContent));
        replaced = result.Placement == RefetchPlacement.Replaced;
        oldMovedTo = result.OldMovedTo;
        return result.Path;
    }

    private void AssertRecordedAs(LocalFileStore store, byte[] content, DateTime time)
    {
        Assert.Equal(content, File.ReadAllBytes(_dir.File("a.img")));
        Assert.True(store.TryGetCompleted("a.img", out var record));
        Assert.Equal(new HistoryRecord(content.Length, time), record);
        Assert.Equal(ExistingLocalFile.CompletedByHistory, store.Classify("a.img", content.Length, time));
        Assert.Empty(Journals);
        Assert.Empty(TempFiles);
    }

    [Fact]
    public void ふつうの置き換えは_古い方を退避し_記録を残さない()
    {
        var store = OpenWithOldVersion();
        var path = Refetch(store, out var replaced, out var oldMovedTo);
        Assert.True(replaced);
        Assert.Equal(_dir.File("a.img"), path);
        Assert.Equal(OldContent, File.ReadAllBytes(Assert.Single(Replaced)));
        Assert.Equal(oldMovedTo, Assert.Single(Replaced));
        Assert.Equal(OldTime, File.GetLastWriteTimeUtc(oldMovedTo!));
        Assert.Equal(NewTime, File.GetLastWriteTimeUtc(path));
        AssertRecordedAs(store, NewContent, NewTime);
        AssertRecordedAs(Open(), NewContent, NewTime);
    }

    [Fact]
    public void 古い方に代替ストリームが付いていても_置き換えた後の更新日時は_リモートのものに合わせる()
    {
        // OS の 1 回の操作は、古い方の代替ストリームを新しい方へ写す。その書き込みで、更新日時が今の時刻になる。
        var store = OpenWithOldVersion();
        File.WriteAllText(_dir.File("a.img") + ":note", "zone");
        File.SetLastWriteTimeUtc(_dir.File("a.img"), OldTime);

        var path = Refetch(store, out var replaced, out _);
        Assert.True(replaced);
        Assert.Equal(NewTime, File.GetLastWriteTimeUtc(path));
        AssertRecordedAs(Open(), NewContent, NewTime);
    }

    [Fact]
    public void 古い方が読み取り専用で置き換えに失敗したら_2回の改名に切り替えず_手を引く()
    {
        // 以前は 2 回の改名 (退避 → 配置) に切り替えていた。いまは置き換え 1 回だけを試し、失敗したら手を引く (何も消さない)。
        var store = OpenWithOldVersion();
        File.SetAttributes(_dir.File("a.img"), FileAttributes.ReadOnly);
        try
        {
            var result = store.CommitRefetched(WriteTemp(store, NewContent), "a.img", NewContent.Length, NewTime, Sha(NewContent));
            Assert.Equal(RefetchPlacement.Withdrawn, result.Placement);
            Assert.Equal(OldContent, File.ReadAllBytes(_dir.File("a.img")));
            Assert.Equal(NewContent, File.ReadAllBytes(result.Path));
            Assert.Empty(Replaced);
            Assert.Empty(Journals); // 何も動いていないので、途中の跡は残さない
            Assert.Contains("a.img を入れ替えられませんでした", result.Note);
            Assert.NotNull(store.HeldNote("a.img"));
        }
        finally
        {
            // 片付けられるように、読み取り専用を外す。
            foreach (var file in Directory.GetFiles(_dir.Path, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, File.GetAttributes(file) & ~FileAttributes.ReadOnly);
            }
        }
    }

    [Fact]
    public void 退避先に同じ名前のファイルがあっても_上書きせず_別の名前で退避する()
    {
        var store = OpenWithOldVersion();
        store.StampOverride = () => "20261125-010000-000";
        byte[] earlier = [9, 9, 9];
        Directory.CreateDirectory(Path.Combine(StateDirectory, "replaced"));
        var taken = Path.Combine(StateDirectory, "replaced", "a.img.20261125-010000-000");
        File.WriteAllBytes(taken, earlier);

        Refetch(store, out var replaced, out var oldMovedTo);
        Assert.True(replaced);
        Assert.Equal(earlier, File.ReadAllBytes(taken)); // 前に退避した版は、そのまま
        Assert.NotEqual(taken, oldMovedTo);
        Assert.Equal(OldContent, File.ReadAllBytes(oldMovedTo!));
        Assert.Equal(2, Replaced.Length);
    }

    [Fact]
    public void 退避した古い版の件数と大きさを数えていて_起動し直しても同じ()
    {
        var store = OpenWithOldVersion();
        Assert.Equal((0, 0L), (store.ReplacedCount, store.ReplacedBytes));
        Refetch(store, out _, out _);
        Assert.Equal((1, (long)OldContent.Length), (store.ReplacedCount, store.ReplacedBytes));

        var reopened = Open();
        Assert.Equal((1, (long)OldContent.Length), (reopened.ReplacedCount, reopened.ReplacedBytes));
    }

    [Fact]
    public void 履歴に残した自動の取り直しの回数は_履歴の記録の行としては読まれず_最後の行を引き継ぐ()
    {
        var at = new DateTime(2026, 11, 25, 3, 0, 0, DateTimeKind.Utc);
        var store = OpenWithOldVersion();
        store.NoteAutoRefetchCount("a.img", 1, at);
        store.NoteAutoRefetchCount("a.img", 2, at.AddMinutes(5));

        // 履歴の記録の行としては読まれない。回数は、最後の行のものを引き継ぐ。
        var reopened = Open();
        AssertRecordedAs(reopened, OldContent, OldTime);
        Assert.Equal(("a.img", 2, at.AddMinutes(5)), Assert.Single(reopened.GetAutoRefetchCounts()));
    }

    [Fact]
    public void 置き換えた後で履歴を書けなかったら_途中の跡を残し_次の起動では直さずに要確認に出す()
    {
        var store = OpenWithOldVersion();

        // 監視の途中で、履歴に書けなくなった (容量不足など) ことにする。
        var writer = (StreamWriter)typeof(LocalFileStore)
            .GetField("_historyWriter", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .GetValue(store)!;
        writer.Dispose();

        // 置き換えそのものは済んだ (画像は正しく保存できている)。履歴に書けていないので、途中の跡は消さずに残す。
        Refetch(store, out var replaced, out _);
        Assert.True(replaced);
        Assert.Equal(NewContent, File.ReadAllBytes(_dir.File("a.img")));
        Assert.NotNull(store.TakeHistoryProblem());
        Assert.Single(Journals);

        // 次の起動: 跡を自動では直さない (履歴を補わない)。要確認に出し、何も動かさない。
        var reopened = Open();
        Assert.Single(Journals);
        Assert.Equal(NewContent, File.ReadAllBytes(_dir.File("a.img")));
        Assert.StartsWith("前回、画像の入れ替えの途中で終了しました。", reopened.HeldNote("a.img"));
        Assert.True(reopened.PreviousRunUnclean); // 履歴に書けないまま終わった実行は、正常に終わったとは扱わない
    }

    // ---- 公開区間の入口: 閉じた後は、どの経路も完成名・履歴・pending を変えない ----

    [Fact]
    public async Task 公開を閉じた後は_通常の確定も_採用も_差し替えも_何も動かさない()
    {
        var store = OpenWithOldVersion();
        File.WriteAllBytes(_dir.File("existing.img"), OldContent); // 記録の無い既存ファイル (照合して採用する相手)
        string[] Everything() => [.. Directory.GetFiles(_dir.Path, "*", SearchOption.AllDirectories)
            .Where(path => Path.GetFileName(path) is not ("lock" or "running") && !path.EndsWith(".part", StringComparison.Ordinal))
            .Select(path => $"{Path.GetRelativePath(_dir.Path, path)}:{new FileInfo(path).Length}").Order(StringComparer.Ordinal)];
        var before = Everything();
        store.ClosePublishing();
        Assert.True(store.PublishingClosed);

        // 通常の確定。
        var fresh = WriteTemp(store, NewContent);
        Assert.Throws<PublishingClosedException>(() => store.Commit(fresh, "new.img", NewContent.Length, NewTime, Sha(NewContent)));
        Assert.False(File.Exists(_dir.File("new.img")));
        Assert.True(File.Exists(fresh)); // 一時ファイルは、呼び出し側が片付ける

        // 全量が一致した既存ファイルの採用。
        await Assert.ThrowsAsync<PublishingClosedException>(() => store.VerifyExistingAsync("existing.img", OldContent.Length, OldTime, Sha(OldContent), default));
        Assert.False(store.TryGetCompleted("existing.img", out _));

        // 差し替え。
        var third = FakeRemote.ContentFor("third version", 5000);
        Assert.Throws<PublishingClosedException>(() => store.CommitRefetched(WriteTemp(store, third), "a.img", third.Length, NewTime.AddSeconds(5), Sha(third)));

        // 完成名・履歴・pending・退避先のどれも、変わっていない。
        Assert.Equal(before, Everything());
        Assert.True(store.WaitForPublishingToDrain(TimeSpan.Zero));
    }

    [Fact]
    public async Task 公開区間に入った操作は最後まで行い_閉じる側は_それが終わるのを待てる()
    {
        var store = OpenWithOldVersion();
        using var inside = new ManualResetEventSlim();
        using var proceed = new ManualResetEventSlim();
        store.ReplaceStageHook = stage =>
        {
            if (stage == "journaled")
            {
                // 差し替えが、公開区間に入ったところ。
                inside.Set();
                Assert.True(proceed.Wait(TimeSpan.FromSeconds(10)));
            }
        };

        var replace = Task.Run(() => Refetch(store, out _, out _));
        Assert.True(inside.Wait(TimeSpan.FromSeconds(10)));
        Assert.Equal(1, store.PublishingInProgress);

        // ここで強制中断。閉じる操作は待たされないが、入場済みの 1 件が終わるまでは「0 件」にならない。
        store.ClosePublishing();
        Assert.False(store.WaitForPublishingToDrain(TimeSpan.FromMilliseconds(200)));
        var drained = store.WaitForPublishingToDrainAsync(TimeSpan.FromSeconds(10));
        proceed.Set();

        // 入場済みの 1 件は、置き換えと記録を最後まで行う (途中で放り出さない)。
        Assert.Equal(_dir.File("a.img"), await replace);
        Assert.True(await drained);
        Assert.Equal(NewContent, File.ReadAllBytes(_dir.File("a.img")));
        Assert.True(store.TryGetCompleted("a.img", out var record));
        Assert.Equal(new HistoryRecord(NewContent.Length, NewTime), record);
        Assert.Empty(Journals);
        Assert.Equal(0, store.PublishingInProgress);

        // その後に来た操作は、入れない。
        var later = FakeRemote.ContentFor("later", 100);
        Assert.Throws<PublishingClosedException>(() => store.CommitRefetched(WriteTemp(store, later), "a.img", later.Length, NewTime.AddSeconds(9), Sha(later)));
    }

    // ---- ほかの道具が置いた既存ファイルを、全量の照合で採用した場合 ----

    [Theory]
    [InlineData(true)] // 全量を取得して SHA-256 が一致した (A + SHA)
    [InlineData(false)] // 大きさと日時だけで採用した、以前の記録 (SHA なし)
    public async Task 全量を照合して採用した版は_後の取り直しで差し替えの対象になる_SHAの無い採用は対象にしない(bool verified)
    {
        File.WriteAllBytes(_dir.File("a.img"), OldContent);
        File.SetLastWriteTimeUtc(_dir.File("a.img"), OldTime);
        var store = Open();
        if (verified)
        {
            Assert.Equal(ExistingVerification.Match, await store.VerifyExistingAsync("a.img", OldContent.Length, OldTime, Sha(OldContent), default));
        }
        else
        {
            store.Adopt("a.img", OldContent.Length, OldTime);
        }

        // 起動し直しても、同じ。
        store = Open();
        Assert.True(store.TryGetCompleted("a.img", out _));

        // サーバー側で作り直された (新しい版を取得・検証できた)。
        Refetch(store, out var replaced, out var oldMovedTo);
        Assert.Equal(verified, replaced);
        if (verified)
        {
            // 置き換えの直前に、手元の全量の SHA-256 が記録と一致することを確かめてある。古い方は退避する。
            Assert.Equal(NewContent, File.ReadAllBytes(_dir.File("a.img")));
            Assert.Equal(OldContent, File.ReadAllBytes(oldMovedTo!));
        }
        else
        {
            // 由来を確かめられないファイルは、動かさない (手を引く。新しい版は pending に置いて、確認を待つ)。
            Assert.Equal(OldContent, File.ReadAllBytes(_dir.File("a.img")));
            Assert.True(store.HasHeldCandidate("a.img"));
        }
    }

    // ---- 訂正の一覧 (corrections.tsv) ----

    /// <summary>訂正の一覧の行 (注釈の行を除く)。項目に分けて返す。</summary>
    private string[][] Corrections()
    {
        var path = Path.Combine(StateDirectory, "corrections.tsv");
        return File.Exists(path)
            ? [.. File.ReadAllLines(path).Where(line => !line.StartsWith('#')).Select(line => line.Split('\t'))]
            : [];
    }

    [Fact]
    public void 差し替えるたびに_訂正の一覧に1行を足す_理由は決め付けない()
    {
        var store = OpenWithOldVersion();
        Refetch(store, out var replaced, out var oldMovedTo);
        Assert.True(replaced);

        var row = Assert.Single(Corrections());
        Assert.Equal(7, row.Length);
        Assert.True(DateTime.TryParse(row[0], out _));
        Assert.Equal("a.img", row[1]);
        Assert.Equal(Sha(OldContent), row[2]);
        Assert.Equal(Sha(NewContent), row[3]);
        Assert.Equal("取得後にサーバー側で更新", row[4]);
        Assert.Equal(oldMovedTo, Path.Combine(_dir.Path, row[5])); // 古い版の退避先 (保存先からの相対パス)
        Assert.Matches("^[0-9a-f]{32}$", row[6]); // 操作 ID

        // 最初の取得や、同じ内容のままのものは、訂正ではない。もう一度差し替えたら、もう 1 行。
        var third = FakeRemote.ContentFor("third version", 5000);
        store.CommitRefetched(WriteTemp(store, third), "a.img", third.Length, NewTime.AddSeconds(5), Sha(third));
        var rows = Corrections();
        Assert.Equal(2, rows.Length);
        Assert.Equal((Sha(NewContent), Sha(third)), (rows[1][2], rows[1][3]));
        Assert.NotEqual(rows[0][6], rows[1][6]);
    }

    private string CorrectionsFile => Path.Combine(StateDirectory, LocalFileStore.CorrectionsFileName);

    /// <summary>訂正の一覧を、ほかのプログラムが排他で開いている (書けない・読めない) 状態にする。</summary>
    private FileStream HoldCorrections()
    {
        if (!File.Exists(CorrectionsFile))
        {
            File.WriteAllText(CorrectionsFile, "# SftpWatcher corrections v1\n");
        }

        return new FileStream(CorrectionsFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    [Fact]
    public void 訂正の一覧に書けなかった差し替えは_覚えておき_書けるようになったら書き直す()
    {
        var store = OpenWithOldVersion();
        using (HoldCorrections())
        {
            Refetch(store, out var replaced, out _);
            Assert.True(replaced); // 完成名は、もう新しい版
            Assert.Equal(1, store.UnwrittenCorrectionCount);

            // 書けない間は、何度試しても残る。
            store.RetryUnwrittenCorrections();
            Assert.Equal(1, store.UnwrittenCorrectionCount);
        }

        Assert.Empty(Corrections());
        store.RetryUnwrittenCorrections(); // 走査のたびに呼ばれる
        var row = Assert.Single(Corrections());
        Assert.Equal(("a.img", Sha(OldContent), Sha(NewContent)), (row[1], row[2], row[3]));
        Assert.Equal(0, store.UnwrittenCorrectionCount);
        Assert.Empty(Journals);
        Assert.Empty(Directory.GetFiles(StateDirectory, "replace-*.owed"));

        // 書き直した訂正は、起動し直しても増えない。
        Open();
        Assert.Single(Corrections());
    }

    [Fact]
    public void 同じ名前が同じ実行で2回差し替わり_どちらの訂正も書けないまま止まっても_次の起動で両方を書く()
    {
        var store = OpenWithOldVersion();
        var third = FakeRemote.ContentFor("third version", 5000);
        using (HoldCorrections())
        {
            Refetch(store, out _, out _);
            store.CommitRefetched(WriteTemp(store, third), "a.img", third.Length, NewTime.AddSeconds(5), Sha(third));
            Assert.Equal(third, File.ReadAllBytes(_dir.File("a.img")));
            Assert.Equal(2, store.UnwrittenCorrectionCount);
            store.SimulateCrashOnDispose = true; // 書き直す機会の無いまま、強制終了した
            store.Dispose();
        }

        var reopened = Open();
        var rows = Corrections();
        Assert.Equal(2, rows.Length);
        Assert.Equal((Sha(OldContent), Sha(NewContent)), (rows[0][2], rows[0][3]));
        Assert.Equal((Sha(NewContent), Sha(third)), (rows[1][2], rows[1][3]));
        Assert.Empty(Journals);
        Assert.Empty(Directory.GetFiles(StateDirectory, "replace-*.owed"));
        Assert.Equal(third, File.ReadAllBytes(_dir.File("a.img"))); // 古い記録に従って、前の版へ戻したりしない
        Assert.True(reopened.PreviousRunUnclean); // 強制終了なので、直近の取得は照合し直す (既存の扱い)。訂正は、それとは別に書けている

        // もう一度起動しても、増えない。
        Open();
        Assert.Equal(2, Corrections().Length);
    }

    [Fact]
    public void 訂正の一覧だけが書けなかった実行は_正常に終わったものとして扱い_次の起動で訂正を書く()
    {
        var store = OpenWithOldVersion();
        using (HoldCorrections())
        {
            Refetch(store, out _, out _);
            store.Dispose(); // ふつうに閉じた (訂正の一覧は、最後まで書けなかった)
        }

        var reopened = Open();
        Assert.False(reopened.PreviousRunUnclean); // 履歴は全部書けている
        var row = Assert.Single(Corrections());
        Assert.Equal((Sha(OldContent), Sha(NewContent)), (row[2], row[3]));
        Assert.Empty(Journals);
        Assert.Empty(Directory.GetFiles(StateDirectory, "replace-*.owed"));
    }

    [Fact]
    public void 訂正の一覧を_ほかのプログラムが書き込みを許して開いていても_書ける()
    {
        var store = OpenWithOldVersion();
        File.WriteAllText(CorrectionsFile, "# SftpWatcher corrections v1\n");
        using (new FileStream(CorrectionsFile, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
        {
            Refetch(store, out _, out _);
            Assert.Equal(0, store.UnwrittenCorrectionCount);
        }

        Assert.Single(Corrections());
    }

    [Fact]
    public void 訂正の一覧の最後の行が途中で切れていても_次の行は_新しい行から書く()
    {
        var store = OpenWithOldVersion();
        File.WriteAllText(Path.Combine(StateDirectory, LocalFileStore.CorrectionsFileName), "# SftpWatcher corrections v1\n2026-11-26T00:00:00.0000000Z\tz.img\tabc");
        Refetch(store, out var replaced, out _);
        Assert.True(replaced);
        var lines = File.ReadAllLines(Path.Combine(StateDirectory, LocalFileStore.CorrectionsFileName));
        Assert.Equal(3, lines.Length);
        Assert.Equal(7, lines[2].Split('\t').Length);
        Assert.Equal("a.img", lines[2].Split('\t')[1]);
    }
}
