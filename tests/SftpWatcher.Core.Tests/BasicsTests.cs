using SftpWatcher.Core;
using SftpWatcher.Core.Sftp;

namespace SftpWatcher.Core.Tests;

public class HostKeyVerifierTests
{
    private static readonly HostKeyInfo Key = new("h", 22, "ssh-ed25519", 256, "I0pTEKloqfoO3wkEDCR6UUKQbpMnsonUlxl5b0mFBRU", "aa:bb:cc:dd:ee:ff:00:11:22:33:44:55:66:77:88:99");

    [Theory]
    [InlineData("SHA256:I0pTEKloqfoO3wkEDCR6UUKQbpMnsonUlxl5b0mFBRU")]
    [InlineData("I0pTEKloqfoO3wkEDCR6UUKQbpMnsonUlxl5b0mFBRU")]
    [InlineData("  sha256:I0pTEKloqfoO3wkEDCR6UUKQbpMnsonUlxl5b0mFBRU=  ")]
    [InlineData("AA:BB:CC:DD:EE:FF:00:11:22:33:44:55:66:77:88:99")]
    [InlineData("MD5:aa:bb:cc:dd:ee:ff:00:11:22:33:44:55:66:77:88:99")]
    public void 登録済みと一致すれば信頼する(string trusted)
    {
        Assert.Equal(HostKeyVerifier.Verdict.Trusted, HostKeyVerifier.Verify([trusted], Key));
    }

    [Fact]
    public void 登録が無ければ未登録で_無条件には信頼しない()
    {
        Assert.Equal(HostKeyVerifier.Verdict.Unknown, HostKeyVerifier.Verify([], Key));
        Assert.Equal(HostKeyVerifier.Verdict.Unknown, HostKeyVerifier.Verify(["", "  "], Key));
    }

    [Theory]
    [InlineData("SHA256:AAAAEKloqfoO3wkEDCR6UUKQbpMnsonUlxl5b0mFBRU")]
    [InlineData("SHA256:i0ptekloqfoo3wkedcr6uukqbpmnsonulxl5b0mfbru")] // Base64 は大文字小文字を区別する
    [InlineData("00:bb:cc:dd:ee:ff:00:11:22:33:44:55:66:77:88:99")]
    public void 登録があって一致しなければ不一致(string trusted)
    {
        Assert.Equal(HostKeyVerifier.Verdict.Mismatch, HostKeyVerifier.Verify([trusted], Key));
    }
}

public class FileNameFilterTests
{
    [Theory]
    [InlineData("*.img", "data_000123.img", true)]
    [InlineData("*.img", "DATA.IMG", true)]
    [InlineData("*.img", "data.img.part", false)]
    [InlineData("*.img", "data.imgx", false)]
    [InlineData("*.img;*.tif", "a.tif", true)]
    [InlineData("run_????.img", "run_0001.img", true)]
    [InlineData("run_????.img", "run_00001.img", false)]
    [InlineData("", "anything", true)]
    [InlineData("a+b(1).img", "a+b(1).img", true)]
    public void ワイルドカードで選ぶ(string pattern, string name, bool expected)
    {
        Assert.Equal(expected, new FileNameFilter(pattern).IsMatch(name));
    }

    // ---- 取得しないファイルの名前 (2026-12-04 作者の依頼。ワイルドカード、欄は 1 つ) ----

    private static readonly WatchOptions Options = new()
    {
        Connection = new ConnectionSettings { Host = "fake", UserName = "u", Password = "p" },
        RemoteDirectory = "/data",
        LocalDirectory = "dest",
    };

    [Theory]
    [InlineData("*", "*.tmp", "a.tmp", false)]
    [InlineData("*", "*.tmp", "a.img", true)]
    [InlineData("*", "*.TMP", "a.tmp", false)]          // 大文字小文字は区別しない
    [InlineData("*", " *.tmp ; *.bak ", "a.bak", false)] // 前後の空白は無視し、; で複数
    [InlineData("*", "*.tmp;;", "a.img", true)]
    [InlineData("*.img", "*_dark.img", "x_dark.img", false)] // 取得の条件に合っても、外す方が勝つ
    [InlineData("*.img", "*_dark.img", "x_000001.img", true)]
    [InlineData("*.img", "*.tmp", "a.tmp", false)]
    [InlineData("*", "run_????.img", "run_0001.img", false)]
    [InlineData("*", "run_????.img", "run_00001.img", true)]
    [InlineData("*", "*.tmp", "sub.tmp/a.img", true)]  // フォルダの名前では外さない
    [InlineData("*", "*.tmp", "sub/a.tmp", false)]     // サブフォルダの中のファイルも外す
    [InlineData("*", "", "a.tmp", true)]
    [InlineData("*", null, "a.tmp", true)]
    [InlineData("*", ";", "a.tmp", true)]
    public void 取得しないファイルの名前に合うものは_取得の条件に合っても選ばない(string pattern, string? exclude, string name, bool expected) =>
        Assert.Equal(expected, new FileNameFilter(pattern, exclude).IsMatch(name));

