using System.Security.Cryptography;
using System.Text.Json;
using SftpWatcher.Core;

namespace SftpWatcher.Core.Tests;

/// <summary>
/// 保存先の持ち主: 1 つの保存先は、1 つの取得元 (接続先とリモートのフォルダ) の画像だけを置く。
/// 開始の順序は「排他 → 持ち主の確認 → その持ち主の復旧 → 掃除」で、持ち主でなければ、何も動かさずに開始を止める。
/// </summary>
public sealed class DestinationOwnerTests : IDisposable
{
    private const string RunA = "user@host:22:/data/runA";
    private const string RunB = "user@host:22:/data/runB";
    private static readonly DateTime OldTime = new(2026, 11, 26, 1, 0, 0, DateTimeKind.Utc);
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

    private string OwnerPath => Path.Combine(StateDirectory, LocalFileStore.OwnerFileName);

    private LocalFileStore Create(string source)
    {
        _store?.Dispose();
        return _store = new LocalFileStore(_dir.Path, source);
    }

    private LocalFileStore Open(string source)
    {
        var store = Create(source);
        store.Initialize();
        return store;
    }

    private static string WriteTemp(LocalFileStore store, byte[] content)
    {
        using var temp = store.CreateTemp(content.Length, out var path);
        temp.Write(content);
        temp.Flush();
        return path;
    }

    /// <summary>作業用フォルダの中身 (排他のファイルを除く) の、名前と大きさ。何も動かしていないことを確かめるのに使う。</summary>
    private string[] Snapshot() =>
        [.. Directory.GetFiles(_dir.Path, "*", SearchOption.AllDirectories)
            .Where(path => Path.GetFileName(path) != "lock")
            .Select(path => $"{Path.GetRelativePath(_dir.Path, path)}:{new FileInfo(path).Length}")
            .Order(StringComparer.Ordinal)];

    [Fact]
    public void 新しい保存先では_今回の取得元を持ち主として記録する_秘密は入れない()
    {
        _store = new LocalFileStore(_dir.Path, RunA) { Source = new DestinationSource("user", "host", 22, "/data/runA") };
        _store.Initialize();

        using var document = JsonDocument.Parse(File.ReadAllText(OwnerPath));
        var root = document.RootElement;
        Assert.Equal(1, root.GetProperty("format").GetInt32());
        Assert.Equal(RunA, root.GetProperty("identity").GetString());
        Assert.Equal(_store.DestinationId, root.GetProperty("destinationId").GetString());
        Assert.Equal(32, _store.DestinationId!.Length);
        var source = root.GetProperty("source");
        Assert.Equal(("user", "host", 22, "/data/runA"),
            (source.GetProperty("user").GetString(), source.GetProperty("host").GetString(), source.GetProperty("port").GetInt32(), source.GetProperty("remotePath").GetString()));
        Assert.True(root.TryGetProperty("createdUtc", out _));
        Assert.Equal(["createdUtc", "destinationId", "format", "identity", "source"], root.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));

