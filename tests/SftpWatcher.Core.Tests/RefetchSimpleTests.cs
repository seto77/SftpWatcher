using System.Globalization;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using Microsoft.Extensions.Time.Testing;
using SftpWatcher.Core;
using SftpWatcher.Core.Sftp;

namespace SftpWatcher.Core.Tests;

/// <summary>
/// 取得後に変わった画像の差し替え: 「1 回だけ試し、だめなら手を引く」(docs/design/refetch-simple.md) の不変条件の試験。
/// <list type="number">
/// <item>差し替えの道で、利用者のフォルダのファイルを消さない (動かすのは replaced・pending への移動と、完成名への 1 回の置き換えだけ)。</item>
/// <item>確かめていない内容を完成名に置かない。</item>
/// <item>途中で止まった・ロックされていた・食い違った、が分かったら、自動では続けない (要確認に出し、[取り直す] でだけ 1 回試す)。</item>
/// <item>起動時は、差し替えの途中の跡を自動で直さない (何も動かさず、要確認に出す)。</item>
/// <item>要確認になった名前は、利用者が片付けるまで、自動の取り直しの対象にしない。</item>
/// </list>
/// </summary>
public sealed class RefetchSimpleTests : IDisposable
{
    private static readonly DateTime OldTime = new(2026, 11, 27, 1, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime NewTime = new(2026, 11, 27, 1, 0, 5, DateTimeKind.Utc);
    private static readonly byte[] OldContent = FakeRemote.ContentFor("old version", 3000);
    private static readonly byte[] NewContent = FakeRemote.ContentFor("new version", 4000);

    private readonly TempDirectory _dir = new();
    private LocalFileStore? _store;

    public void Dispose()
    {
        _store?.Dispose();
        _dir.Dispose();
    }

    private sealed class SimulatedCrash : Exception;

    private static string Sha(byte[] content) => Convert.ToHexStringLower(SHA256.HashData(content));

    private string StateDirectory => Path.Combine(_dir.Path, LocalFileStore.StateDirectoryName);

    private string[] In(string folder) => Directory.Exists(Path.Combine(StateDirectory, folder))
        ? Directory.GetFiles(Path.Combine(StateDirectory, folder))
        : [];

    private string[] Journals => Directory.GetFiles(StateDirectory, "replace-*.journal");

    /// <summary>保存先と、作業用フォルダの tmp・pending・replaced にあるファイル (名前と中身の SHA-256)。何かが動いたか・消えたかを見る。</summary>
    private string[] Files() =>
    [
        .. Directory.GetFiles(_dir.Path).Concat(In("tmp")).Concat(In("pending")).Concat(In("replaced")).Concat(Journals)
            .Select(path => $"{Path.GetRelativePath(_dir.Path, path)}:{Sha(File.ReadAllBytes(path))}")
            .Order(StringComparer.Ordinal),
    ];

    private string[][] Corrections()
    {
        var path = Path.Combine(StateDirectory, LocalFileStore.CorrectionsFileName);
        return File.Exists(path)
            ? [.. File.ReadAllLines(path).Where(line => !line.StartsWith('#')).Select(line => line.Split('\t'))]
            : [];
    }

    private string HistoryFileName() => Path.GetFileName(Directory.GetFiles(StateDirectory, "history-*.tsv").Single());

    /// <summary>履歴にある a.img の取得の行の種類 (D・A・R…)。保存先が開いたままの履歴も読めるように、書き込みを許して読む。</summary>
    private char[] HistoryKinds()
    {
        using var stream = new FileStream(Path.Combine(StateDirectory, HistoryFileName()), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return [.. reader.ReadToEnd().Split('\n').Select(line => line.Split('\t')).Where(parts => parts is ["F", "a.img", _, _, _, { Length: 1 }, ..]).Select(parts => parts[5][0])];
    }

    /// <summary>入れ替えの段階 <paramref name="stage"/> で強制終了した保存先を、起動し直したもの (途中の跡が確認待ちになっている)。</summary>
    private LocalFileStore ReopenAfterCrashAt(string stage)
    {
        var store = OpenWithOldVersion();
        store.ReplaceStageHook = reached =>
        {
            if (reached == stage)
            {
                throw new SimulatedCrash();
            }
        };
        Assert.Throws<SimulatedCrash>(() => Refetch(store));
        store.SimulateCrashOnDispose = true;
        return Open();
    }

    /// <summary>途中の跡 (v3) を手で置く。新しい版は pending にある形。</summary>
    private string WriteJournal(string id, string parkedName, string newName, string oldSha256)
    {
        var path = Path.Combine(StateDirectory, $"replace-{id}.journal");
        File.WriteAllText(path, string.Join('\t', "replace v3", HistoryFileName(), "0", "a.img", parkedName, "pending", newName,
            NewContent.Length, NewTime.Ticks.ToString(CultureInfo.InvariantCulture), Sha(NewContent), oldSha256, LocalFileStore.ServerUpdatedReason) + "\n");
        return path;
    }

    private LocalFileStore Open()
    {
        _store?.Dispose();
        _store = new LocalFileStore(_dir.Path, "id");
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

    private LocalFileStore OpenWithOldVersion()
    {
        var store = Open();
        store.Commit(WriteTemp(store, OldContent), "a.img", OldContent.Length, OldTime, Sha(OldContent));
        return store;
    }

    private static RefetchResult Refetch(LocalFileStore store, byte[]? content = null) =>
        store.CommitRefetched(WriteTemp(store, content ??= NewContent), "a.img", content.Length, NewTime, Sha(content));

    /// <summary>ほかのプログラムが保存し直す。書き込めなければ、別名に書いて置き換える形で保存する (多くの編集ソフトの保存の仕方)。</summary>
    private static void SaveFromAnotherProgram(string path, byte[] content)
    {
        try
        {
            File.WriteAllBytes(path, content);
            return;
        }
        catch (IOException)
        {
            // このアプリが、書き込みを許さずに開いている。
        }

        var saving = path + ".saving";
        File.WriteAllBytes(saving, content);
        File.Replace(saving, path, null);
    }

    // ---- (a) 普段の入れ替え ----

    [Fact]
    public void ふつうの入れ替えは_古い版を退避し_訂正を1行書き_履歴に新しい版を残し_途中の跡を消す()
    {
        var store = OpenWithOldVersion();
        var stages = new List<string>();
        store.ReplaceStageHook = stages.Add;

        var result = Refetch(store);
        Assert.Equal(RefetchPlacement.Replaced, result.Placement);
        Assert.Null(result.Note);
        Assert.Equal(_dir.File("a.img"), result.Path);
        Assert.Equal(["journaled", "placed", "recorded", "corrected"], stages);

        // 完成名は新しい版 (更新日時はサーバー側のもの)。古い版は replaced にある (消していない)。
        Assert.Equal(NewContent, File.ReadAllBytes(_dir.File("a.img")));
        Assert.Equal(NewTime, File.GetLastWriteTimeUtc(_dir.File("a.img")));
        Assert.Equal(OldContent, File.ReadAllBytes(Assert.Single(In("replaced"))));
        Assert.Equal(result.OldMovedTo, Assert.Single(In("replaced")));
        Assert.Empty(In("pending"));
        Assert.Empty(In("tmp"));
        Assert.Empty(Journals);
        Assert.Empty(store.GetReplaceAttention());

        // 訂正の一覧に 1 行: 古い版と新しい版の SHA-256、退避先、操作 ID。
        var row = Assert.Single(Corrections());
        Assert.Equal(("a.img", Sha(OldContent), Sha(NewContent), LocalFileStore.ServerUpdatedReason), (row[1], row[2], row[3], row[4]));
        Assert.Equal(result.OldMovedTo, Path.Combine(_dir.Path, row[5]));
        Assert.Matches("^[0-9a-f]{32}$", row[6]);

        // 起動し直しても、新しい版が取得済み。確認待ちは無い。
        var reopened = Open();
        Assert.True(reopened.TryGetCompleted("a.img", out var record));
        Assert.Equal(new HistoryRecord(NewContent.Length, NewTime), record);
        Assert.Null(reopened.HeldNote("a.img"));
        Assert.Single(Corrections());
    }

    // ---- (b) 完成名がロックされていた → 手を引く ----

    [Theory]
    [InlineData(FileShare.Read)] // 解析ソフトが、読み取りだけを許して開いている (置き換えの操作が失敗する)
    [InlineData(FileShare.None)] // 排他で開いている (確かめることもできない)
    public void 完成名をほかのソフトが開いていたら_手を引き_新しい版はpending_完成名はそのまま_要確認_自動では試し直さない(FileShare share)
    {
        var store = OpenWithOldVersion();
        RefetchResult result;
        using (new FileStream(_dir.File("a.img"), FileMode.Open, FileAccess.Read, share))
        {
            result = Refetch(store);
        }

        Assert.Equal(RefetchPlacement.Withdrawn, result.Placement);
        Assert.Equal(OldContent, File.ReadAllBytes(_dir.File("a.img"))); // 完成名はそのまま
        Assert.Equal("a.img", Assert.Single(Directory.GetFiles(_dir.Path).Select(Path.GetFileName)));
        Assert.Equal(NewContent, File.ReadAllBytes(Assert.Single(In("pending")))); // 取得した内容は失わない
        Assert.Equal(result.Path, Assert.Single(In("pending")));
        Assert.Empty(In("replaced"));
        Assert.Empty(In("tmp"));
        Assert.Empty(Journals);
        Assert.Empty(Corrections());

        // 要確認: 理由と、新しい版の場所。
        Assert.Contains("ほかのソフトが a.img を開いていたので、入れ替えていません。閉じてから [取り直す] を押してください。", result.Note);
        Assert.Contains($"新しい版: {result.Path}", result.Note);
        Assert.Equal(result.Note, store.HeldNote("a.img"));
        Assert.True(store.HasHeldCandidate("a.img"));
        Assert.Equal(("a.img", result.Note), Assert.Single(store.GetReplaceAttention()));

        // 完成名にあるのは古い版 (取得済みの版の記録も、古い版のまま)。開放された後も、自動では何も動かさない。
        Assert.True(store.TryGetCompleted("a.img", out var record));
        Assert.Equal(new HistoryRecord(OldContent.Length, OldTime), record);
        var before = Files();
        store.RetryUnwrittenCorrections(); // 走査のたびの後始末
        Assert.Equal(before, Files());

        // 起動し直しても、確認待ちのまま (履歴の R)。何も動かさない。
        var reopened = Open();
        Assert.Equal(before, Files());
        Assert.NotNull(reopened.HeldNote("a.img"));
        Assert.Contains("入れ替えていません", reopened.HeldNote("a.img"));
        Assert.True(reopened.TryGetCompleted("a.img", out record));
        Assert.Equal(new HistoryRecord(OldContent.Length, OldTime), record);

        // 利用者が [取り直す] を押した: 確認待ちを外し (前の新しい版は、消さずに replaced へ移す)、もう 1 回だけ試す (今度は開かれていない)。
        Assert.True(reopened.ReleaseHeld("a.img"));
        Assert.Null(reopened.HeldNote("a.img"));
        Assert.Empty(In("pending"));
        Assert.Equal(NewContent, File.ReadAllBytes(Assert.Single(In("replaced"))));
        var again = Refetch(reopened);
        Assert.Equal(RefetchPlacement.Replaced, again.Placement);
        Assert.Equal(NewContent, File.ReadAllBytes(_dir.File("a.img")));
        Assert.Equal(OldContent, File.ReadAllBytes(again.OldMovedTo!));
        Assert.Equal(2, In("replaced").Length);
        Assert.Single(Corrections());

        // 起動し直しても、確認待ちに戻らない。
        Assert.Null(Open().HeldNote("a.img"));
    }

    [Fact]
    public void 取り直すで外した確認待ちは_取り直しが入れ替えに至らなくても_起動し直して確認待ちに戻らない()
    {
        // 手を引いた後、[取り直す] を押した。取り直しが入れ替えに至らなくても (サーバー側が手元の版に戻った、取得できなかった、など。
        // 履歴に D を書かない)、前の新しい版は replaced へ移してあるので、次の起動で、履歴の R から確認待ちに戻らない。
        var store = OpenWithOldVersion();
        using (new FileStream(_dir.File("a.img"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.Equal(RefetchPlacement.Withdrawn, Refetch(store).Placement);
        }

        Assert.True(store.ReleaseHeld("a.img"));
        var reopened = Open();
        Assert.Null(reopened.HeldNote("a.img"));
        Assert.Equal(OldContent, File.ReadAllBytes(_dir.File("a.img")));
        Assert.Empty(In("pending"));
        Assert.Equal(NewContent, File.ReadAllBytes(Assert.Single(In("replaced"))));
    }

    // ---- (c) 完成名の内容が履歴と違う → 手を引く ----

    [Fact]
    public void 完成名の内容が履歴と違ったら_手を引き_利用者のファイルは動かさない()
    {
        var store = OpenWithOldVersion();
        var edited = FakeRemote.ContentFor("edited by the analysis", OldContent.Length);
        File.WriteAllBytes(_dir.File("a.img"), edited);

        var result = Refetch(store);
        Assert.Equal(RefetchPlacement.Withdrawn, result.Placement);
        Assert.Equal(edited, File.ReadAllBytes(_dir.File("a.img")));
        Assert.Equal(NewContent, File.ReadAllBytes(Assert.Single(In("pending"))));
        Assert.Empty(In("replaced"));
        Assert.Empty(Corrections());
        Assert.Contains("保存先の a.img の内容が取得の履歴と違うので、入れ替えていません。保存先の a.img を別の場所へ移してから [取り直す] を押すと、新しい版を置きます。", result.Note);
    }

    [Fact]
    public void 内容の記録の無い採用の版は_手を引き_動かさない()
    {
        // 大きさと日時だけで採用した (SHA-256 の記録が無い) 版。このアプリの取得したままのものと確かめられない。
        File.WriteAllBytes(_dir.File("a.img"), OldContent);
        File.SetLastWriteTimeUtc(_dir.File("a.img"), OldTime);
        var store = Open();
        store.Adopt("a.img", OldContent.Length, OldTime);

        var result = Refetch(store);
        Assert.Equal(RefetchPlacement.Withdrawn, result.Placement);
        Assert.Equal(OldContent, File.ReadAllBytes(_dir.File("a.img")));
        Assert.Contains("取得の履歴に a.img の内容の記録が無いので、入れ替えていません。", result.Note);
    }

    // ---- (d) 確かめてから置き換えるまでの間に、ほかのプログラムが保存した ----

    [Fact]
    public void 確かめてから置き換えるまでの間にほかのプログラムが保存したら_その版はreplacedに残り_何も消えず_要確認()
    {
        var store = OpenWithOldVersion();
        var edited = FakeRemote.ContentFor("saved by the analysis", OldContent.Length);
        store.ReplaceStageHook = stage =>
        {
            if (stage == "journaled")
            {
                // 古い版を確かめ、途中の跡を書いた直後。解析ソフトが、完成名に別の版を保存した (別名に書いて置き換える形)。
                SaveFromAnotherProgram(_dir.File("a.img"), edited);
            }
        };

        var result = Refetch(store);

        // 完成名はサーバー側の新しい版。利用者が保存した版は replaced にある (消していない)。
        Assert.Equal(RefetchPlacement.Replaced, result.Placement);
        Assert.Equal(NewContent, File.ReadAllBytes(_dir.File("a.img")));
        Assert.Equal(edited, File.ReadAllBytes(result.OldMovedTo!));
        Assert.Equal(result.OldMovedTo, Assert.Single(In("replaced")));
        Assert.Empty(In("pending"));
        Assert.Empty(Journals);

        // 要確認: 入れ替えの直前に保存された版を退避したことと、その場所。
        Assert.Contains("入れ替えの直前に保存された版を退避しました。", result.Note);
        Assert.Contains(result.OldMovedTo!, result.Note);
        Assert.Equal(("a.img", result.Note), Assert.Single(store.GetReplaceAttention()));

        // 訂正の「古い版」は、実際に退避した版 (利用者が保存した版) のもの。
        var row = Assert.Single(Corrections());
        Assert.Equal((Sha(edited), Sha(NewContent)), (row[2], row[3]));

        // その名前は利用者の確認待ち (片付けるまで、サーバー側でまた変わっても自動では取り直さない)。pending に新しい版は無い。
        Assert.Contains("サーバー側でまた変わっても、自動では取り直しません。", result.Note);
        Assert.Equal(result.Note, store.HeldNote("a.img"));
        Assert.False(store.HasHeldCandidate("a.img"));
    }

    [Fact]
    public void 退避した版を読めなければ_訂正の古い版のSHAは書かず_確認待ちにする()
    {
        var store = OpenWithOldVersion();
        FileStream? holding = null;
        store.ReplaceStageHook = stage =>
        {
            if (stage == "placed")
            {
                // 置き換えの直後に、ほかのプログラムが退避先の版を、共有なしで開いた。
                holding = new FileStream(Assert.Single(In("replaced")), FileMode.Open, FileAccess.Read, FileShare.None);
            }
        };

        RefetchResult result;
        try
        {
            result = Refetch(store);
        }
        finally
        {
            holding?.Dispose();
        }

        Assert.Equal(RefetchPlacement.Replaced, result.Placement);
        Assert.Equal(NewContent, File.ReadAllBytes(_dir.File("a.img")));
        Assert.Equal(OldContent, File.ReadAllBytes(result.OldMovedTo!));
        Assert.Empty(Journals);

        // 測れなかった SHA は書かない (確かめる前の記録の値で埋めない)。
        var row = Assert.Single(Corrections());
        Assert.Equal(("a.img", "-", Sha(NewContent)), (row[1], row[2], row[3]));

        // 要確認に出し、確認待ちにする。
        Assert.Contains("退避した版を読めないので、入れ替えの直前に確かめた版と同じかを確かめていません。", result.Note);
        Assert.Contains(result.OldMovedTo!, result.Note);
        Assert.NotNull(store.HeldNote("a.img"));
        Assert.Equal(result.Note, store.HeldNote("a.img"));
    }

    // ---- (e) 強制終了 → 起動時は何も動かさず要確認、[取り直す] で 1 回試せる ----

    [Theory]
    [InlineData("journaled")] // 途中の跡を書いた後 (まだ何も動いていない)
    [InlineData("placed")] // 置き換えの後 (履歴に書く前)
    [InlineData("recorded")] // 履歴を書いた後 (訂正の一覧と、跡を消す前)
    public void 入れ替えの途中で強制終了したら_起動時は何も動かさず要確認に出し_取り直すで1回試せる(string stage)
    {
        var store = OpenWithOldVersion();
        store.ReplaceStageHook = reached =>
        {
            if (reached == stage)
            {
                throw new SimulatedCrash();
            }
        };
        Assert.Throws<SimulatedCrash>(() => Refetch(store));
        store.SimulateCrashOnDispose = true;
        var journal = Assert.Single(Journals);
        var before = Files();

        // 起動し直す。跡は直さず、何も動かさない。要確認に、完成名・退避先・新しい版の場所を出す。
        var reopened = Open();
        Assert.Equal(before, Files());
        Assert.True(File.Exists(journal));
        var note = reopened.HeldNote("a.img");
        Assert.NotNull(note);
        Assert.StartsWith("前回、画像の入れ替えの途中で終了しました。次のファイルを確かめてください。", note);
        Assert.Contains($"保存先の画像: {_dir.File("a.img")}", note);
        Assert.Contains("退避先: " + Path.Combine(StateDirectory, "replaced"), note);
        Assert.Contains("新しい版: " + Path.Combine(StateDirectory, "pending"), note);
        Assert.Contains(reopened.RecoveryNotes, line => line.Contains("入れ替えの途中で終了しました", StringComparison.Ordinal));
        Assert.Equal(("a.img", note), Assert.Single(reopened.GetReplaceAttention()));

        // 何度起動し直しても、同じ (自動では直さない)。訂正の一覧にも、起動のときには書かない。
        reopened = Open();
        Assert.Equal(before, Files());
        Assert.NotNull(reopened.HeldNote("a.img"));
        Assert.Empty(Corrections());

        // 利用者が [取り直す] を押した: 跡を消して、1 回だけ試す。置き換えまで済んでいた (退避先がある) なら、先に訂正の一覧に書く
        // (古い版の SHA-256 は、退避先の実物のもの。操作 ID は途中の跡のもの)。
        var operationId = Path.GetFileNameWithoutExtension(journal)["replace-".Length..];
        Assert.True(reopened.ReleaseHeld("a.img"));
        Assert.Empty(Journals);
        if (stage == "journaled")
        {
            Assert.Empty(Corrections()); // 置き換えの前で止まった。退避先が無いので、訂正は書かない
        }
        else
        {
            var written = Assert.Single(Corrections());
            var parked = Assert.Single(In("replaced"));
            Assert.Equal(("a.img", Sha(File.ReadAllBytes(parked)), Sha(NewContent), operationId), (written[1], written[2], written[3], written[6]));
            Assert.Equal(parked, Path.Combine(_dir.Path, written[5]));
        }

        var result = Refetch(reopened);
        Assert.Equal(RefetchPlacement.Replaced, result.Placement);
        Assert.Equal(NewContent, File.ReadAllBytes(_dir.File("a.img")));
        Assert.True(reopened.TryGetCompleted("a.img", out var record));
        Assert.Equal(new HistoryRecord(NewContent.Length, NewTime), record);
        Assert.Empty(Journals);

        // 古い版は、どの場合も replaced に残っている (消していない)。
        Assert.Contains(In("replaced"), path => File.ReadAllBytes(path).AsSpan().SequenceEqual(OldContent));

        // 取り直しの後、訂正はちょうど 1 行 (置き換えまで済んでいたものは [取り直す] のときの行だけ。journaled は今回の置き換えの行)。
        // 古い版の SHA-256 は、退避先の実物のもの。
        // journaled では、跡の指していた pending の新しい版も、消さずに replaced へ *.released として移してある。
        var row = Assert.Single(Corrections());
        var kept = Assert.Single(In("replaced"), path => !path.EndsWith(".released", StringComparison.Ordinal));
        Assert.Equal(stage == "journaled", In("replaced").Any(path => path.EndsWith(".released", StringComparison.Ordinal)));
        Assert.Equal((Sha(File.ReadAllBytes(kept)), Sha(NewContent)), (row[2], row[3]));
        Assert.Equal(kept, Path.Combine(_dir.Path, row[5]));
        Assert.Equal(stage != "journaled", row[6] == operationId);

        // 起動し直しを 2 回しても、行は増えない。
        Open();
        Open();
        Assert.Equal(row, Assert.Single(Corrections()));
    }

    [Fact]
    public void 訂正を書いた後で途中の跡を消せなければ_確認待ちのまま残り_起動し直して取り直すを押しても_訂正は同じ操作IDの1行のまま()
    {
        var store = ReopenAfterCrashAt("placed");
        var journal = Assert.Single(Journals);
        var operationId = Path.GetFileNameWithoutExtension(journal)["replace-".Length..];

        // ほかのプログラムが、読み取りだけを許して跡を開いている (読めるが、消せない)。
        using (new FileStream(journal, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.False(store.ReleaseHeld("a.img"));
        }

        Assert.True(File.Exists(journal));
        Assert.NotNull(store.HeldNote("a.img"));
        Assert.Equal(operationId, Assert.Single(Corrections())[6]);

        // 起動し直しても、跡は確認待ちのまま (訂正は書き足さない)。[取り直す] で跡を消す。訂正は同じ操作 ID の行があるので、書き足さない。
        Assert.NotNull(Open().HeldNote("a.img"));
        var reopened = Open();
        Assert.Single(Corrections());
        Assert.True(reopened.ReleaseHeld("a.img"));
        Assert.Empty(Journals);
        Assert.Null(reopened.HeldNote("a.img"));
        Assert.Equal(operationId, Assert.Single(Corrections())[6]);
    }

    // ---- (f) 途中の跡を読めない → 一時ファイル・pending を消さない ----

    [Theory]
    [InlineData(false)] // ほかのプログラムが掴んでいて読めない
    [InlineData(true)] // 形が合わない (壊れている・知らない形)
    public void 途中の跡を読めないときは_sftpwatcherの一時ファイルもpendingも消さず_要確認で知らせる(bool malformed)
    {
        OpenWithOldVersion().Dispose();
        _store = null;
        var journal = Path.Combine(StateDirectory, "replace-0123456789abcdef0123456789abcdef.journal");
        File.WriteAllText(journal, malformed ? "replace v9\ta.img\t..\\..\\evil" : "replace v3\t…");
        var temp = Path.Combine(StateDirectory, "tmp", "0123456789abcdef0123456789abcdef.part");
        File.WriteAllBytes(temp, NewContent);
        Directory.CreateDirectory(Path.Combine(StateDirectory, "pending"));
        var candidate = Path.Combine(StateDirectory, "pending", "a.img.20261127-010000-000");
        File.WriteAllBytes(candidate, NewContent);

        LocalFileStore store;
        using (malformed ? null : new FileStream(journal, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            store = Open();
        }

        Assert.True(File.Exists(journal));
        Assert.True(File.Exists(temp)); // 何を指しているか分からないので、一時ファイルを消さない
        Assert.True(File.Exists(candidate)); // pending も片付けない
        Assert.Empty(In("replaced"));
        Assert.Equal(OldContent, File.ReadAllBytes(_dir.File("a.img")));
        var (name, note) = Assert.Single(store.GetReplaceAttention());
        Assert.Equal(Path.GetFileName(journal), name);
        Assert.Contains($"画像の入れ替えの途中の記録 {journal} を読めません。", note);
        Assert.Contains(store.RecoveryNotes, line => line.Contains("を読めません", StringComparison.Ordinal));
    }

    // ---- (g) 暫定版 (64fa739) の形の途中の跡と、pending の P の行 ----

    [Theory]
    [InlineData("v1")] // 7 項目。新しい版は一時ファイル
    [InlineData("v2")] // 10 項目。新しい版は pending
    [InlineData("v3")] // 12 項目。新しい版は一時ファイル (暫定版の取り直しの確定)
    public void 暫定版の形の途中の跡は_途中の跡として読み_何も動かさず要確認に出す(string version)
    {
        OpenWithOldVersion().Dispose();
        _store = null;
        var inTmp = version != "v2";
        var newName = inTmp ? "fedcba9876543210fedcba9876543210.part" : "a.img.20261127-010000-000";
        var newPath = Path.Combine(StateDirectory, inTmp ? "tmp" : "pending", newName);
        Directory.CreateDirectory(Path.GetDirectoryName(newPath)!);
        File.WriteAllBytes(newPath, NewContent);
        var ticks = NewTime.Ticks.ToString(CultureInfo.InvariantCulture);
        var history = Path.GetFileName(Directory.GetFiles(StateDirectory, "history-*.tsv").Single());
        var line = version switch
        {
            "v1" => string.Join('\t', "replace v1", "a.img", "a.img.20261127-010000-000", newName, NewContent.Length, ticks, Sha(NewContent)),
            "v2" => string.Join('\t', "replace v2", history, "0", "a.img", "a.img.20261127-010000-000", "pending", newName, NewContent.Length, ticks, Sha(NewContent)),
            _ => string.Join('\t', "replace v3", history, "0", "a.img", "a.img.20261127-010000-000", "tmp", newName, NewContent.Length, ticks, Sha(NewContent), Sha(OldContent), LocalFileStore.ServerUpdatedReason),
        };
        File.WriteAllText(Path.Combine(StateDirectory, "replace-00112233445566778899aabbccddeeff.journal"), line + "\n");
        var before = Files();

        var store = Open();
        Assert.Equal(before, Files()); // 一時ファイルも pending も、完成名も、そのまま
        Assert.Contains("前回、画像の入れ替えの途中で終了しました。", store.HeldNote("a.img"));
        Assert.Contains($"新しい版: {newPath}", store.HeldNote("a.img"));

        // [取り直す] で跡を消す。跡の指す新しい版は、消さずに replaced へ *.released として移す (tmp・pending には残さない)。
        // 置き換えの前で止まった跡 (退避先が無く、完成名は古い版) なので、訂正は書かない。
        Assert.True(store.ReleaseHeld("a.img"));
        Assert.Empty(Journals);
        Assert.Empty(In("tmp"));
        Assert.Empty(In("pending"));
        var released = Assert.Single(In("replaced"));
        Assert.EndsWith(".released", released, StringComparison.Ordinal);
        Assert.Equal(NewContent, File.ReadAllBytes(released));
        Assert.Empty(Corrections());
    }

    [Theory]
    [InlineData('P')] // 暫定版の「開放されしだい入れ替える」
    [InlineData('R')] // 利用者の確認待ち
    public void pendingのPとRの行は_利用者の確認待ちとして読み_自動では入れ替えない(char kind)
    {
        OpenWithOldVersion().Dispose();
        _store = null;
        Directory.CreateDirectory(Path.Combine(StateDirectory, "pending"));
        var candidate = Path.Combine(StateDirectory, "pending", "a.img.20261127-010000-000");
        File.WriteAllBytes(candidate, NewContent);
        var historyPath = Directory.GetFiles(StateDirectory, "history-*.tsv").Single();
        File.AppendAllText(historyPath, string.Join('\t', "F", "a.img", NewContent.Length, NewTime.Ticks.ToString(CultureInfo.InvariantCulture),
            NewTime.ToString("O", CultureInfo.InvariantCulture), kind, Sha(NewContent), Path.GetFileName(candidate)) + "\n");
        var before = Files();

        var store = Open();
        Assert.Equal(before, Files());
        Assert.Contains("サーバー側で更新された新しい版を取得しましたが、入れ替えていません。保存先の a.img を見てから [取り直す] を押してください。", store.HeldNote("a.img"));
        Assert.Contains($"新しい版: {candidate}", store.HeldNote("a.img"));
        Assert.True(store.HasHeldCandidate("a.img"));

        // 完成名にあるのは古い版。取得済みの版も、古い版 (候補の記録にしない)。
        Assert.True(store.TryGetCompleted("a.img", out var record));
        Assert.Equal(new HistoryRecord(OldContent.Length, OldTime), record);
        store.RetryUnwrittenCorrections();
        Assert.Equal(before, Files());
    }

    [Fact]
    public void pendingの候補を利用者が片付けていれば_確認待ちにはしない()
    {
        // 手を引いた後で、利用者が pending の新しい版を片付けた。次の起動では、確認待ちにしない (変化は未解決のまま、ふつうの取り直しの対象)。
        var store = OpenWithOldVersion();
        Assert.True(store.RecordChanged("a.img", OldContent.Length, OldTime, contentOnly: false, NewContent.Length, NewTime));
        using (new FileStream(_dir.File("a.img"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.Equal(RefetchPlacement.Withdrawn, Refetch(store).Placement);
        }

        File.Delete(Assert.Single(In("pending")));
        var reopened = Open();
        Assert.Null(reopened.HeldNote("a.img"));
        Assert.True(reopened.TryGetUnresolvedChange("a.img", out _));
    }

    // ---- (h) 新しい版を確かめられない・pending へ移せない → 例外にせず手を引く (自動では取り直さない) ----

    [Fact]
    public void 取り直した一時ファイルの内容を確かめられなければ_例外にせず手を引き_一時ファイルを片付け_履歴には書かず_確認待ちにする()
    {
        var store = OpenWithOldVersion();
        var temp = WriteTemp(store, NewContent);

        // 取得した後で、一時ファイルの 1 バイトが変わった (装置の不調・ほかのプログラム)。
        var changed = File.ReadAllBytes(temp);
        changed[1234] ^= 0xFF;
        File.WriteAllBytes(temp, changed);

        var result = store.CommitRefetched(temp, "a.img", NewContent.Length, NewTime, Sha(NewContent));
        Assert.Equal(RefetchPlacement.Withdrawn, result.Placement);

        // 完成名は古い版のまま。確かめていない内容は、どこにも置かない (一時ファイルも残さない)。
        Assert.Equal(OldContent, File.ReadAllBytes(_dir.File("a.img")));
        Assert.Empty(In("tmp"));
        Assert.Empty(In("pending"));
        Assert.Empty(In("replaced"));
        Assert.Empty(Journals);
        Assert.Empty(Corrections());

        // 確認待ち (新しい版の候補は無い)。履歴に R は書かない。
        Assert.Contains("取得した内容を確かめられないので、入れ替えていません。a.img は古い版のままです。", result.Note);
        Assert.NotNull(store.HeldNote("a.img"));
        Assert.Equal(result.Note, store.HeldNote("a.img"));
        Assert.False(store.HasHeldCandidate("a.img"));
        Assert.DoesNotContain('R', HistoryKinds());
        Assert.True(store.TryGetCompleted("a.img", out var record));
        Assert.Equal(new HistoryRecord(OldContent.Length, OldTime), record);
    }

    [Theory]
    [InlineData(false)] // 完成名の古い版は、履歴と同じ内容
    [InlineData(true)] // 完成名の古い版を、ほかのプログラムが共有なしで開いている
    public void 新しい版をpendingへ移せなければ_例外にせず手を引き_確かめた新しい版は消さずに残し_履歴には書かず_確認待ちにする(bool oldVersionOpen)
    {
        var store = OpenWithOldVersion();

        // 作業用フォルダの中に pending という名前のファイルがあり、フォルダを作れない。
        File.WriteAllText(Path.Combine(StateDirectory, "pending"), string.Empty);

        RefetchResult result;
        using (oldVersionOpen ? new FileStream(_dir.File("a.img"), FileMode.Open, FileAccess.Read, FileShare.None) : null)
        {
            result = Refetch(store);
        }

        Assert.Equal(RefetchPlacement.Withdrawn, result.Placement);
        Assert.Equal(OldContent, File.ReadAllBytes(_dir.File("a.img")));
        Assert.Equal("a.img", Assert.Single(Directory.GetFiles(_dir.Path).Select(Path.GetFileName)));
        Assert.Empty(In("replaced"));
        Assert.Empty(Journals);
        Assert.Empty(Corrections());

        // 確かめた新しい版は消さずに、一時フォルダの中で起動のときの掃除に当たらない名前へ変えて残し、場所を知らせる
        // (サーバー側がまた変わっても、取得できていた版を失わない)。
        var kept = Assert.Single(In("tmp"));
        Assert.DoesNotMatch(@"^[0-9a-f]{32}\.part$", Path.GetFileName(kept));
        Assert.Equal(NewContent, File.ReadAllBytes(kept));

        Assert.Contains("保存先の中へ移せないので", result.Note);
        Assert.Contains("a.img は古い版のままです。", result.Note);
        Assert.Contains($"新しい版: {kept}", result.Note);
        Assert.NotNull(store.HeldNote("a.img"));
        Assert.Equal(result.Note, store.HeldNote("a.img"));
        Assert.False(store.HasHeldCandidate("a.img"));
        Assert.DoesNotContain('R', HistoryKinds());

        // 起動し直しても、残した新しい版は消えない。pending がフォルダでなくても、残っている数と場所を知らせる (codex2 r12 B)。
        var reopened = Open();
        Assert.Equal(NewContent, File.ReadAllBytes(kept));
        Assert.Contains(reopened.RecoveryNotes, line => line.Contains("前に入れ替えられなかった新しい版が 1 件あります", StringComparison.Ordinal));
    }

    [Fact]
    public void 長い名前でも_取り直しの新しい版を入れ替えられる()
    {
        // 236 文字の名前でも、pending と replaced での名前 (後ろの 200 文字 + 日時) は 1 要素の上限 (255 文字) に収まる (codex2 s2 B)。
        var name = new string('a', 232) + ".img";
        var store = Open();
        Assert.Null(store.ValidateName(name));
        store.Commit(WriteTemp(store, OldContent), name, OldContent.Length, OldTime, Sha(OldContent));

        var result = store.CommitRefetched(WriteTemp(store, NewContent), name, NewContent.Length, NewTime, Sha(NewContent));

        Assert.Equal(RefetchPlacement.Replaced, result.Placement);
        Assert.Equal(NewContent, File.ReadAllBytes(Path.Combine(_dir.Path, name)));
        Assert.Equal(OldContent, File.ReadAllBytes(Assert.Single(In("replaced"))));
    }

    [Fact]
    public void 長い名前で新しい版をpendingへ移せなくても_確かめた新しい版は短い名前で残し_起動し直しても消えず_数を知らせる()
    {
        // codex2 r11 A3: 長い名前のとき、残す名前を <名前>.<日時> の形にすると 1 要素の上限 (255 文字) を超えて改名できず、
        // 元の <32 桁>.part のまま残って、次の起動の掃除で消える。pending へ移せない状況は、pending という名前のファイルで作る。
        var name = new string('a', 232) + ".img";
        var store = Open();
        Assert.Null(store.ValidateName(name));
        store.Commit(WriteTemp(store, OldContent), name, OldContent.Length, OldTime, Sha(OldContent));
        File.WriteAllText(Path.Combine(StateDirectory, "pending"), string.Empty);

        var result = store.CommitRefetched(WriteTemp(store, NewContent), name, NewContent.Length, NewTime, Sha(NewContent));

        Assert.Equal(RefetchPlacement.Withdrawn, result.Placement);
        Assert.Equal(OldContent, File.ReadAllBytes(Path.Combine(_dir.Path, name)));
        Assert.Empty(In("pending"));
        var kept = Assert.Single(In("tmp"));
        Assert.EndsWith(".kept", kept, StringComparison.Ordinal);
        Assert.Equal(NewContent, File.ReadAllBytes(kept));
        Assert.Contains($"新しい版: {kept}", result.Note);

        // 起動し直しても、残した新しい版は掃除に当たらない。起動のときに、残っている数と場所を知らせる。
        var reopened = Open();
        Assert.Equal(NewContent, File.ReadAllBytes(kept));
        Assert.Contains(reopened.RecoveryNotes, line => line.Contains("前に入れ替えられなかった新しい版が 1 件あります", StringComparison.Ordinal));
    }

    [Fact]
    public void 手を引いたときの確認待ちの印をディスクまで書けなければ_そう知らせる()
    {
        var store = OpenWithOldVersion();
        var flushed = new List<string>();
        store.HistoryFlushToDiskHook = what =>
        {
            flushed.Add(what);
            if (what == "R")
            {
                throw new IOException("ディスクまで書き出せない (試験)");
            }
        };

        RefetchResult result;
        using (new FileStream(_dir.File("a.img"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            result = Refetch(store);
        }

        Assert.Equal(RefetchPlacement.Withdrawn, result.Placement);
        Assert.Contains("R", flushed);
        Assert.Contains("履歴に書けないので、監視を始め直すと、自動でもう一度試すことがあります。", result.Note);
        Assert.Equal(result.Note, store.HeldNote("a.img"));
        Assert.Equal(("a.img", result.Note), Assert.Single(store.GetReplaceAttention()));
        Assert.True(store.HasHeldCandidate("a.img"));
        Assert.False(store.AllRecordsWritten);
    }

    // ---- (i) [取り直す] の片付け: 置き換えまで済んでいた跡は訂正を書いてから消す。片付けられなければ確認待ちのまま ----

    [Theory]
    [InlineData(false)] // 退避先には古い版
    [InlineData(true)] // 退避先には、入れ替えの直前にほかのプログラムが保存した版 (跡の古い SHA とは違う)
    public void 置き換えの途中で止まった跡は_起動時は何も動かさず確認待ちにし_取り直すで訂正を書いてから跡を消し_次の取り直しで新しい版を置く(bool savedAgain)
    {
        OpenWithOldVersion().Dispose();
        _store = null;

        // File.Replace の途中で止まった形: 完成名が無く、退避先に古い版、pending に新しい版、それを指す途中の跡 (v3)。
        var parkedContent = savedAgain ? FakeRemote.ContentFor("saved by the analysis", OldContent.Length) : OldContent;
        File.Delete(_dir.File("a.img"));
        var parked = Path.Combine(StateDirectory, "replaced", "a.img.20261127-010000-000");
        Directory.CreateDirectory(Path.GetDirectoryName(parked)!);
        File.WriteAllBytes(parked, parkedContent);
        var newVersion = Path.Combine(StateDirectory, "pending", "a.img.20261127-010000-001");
        Directory.CreateDirectory(Path.GetDirectoryName(newVersion)!);
        File.WriteAllBytes(newVersion, NewContent);
        const string id = "00112233445566778899aabbccddeeff";
        var journal = WriteJournal(id, Path.GetFileName(parked), Path.GetFileName(newVersion), Sha(OldContent));
        var before = Files();

        // 起動: 何も動かさず、確認待ち。訂正もまだ書かない。
        var store = Open();
        Assert.Equal(before, Files());
        var note = store.HeldNote("a.img");
        Assert.NotNull(note);
        Assert.StartsWith("前回、画像の入れ替えの途中で終了しました。", note);
        Assert.Contains($"退避先: {parked}", note);
        Assert.Contains($"新しい版: {newVersion}", note);
        Assert.Contains($"記録: {journal}", note);
        Assert.False(File.Exists(_dir.File("a.img")));
        Assert.Empty(Corrections());

        // [取り直す]: 訂正の一覧に 1 行 (古い版の SHA-256 は退避先の実物のもの) 書いてから、跡を消す。退避先は動かさない。
        // 完成名にはまだ新しい版が無いので、新しい版の SHA-256 は書かない (測れた値だけ)。跡の指す新しい版は replaced へ *.released として移す。
        Assert.True(store.ReleaseHeld("a.img"));
        Assert.Empty(Journals);
        Assert.Null(store.HeldNote("a.img"));
        Assert.Empty(In("pending"));
        Assert.Contains(In("replaced"), path => path.EndsWith(".released", StringComparison.Ordinal) && File.ReadAllBytes(path).AsSpan().SequenceEqual(NewContent));
        var row = Assert.Single(Corrections());
        Assert.Equal(("a.img", Sha(parkedContent), "-", LocalFileStore.ServerUpdatedReason, id), (row[1], row[2], row[3], row[4], row[6]));
        Assert.Equal(parked, Path.Combine(_dir.Path, row[5]));
        Assert.Equal(parkedContent, File.ReadAllBytes(parked));

        // その後の取り直しで、完成名に新しい版を置く。
        var result = Refetch(store);
        Assert.Equal(RefetchPlacement.Replaced, result.Placement);
        Assert.Equal(NewContent, File.ReadAllBytes(_dir.File("a.img")));
        Assert.True(store.TryGetCompleted("a.img", out var record));
        Assert.Equal(new HistoryRecord(NewContent.Length, NewTime), record);
        Assert.Single(Corrections());
    }

    [Theory]
    [InlineData("journal")] // 入れ替えの途中の跡 (記録) を、ほかのプログラムが共有なしで開いている
    [InlineData("candidate")] // 手を引いたときの新しい版 (pending) を、ほかのプログラムが共有なしで開いている
    [InlineData("corrections")] // 訂正の一覧を、ほかのプログラムが共有なしで開いている (置き換えまで済んでいた跡の訂正を書けない)
    public void 確認待ちを片付けられなければ_取り直すはfalseを返し_確認待ちも記録も残し_閉じた後なら片付く(string locked)
    {
        LocalFileStore store;
        string held; // 片付けると無くなるもの (途中の跡、または pending の新しい版)
        if (locked == "candidate")
        {
            store = OpenWithOldVersion();
            using (new FileStream(_dir.File("a.img"), FileMode.Open, FileAccess.Read, FileShare.None))
            {
                Assert.Equal(RefetchPlacement.Withdrawn, Refetch(store).Placement);
            }

            held = Assert.Single(In("pending"));
        }
        else
        {
            store = ReopenAfterCrashAt("placed");
            held = Assert.Single(Journals);
        }

        var note = store.HeldNote("a.img");
        Assert.NotNull(note);
        var before = Files();
        var locking = locked == "corrections" ? Path.Combine(StateDirectory, LocalFileStore.CorrectionsFileName) : held;
        using (new FileStream(locking, FileMode.OpenOrCreate, FileAccess.Read, FileShare.None))
        {
            Assert.False(store.ReleaseHeld("a.img"));
            Assert.Equal(note, store.HeldNote("a.img"));
            Assert.Equal(locked == "candidate", store.HasHeldCandidate("a.img"));
        }

        // 何も動いていない。訂正も書いていない。
        Assert.Equal(before, Files());
        Assert.True(File.Exists(held));
        Assert.Empty(Corrections());

        // 閉じた後なら、片付く。
        Assert.True(store.ReleaseHeld("a.img"));
        Assert.Null(store.HeldNote("a.img"));
        Assert.False(File.Exists(held));
        if (locked == "candidate")
        {
            Assert.Equal(NewContent, File.ReadAllBytes(Assert.Single(In("replaced")))); // 前の新しい版は、消さずに replaced へ
        }
        else
        {
            Assert.Single(Corrections()); // 置き換えまで済んでいたので、訂正を書いてから跡を消した
        }
    }

    [Theory]
    [InlineData("candidate")] // 手を引いたときの新しい版 (pending) と、履歴の R
    [InlineData("journal")] // 置き換えの後で止まった途中の跡 (片付けるなら、訂正を書いてから消す)
    public void 保存先の公開を閉じた後の取り直すは_falseを返し_確認待ちもpendingの候補も途中の跡も訂正の一覧もそのまま(string held)
    {
        LocalFileStore store;
        if (held == "candidate")
        {
            store = OpenWithOldVersion();
            using (new FileStream(_dir.File("a.img"), FileMode.Open, FileAccess.Read, FileShare.None))
            {
                Assert.Equal(RefetchPlacement.Withdrawn, Refetch(store).Placement);
            }
        }
        else
        {
            store = ReopenAfterCrashAt("placed");
        }

        var note = store.HeldNote("a.img");
        Assert.NotNull(note);
        var hadCandidate = store.HasHeldCandidate("a.img");
        Assert.Equal(held == "candidate", hadCandidate);
        Assert.Equal(held == "candidate" ? 1 : 0, In("pending").Length);
        var journals = Journals;
        Assert.Equal(held == "journal" ? 1 : 0, journals.Length);
        var before = Files();

        // 強制中断・保存先の退役で、公開を閉じた。その後で、古い確認の画面から [取り直す] が届いた。
        store.ClosePublishing();
        Assert.False(store.ReleaseHeld("a.img"));

        // 何も動かさない: 確認待ち、pending の候補、途中の跡はそのまま。訂正の一覧にも書かない。
        Assert.Equal(note, store.HeldNote("a.img"));
        Assert.Equal(hadCandidate, store.HasHeldCandidate("a.img"));
        Assert.Equal(before, Files());
        Assert.Equal(journals, Journals);
        Assert.Empty(Corrections());
        Assert.Equal(0, store.PublishingInProgress);

        // 開き直した保存先でなら、[取り直す] で片付く (確認待ちは、履歴の R・途中の跡から戻る)。
        var reopened = Open();
        Assert.NotNull(reopened.HeldNote("a.img"));
        Assert.True(reopened.ReleaseHeld("a.img"));
        Assert.Null(reopened.HeldNote("a.img"));
        Assert.Empty(Journals);
        Assert.Empty(In("pending"));
    }

    /// <summary>
    /// このユーザーに、ファイルの中身と属性の読み取り、親のフォルダの一覧を禁じる (そのファイルがあるかどうかを確かめられない状態:
    /// <see cref="File.Exists(string?)"/> は false を返し、<see cref="File.GetAttributes(string)"/> は <see cref="UnauthorizedAccessException"/> を投げる)。
    /// 破棄すると元に戻す。
    /// </summary>
    [SupportedOSPlatform("windows")]
    private sealed class Unprobeable : IDisposable
    {
        private readonly FileInfo _file;
        private readonly DirectoryInfo _parent;
        private readonly FileSystemAccessRule _fileRule;
        private readonly FileSystemAccessRule _parentRule;

        public Unprobeable(string path)
        {
            var me = WindowsIdentity.GetCurrent().User!;
            _file = new FileInfo(path);
            _parent = _file.Directory!;
            _fileRule = new FileSystemAccessRule(me, FileSystemRights.ReadData | FileSystemRights.ReadAttributes | FileSystemRights.ReadExtendedAttributes, AccessControlType.Deny);
            _parentRule = new FileSystemAccessRule(me, FileSystemRights.ListDirectory, AccessControlType.Deny);
            var fileSecurity = _file.GetAccessControl();
            fileSecurity.AddAccessRule(_fileRule);
            _file.SetAccessControl(fileSecurity);
            var parentSecurity = _parent.GetAccessControl();
            parentSecurity.AddAccessRule(_parentRule);
            _parent.SetAccessControl(parentSecurity);
        }

        public void Dispose()
        {
            var parentSecurity = _parent.GetAccessControl();
            parentSecurity.RemoveAccessRule(_parentRule);
            _parent.SetAccessControl(parentSecurity);
            var fileSecurity = _file.GetAccessControl();
            fileSecurity.RemoveAccessRule(_fileRule);
            _file.SetAccessControl(fileSecurity);
        }
    }

    [Theory]
    [InlineData("candidate")] // 手を引いたときの新しい版 (pending)
    [InlineData("pending")] // 置き換えの前で止まった途中の跡が指す新しい版 (pending)
    [InlineData("tmp")] // 暫定版 (v1) の途中の跡が指す新しい版 (一時ファイル。跡を消すと、次の起動の掃除で消える)
    public void 新しい版や候補があるかどうかを確かめられなければ_取り直すはfalseを返し_途中の跡も新しい版も消さず_確かめられるようになってから片付く(string where)
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // アクセス制御で「確かめられない」状態を作るので、Windows でだけ試す
        }

        LocalFileStore store;
        string newVersion;
        switch (where)
        {
            case "candidate":
                store = OpenWithOldVersion();
                using (new FileStream(_dir.File("a.img"), FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    Assert.Equal(RefetchPlacement.Withdrawn, Refetch(store).Placement);
                }

                newVersion = Assert.Single(In("pending"));
                Assert.True(store.HasHeldCandidate("a.img"));
                break;

            case "pending":
                store = ReopenAfterCrashAt("journaled");
                newVersion = Assert.Single(In("pending"));
                Assert.Single(Journals);
                break;

            default:
                OpenWithOldVersion().Dispose();
                _store = null;
                newVersion = Path.Combine(StateDirectory, "tmp", "fedcba9876543210fedcba9876543210.part");
                Directory.CreateDirectory(Path.GetDirectoryName(newVersion)!);
                File.WriteAllBytes(newVersion, NewContent);
                File.WriteAllText(Path.Combine(StateDirectory, "replace-00112233445566778899aabbccddeeff.journal"),
                    string.Join('\t', "replace v1", "a.img", "a.img.20261127-010000-000", Path.GetFileName(newVersion), NewContent.Length,
                        NewTime.Ticks.ToString(CultureInfo.InvariantCulture), Sha(NewContent)) + "\n");
                store = Open();
                Assert.Single(Journals);
                break;
        }

        var note = store.HeldNote("a.img");
        Assert.NotNull(note);
        var before = Files();

        // 属性が一時的に読めない (権限・媒体の不調)。無いと決めて跡を消すと、残った新しい版は、どの記録からも指されなくなる。
        using (new Unprobeable(newVersion))
        {
            Assert.False(File.Exists(newVersion)); // File.Exists では「無い」に見える状態
            Assert.Throws<UnauthorizedAccessException>(() => File.GetAttributes(newVersion));
            Assert.False(store.ReleaseHeld("a.img"));
            Assert.Equal(note, store.HeldNote("a.img"));
        }

        // 何も動いていない (跡も、新しい版も)。訂正も書いていない。
        Assert.Equal(before, Files());
        Assert.Equal(NewContent, File.ReadAllBytes(newVersion));
        Assert.Empty(Corrections());

        // 起動し直しても、跡が残っているので、新しい版は掃除に当たらず、確認待ちのまま。
        store = Open();
        Assert.Equal(before, Files());
        Assert.NotNull(store.HeldNote("a.img"));

        // 確かめられるようになってから [取り直す] を押せば、片付く (新しい版は、消さずに replaced へ *.released として移す)。
        Assert.True(store.ReleaseHeld("a.img"));
        Assert.Null(store.HeldNote("a.img"));
        Assert.Empty(Journals);
        Assert.False(File.Exists(newVersion));
        var released = Assert.Single(In("replaced"));
        Assert.EndsWith(".released", released, StringComparison.Ordinal);
        Assert.Equal(NewContent, File.ReadAllBytes(released));
    }

    [Fact]
    public void 手を引いたときの新しい版があるかどうかを起動のときに確かめられなくても_確認待ちに戻す()
    {
        // codex2 r11 A2: 起動のときの R の復元が File.Exists だと、確かめられない候補を「無い」と取り違え、確認待ちを外す (自動の取り直しに戻る)。
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var store = OpenWithOldVersion();
        using (new FileStream(_dir.File("a.img"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.Equal(RefetchPlacement.Withdrawn, Refetch(store).Placement);
        }

        var candidate = Assert.Single(In("pending"));
        store.Dispose();
        _store = null;

        using (new Unprobeable(candidate))
        {
            Assert.False(File.Exists(candidate));
            var reopened = Open();
            Assert.NotNull(reopened.HeldNote("a.img"));
            Assert.True(reopened.HasHeldCandidate("a.img"));
        }

        Assert.Equal(NewContent, File.ReadAllBytes(candidate));
    }

    [Fact]
    public void 置き換えの後で止まった跡は_退避した版が無く完成名を照合できなければ_取り直すで跡を消さず_照合できるようになってから訂正を1行書いて片付く()
    {
        // codex2 r11 A2: 完成名を読めない (共有なしで開かれている) のを「新しい版ではない」と取り違え、訂正の要らない跡として消さない。
        var store = ReopenAfterCrashAt("placed");
        Assert.NotNull(store.HeldNote("a.img"));
        Assert.Single(Journals);

        // 利用者が、退避した古い版を、別の場所に保管した。
        var parked = Assert.Single(In("replaced"));
        File.Move(parked, Path.Combine(StateDirectory, "kept-by-user.bin"));

        using (new FileStream(_dir.File("a.img"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.False(store.ReleaseHeld("a.img"));
            Assert.NotNull(store.HeldNote("a.img"));
            Assert.Single(Journals);
            Assert.Empty(Corrections());
        }

        // 閉じられた後なら、片付く。完成名は新しい版なので、訂正の一覧に 1 行 (古い版の SHA は測れないので書かない)。
        Assert.True(store.ReleaseHeld("a.img"));
        Assert.Null(store.HeldNote("a.img"));
        Assert.Empty(Journals);
        var row = Assert.Single(Corrections());
        Assert.Equal(("a.img", "-", Sha(NewContent)), (row[1], row[2], row[3]));
    }

    [Fact]
    public void 同じ名前の途中の跡が2つあれば_要確認の文に両方の記録の場所を出し_取り直すで両方を消す()
    {
        OpenWithOldVersion().Dispose();
        _store = null;
        Directory.CreateDirectory(Path.Combine(StateDirectory, "pending"));
        File.WriteAllBytes(Path.Combine(StateDirectory, "pending", "a.img.20261127-010000-000"), NewContent);
        File.WriteAllBytes(Path.Combine(StateDirectory, "pending", "a.img.20261127-010001-000"), NewContent);
        var first = WriteJournal("00112233445566778899aabbccddeeff", "a.img.20261127-010000-000", "a.img.20261127-010000-000", Sha(OldContent));
        var second = WriteJournal("ffeeddccbbaa99887766554433221100", "a.img.20261127-010001-000", "a.img.20261127-010001-000", Sha(OldContent));
        var before = Files();

        var store = Open();
        Assert.Equal(before, Files());
        var note = store.HeldNote("a.img");
        Assert.NotNull(note);
        Assert.Contains($"記録: {first}", note);
        Assert.Contains($"記録: {second}", note);
        Assert.Contains("同じ画像の別の記録: ", note);
        Assert.Equal(("a.img", note), Assert.Single(store.GetReplaceAttention()));

        // [取り直す] で、両方の跡を消す (どちらも置き換えの前で止まっているので、訂正は書かない)。
        Assert.True(store.ReleaseHeld("a.img"));
        Assert.Empty(Journals);
        Assert.Null(store.HeldNote("a.img"));
        Assert.Empty(Corrections());
    }

    // ---- (j) 起動のときの片付け: 形の分からない .owed と、どこからも指されない pending の版は動かさない ----

    [Fact]
    public void 形の分からない訂正だけの記録は_起動しても消さず_訂正の一覧にも書かない()
    {
        OpenWithOldVersion().Dispose();
        _store = null;
        var owed = Path.Combine(StateDirectory, "replace-0123456789abcdef0123456789abcdef.owed");
        File.WriteAllText(owed, "garbage\n");

        var store = Open();
        Assert.True(File.Exists(owed));
        Assert.Equal("garbage\n", File.ReadAllText(owed));
        Assert.Empty(Corrections());
        Assert.Equal(0, store.UnwrittenCorrectionCount);

        // 起動し直しても、同じ。
        Open();
        Assert.True(File.Exists(owed));
        Assert.Empty(Corrections());
    }

    [Fact]
    public void 訂正だけの記録から書く訂正の古い版のSHAは_退避先の実物を測ったもの()
    {
        var store = OpenWithOldVersion();
        var edited = FakeRemote.ContentFor("saved again in replaced", OldContent.Length);
        string parked;
        string owed;

        // 解析ソフトが、訂正の一覧を共有なしで開いている (入れ替えは済むが、訂正を書けない)。
        using (new FileStream(Path.Combine(StateDirectory, LocalFileStore.CorrectionsFileName), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            var result = Refetch(store);
            Assert.Equal(RefetchPlacement.Replaced, result.Placement);
            parked = result.OldMovedTo!;
            owed = Assert.Single(Directory.GetFiles(StateDirectory, "replace-*.owed"));
            Assert.Empty(Journals);
            Assert.Equal(1, store.UnwrittenCorrectionCount);

            // 止める (止めるときの書き直しも、一覧が開かれているので書けない)。止めている間に、退避先の版が保存し直された。
            store.Dispose();
            _store = null;
            Assert.True(File.Exists(owed));
            File.WriteAllBytes(parked, edited);
        }

        // 起動し直す: 訂正だけの記録から書く。古い版の SHA-256 は、記録の値ではなく、退避先の実物のもの。
        var reopened = Open();
        var row = Assert.Single(Corrections());
        Assert.Equal(("a.img", Sha(edited), Sha(NewContent)), (row[1], row[2], row[3]));
        Assert.Equal(parked, Path.Combine(_dir.Path, row[5]));
        Assert.Equal(Path.GetFileNameWithoutExtension(owed)["replace-".Length..], row[6]);
        Assert.False(File.Exists(owed));
        Assert.Equal(0, reopened.UnwrittenCorrectionCount);
    }

    [Fact]
    public void 起動のとき_どの確認待ちにも途中の跡にも当たらないpendingの版は動かさず_件数を知らせる()
    {
        OpenWithOldVersion().Dispose();
        _store = null;
        Directory.CreateDirectory(Path.Combine(StateDirectory, "pending"));
        var stray = Path.Combine(StateDirectory, "pending", "a.img.20261127-010000-000");
        File.WriteAllBytes(stray, NewContent);
        var before = Files();

        var store = Open();
        Assert.Equal(before, Files());
        Assert.Equal(NewContent, File.ReadAllBytes(stray));
        Assert.Empty(In("replaced"));
        Assert.Null(store.HeldNote("a.img"));
        Assert.Contains(store.RecoveryNotes, line => line.Contains($"{store.PendingDirectory} に、どの確認待ちにも当たらない新しい版が 1 件あります (このアプリは動かしません)。", StringComparison.Ordinal));

        // 起動し直しても、動かさない。
        Open();
        Assert.Equal(before, Files());
    }
}

/// <summary>
/// 「1 回だけ試し、だめなら手を引く」の、監視の流れ (追跡・転送・走査) の試験: 要確認の名前は自動では取り直さない、ほかの画像の監視は続く。
/// </summary>
public sealed class RefetchSimpleFlowTests : IDisposable
{
    private static readonly DateTime T0 = new(2026, 11, 27, 0, 0, 0, DateTimeKind.Utc);

    private readonly TempDirectory _dir = new();
    private readonly FakeRemote _remote = new();
    private readonly ListLog _log = new();
    private readonly FakeTimeProvider _time = new();
    private LocalFileStore? _store;

    public void Dispose()
    {
        _store?.Dispose();
        _dir.Dispose();
    }

    /// <param name="since">「指定した日時以降だけ取得」の日時 (null なら指定なし)。</param>
    private WatchOptions Options(DateTime? since = null) => new()
    {
        Connection = new ConnectionSettings { Host = "fake", UserName = "u", Password = "p" },
        RemoteDirectory = "/data/run1",
        LocalDirectory = _dir.Path,
        ScanInterval = TimeSpan.FromSeconds(10),
        StabilityInterval = TimeSpan.FromSeconds(2),
        MinimumFreeSpace = 0,
        ModifiedSinceUtc = since,
    };

    private sealed record Rig(FileStateTracker Tracker, RemoteMonitor Monitor, DownloadWorker Worker, ISftpSession Session, WatcherMetrics Metrics);

    private async Task<Rig> StartAsync(Action<LocalFileStore>? configure = null, DateTime? since = null)
    {
        _store?.Dispose();
        _store = new LocalFileStore(_dir.Path, "id");
        configure?.Invoke(_store);
        _store.Initialize();
        var options = Options(since);
        var tracker = new FileStateTracker(options, _store, _time);
        var metrics = new WatcherMetrics(_time);
        var monitor = new RemoteMonitor(options, tracker, metrics, _log, _time, _store);
        var worker = new DownloadWorker(options, tracker, _store, metrics, _log, _time, monitor.PathOf, monitor.GetCurrentAttributesAsync, _ => { });
        var session = _remote.Create(options.Connection);
        await session.ConnectAsync(default);
        return new Rig(tracker, monitor, worker, session, metrics);
    }

    private static Task Scan(Rig rig) => rig.Monitor.ScanOnceAsync(rig.Session, default);

    private static async Task Transfer(Rig rig)
    {
        using var stop = new CancellationTokenSource();
        var run = rig.Worker.RunAsync(rig.Session, stop.Token, default);
        var deadline = Environment.TickCount64 + 10000;
        while (rig.Tracker.GetCounts() is { Queued: > 0 } or { Downloading: > 0 })
        {
            Assert.True(Environment.TickCount64 < deadline, "時間内に転送が終わりませんでした");
            await Task.Delay(10);
        }

        stop.Cancel();
        await run.WaitAsync(TimeSpan.FromSeconds(5));
    }

    private async Task Fetch(Rig rig)
    {
        await Scan(rig);
        _time.Advance(rig.Tracker.CurrentStabilityInterval + TimeSpan.FromSeconds(1));
        await Scan(rig);
        await Transfer(rig);
    }

    /// <summary>サーバー側の変化に気付いてから、自動の取り直しの完成の確認 (30 秒・見本 2 回) を通し、転送待ちまで進める。</summary>
    private async Task RefetchUntilQueued(Rig rig)
    {
        await Scan(rig);
        _time.Advance(TimeSpan.FromSeconds(31));
        await Scan(rig);
        Assert.Equal(1, rig.Tracker.GetCounts().Queued);
    }

    private string StateDirectory => Path.Combine(_dir.Path, LocalFileStore.StateDirectoryName);

    private string[] In(string folder) => Directory.Exists(Path.Combine(StateDirectory, folder))
        ? Directory.GetFiles(Path.Combine(StateDirectory, folder))
        : [];

    /// <summary>a.img を取得し、サーバー側が変わったので自動で取り直したが、完成名が開かれていたので手を引いた状態。</summary>
    private async Task<(Rig Rig, byte[] Old, byte[] Renewed)> WithdrawnAsync()
    {
        var rig = await StartAsync();
        await Scan(rig);
        var old = FakeRemote.ContentFor("old", 1000);
        var renewed = FakeRemote.ContentFor("new", 1500);
        _remote.Put("a.img", old, T0);
        await Fetch(rig);
        _remote.Put("a.img", renewed, T0.AddSeconds(5));
        await RefetchUntilQueued(rig);
        using (new FileStream(_dir.File("a.img"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            await Transfer(rig);
        }

        return (rig, old, renewed);
    }

    [Fact]
    public async Task 手を引いた名前は_要確認と古い版に出て_サーバー側がさらに変わっても_起動し直しても_自動では取り直さない()
    {
        var (rig, old, renewed) = await WithdrawnAsync();
        Assert.Equal(2, _remote.Downloads);
        Assert.Equal(old, File.ReadAllBytes(_dir.File("a.img")));
        Assert.Equal(renewed, File.ReadAllBytes(Assert.Single(In("pending"))));
        Assert.True(_log.Contains("要確認: a.img — サーバー側で更新された新しい版を取得しましたが、ほかのソフトが a.img を開いていたので、入れ替えていません。"));

        // 小窓の区分: 古い版 (差し替え待ち) 1 枚。「取得後に変わった」の一覧に、理由つきで出る ([取り直す] の対象)。
        var counts = rig.Tracker.GetCounts();
        Assert.Equal((0, 1, 1), (counts.Completed, counts.Unpublished, counts.ChangedAfterCompletion));
        var item = Assert.Single(rig.Tracker.GetChangedAfterCompletion());
        Assert.True(item.Withdrawn);
        Assert.Equal((1000L, 1500L), (item.SizeAtDownload, item.SizeNow));
        Assert.Contains("[取り直す]", item.Note);
        Assert.Contains(rig.Tracker.GetRefetchAttention(), attention => attention.Name == "a.img");
        Assert.Null(rig.Tracker.Latest); // 古い版を、最新画像として開かせない

        // 開放されても、サーバー側がさらに変わっても、自動では取り直さない・入れ替えない。
        var third = FakeRemote.ContentFor("third", 1700);
        _remote.Put("a.img", third, T0.AddSeconds(20));
        for (var i = 0; i < 6; i++)
        {
            _time.Advance(TimeSpan.FromMinutes(2));
            await Scan(rig);
            await Transfer(rig);
        }

        Assert.Equal(2, _remote.Downloads);
        Assert.Equal(old, File.ReadAllBytes(_dir.File("a.img")));
        Assert.Equal(1, rig.Tracker.GetCounts().AutoRefetchStarted); // 最初の 1 回だけ
        Assert.True(Assert.Single(rig.Tracker.GetChangedAfterCompletion()).Withdrawn);

        // 起動し直しても、同じ (履歴の R と、pending の新しい版)。
        await rig.Session.DisposeAsync();
        var restarted = await StartAsync();
        for (var i = 0; i < 4; i++)
        {
            await Scan(restarted);
            await Transfer(restarted);
            _time.Advance(TimeSpan.FromMinutes(2));
        }

        Assert.Equal(2, _remote.Downloads);
        Assert.Equal(0, restarted.Tracker.GetCounts().AutoRefetchStarted);
        Assert.Equal(old, File.ReadAllBytes(_dir.File("a.img")));
        item = Assert.Single(restarted.Tracker.GetChangedAfterCompletion());
        Assert.True(item.Withdrawn);
        Assert.Contains("[取り直す]", item.Note);
        Assert.Equal(1, restarted.Tracker.GetCounts().Unpublished);

        // 利用者が [取り直す] を押した: 1 回だけ試す (書き込みが落ち着いたことを確かめてから)。
        Assert.Equal(1, restarted.Tracker.RequestRefetch(["a.img"]));
        Assert.Null(_store!.HeldNote("a.img"));
        await RefetchUntilQueued(restarted);
        await Transfer(restarted);
        Assert.Equal(third, File.ReadAllBytes(_dir.File("a.img")));
        Assert.Contains(In("replaced"), path => File.ReadAllBytes(path).AsSpan().SequenceEqual(old));
        counts = restarted.Tracker.GetCounts();
        Assert.Equal((1, 0, 0), (counts.Completed, counts.Unpublished, counts.ChangedAfterCompletion));
        Assert.Equal(_dir.File("a.img"), restarted.Tracker.Latest?.Path);
    }

    [Fact]
    public async Task 手を引いた後も_ほかの画像の監視と取得は続く()
    {
        var (rig, old, _) = await WithdrawnAsync();

        // 新しい画像が来た。ふつうに取得する。
        var b = FakeRemote.ContentFor("b", 1200);
        _remote.Put("b.img", b, T0.AddSeconds(30));
        await Fetch(rig);
        Assert.Equal(b, File.ReadAllBytes(_dir.File("b.img")));
        Assert.Equal("b.img", rig.Tracker.Latest?.Name);

        // 取得済みの別の画像がサーバー側で変われば、そちらは自動で取り直して入れ替える (手を引いたのは a.img だけ)。
        var b2 = FakeRemote.ContentFor("b2", 1300);
        _remote.Put("b.img", b2, T0.AddSeconds(40));
        await RefetchUntilQueued(rig);
        await Transfer(rig);
        Assert.Equal(b2, File.ReadAllBytes(_dir.File("b.img")));
        Assert.Equal(old, File.ReadAllBytes(_dir.File("a.img")));
        var counts = rig.Tracker.GetCounts();
        Assert.Equal((1, 1), (counts.Completed, counts.Unpublished));
    }

    [Fact]
    public async Task 入れ替えの途中で終了した後の起動では_何も動かさず要確認に出し_自動では取り直さず_取り直すで1回試せる()
    {
        var rig = await StartAsync();
        await Scan(rig);
        var old = FakeRemote.ContentFor("old", 1000);
        var renewed = FakeRemote.ContentFor("new", 1500);
        _remote.Put("a.img", old, T0);
        await Fetch(rig);
        _remote.Put("a.img", renewed, T0.AddSeconds(5));
        await RefetchUntilQueued(rig);

        // 置き換えの直後 (履歴に書く前) に、強制終了した。
        _store!.ReplaceStageHook = stage =>
        {
            if (stage == "placed")
            {
                throw new IOException("強制終了の代わり");
            }
        };
        await Transfer(rig);
        _store.SimulateCrashOnDispose = true;
        await rig.Session.DisposeAsync();
        var journal = Assert.Single(Directory.GetFiles(StateDirectory, "replace-*.journal"));

        // 起動し直す。跡は直さない。要確認に出し、自動では取り直さない。
        var restarted = await StartAsync();
        for (var i = 0; i < 4; i++)
        {
            await Scan(restarted);
            await Transfer(restarted);
            _time.Advance(TimeSpan.FromMinutes(2));
        }

        Assert.True(File.Exists(journal));
        Assert.Equal(0, restarted.Tracker.GetCounts().AutoRefetchStarted);
        var item = Assert.Single(restarted.Tracker.GetChangedAfterCompletion());
        Assert.StartsWith("前回、画像の入れ替えの途中で終了しました。", item.Note);

        // [取り直す] で跡を消して、1 回だけ試す。完成名は、もう新しい版と同じ内容なので、動かさずに記録だけする。
        Assert.Equal(1, restarted.Tracker.RequestRefetch(["a.img"]));
        Assert.False(File.Exists(journal));
        await RefetchUntilQueued(restarted);
        await Transfer(restarted);
        Assert.Equal(renewed, File.ReadAllBytes(_dir.File("a.img")));
        Assert.Contains(In("replaced"), path => File.ReadAllBytes(path).AsSpan().SequenceEqual(old));
        Assert.Equal((1, 0), (restarted.Tracker.GetCounts().Completed, restarted.Tracker.GetCounts().ChangedAfterCompletion));
        Assert.True(_store!.TryGetCompleted("a.img", out var record));
        Assert.Equal(1500, record.Size);
    }

    /// <summary>a.img を取得し、サーバー側が変わったので自動で取り直したが、置き換えの直後 (履歴に書く前) に強制終了した。跡は残っている (起動し直す前)。</summary>
    private async Task<byte[]> CrashedAfterPlacedAsync()
    {
        var rig = await StartAsync();
        await Scan(rig);
        var old = FakeRemote.ContentFor("old", 1000);
        var renewed = FakeRemote.ContentFor("new", 1500);
        _remote.Put("a.img", old, T0);
        await Fetch(rig);
        _remote.Put("a.img", renewed, T0.AddSeconds(5));
        await RefetchUntilQueued(rig);
        _store!.ReplaceStageHook = stage =>
        {
            if (stage == "placed")
            {
                throw new IOException("強制終了の代わり");
            }
        };
        await Transfer(rig);
        _store.SimulateCrashOnDispose = true;
        await rig.Session.DisposeAsync();
        Assert.Single(Directory.GetFiles(StateDirectory, "replace-*.journal"));
        return renewed;
    }

    [Fact]
    public async Task 新しい版をpendingへ移せずに手を引いた名前は_自動では取り直さず_古い版のままには数えず_直した後の取り直すで1回試せる()
    {
        var rig = await StartAsync();
        await Scan(rig);
        var old = FakeRemote.ContentFor("old", 1000);
        var renewed = FakeRemote.ContentFor("new", 1500);
        _remote.Put("a.img", old, T0);
        await Fetch(rig);
        _remote.Put("a.img", renewed, T0.AddSeconds(5));
        await RefetchUntilQueued(rig);

        // 作業用フォルダの中に pending という名前のファイルがあり、フォルダを作れない。
        var blocker = Path.Combine(StateDirectory, "pending");
        File.WriteAllText(blocker, string.Empty);
        await Transfer(rig);

        Assert.Equal(2, _remote.Downloads);
        Assert.Equal(old, File.ReadAllBytes(_dir.File("a.img")));
        Assert.Equal(renewed, File.ReadAllBytes(Assert.Single(In("tmp")))); // 確かめた新しい版は、消さずに残す
        Assert.True(_log.Contains("要確認: a.img — サーバー側で更新された新しい版を取得しましたが、保存先の中へ移せないので"));
        var note = _store!.HeldNote("a.img");
        Assert.NotNull(note);
        Assert.False(_store.HasHeldCandidate("a.img"));

        // 新しい版は手元に無いので、古い版のまま (差し替え待ち) には数えない。「取得後に変わった」に 1 件 (理由つき)。
        var counts = rig.Tracker.GetCounts();
        Assert.Equal((1, 0, 1, 0), (counts.Completed, counts.Unpublished, counts.ChangedAfterCompletion, counts.NeedsAttention));
        var item = Assert.Single(rig.Tracker.GetChangedAfterCompletion());
        Assert.False(item.Withdrawn);
        Assert.Equal(note, item.Note);

        // 転送と時間送りを繰り返しても、自動では取り直さない (転送の失敗の再試行にも落ちない)。
        for (var i = 0; i < 6; i++)
        {
            _time.Advance(TimeSpan.FromMinutes(2));
            await Scan(rig);
            await Transfer(rig);
        }

        Assert.Equal(2, _remote.Downloads);
        Assert.Equal(1, rig.Tracker.GetCounts().AutoRefetchStarted);
        Assert.Equal(0, rig.Tracker.GetCounts().NeedsAttention);
        Assert.Equal("a.img", Assert.Single(rig.Tracker.GetChangedAfterCompletion()).Name);
        Assert.Equal(old, File.ReadAllBytes(_dir.File("a.img")));

        // pending を作れるように直してから [取り直す]: 1 回だけ試す。
        File.Delete(blocker);
        Assert.Equal(1, rig.Tracker.RequestRefetch(["a.img"]));
        Assert.Null(_store.HeldNote("a.img"));
        await RefetchUntilQueued(rig);
        await Transfer(rig);
        Assert.Equal(3, _remote.Downloads);
        Assert.Equal(renewed, File.ReadAllBytes(_dir.File("a.img")));
        Assert.Contains(In("replaced"), path => File.ReadAllBytes(path).AsSpan().SequenceEqual(old));
    }

    [Fact]
    public async Task 入れ替えの直前に保存された版を退避した名前は_サーバー側でまた変わっても_自動では取り直さず_取り直すで1回試せる()
    {
        var rig = await StartAsync();
        await Scan(rig);
        var old = FakeRemote.ContentFor("old", 1000);
        var renewed = FakeRemote.ContentFor("new", 1500);
        var saved = FakeRemote.ContentFor("saved by the analysis", 1000);
        _remote.Put("a.img", old, T0);
        await Fetch(rig);
        _remote.Put("a.img", renewed, T0.AddSeconds(5));
        await RefetchUntilQueued(rig);

        // 古い版を確かめ、途中の跡を書いた直後に、解析ソフトが完成名へ別の版を保存した (別名に書いて置き換える形)。
        _store!.ReplaceStageHook = stage =>
        {
            if (stage == "journaled")
            {
                var saving = _dir.File("a.img") + ".saving";
                File.WriteAllBytes(saving, saved);
                File.Replace(saving, _dir.File("a.img"), null);
            }
        };
        await Transfer(rig);
        _store.ReplaceStageHook = null;

        Assert.Equal(2, _remote.Downloads);
        Assert.Equal(renewed, File.ReadAllBytes(_dir.File("a.img")));
        Assert.Contains(In("replaced"), path => File.ReadAllBytes(path).AsSpan().SequenceEqual(saved));
        var note = _store.HeldNote("a.img");
        Assert.NotNull(note);
        Assert.Contains("入れ替えの直前に保存された版を退避しました。", note);

        // サーバー側がまた変わった。確認待ちのうちは、自動では取り直さない。
        var third = FakeRemote.ContentFor("third", 1700);
        _remote.Put("a.img", third, T0.AddSeconds(20));
        for (var i = 0; i < 6; i++)
        {
            _time.Advance(TimeSpan.FromMinutes(2));
            await Scan(rig);
            await Transfer(rig);
        }

        Assert.Equal(2, _remote.Downloads);
        Assert.Equal(1, rig.Tracker.GetCounts().AutoRefetchStarted);
        Assert.Equal(renewed, File.ReadAllBytes(_dir.File("a.img")));
        var item = Assert.Single(rig.Tracker.GetChangedAfterCompletion());
        Assert.Equal(note, item.Note);
        Assert.False(item.Withdrawn);

        // [取り直す] で、1 回だけ試す。
        Assert.Equal(1, rig.Tracker.RequestRefetch(["a.img"]));
        Assert.Null(_store.HeldNote("a.img"));
        await RefetchUntilQueued(rig);
        await Transfer(rig);
        Assert.Equal(3, _remote.Downloads);
        Assert.Equal(third, File.ReadAllBytes(_dir.File("a.img")));
    }

    [Theory]
    [InlineData("journal")] // 入れ替えの途中の跡 (記録) を、ほかのプログラムが共有なしで開いている
    [InlineData("candidate")] // 手を引いたときの新しい版 (pending) を、ほかのプログラムが共有なしで開いている
    public async Task 確認待ちを片付けられないときは_取り直すを押しても取り直さず_理由を知らせ_閉じた後なら1回試せる(string locked)
    {
        Rig rig;
        byte[] renewed;
        string path;
        if (locked == "journal")
        {
            renewed = await CrashedAfterPlacedAsync();
            rig = await StartAsync();
            await Scan(rig);
            path = Assert.Single(Directory.GetFiles(StateDirectory, "replace-*.journal"));
        }
        else
        {
            (rig, _, renewed) = await WithdrawnAsync();
            path = Assert.Single(In("pending"));
        }

        var downloads = _remote.Downloads;
        var note = _store!.HeldNote("a.img");
        Assert.NotNull(note);

        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.Equal(0, rig.Tracker.RequestRefetch(["a.img"]));
            for (var i = 0; i < 3; i++)
            {
                _time.Advance(TimeSpan.FromMinutes(1));
                await Scan(rig);
                await Transfer(rig);
            }
        }

        // 転送は始まらない。確認待ちも、記録も、そのまま。片付けられなかったことを知らせる。
        Assert.Equal(downloads, _remote.Downloads);
        Assert.Equal(note, _store.HeldNote("a.img"));
        Assert.True(File.Exists(path));
        Assert.True(_log.Contains("要確認: a.img — 確認待ちを片付けられないので"));
        Assert.Equal("a.img", Assert.Single(rig.Tracker.GetChangedAfterCompletion()).Name);

        // 閉じた後なら、[取り直す] で 1 回だけ試す。
        Assert.Equal(1, rig.Tracker.RequestRefetch(["a.img"]));
        Assert.Null(_store.HeldNote("a.img"));
        Assert.False(File.Exists(path));
        await RefetchUntilQueued(rig);
        await Transfer(rig);
        Assert.Equal(downloads + 1, _remote.Downloads);
        Assert.Equal(renewed, File.ReadAllBytes(_dir.File("a.img")));
        if (locked == "journal")
        {
            // 完成名は既に新しい版だった (動かさずに記録だけした)。退避先が「無くなっていました」とは書かない。
            Assert.Contains(_log.Entries, e => e.Message == "取り直しました: a.img");
            Assert.False(_log.Contains("無くなっていました"));
        }
    }

    [Fact]
    public async Task 取り直しを受け付けない名前の確認待ちは_取り直すを押しても片付けない()
    {
        // 手を引いた後、サーバー側の画像が消えてから起動し直すと、その名前は追跡に入らない (確認待ちは保存先の側だけにある)。
        // [取り直す] を受け付けないので、確認待ちも pending の新しい版も、そのまま残す (受け付けるかを確かめる前に片付けると、確認待ちが黙って外れる)。
        var (rig, _, renewed) = await WithdrawnAsync();
        var candidate = Assert.Single(In("pending"));
        _remote.Remove("a.img");
        await rig.Session.DisposeAsync();
        var restarted = await StartAsync();
        await Scan(restarted);
        var note = _store!.HeldNote("a.img");
        Assert.NotNull(note);
        Assert.DoesNotContain(restarted.Tracker.GetChangedAfterCompletion(), c => c.Name == "a.img");

        Assert.Equal(0, restarted.Tracker.RequestRefetch(["a.img"]));
        Assert.Equal(note, _store.HeldNote("a.img"));
        Assert.Equal(renewed, File.ReadAllBytes(candidate));
        Assert.DoesNotContain(In("replaced"), path => path.EndsWith(".released", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("journal")] // 入れ替えの途中の跡が残っている (完成名は新しい版、履歴は古い版)
    [InlineData("R")] // 履歴の R と pending の候補 (完成名は、解析ソフトが書き換えた古い版)
    public async Task 指定した日時より前の名前でも_確認待ちなら追跡に入れ_取得後に変わったに出し_取り直すが効く(string held)
    {
        if (held == "journal")
        {
            await CrashedAfterPlacedAsync();
        }
        else
        {
            var rig = await StartAsync();
            await Scan(rig);
            _remote.Put("a.img", FakeRemote.ContentFor("old", 1000), T0);
            await Fetch(rig);

            // 解析ソフトが、手元の a.img を同じ大きさで書き換えた。サーバー側も変わり、取り直したが、内容が履歴と違うので手を引いた。
            File.WriteAllBytes(_dir.File("a.img"), FakeRemote.ContentFor("edited", 1000));
            _remote.Put("a.img", FakeRemote.ContentFor("new", 1500), T0.AddSeconds(5));
            await RefetchUntilQueued(rig);
            await Transfer(rig);
            Assert.Single(In("pending"));
            await rig.Session.DisposeAsync();
        }

        // 「指定した日時以降だけ取得」を、サーバー側の更新日時より後にして、監視を始め直す。
        var restarted = await StartAsync(since: T0.AddHours(1));
        Assert.False(_store!.TryGetCompleted("a.img", out _)); // 取得済みの記録には当たらない (確認待ちだけが、追跡に入れる理由)
        Assert.NotNull(_store.HeldNote("a.img"));
        await Scan(restarted);

        Assert.True(restarted.Tracker.IsTracked("a.img"));
        Assert.False(restarted.Tracker.IsOlderThanSince("a.img"));
        Assert.Equal(0, restarted.Tracker.GetCounts().OlderThanSince);
        var item = Assert.Single(restarted.Tracker.GetChangedAfterCompletion());
        Assert.Equal("a.img", item.Name);
        Assert.Equal(_store.HeldNote("a.img"), item.Note);

        // [取り直す] が効く (取り直しの経路に入り、指定の日時より前でも、追跡から外れない)。
        Assert.Equal(1, restarted.Tracker.RequestRefetch(["a.img"]));
        await RefetchUntilQueued(restarted);
    }

    [Theory]
    [InlineData(1500)] // 大きさが変わった (起動のときに、すぐ要確認になる)
    [InlineData(1000)] // 大きさは同じで、内容と日時が変わった (安定待ちに入る。codex2 r11 A4: そこで追跡から外さない)
    public async Task 指定した日時より前の名前でも_取得後に変わったと記録してあれば_起動のときに手元を照合できなくても_追跡に入れて要確認に残し_変化の記録も残す(int newSize)
    {
        // a.img を取得した後で、サーバー側が変わった (履歴に未解決の C)。取り直す前に、監視を止めた。確認待ち (R・途中の跡) は無い。
        var rig = await StartAsync();
        await Scan(rig);
        var old = FakeRemote.ContentFor("old", 1000);
        _remote.Put("a.img", old, T0);
        await Fetch(rig);
        _remote.Put("a.img", FakeRemote.ContentFor("new", newSize), T0.AddSeconds(5));
        await Scan(rig);
        Assert.Equal(1, _store!.UnresolvedChangeCount);
        await rig.Session.DisposeAsync();
        _store.Dispose();
        _store = null;
        Assert.Empty(Directory.GetFiles(StateDirectory, "replace-*.journal"));
        Assert.Empty(In("pending"));

        // 手元の a.img の更新日時が、取得の記録とずれた。起動のときは、ほかのプログラムが共有なしで開いていた (内容を照合できない)。
        // 「指定した日時以降だけ取得」は、サーバー側の更新日時より後にして、監視を始め直す。
        File.SetLastWriteTimeUtc(_dir.File("a.img"), T0.AddMinutes(10));
        Rig restarted;
        using (new FileStream(_dir.File("a.img"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            restarted = await StartAsync(since: T0.AddHours(1));
        }

        Assert.False(_store!.TryGetCompleted("a.img", out _)); // 取得済みの記録には当たらない (照合できなかった)
        Assert.Null(_store.HeldNote("a.img")); // 確認待ちでもない
        Assert.True(_store.TryGetUnresolvedChange("a.img", out _)); // 変わったという記録だけが、追跡に入れる理由
        Assert.Contains(_store.RecoveryNotes, line => line.Contains("起動のときに内容を確かめられませんでした", StringComparison.Ordinal));

        // 指定した日時より前でも、追跡に入れる。開放された後の走査でも、要確認から消えない。手元の版は上書きしない。変化の記録も残る。
        for (var i = 0; i < 4; i++)
        {
            await Scan(restarted);
            await Transfer(restarted);
            Assert.True(restarted.Tracker.IsTracked("a.img"));
            Assert.False(restarted.Tracker.IsOlderThanSince("a.img"));
            var counts = restarted.Tracker.GetCounts();
            Assert.Equal((0, 1), (counts.OlderThanSince, counts.NeedsAttention));
            Assert.Equal("a.img", Assert.Single(restarted.Tracker.GetAttentionList()).Name);
            _time.Advance(TimeSpan.FromMinutes(2));
        }

        Assert.Equal(1, _remote.Downloads);
        Assert.Equal(old, File.ReadAllBytes(_dir.File("a.img")));
        Assert.True(_store.TryGetUnresolvedChange("a.img", out _));
    }
}