    [Fact]
    public void 外すものがあれば_言い方に添え_すべてを取るとはみなさない()
    {
        var all = new FileNameFilter("*");
        Assert.True(all.MatchesAll);
        Assert.True(all.TakesEverything);
        Assert.False(all.Excludes);
        Assert.Equal("すべてのファイル", all.Description);

        var skip = new FileNameFilter("*", " *.tmp ;*.bak");
        Assert.True(skip.MatchesAll); // 付属のファイルも取る、という意味は変わらない
        Assert.False(skip.TakesEverything);
        Assert.True(skip.Excludes);
        Assert.Equal("*.tmp;*.bak", skip.ExcludePattern);
        Assert.Equal("すべてのファイル (*.tmp;*.bak を除く)", skip.Description);

        Assert.Equal("*.img (*_dark.img を除く)", FileNameFilter.Describe("*.img", "*_dark.img"));
        Assert.Equal("*.img", FileNameFilter.Describe("*.img", " ; "));
        Assert.Equal("*.img (*.tmp を除く)", FileNameFilter.Describe(Options with { FilePattern = "*.img", ExcludePattern = "*.tmp" }));
        Assert.Equal("*.tmp", FileNameFilter.For(Options with { ExcludePattern = "*.tmp" }).ExcludePattern);
    }
}

public class LocalFileStoreTests
{
    private static readonly DateTime Mtime = new(2026, 11, 25, 1, 2, 3, DateTimeKind.Utc);

    private static string WriteTemp(LocalFileStore store, byte[] content)
    {
        using var stream = store.CreateTemp(content.Length, out var path);
        stream.Write(content);
        return path;
    }
    [Theory]
    [InlineData("data_000123.img")]
    [InlineData("日本語.img")]
    [InlineData("a b.img")]
    [InlineData("sub/data.img")] // サブフォルダの中のファイル (取得元からの相対パス。2026-12-03 からフォルダ構造ごと写す)
    public void 普通の名前は受け入れる(string name)
    {
        using var dir = new TempDirectory();
        using var store = new LocalFileStore(dir.Path, "id");
        Assert.Null(store.ValidateName(name));
    }

    [Theory]
    [InlineData("")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("../evil.img")]
    [InlineData("..\\evil.img")]
    [InlineData("sub/../../evil.img")]
    [InlineData("sub/C:evil.img")]
    [InlineData("sub/CON")]
    [InlineData("sub./evil.img")]
    [InlineData("C:evil.img")]
    [InlineData("a:stream.img")]
    [InlineData("CON")]
    [InlineData("con.img")]
    [InlineData("NUL.img")]
    [InlineData("COM1.img")]
    [InlineData("LPT9")]
    [InlineData("trailingdot.")]
    [InlineData("trailingspace ")]
    [InlineData("a<b.img")]
    [InlineData("a|b.img")]
    [InlineData("a?b.img")]
    [InlineData("a*b.img")]
    [InlineData("tab\tname.img")]
    [InlineData(".sftpwatcher")]
    [InlineData(".SftpWatcher")]
    public void 保存先の外を指す名前や_Windowsで別物になる名前は拒否する(string name)
    {
        using var dir = new TempDirectory();
        using var store = new LocalFileStore(dir.Path, "id");
        Assert.NotNull(store.ValidateName(name));
    }

    [Fact]
    public void 確定すると完成名ができ_履歴に残り_再起動後も取得済みと分かる()
    {
        using var dir = new TempDirectory();
        var mtime = new DateTime(2026, 11, 25, 1, 2, 3, DateTimeKind.Utc);

        using (var store = new LocalFileStore(dir.Path, "id"))
        {
            store.Initialize();
            var temp = WriteTemp(store, [1, 2, 3]);

            // 転送中のファイルは保存先フォルダには見えない (専用の作業フォルダの中にある)。
            Assert.False(File.Exists(dir.File("a.img")));
            Assert.Empty(Directory.GetFiles(dir.Path));
            Assert.Equal(ExistingLocalFile.None, store.Classify("a.img", 3, mtime));

            store.Commit(temp, "a.img", 3, mtime, new string('a', 64));

            Assert.True(File.Exists(dir.File("a.img")));
            Assert.False(File.Exists(temp));
            Assert.Equal(mtime, File.GetLastWriteTimeUtc(dir.File("a.img")));
            Assert.Equal(ExistingLocalFile.CompletedByHistory, store.Classify("a.img", 3, Mtime));
        }

        using (var store = new LocalFileStore(dir.Path, "id"))
        {
            store.Initialize();
            Assert.Equal(ExistingLocalFile.CompletedByHistory, store.Classify("a.img", 3, Mtime));
            Assert.True(store.TryGetCompleted("a.img", out var record));
            Assert.Equal(new HistoryRecord(3, mtime), record);
        }
    }