        // 同じ取得元なら、何度でも開ける。保存先の ID は変わらない。
        var id = _store.DestinationId;
        Assert.Equal(id, Open(RunA).DestinationId);
    }

    [Fact]
    public void 持ち主が別の取得元なら_何も動かさずに開始を止める_途中の跡にも手を出さない()
    {
        // 取得元 A が、取り直しの置き換えの途中 (置き換えた直後、履歴に書く前) で落ちた。途中の跡 (journal) が残っている。
        var a = Open(RunA);
        a.Commit(WriteTemp(a, OldContent), "a.img", OldContent.Length, OldTime, Sha(OldContent));
        a.ReplaceStageHook = stage =>
        {
            if (stage == "placed")
            {
                throw new SimulatedCrash();
            }
        };
        Assert.Throws<SimulatedCrash>(() => a.CommitRefetched(WriteTemp(a, NewContent), "a.img", NewContent.Length, OldTime.AddSeconds(5), Sha(NewContent)));
        a.Dispose();
        Assert.Single(Directory.GetFiles(StateDirectory, "replace-*.journal"));
        var before = Snapshot();

        // 次に、別の取得元 B が、同じ保存先で始めようとした。
        var b = Create(RunB);
        var rejected = Assert.Throws<DestinationOwnedByOtherException>(b.Initialize);
        Assert.Equal(RunA, rejected.OtherSource);
        Assert.Equal(b.Directory, rejected.DestinationDirectory);
        Assert.Contains(RunA, rejected.Message);

        // B は、何も動かしていない: A の途中の跡も、A の pending も、そのまま。自分の履歴も作っていない。
        Assert.Equal(before, Snapshot());
        Assert.Single(Directory.GetFiles(StateDirectory, "history-*.tsv"));

        // 排他も手放している。持ち主の A が起動すれば、A は跡を直さずに要確認に出す (何も動かさない)。
        var again = Open(RunA);
        Assert.Single(Directory.GetFiles(StateDirectory, "replace-*.journal"));
        Assert.Equal(NewContent, File.ReadAllBytes(_dir.File("a.img")));
        Assert.NotNull(again.HeldNote("a.img"));
    }

    [Fact]
    public void ほかの道具が置いた画像だけがある保存先は_今回の取得元のものとして使い始める()
    {
        // WinSCP で取得していた保存先 (作業用フォルダは無い)。
        File.WriteAllBytes(_dir.File("a.img"), OldContent);
        var store = Open(RunA);
        Assert.NotNull(store.DestinationId);
        Assert.True(File.Exists(OwnerPath));

        // 既存の画像は、取得済みとは決めない (全量の照合を待つ)。
        Assert.False(store.TryGetCompleted("a.img", out _));
        Assert.Equal(ExistingLocalFile.VerifyContents, store.Classify("a.img", OldContent.Length, OldTime));
    }

    [Fact]
    public void 持ち主の記録を作る前の版の保存先は_同じ取得元の履歴だけなら_移行として引き継ぐ()
    {
        var store = Open(RunA);
        store.Commit(WriteTemp(store, OldContent), "a.img", OldContent.Length, OldTime, Sha(OldContent));
        store.Dispose();
        File.Delete(OwnerPath); // 以前の版は、持ち主の記録を作らなかった

        var migrated = Open(RunA);
        Assert.True(File.Exists(OwnerPath));
        Assert.True(migrated.TryGetCompleted("a.img", out _));
    }

    [Theory]
    [InlineData("other-history")] // ほかの取得元の履歴が残っている
    [InlineData("orphan-journal")] // 履歴は無いのに、途中の置き換えの記録がある
    [InlineData("orphan-pending")] // 履歴は無いのに、差し替えを待つ版がある
    [InlineData("corrupt-owner")] // 持ち主の記録が壊れている
    [InlineData("newer-owner")] // 持ち主の記録が、新しい版のアプリの形式
    public void 由来を確かめられない保存先は_触れずに開始を止める(string situation)
    {
        var first = Open(RunA);
        first.Commit(WriteTemp(first, OldContent), "a.img", OldContent.Length, OldTime, Sha(OldContent));
        first.Dispose();
        var history = Assert.Single(Directory.GetFiles(StateDirectory, "history-*.tsv"));
        switch (situation)
        {
            case "other-history":
                File.Delete(OwnerPath);
                break;
            case "orphan-journal":
                File.Delete(OwnerPath);
                File.Delete(history);
                File.WriteAllText(Path.Combine(StateDirectory, "replace-0123456789abcdef0123456789abcdef.journal"), "replace v2\tx");
                break;
            case "orphan-pending":
                File.Delete(OwnerPath);
                File.Delete(history);
                Directory.CreateDirectory(Path.Combine(StateDirectory, "pending"));
                File.WriteAllBytes(Path.Combine(StateDirectory, "pending", "a.img.20261126-010000-000"), NewContent);
                break;
            case "corrupt-owner":
                File.WriteAllText(OwnerPath, "{ \"format\": 1, ");
                break;
            default:
                File.WriteAllText(OwnerPath, "{ \"format\": 99, \"destinationId\": \"x\", \"identity\": \"" + RunB + "\" }");
                break;
        }

        var before = Snapshot();
        var second = Create(RunB);
        var rejected = Assert.Throws<DestinationOriginUnknownException>(second.Initialize);
        Assert.False(string.IsNullOrEmpty(rejected.Reason));
        Assert.Equal(before, Snapshot());
    }

    // ---- 同じサーバーの、別の書き方 (SSH のトンネルの転送ポート、サーバーの別名・FQDN・IP アドレス) ----

    private const string KeyA = "SHA256:AAAAC3NzaC1lZDI1NTE5AAAAIAbcdefghijklmnopqrstuv";
    private const string KeyB = "SHA256:BBBBC3NzaC1lZDI1NTE5AAAAIAbcdefghijklmnopqrstuv";

    private static string[] Keys(string label) => label switch
    {
        "A" => [KeyA],
        "B" => [KeyB],
        "MD5" => ["aa:bb:cc:dd:ee:ff:00:11:22:33:44:55:66:77:88:99"],
        _ => [],
    };

    private LocalFileStore CreateAs(string host, int port, string[] keys, string user = "user", string path = "/data/runA")
    {
        _store?.Dispose();
        var source = new DestinationSource(user, host, port, path);
        return _store = new LocalFileStore(_dir.Path, source.Identity) { Source = source, HostKeyFingerprints = keys };
    }

    private LocalFileStore OpenAs(string host, int port, string[] keys, string user = "user", string path = "/data/runA")
    {
        var store = CreateAs(host, port, keys, user, path);
        store.Initialize();
        return store;
    }

    private static void Fetch(LocalFileStore store, string name) =>
        store.Commit(WriteTemp(store, OldContent), name, OldContent.Length, OldTime, Sha(OldContent));

    /// <summary>持ち主の記録の、文字列の配列の項目 (無ければ空)。</summary>
    private string[] OwnerList(string property)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(OwnerPath));
        return document.RootElement.TryGetProperty(property, out var list) ? [.. list.EnumerateArray().Select(e => e.GetString()!)] : [];
    }

    private (string? Host, int Port)[] OwnerAliases()
    {
        using var document = JsonDocument.Parse(File.ReadAllText(OwnerPath));
        return document.RootElement.TryGetProperty("aliases", out var list)
            ? [.. list.EnumerateArray().Select(e => (e.GetProperty("host").GetString(), e.GetProperty("port").GetInt32()))]
            : [];
    }

    [Theory]
    [InlineData("host", 50123)] // (1) ポートだけ違う (SSH のトンネルの転送ポート、ベンチの中継)
    [InlineData("192.0.2.10", 22)] // (2) ホストの書き方だけ違う (別名・FQDN・IP アドレス)
    [InlineData("localhost", 50123)] // 両方違う
    public void ホスト鍵の指紋が同じなら_ホストやポートの書き方が違っても_同じ取得元として続きから使う(string host, int port)
    {
        var first = OpenAs("host", 22, [KeyA]);
        Fetch(first, "a.img");
        var id = first.DestinationId;
        var history = first.HistoryPath;
        Assert.Null(first.OwnerNote);

        // 別の書き方で、同じサーバーの同じフォルダを指して始めた。
        var second = OpenAs(host, port, [KeyA]);
        Assert.Equal(id, second.DestinationId);
        Assert.Equal(history, second.HistoryPath); // 持ち主の履歴を、そのまま使う
        Assert.True(second.TryGetCompleted("a.img", out _)); // 取得済みを、取り直さない
        Assert.Equal(ExistingLocalFile.CompletedByHistory, second.Classify("a.img", OldContent.Length, OldTime));
        Assert.Contains(RunA, second.OwnerNote);
        Fetch(second, "b.img");
        Assert.Equal(new DestinationCheck(true, null), second.VerifySameDestination());
        Assert.Single(Directory.GetFiles(StateDirectory, "history-*.tsv"));

        // 持ち主の記録に、いまの書き方が残る (元の書き方は、そのまま)。
        using (var document = JsonDocument.Parse(File.ReadAllText(OwnerPath)))
        {
            Assert.Equal(RunA, document.RootElement.GetProperty("identity").GetString());
            Assert.Equal("host", document.RootElement.GetProperty("source").GetProperty("host").GetString());
        }

        Assert.Equal([KeyA], OwnerList("hostKeys"));
        Assert.Equal([(host, port)], OwnerAliases());

        // 同じ書き方で何度始めても、別名は増えない。
        OpenAs(host, port, [KeyA]);
        Assert.Equal([(host, port)], OwnerAliases());

        // 元の書き方で始めれば、どちらの書き方で取得したものも見える。
        var third = OpenAs("host", 22, [KeyA]);
        Assert.True(third.TryGetCompleted("a.img", out _));
        Assert.True(third.TryGetCompleted("b.img", out _));
        Assert.Null(third.OwnerNote);
    }

    [Theory]
    [InlineData("A", "other", 2222, "B", "user", "/data/runA")] // (3) ホストもポートも指紋も違う (ユーザーとパスは同じ)
    [InlineData("", "host", 2222, "", "user", "/data/runA")] // (4) 指紋が未登録どうしで、ポートが違う
    [InlineData("A", "host", 2222, "", "user", "/data/runA")] // 持ち主には指紋があるが、今回は未登録で、ポートが違う
    [InlineData("", "host", 2222, "A", "user", "/data/runA")] // 持ち主に指紋が無く、ポートが違う
    [InlineData("A", "host", 22, "A", "user", "/data/runB")] // (5) パスが違う (指紋は同じ)
    [InlineData("A", "host", 2222, "A", "someone", "/data/runA")] // ユーザーが違う (指紋は同じ)
    [InlineData("MD5", "host", 2222, "MD5", "user", "/data/runA")] // MD5 の指紋は、取得元の見分けには使わない
    public void 同じサーバーの同じフォルダと確かめられなければ_別の取得元として開始を止める(string ownerKey, string host, int port, string key, string user, string path)
    {
        Fetch(OpenAs("host", 22, Keys(ownerKey)), "a.img");
        _store!.Dispose();
        var before = Snapshot();

        var rejected = Assert.Throws<DestinationOwnedByOtherException>(CreateAs(host, port, Keys(key), user, path).Initialize);
        Assert.Equal(RunA, rejected.OtherSource);
        Assert.Equal(before, Snapshot()); // 何も動かしていない (持ち主の記録にも、書き足していない)

        Assert.True(OpenAs("host", 22, Keys(ownerKey)).TryGetCompleted("a.img", out _));
    }

    [Fact]
    public void ホストとポートが同じなら_ホスト鍵が替わっていても_同じ取得元のまま_見分けに使う指紋は新しい鍵に替える()
    {
        Fetch(OpenAs("host", 22, [KeyA]), "a.img");

        // サーバーの鍵が替わり、利用者が新しい鍵を登録し直した。鍵の問題は接続の側が扱う。持ち主の判定は、同じ取得元のまま。
        var second = OpenAs("host", 22, [KeyB]);
        Assert.True(second.TryGetCompleted("a.img", out _));
        Assert.Equal([KeyB], OwnerList("hostKeys"));
        Assert.Equal([KeyA], OwnerList("previousHostKeys"));
        Assert.Contains("ホスト鍵", second.OwnerNote);

        // 別の書き方からは、いまの鍵のサーバーだけを、同じ取得元と扱う (前の鍵のサーバーが別に残っていても、混ぜない)。
        Assert.Throws<DestinationOwnedByOtherException>(CreateAs("alias", 2222, [KeyA]).Initialize);
        Assert.True(OpenAs("alias", 2222, [KeyB]).TryGetCompleted("a.img", out _));
    }

    [Fact]
    public void 初めての接続で指紋が未登録でも_接続で確かめた鍵を記録し_次からは別の書き方でも同じ取得元と分かる()
    {
        var first = OpenAs("host", 22, []);
        Assert.Empty(OwnerList("hostKeys"));

        // 接続できた (利用者が、提示された鍵を承認した)。表記の違い (末尾の =) は吸収する。同じ鍵を何度渡しても、記録は 1 つ。
        first.RecordHostKey(KeyA + "=");
        first.RecordHostKey(KeyA);
        first.RecordHostKey(null);
        Fetch(first, "a.img");
        Assert.Equal([KeyA], OwnerList("hostKeys"));
        Assert.Equal(new DestinationCheck(true, null), first.VerifySameDestination());

        // 翌日、トンネルの転送ポートが違う。登録済みの指紋 (接頭辞の大文字小文字が違う書き方) で、同じ取得元と分かる。
        var second = OpenAs("localhost", 50123, ["sha256:" + KeyA[7..]]);
        Assert.True(second.TryGetCompleted("a.img", out _));
        Assert.Equal([KeyA], OwnerList("hostKeys"));
    }

    [Fact]
    public void 持ち主に指紋が無くても_同じホストとポートで始めたときに_登録済みの指紋を書き足す()
    {
        Fetch(OpenAs("host", 22, []), "a.img");
        OpenAs("host", 22, [KeyA, KeyB]); // サーバーが複数の種類の鍵を持ち、どちらも登録してある
        Assert.Equal([KeyA, KeyB], OwnerList("hostKeys"));
        Assert.Empty(OwnerList("previousHostKeys"));
        Assert.True(OpenAs("localhost", 50123, [KeyB]).TryGetCompleted("a.img", out _));
    }

    [Fact]
    public void 持ち主の記録が無い旧版の保存先は_履歴のホストやポートが今と違えば_指紋があっても_由来を確かめられない()
    {
        Fetch(OpenAs("host", 22, [KeyA]), "a.img");
        _store!.Dispose();
        File.Delete(OwnerPath); // 以前の版は、持ち主の記録を作らなかった (履歴のファイル名は、取得元の文字列から決まる)
        var before = Snapshot();

        // 指紋では確かめられない (履歴に、サーバーの鍵は残っていない)。
        Assert.Throws<DestinationOriginUnknownException>(CreateAs("host", 50123, [KeyA]).Initialize);
        Assert.Equal(before, Snapshot());

        // 同じ書き方なら、従来どおり移行として引き継ぐ。
        Assert.True(OpenAs("host", 22, [KeyA]).TryGetCompleted("a.img", out _));
    }

    [Fact]
    public void 準備の途中で失敗したら_排他を手放す_直せば_もう一度始められる()
    {
        Open(RunA).Dispose();
        _store = null;

        // 持ち主の確認の後の準備で失敗する (ここでは、一時ファイルのフォルダの場所に、同じ名前のファイルがある)。
        var temp = Path.Combine(StateDirectory, "tmp");
        Directory.Delete(temp, recursive: true);
        File.WriteAllText(temp, "x");
        var failed = new LocalFileStore(_dir.Path, RunA);
        Assert.ThrowsAny<IOException>(failed.Initialize);

        // 失敗した側を片付けていなくても (呼び出し側が後始末を忘れても)、排他は残っていない。直せば、すぐに始められる。
        File.Delete(temp);
        Assert.NotNull(Open(RunA).DestinationId);
        GC.KeepAlive(failed);
    }

    [Fact]
    public void 使用中の保存先は_使用中と伝える_それ以外の失敗は_使用中とは言い換えない()
    {
        Open(RunA);
        using (var second = new LocalFileStore(_dir.Path, RunA))
        {
            var busy = Assert.Throws<DestinationInUseException>(second.Initialize);
            Assert.Contains("使用中", busy.Message);
        }

        // 排他のファイルを開けない理由が、共有違反ではない場合 (ここでは、同じ名前のフォルダがある)。
        _store!.Dispose();
        _store = null;
        File.Delete(Path.Combine(StateDirectory, "lock"));
        Directory.CreateDirectory(Path.Combine(StateDirectory, "lock"));
        using var third = new LocalFileStore(_dir.Path, RunA);
        var failure = Assert.ThrowsAny<Exception>(third.Initialize);
        Assert.IsNotType<DestinationInUseException>(failure);
        Assert.DoesNotContain("使用中", failure.Message);
    }

    [Fact]
    public void 再開の前に_保存先が開始時と同じ媒体と持ち主のままかを確かめられる()
    {
        var store = Open(RunA);
        Assert.Equal(new DestinationCheck(true, null), store.VerifySameDestination());
        Assert.Empty(Directory.GetFiles(StateDirectory, "probe-*")); // 確かめるために書いたファイルは残さない

        // 同じ場所に、別の媒体の同じ名前のフォルダが現れた (保存先の ID が違う)。
        var original = File.ReadAllText(OwnerPath);
        File.WriteAllText(OwnerPath, original.Replace(store.DestinationId!, new string('0', 32)));
        var other = store.VerifySameDestination();
        Assert.False(other.Same);
        Assert.Contains("ID", other.Problem);

        // 持ち主が違う。
        File.WriteAllText(OwnerPath, original.Replace(RunA, RunB));
        Assert.Contains(RunB, store.VerifySameDestination().Problem);

        // 持ち主の記録が無い (作業用フォルダごと消えた、空の媒体)。
        File.Delete(OwnerPath);
        Assert.False(store.VerifySameDestination().Same);

        File.WriteAllText(OwnerPath, original);
        Assert.True(store.VerifySameDestination().Same);
    }
}
