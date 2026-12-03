using System.Security.Cryptography;
using SftpWatcher.Benchmark;

namespace SftpWatcher.Core.Tests;

/// <summary>
/// ベンチマーク (live / watch-local) の合否の判定: 完成フォルダ直下のファイルの内容を、生成器の記録と独立に照合する。
/// </summary>
public sealed class PublishedWatchTests : IDisposable
{
    private static readonly DateTime Finished = new(2026, 11, 26, 3, 0, 0, DateTimeKind.Utc);
    private static readonly byte[] Right = FakeRemote.ContentFor("right", 4000);
    private static readonly byte[] Partial = HalfWritten(Right);

    private readonly TempDirectory _dir = new();

    public void Dispose() => _dir.Dispose();

    private static byte[] HalfWritten(byte[] full)
    {
        var partial = new byte[full.Length];
        full.AsSpan(0, full.Length / 2).CopyTo(partial);
        return partial;
    }

    private static GeneratedFile Generated(string name, byte[] content) =>
        new(name, content.Length, Convert.ToHexStringLower(SHA256.HashData(content)), Finished, "normal");

    private string Pending => Path.Combine(_dir.Path, LocalFileStore.StateDirectoryName, "pending");

    /// <summary>完成名にファイルを置く (置き換えたことが分かるよう、更新日時を変える)。</summary>
    private void Publish(string name, byte[] content, int mtimeSeconds)
    {
        File.WriteAllBytes(_dir.File(name), content);
        File.SetLastWriteTimeUtc(_dir.File(name), Finished.AddSeconds(mtimeSeconds));
    }

    [Fact]
    public void 正しい内容が完成名に現れたら_その時刻を_最初に現れた時刻としても覚える()
    {
        GeneratedFile[] manifest = [Generated("a.img", Right)];
        var watch = new PublishedWatch(_dir.Path);
        watch.Observe(manifest, Finished.AddSeconds(1));
        Assert.False(watch.HasAppeared("a.img"));

        Publish("a.img", Right, 0);
        watch.Observe(manifest, Finished.AddSeconds(3));
        watch.Observe(manifest, Finished.AddSeconds(9));

        var summary = watch.Judge(manifest, Pending, Finished.AddSeconds(10));
        Assert.True(summary.AllPublishedCorrectly);
        Assert.Equal(3, Assert.Single(summary.FirstAppearanceDelays).Seconds);
        Assert.Equal(3, Assert.Single(summary.CorrectDelays).Seconds);
        Assert.Empty(summary.WrongPublished);
    }

    [Fact]
    public void 途中の版が先に完成名に出て_後から正しい版に置き換わったら_2つの時刻を分けて数える()
    {
        GeneratedFile[] manifest = [Generated("a.img", Right)];
        var watch = new PublishedWatch(_dir.Path);

        // 大きさは同じだが、後半がまだ書かれていない版が、先に完成名に出た。
        Publish("a.img", Partial, 0);
        watch.Observe(manifest, Finished.AddSeconds(2));
        watch.Observe(manifest, Finished.AddSeconds(30));

        // 取り直されて、正しい版に置き換わった。
        Publish("a.img", Right, 1);
        watch.Observe(manifest, Finished.AddSeconds(95));

        var summary = watch.Judge(manifest, Pending, Finished.AddSeconds(100));
        Assert.True(summary.AllPublishedCorrectly); // 最後は正しい

        // 「速かった時刻」と「正しかった内容」を、別々の版から取らない: 正しい内容が現れたのは 95 秒後。
        Assert.Equal(2, Assert.Single(summary.FirstAppearanceDelays).Seconds);
        Assert.Equal(95, Assert.Single(summary.CorrectDelays).Seconds);
        var wrong = Assert.Single(summary.WrongPublished);
        Assert.Equal(("a.img", 93.0), wrong); // 誤った版を公開していた時間
    }