    [Fact]
    public void 既存の完成ファイルは上書きしない()
    {
        using var dir = new TempDirectory();
        File.WriteAllBytes(dir.File("a.img"), [9, 9, 9, 9]);
        using var store = new LocalFileStore(dir.Path, "id");
        store.Initialize();
        Assert.Throws<IOException>(() => store.Commit(WriteTemp(store, [1, 2, 3]), "a.img", 3, DateTime.UtcNow, null));
        Assert.Equal(new byte[] { 9, 9, 9, 9 }, File.ReadAllBytes(dir.File("a.img")));
    }

    [Fact]
    public void ローカルから消えたファイルは_履歴にあっても取得済みとみなさない()
    {
        using var dir = new TempDirectory();
        using (var store = new LocalFileStore(dir.Path, "id"))
        {
            store.Initialize();
            store.Commit(WriteTemp(store, [1, 2, 3]), "a.img", 3, DateTime.UtcNow, null);
        }

        File.Delete(dir.File("a.img"));

        using (var store = new LocalFileStore(dir.Path, "id"))
        {
            store.Initialize();
            Assert.Equal(ExistingLocalFile.None, store.Classify("a.img", 3, Mtime));
            Assert.Equal(1, store.HistoryEntriesWithoutLocalFile);
        }
    }

    [Fact]
    public void 履歴の無い既存ファイルは_大きさが同じなら照合の対象にし_大きさが違えば別のファイルとする()
    {
        using var dir = new TempDirectory();
        foreach (var name in new[] { "same.img", "othersize.img", "othertime.img", "Case.img" })
        {
            File.WriteAllBytes(dir.File(name), new byte[10]);
            File.SetLastWriteTimeUtc(dir.File(name), Mtime);
        }

        using var store = new LocalFileStore(dir.Path, "id");
        store.Initialize();

        // 大きさも更新日時も同じでも、それだけでは取得済みにしない (検出器の画像は、別の Run の同名のものでも同じ大きさ・日時になりうる)。
        // 全量を取得して、SHA-256 を見比べる対象にする。
        Assert.Equal(ExistingLocalFile.VerifyContents, store.Classify("same.img", 10, Mtime));
        Assert.Equal(ExistingLocalFile.Different, store.Classify("othersize.img", 11, Mtime));

        // 更新日時が違っていても (日時を保たない道具で取得した、など)、大きさが同じなら、照合の対象にする。
        Assert.Equal(ExistingLocalFile.VerifyContents, store.Classify("othertime.img", 10, Mtime.AddMinutes(5)));
        Assert.Equal(ExistingLocalFile.CaseCollision, store.Classify("case.img", 10, Mtime));
    }

    [Fact]
    public void 別のRunは_同じ保存先では始められない()
    {
        using var dir = new TempDirectory();
        using (var store = new LocalFileStore(dir.Path, "user@host:22:/data/run1"))
        {
            store.Initialize();
            store.Commit(WriteTemp(store, [1, 2, 3]), "a.img", 3, Mtime, null);
        }

        // 保存先は run1 のもの。run2 の履歴と混ざることは無い (そもそも、run2 はこの保存先を使えない)。
        using (var store = new LocalFileStore(dir.Path, "user@host:22:/data/run2"))
        {
            var rejected = Assert.Throws<DestinationOwnedByOtherException>(store.Initialize);
            Assert.Equal("user@host:22:/data/run1", rejected.OtherSource);
        }

        Assert.Single(Directory.GetFiles(Path.Combine(dir.Path, LocalFileStore.StateDirectoryName), "history-*.tsv"));
    }

    [Fact]
    public void 同じ保存先を二重に使えない()
    {
        using var dir = new TempDirectory();
        using var first = new LocalFileStore(dir.Path, "id");
        first.Initialize();
        using var second = new LocalFileStore(dir.Path, "id");
        Assert.Throws<DestinationInUseException>(second.Initialize);
    }

    [Fact]
    public void 大文字小文字だけが違うリモート名の衝突が分かる()
    {
        using var dir = new TempDirectory();
        using var store = new LocalFileStore(dir.Path, "id");
        store.Initialize();
        Assert.Null(store.ClaimLocalName("Data.img"));
        Assert.Null(store.ClaimLocalName("Data.img"));
        Assert.Equal("Data.img", store.ClaimLocalName("data.IMG"));
        Assert.Equal(ExistingLocalFile.None, store.Classify("Data.img", 5, Mtime));
    }

    [Fact]
    public void 途中で切れた履歴の行は読み飛ばす()
    {
        using var dir = new TempDirectory();
        string historyPath;
        using (var store = new LocalFileStore(dir.Path, "id"))
        {
            store.Initialize();
            historyPath = store.HistoryPath;
            foreach (var name in new[] { "a.img", "b.img" })
            {
                store.Commit(WriteTemp(store, [1, 2, 3]), name, 3, DateTime.UtcNow, null);
            }
        }

        File.AppendAllText(historyPath, "c.img\t3\t63900"); // 強制終了で途中まで書かれた行

        using (var store = new LocalFileStore(dir.Path, "id"))
        {
            store.Initialize();
            Assert.Equal(2, store.CompletedCount);
        }
    }
}