    [Theory]
    [InlineData(true)] // 完成名には、途中の版が出たまま
    [InlineData(false)] // 完成名には、何も無い
    public void 正しい版がpendingにだけあるものは_未公開として数え_合格にしない(bool wrongVersionPublished)
    {
        GeneratedFile[] manifest = [Generated("a.img", Right), Generated("b.img", Right)];
        var watch = new PublishedWatch(_dir.Path);
        Publish("b.img", Right, 0);
        if (wrongVersionPublished)
        {
            Publish("a.img", Partial, 0);
        }

        watch.Observe(manifest, Finished.AddSeconds(2));

        // 正しい版は取得できているが、完成名へは置けていない (解析ソフトからは見えない)。
        Directory.CreateDirectory(Pending);
        File.WriteAllBytes(Path.Combine(Pending, "a.img.20261126-030100-000"), Right);
        watch.Observe(manifest, Finished.AddSeconds(60));

        var summary = watch.Judge(manifest, Pending, Finished.AddSeconds(100));
        Assert.False(summary.AllPublishedCorrectly);
        Assert.Equal(1, summary.Correct);
        Assert.Equal("a.img", Assert.Single(summary.UnpublishedNames));
        Assert.Equal("b.img", Assert.Single(summary.CorrectDelays).File.Name); // a.img は、正しい内容が完成名に現れていない
        if (wrongVersionPublished)
        {
            Assert.Equal("a.img", Assert.Single(summary.WrongNames));
            Assert.Empty(summary.MissingNames);
            Assert.Equal(("a.img", 98.0), Assert.Single(summary.WrongPublished)); // いまも誤った版を公開している
            Assert.Equal(2, summary.FirstAppearanceDelays.Count);
        }
        else
        {
            Assert.Equal("a.img", Assert.Single(summary.MissingNames));
            Assert.Empty(summary.WrongNames);
            Assert.Empty(summary.WrongPublished);
        }
    }

    [Fact]
    public void 大きさの違う版は_読まなくても誤った版と分かる_記録に無いファイルも数える()
    {
        GeneratedFile[] manifest = [Generated("a.img", Right)];
        var watch = new PublishedWatch(_dir.Path);
        Publish("a.img", Right[..1000], 0);
        Publish("stray.img", Right, 0);
        watch.Observe(manifest, Finished.AddSeconds(2));

        var summary = watch.Judge(manifest, null, Finished.AddSeconds(10));
        Assert.False(summary.AllPublishedCorrectly);
        Assert.Equal("a.img", Assert.Single(summary.WrongNames));
        Assert.Equal("stray.img", Assert.Single(summary.ExtraNames));
        Assert.Empty(summary.CorrectDelays);
    }

    [Fact]
    public void 置かれた時刻の手掛かりがあれば_見張りの刻みより正確な時刻を使う_内容は完成名を読んで決める()
    {
        GeneratedFile[] manifest = [Generated("a.img", Right), Generated("b.img", Right)];
        var watch = new PublishedWatch(_dir.Path);
        Publish("a.img", Right, 0);
        Publish("b.img", Partial, 0);

        // 取得したアプリが「4.25 秒後に置いた」と知らせてきた。見張りが実際に見たのは 5 秒後。
        watch.Hint("a.img", Finished.AddSeconds(4.25));
        watch.Hint("b.img", Finished.AddSeconds(4.5));
        watch.Observe(manifest, Finished.AddSeconds(5));

        var summary = watch.Judge(manifest, null, Finished.AddSeconds(10));
        Assert.Equal(4.25, Assert.Single(summary.CorrectDelays).Seconds);

        // 知らせがあっても、内容が違えば、正しい版が現れたことにはしない。
        Assert.Equal("b.img", Assert.Single(summary.WrongNames));
        Assert.Equal(("b.img", 5.5), Assert.Single(summary.WrongPublished));
    }

    /// <summary>アプリの差し替えと同じやり方 (別の場所に置いた新しい版と、OS の 1 回の操作で入れ替える) で、完成名を入れ替える。大きさも更新日時も変えない。</summary>
    private void ReplaceKeepingSizeAndTime(string name, byte[] content)
    {
        var final = _dir.File(name);
        var stamp = File.GetLastWriteTimeUtc(final);
        var work = Path.Combine(_dir.Path, LocalFileStore.StateDirectoryName, "tmp");
        Directory.CreateDirectory(work);
        var fresh = Path.Combine(work, Guid.NewGuid().ToString("N") + ".part");
        File.WriteAllBytes(fresh, content);
        File.SetLastWriteTimeUtc(fresh, stamp);
        File.Replace(fresh, final, Path.Combine(work, Guid.NewGuid().ToString("N") + ".old"), ignoreMetadataErrors: true);
        File.SetLastWriteTimeUtc(final, stamp);
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(final));
    }

    [Theory]
    [InlineData(false)] // 見張りだけで気付く
    [InlineData(true)] // アプリの通知を合図に読み直す (その時刻を使う)
    public void 大きさも更新日時も同じまま入れ替わった完成名を_正しい版が現れたと捉える(bool hinted)
    {
        // 中身だけが後から埋まる書き方: 途中の版と完成した版で、大きさも、サーバー側の更新日時 (= 手元に付ける日時) も同じ。
        GeneratedFile[] manifest = [Generated("a.img", Right)];
        var watch = new PublishedWatch(_dir.Path);
        Publish("a.img", Partial, 0);
        watch.Observe(manifest, Finished.AddSeconds(2));
        watch.Observe(manifest, Finished.AddSeconds(30));

        ReplaceKeepingSizeAndTime("a.img", Right);
        if (hinted)
        {
            watch.Hint("a.img", Finished.AddSeconds(94.5));
        }

        watch.Observe(manifest, Finished.AddSeconds(95));
        watch.Observe(manifest, Finished.AddSeconds(150));

        var summary = watch.Judge(manifest, Pending, Finished.AddSeconds(160));
        Assert.True(summary.AllPublishedCorrectly);
        var expected = hinted ? 94.5 : 95;
        Assert.Equal(expected, Assert.Single(summary.CorrectDelays).Seconds);
        Assert.Equal(("a.img", expected - 2), Assert.Single(summary.WrongPublished));
    }

    [Fact]
    public void 同じ場所で書き足されて正しくなった完成名も_間を置いて読み直して捉える()
    {
        // 更新日時を保ったまま、その場で書き換える道具もある。入れ替えの痕跡 (別のファイルになった) が無くても、
        // 誤った版のままのものは、数秒おきに読み直す。
        GeneratedFile[] manifest = [Generated("a.img", Right)];
        var watch = new PublishedWatch(_dir.Path);
        Publish("a.img", Partial, 0);
        watch.Observe(manifest, Finished.AddSeconds(2));

        Publish("a.img", Right, 0);
        watch.Observe(manifest, Finished.AddSeconds(3)); // まだ読み直さない (毎回は読まない)
        watch.Observe(manifest, Finished.AddSeconds(20));

        var summary = watch.Judge(manifest, null, Finished.AddSeconds(30));
        Assert.Equal(20, Assert.Single(summary.CorrectDelays).Seconds);
    }

    [Fact]
    public void 総合の行は_誤った版を一時公開したことを分けて示し_厳しい判定では不合格にする()
    {
        var clean = new PublishedSummary { Generated = 2, Correct = 2 };
        Assert.Equal(("判定: 合格", 0), PublishedVerdict.Decide([], clean, strictPublish: true));

        var corrected = new PublishedSummary { Generated = 2, Correct = 2 };
        corrected.WrongPublished.Add(("a.img", 93));
        Assert.Equal(("判定: 合格 (誤った版を一時公開 1 枚)", 0), PublishedVerdict.Decide([], corrected, strictPublish: false));
        var strict = PublishedVerdict.Decide([], corrected, strictPublish: true);
        Assert.Equal(2, strict.ExitCode);
        Assert.StartsWith("判定: 不合格 — 誤った版を一時公開 1 枚", strict.Text);

        // ほかの問題があれば、ふつうの不合格 (終了コード 1)。誤った版の公開も、理由に並べる。
        var failed = PublishedVerdict.Decide(["完成名に無い 1"], corrected, strictPublish: false);
        Assert.Equal(1, failed.ExitCode);
        Assert.Equal("判定: 不合格 — 完成名に無い 1; 誤った版を一時公開 1 枚", failed.Text);
    }

    [Fact]
    public void 予定の名前を先に渡しておけば_記録に載る前に完成名へ出た途中の版も_捉える()
    {
        // 生成器は、書き終えてから記録に行を足す。途中の版が完成名に出て、正しい版に差し替わり、その後で記録に載った。
        GeneratedFile[] none = [];
        GeneratedFile[] manifest = [Generated("a.img", Right)];
        var watch = new PublishedWatch(_dir.Path);
        watch.Expect(["a.img"]);
        var unaware = new PublishedWatch(_dir.Path); // 予定の名前を渡していない見張り

        Publish("a.img", Partial, 0);
        watch.Observe(none, Finished.AddSeconds(-8));
        unaware.Observe(none, Finished.AddSeconds(-8));
        ReplaceKeepingSizeAndTime("a.img", Right);
        watch.Observe(none, Finished.AddSeconds(-1));
        unaware.Observe(none, Finished.AddSeconds(-1));
        watch.Observe(manifest, Finished.AddSeconds(1));
        unaware.Observe(manifest, Finished.AddSeconds(1));

        var summary = watch.Judge(manifest, null, Finished.AddSeconds(10));
        Assert.True(summary.AllPublishedCorrectly);
        Assert.Equal(("a.img", 7.0), Assert.Single(summary.WrongPublished)); // 途中の版が 7 秒間、完成名に見えていた
        Assert.Equal(-8, Assert.Single(summary.FirstAppearanceDelays).Seconds);
        Assert.Equal(-1, Assert.Single(summary.CorrectDelays).Seconds);

        // 記録に載った名前だけを見張ると、同じ出来事が「誤った版の公開なし」に見える。
        Assert.Empty(unaware.Judge(manifest, null, Finished.AddSeconds(10)).WrongPublished);
    }

    [Fact]
    public void 正しい版の後で誤った版に変わり_また正しくなったものも_誤った版を公開したと数える()
    {
        GeneratedFile[] manifest = [Generated("a.img", Right)];
        var watch = new PublishedWatch(_dir.Path);
        Publish("a.img", Right, 0);
        watch.Observe(manifest, Finished.AddSeconds(2));
        Publish("a.img", Partial, 0);
        ReplaceKeepingSizeAndTime("a.img", Partial); // 大きさも日時も同じまま、別のファイルに入れ替わった
        watch.Observe(manifest, Finished.AddSeconds(10));
        ReplaceKeepingSizeAndTime("a.img", Right);
        watch.Observe(manifest, Finished.AddSeconds(25));

        var summary = watch.Judge(manifest, null, Finished.AddSeconds(30));
        Assert.True(summary.AllPublishedCorrectly);
        Assert.Equal(2, Assert.Single(summary.CorrectDelays).Seconds);
        Assert.Equal(("a.img", 15.0), Assert.Single(summary.WrongPublished));
    }

    [Fact]
    public void サーバー側で作り直した版は_途中の版の訂正と区別する_古い版は新しい版が届くまで正当()
    {
        // 完成した A を取得した後、利用者がサーバー側で、同じ名前を完成した B に作り直した (生成器の記録に、同じ名前の行が 2 つ)。
        var b = FakeRemote.ContentFor("re-exported", 4000);
        var versionA = Generated("a.img", Right);
        var versionB = Generated("a.img", b) with { FinishedUtc = Finished.AddSeconds(100) };
        var watch = new PublishedWatch(_dir.Path);

        Publish("a.img", Right, 0);
        watch.Observe([versionA], Finished.AddSeconds(5));
        watch.Observe([versionA, versionB], Finished.AddSeconds(110)); // B ができた後も、しばらくは A が見えている (更新待ち)
        Publish("a.img", b, 100);
        watch.Observe([versionA, versionB], Finished.AddSeconds(130));

        var summary = watch.Judge([versionA, versionB], null, Finished.AddSeconds(140));
        Assert.True(summary.AllPublishedCorrectly);
        Assert.Equal(1, summary.Generated); // 名前は 1 つ
        Assert.Empty(summary.WrongPublished); // A が見えていたことは、誤りではない
        Assert.Equal(5, Assert.Single(summary.CorrectDelays).Seconds);
        Assert.Equal(30, Assert.Single(summary.UpdateDelays).Seconds); // 更新が手元に届くまで
        Assert.Equal(0, summary.RepublishedOlder);
        Assert.Empty(PublishedVerdict.Problems(summary, expect: 1, finishedInTime: true));

        // B を見せた後で、古い A に戻したら、それは不合格。
        Publish("a.img", Right, 0);
        watch.Observe([versionA, versionB], Finished.AddSeconds(150));
        var regressed = watch.Judge([versionA, versionB], null, Finished.AddSeconds(160));
        Assert.Equal(1, regressed.RepublishedOlder);
        Assert.Equal("a.img", Assert.Single(regressed.WrongNames));
        Assert.Contains(PublishedVerdict.Problems(regressed, expect: 1, finishedInTime: true), problem => problem.Contains("古い版に戻した 1 回"));
    }

    [Fact]
    public void 件数は_期待とちょうど同じでなければ不合格_多くても成功にしない()
    {
        var exact = new PublishedSummary { Generated = 6, Correct = 6 };
        Assert.Empty(PublishedVerdict.Problems(exact, expect: 6, finishedInTime: true));

        var extra = new PublishedSummary { Generated = 7, Correct = 7 };
        Assert.Equal("生成器の記録の名前が 7 件 (期待 6 件)", Assert.Single(PublishedVerdict.Problems(extra, expect: 6, finishedInTime: true)));

        var late = new PublishedSummary { Generated = 6, Correct = 6 };
        Assert.Single(PublishedVerdict.Problems(late, expect: 6, finishedInTime: false));
    }

    [Fact]
    public void 余分な画像は不合格_製品が作るファイルと_対象外のファイルは余分に数えない()
    {
        GeneratedFile[] manifest = [Generated("a.img", Right)];
        var watch = new PublishedWatch(_dir.Path);
        Publish("a.img", Right, 0);
        Publish("stray.img", Right, 0); // 対象のパターンに合う、記録に無い画像
        File.WriteAllText(_dir.File("corrections.txt"), "x"); // 取得したアプリが置く、人が見る一覧 (仮の名前)
        File.WriteAllText(_dir.File("notes.txt"), "x"); // 利用者のメモ
        watch.Observe(manifest, Finished.AddSeconds(2));

        var summary = watch.Judge(manifest, null, Finished.AddSeconds(10), name => name.EndsWith(".img", StringComparison.Ordinal), ["corrections.txt"]);
        Assert.Equal("stray.img", Assert.Single(summary.ExtraNames));
        Assert.Equal("notes.txt", Assert.Single(summary.OtherFiles));
        Assert.False(summary.AllPublishedCorrectly);
    }

    [Fact]
    public void 完成名を読めなかった区間は_観測できずと残す_誤り0とは言わない()
    {
        GeneratedFile[] manifest = [Generated("a.img", Right)];
        var watch = new PublishedWatch(_dir.Path);
        Publish("a.img", Right, 0);
        using (new FileStream(_dir.File("a.img"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            watch.Observe(manifest, Finished.AddSeconds(2)); // ほかのプログラムが排他で開いていて、読めない
        }

        watch.Observe(manifest, Finished.AddSeconds(4));
        var summary = watch.Judge(manifest, null, Finished.AddSeconds(10));
        Assert.True(summary.AllPublishedCorrectly);
        Assert.Equal("a.img", Assert.Single(summary.UnobservedNames));
        Assert.Equal(2, Assert.Single(summary.FirstAppearanceDelays).Seconds);
        Assert.Equal(("判定: 合格 (観測できなかった区間あり 1 枚)", 0), PublishedVerdict.Decide([], summary, strictPublish: false));
        Assert.Equal(2, PublishedVerdict.Decide([], summary, strictPublish: true).ExitCode);
    }

    [Fact]
    public async Task 全部の名前が現れた後に記録へ足された版も読んで_最後の版で判定する()
    {
        // 実サーバーで起きた順序: 6 枚とも版 1 が完成名に現れた (「全件そろった」) 後、見張りを続けている間に、
        // 生成器が同じ名前を版 2 に作り直し、記録に行を足した。アプリは版 2 に差し替えた。
        var b = FakeRemote.ContentFor("re-exported", 4000);
        var versionA = Generated("a.img", Right);
        var versionB = Generated("a.img", b) with { FinishedUtc = Finished.AddSeconds(45) };
        var watch = new PublishedWatch(_dir.Path);
        watch.Expect(["a.img"]);
        Publish("a.img", Right, 0);
        watch.Observe([versionA], Finished.AddSeconds(5));
        IReadOnlyList<GeneratedFile> atCompletion = [versionA]; // 「全件そろった」時点の記録

        // 見張りを続ける (--settle)。その間に、生成器の記録が増え、完成名も差し替わる。
        var clock = Finished.AddSeconds(5);
        var reads = 0;
        var final = await PublishedSettle.WatchAsync(
            () => Task.FromResult<IReadOnlyList<GeneratedFile>>(++reads < 3 ? [versionA] : [versionA, versionB]),
            manifest => watch.Observe(manifest, clock),
            TimeSpan.FromSeconds(100),
            TimeSpan.FromSeconds(20),
            step =>
            {
                clock += step;
                if (clock == Finished.AddSeconds(85))
                {
                    Publish("a.img", b, 45); // アプリが、版 2 に差し替えた
                }

                return Task.CompletedTask;
            });

        // 最後に読んだ記録 (版 2 の行を含む) で判定する。版 2 が正しい版。版 1 が見えていたことは、誤りではない。
        Assert.Equal(2, final.Count);
        var summary = watch.Judge(final, null, clock);
        Assert.True(summary.AllPublishedCorrectly);
        Assert.Empty(summary.WrongPublished);
        Assert.Equal(5, Assert.Single(summary.CorrectDelays).Seconds);
        Assert.Equal(40, Assert.Single(summary.UpdateDelays).Seconds); // 版 2 を書き終えてから、手元に届くまで
        Assert.Equal(("判定: 合格", 0), PublishedVerdict.Decide(PublishedVerdict.Problems(summary, 1, true), summary, strictPublish: true));

        // 「全件そろった」時点の記録のまま判定すると、正しく差し替わった版 2 を、誤った版と数えてしまう (直す前の動作)。
        var stale = watch.Judge(atCompletion, null, clock);
        Assert.False(stale.AllPublishedCorrectly);
        Assert.Single(stale.WrongPublished);
    }
}
