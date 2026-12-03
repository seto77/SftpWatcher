using SftpWatcher.Benchmark;
using SftpWatcher.Core.Sftp;

namespace SftpWatcher.Core.Tests;

/// <summary>
/// 診断の判定の境界。閾値のちょうど上と下で結果が変わることを確かめる
/// (閾値を見直したときは、ここの数字も一緒に変えることになる)。
/// </summary>
public sealed class DiagnoseBoundaryTests
{
    // 往復の基準 5 ms、応答 10 回で 1000 件。残余 = (SumMs - 10 × 5) / 1000。
    private static ListingNumbers Listing(double wallMs, double sumMs, int responses = 10, int entries = 1000, double? batch = 100) =>
        new(responses, entries, wallMs, sumMs, batch);

    private static readonly DiagnosisEvidence Base = new(Listing(80, 80), Listing(80, 80), 1, 100, 0, 5, 5.1, null, false, false)
    {
        RoundTripSamples = 3,
        FileLstatSamples = 32,
        LinkStatSamples = 16,
    };

    private const int A = 0, B = 1, C = 2, D = 3, E = 4, F = 5;

    private static string Status(Diagnosis result, int candidate) => result.Findings[candidate].Status;

    [Theory]
    [InlineData(1050, 1.0, "有力")] // 残余がちょうど 1 ms/件
    [InlineData(1049, 0.999, "判定保留")]
    public void 残余が1件あたり1ms以上でサーバー側とみなす(double sumMs, double residual, string expected)
    {
        var slow = Listing(sumMs, sumMs);
        var result = DiagnoseAnalysis.Evaluate(Base with { Warm = slow, Pipeline = slow, FileLstatMs = 6 });
        Assert.Equal(residual, result.ResidualMs!.Value, 6);
        Assert.Equal(expected, Status(result, B));
        Assert.Equal(expected == "有力", result.Summary.Contains("サーバー側の一覧生成が遅い ("));
        Assert.Equal(expected != "有力", result.Summary.Contains("一覧の生成は遅くない"));
    }

    [Theory]
    [InlineData(1000, 1.25, "判定保留")] // 速度比がちょうど 1.25 = 先行発行で速くなった側
    [InlineData(1001, 1.2488, "有力")]
    public void 速度比が1点25未満なら先行発行で速くならないとみなす(double pipelineWallMs, double speedup, string expected)
    {
        var warm = Listing(1250, 3050);
        var result = DiagnoseAnalysis.Evaluate(Base with { Warm = warm, Pipeline = warm with { WallMs = pipelineWallMs }, FileLstatMs = 8 });
        Assert.Equal(speedup, result.Speedup!.Value, 4);
        Assert.Equal(expected, Status(result, B));
    }

    [Theory]
    [InlineData(5.75, "判定保留", "有力")] // 余分 0.75 < 残余 2.5 × 0.4 → 属性取得では説明できない (F)
    [InlineData(6.0, "有力", "判定保留")] // 余分 1.0 = 残余 × 0.4 → B
    [InlineData(11.25, "有力", "判定保留")] // 余分 6.25 = 残余 × 2.5 → B
    [InlineData(11.5, "判定保留", "判定保留")] // 余分が残余の 2.5 倍を超える → どちらとも言わない
    public void LSTATの余分な時間が残余の0点4倍から2点5倍ならBそれ未満ならF(double fileLstatMs, string b, string f)
    {
        var slow = Listing(2550, 2550); // 残余 2.5 ms/件
        var result = DiagnoseAnalysis.Evaluate(Base with { Warm = slow, Pipeline = slow, FileLstatMs = fileLstatMs });
        Assert.Equal(2.5, result.ResidualMs);
        Assert.Equal(b, Status(result, B));
        Assert.Equal(f, Status(result, F));
        Assert.Contains("サーバー側の一覧生成が遅い (", result.Summary);
        Assert.Equal(b == "有力" || f == "有力", result.Summary.Contains("内訳は B・F"));
    }

    [Fact]
    public void 一覧が速ければFにしない()
    {
        // LSTAT の余分な時間が小さくても、残余が 1 ms/件に満たなければ F ではない。
        var result = DiagnoseAnalysis.Evaluate(Base with { FileLstatMs = 5 });
        Assert.Equal("判定保留", Status(result, F));
        Assert.Contains("一覧の生成は遅くない", result.Summary);
    }

    [Theory]
    [InlineData(1000, 1.35, "有力")] // 速度比がちょうど 1.35
    [InlineData(1001, 1.3487, "観測された")]
    public void 速度比が1点35以上なら少数件のREADDIRを有力にする(double pipelineWallMs, double speedup, string expected)
    {
        // 9 回の応答で 27 件 (1 回 3 件)。往復 5 ms × 9 回 = 45 ms が、応答時間の合計 100 ms の 3 割を超える。
        var warm = Listing(1350, 100, responses: 9, entries: 27, batch: 3);
        var result = DiagnoseAnalysis.Evaluate(Base with { Warm = warm, Pipeline = warm with { WallMs = pipelineWallMs } });
        Assert.Equal(speedup, result.Speedup!.Value, 4);
        Assert.Equal(expected, Status(result, C));
        Assert.Equal(expected == "有力", result.Summary.Contains("往復の回数が支配的"));
    }

    [Theory]
    [InlineData(10.0, "有力")]
    [InlineData(10.5, "判定保留")]
    public void 通常の返却件数が10件以下のときだけ少数件とみなす(double batch, string expected)
    {
        var warm = Listing(1350, 100, responses: 9, entries: 27, batch: batch);
        var result = DiagnoseAnalysis.Evaluate(Base with { Warm = warm, Pipeline = warm with { WallMs = 1000 } });
        Assert.Equal(expected, Status(result, C));
    }

    [Theory]
    [InlineData(150, "有力")] // 往復 45 ms = 合計 150 ms のちょうど 3 割
    [InlineData(151, "観測された")]
    public void 往復が応答時間の3割以上を占めるときだけ往復が支配的とみなす(double sumMs, string expected)
    {
        var warm = Listing(1350, sumMs, responses: 9, entries: 27, batch: 3);
        var result = DiagnoseAnalysis.Evaluate(Base with { Warm = warm, Pipeline = warm with { WallMs = 1000 } });
        Assert.Equal(expected, Status(result, C));
    }

    [Theory]
    [InlineData(8, 4, "有力")] // 対象 8 件、リンクがちょうど半分
    [InlineData(8, 3, "観測された")]
    [InlineData(7, 7, "観測された")] // 対象が 8 件に満たない
    [InlineData(8, 0, "判定保留")]
    public void リンクは対象8件以上で半分以上のとき有力にする(int matched, int links, string expected)
    {
        var result = DiagnoseAnalysis.Evaluate(Base with { Matched = matched, Links = links, LinkStatMs = 8 });
        Assert.Equal(expected, Status(result, A));
        Assert.Equal(expected == "有力", result.Summary.Contains("リンクの追跡 (A)"));
    }

    [Theory]
    [InlineData(3.0, "有力")] // (往復 1 + STAT 3) × リンクの割合 0.5 = 2 ms/件
    [InlineData(2.5, "観測された")]
    public void リンクの追跡は1件あたり2ms以上になるとき有力にする(double linkStatMs, string expected)
    {
        var result = DiagnoseAnalysis.Evaluate(Base with { Matched = 8, Links = 4, RoundTripMs = 1, LinkStatMs = linkStatMs });
        Assert.Equal(expected, Status(result, A));
    }

    [Theory]
    [InlineData(0.90, true)]
    [InlineData(0.89, false)]
    public void 名前の一致が9割以上のときだけ速度を比べる(double overlap, bool comparable)
    {
        var slow = Listing(3050, 3050);
        var result = DiagnoseAnalysis.Evaluate(Base with { Warm = slow, Pipeline = slow, FileLstatMs = 8, Overlap = overlap });
        Assert.Equal(comparable, result.Speedup.HasValue);
        Assert.Equal(comparable ? "有力" : "判定保留", Status(result, B));
        Assert.Equal(!comparable, result.Summary.Contains("サーバー側の一覧生成が遅い可能性"));
    }

    [Theory]
    [InlineData(3, 300, 3, 300, true)] // 応答 3 回
    [InlineData(2, 999, 3, 300, false)] // 2 回で 1 秒未満
    [InlineData(2, 1000, 2, 1000, true)] // 2 回でも合計 1 秒以上
    [InlineData(3, 300, 2, 999, false)] // 深さ 4 の側が足りない
    [InlineData(1, 5000, 1, 5000, false)] // 1 回では比べない
    public void 応答3回以上または2回で1秒以上のときだけ速度を比べる(int warmResponses, double warmWallMs, int pipelineResponses, double pipelineWallMs, bool comparable)
    {
        var result = DiagnoseAnalysis.Evaluate(Base with
        {
            Warm = Listing(warmWallMs, warmWallMs, warmResponses, 100 * warmResponses),
            Pipeline = Listing(pipelineWallMs, pipelineWallMs, pipelineResponses, 100 * pipelineResponses),
        });
        Assert.Equal(comparable, result.Speedup.HasValue);
        Assert.Equal(comparable, new ListingNumbers(warmResponses, 1, warmWallMs, 0, null).Comparable
            && new ListingNumbers(pipelineResponses, 1, pipelineWallMs, 0, null).Comparable);
    }

    [Fact]
    public void 何も測れていなければすべて未測定で判定できないと答える()
    {
        var result = DiagnoseAnalysis.Evaluate(new(null, null, 0, 0, 0, null, null, null, false, false));
        Assert.Null(result.ResidualMs);
        Assert.Null(result.SecondsForTenThousand);
        Assert.Null(result.Speedup);
        Assert.All(result.Findings, f => Assert.Equal("未測定", f.Status));
        Assert.Equal("判定できない (再読の一覧を測れていない)", result.Summary);
    }

    [Fact]
    public void 再読だけで深さ4や個別属性が無くても落ちずに保留にする()
    {
        var slow = Listing(3050, 3050);
        var result = DiagnoseAnalysis.Evaluate(Base with { Warm = slow, Pipeline = null, FileLstatMs = null, RoundTripMs = 5 });
        Assert.Equal(3, result.ResidualMs);
        Assert.Equal(30.5, result.SecondsForTenThousand);
        Assert.Null(result.Speedup);
        Assert.DoesNotContain(result.Findings, f => f.Status == "有力");
        Assert.Contains("サーバー側の一覧生成が遅い可能性", result.Summary);

        // 往復の基準が無ければ、残余も出さない。空の一覧 (0 件) でも 0 で割らない。
        var noTrip = DiagnoseAnalysis.Evaluate(Base with { Warm = slow, Pipeline = slow, RoundTripMs = null });
        Assert.Null(noTrip.ResidualMs);
        Assert.Equal("未測定", Status(noTrip, B));
        var empty = DiagnoseAnalysis.Evaluate(Base with { Warm = new(0, 0, 0, 0, null), Pipeline = new(0, 0, 0, 0, null), Matched = 0 });
        Assert.Null(empty.ResidualMs);
        Assert.Null(empty.SecondsForTenThousand);
        Assert.Null(empty.Speedup);
    }

    [Fact]
    public void 最初の応答が返らなかったときはそのことを総合に書く()
    {
        var result = DiagnoseAnalysis.Evaluate(new(null, null, 0, 0, 0, 5, null, null, false, false) { ListingStalled = true, RoundTripSamples = 6 });
        Assert.StartsWith("READDIR の最初の応答が期限までに返らない", result.Summary);
    }

    [Fact]
    public void 転送と保存先は測っても判定保留のままにする()
    {
        var result = DiagnoseAnalysis.Evaluate(Base with { PrefixMeasured = true, LocalMeasured = true });
        Assert.Equal("判定保留", Status(result, D));
        Assert.Equal("判定保留", Status(result, E));
        Assert.Equal("未測定", Status(DiagnoseAnalysis.Evaluate(Base), D));
    }

    private static readonly DateTime Date = DateTime.UnixEpoch.AddDays(20000);

    private static RemoteEntry[] Names(string prefix, int count, RemoteEntryKind kind = RemoteEntryKind.File, string extension = ".img") =>
        [.. Enumerable.Range(0, count).Select(i => new RemoteEntry($"{prefix}{i:D3}{extension}", 10, Date, kind))];

    private static ProbeRequest Reply(double issuedMs, double completedMs, RemoteEntry[]? entries, int outstanding = 1) =>
        new(TimeSpan.FromMilliseconds(issuedMs), outstanding, TimeSpan.FromMilliseconds(completedMs), entries, entries is null);

    [Fact]
    public void 終端の直前の端数を通常の返却件数に数えない()
    {
        var sample = new DirectorySample(1);
        sample.Requests.Add(Reply(1000, 1040, Names("a", 100)));
        sample.Requests.Add(Reply(1040, 1100, Names("b", 100)));
        sample.Requests.Add(Reply(1100, 1110, Names("c", 37)));
        sample.Requests.Add(Reply(1110, 1115, null));
        var numbers = ListingNumbers.From(sample);

        Assert.Equal(3, numbers.Responses);
        Assert.Equal(237, numbers.Entries);
        Assert.Equal(100, numbers.TypicalBatch); // 端数の 37 件は除く

        // 時間は NAME の応答だけで測る (EOF の応答は含めない)。
        Assert.Equal(110, numbers.WallMs, 6);
        Assert.Equal(110, numbers.SumMs, 6);
        Assert.Equal(237 / 0.110, numbers.EntriesPerSecond!.Value, 6);
    }

    [Fact]
    public void 終端に達していない標本は最後の応答も通常の件数に数える()
    {
        var sample = new DirectorySample(1);
        sample.Requests.Add(Reply(0, 10, Names("a", 4)));
        sample.Requests.Add(Reply(10, 20, Names("b", 6)));
        sample.Requests.Add(Reply(20, 30, Names("c", 20)));
        Assert.Equal(6, ListingNumbers.From(sample).TypicalBatch);

        // 終端の手前の応答が 1 回しか無いと、通常の件数は分からない。
        var tiny = new DirectorySample(1);
        tiny.Requests.Add(Reply(0, 10, Names("a", 5)));
        tiny.Requests.Add(Reply(10, 12, null));
        Assert.Null(ListingNumbers.From(tiny).TypicalBatch);
    }

    [Fact]
    public void 先行発行では経過時間と応答時間の合計を別々に数える()
    {
        // 4 本を同時に出し、サーバーが順に 100 ms ずつで返す。経過は 400 ms、個々の待ち時間の合計は 1000 ms。
        var sample = new DirectorySample(4);
        for (var i = 0; i < 4; i++)
        {
            sample.Requests.Add(Reply(0, 100 * (i + 1), Names($"n{i}", 100), outstanding: i + 1));
        }

        var numbers = ListingNumbers.From(sample);
        Assert.Equal(400, numbers.WallMs, 6);
        Assert.Equal(1000, numbers.SumMs, 6);
        Assert.Equal(1000, numbers.EntriesPerSecond!.Value, 6);
    }

    [Fact]
    public void 応答の無い要求と空の標本は数えずゼロで割らない()
    {
        var sample = new DirectorySample(1);
        sample.Requests.Add(Reply(0, 50, Names("a", 100)));
        sample.Requests.Add(new ProbeRequest(TimeSpan.FromMilliseconds(50), 1)); // 期限までに返らなかった
        var numbers = ListingNumbers.From(sample);
        Assert.Equal(1, numbers.Responses);
        Assert.Equal(100, numbers.Entries);
        Assert.Equal(50, numbers.WallMs, 6);
        Assert.Equal(1, sample.Answered);

        var none = ListingNumbers.From(new DirectorySample(1));
        Assert.Equal(new ListingNumbers(0, 0, 0, 0, null), none);
        Assert.Null(none.EntriesPerSecond);
        Assert.False(none.Comparable);
        Assert.Null(DiagnoseAnalysis.Percentile([], 0.5));
        Assert.Equal(7, DiagnoseAnalysis.Percentile([7], 0.95));
        Assert.Equal(2.5, DiagnoseAnalysis.Percentile([4, 1, 3, 2], 0.5));
    }

    private static DirectorySample Sample(params RemoteEntry[][] batches)
    {
        var sample = new DirectorySample(1);
        foreach (var batch in batches)
        {
            sample.Requests.Add(Reply(0, 1, batch));
        }

        return sample;
    }

    private static readonly FileNameFilter Images = new("*.img");

    [Fact]
    public void 個別に調べる名前は応答をまたいで巡回して16件まで選ぶ()
    {
        var picked = Diagnose.SelectNames(Sample(Names("a", 30), Names("b", 30), Names("c", 30)), Images);
        Assert.Equal(16, picked.Length);

        // 先頭の応答だけに偏らない: a000, b000, c000, a001, …
        Assert.Equal(["a000.img", "b000.img", "c000.img", "a001.img"], picked.Take(4).Select(e => e.Name));
        Assert.Equal(6, picked.Count(e => e.Name.StartsWith('a')));
        Assert.Equal(5, picked.Count(e => e.Name.StartsWith('c')));
    }

    [Theory]
    [InlineData(30, 30, 8, 8)] // 両方が十分あれば半々
    [InlineData(30, 3, 13, 3)] // リンクが少なければ、残りを通常ファイルで埋める
    [InlineData(2, 30, 2, 14)] // 通常ファイルが少なければ、残りをリンクで埋める
    [InlineData(5, 0, 5, 0)]
    [InlineData(0, 0, 0, 0)]
    public void 通常ファイルを8件以上あるだけ選び残りをリンクに充てる(int files, int links, int pickedFiles, int pickedLinks)
    {
        var picked = Diagnose.SelectNames(Sample(Names("f", files), Names("l", links, RemoteEntryKind.Symlink)), Images);
        Assert.Equal(pickedFiles, picked.Count(e => e.Kind == RemoteEntryKind.File));
        Assert.Equal(pickedLinks, picked.Count(e => e.Kind == RemoteEntryKind.Symlink));
    }

    [Fact]
    public void パターンに合わない名前と危ない名前と他の種別は選ばない()
    {
        RemoteEntry[] odd =
        [
            new(".", 0, Date, RemoteEntryKind.Directory),
            new("..", 0, Date, RemoteEntryKind.Directory),
            new("sub/escape.img", 10, Date, RemoteEntryKind.File),
            new("", 10, Date, RemoteEntryKind.File),
            new("folder.img", 10, Date, RemoteEntryKind.Directory),
            new("pipe.img", 10, Date, RemoteEntryKind.Other),
            new("unknown.img", -1, DateTime.MinValue, RemoteEntryKind.Unknown),
            new("notes.txt", 10, Date, RemoteEntryKind.File),
            new("good.img", 10, Date, RemoteEntryKind.File),
            new("good.img", 10, Date, RemoteEntryKind.File), // 同じ名前が 2 回返ってきても 1 件
        ];
        var sample = Sample(odd, Names("h", 3, extension: ".h5"));
        sample.Requests.Add(Reply(1, 2, null)); // EOF
        sample.Requests.Add(new ProbeRequest(TimeSpan.Zero, 1)); // 応答なし

        Assert.Equal(["good.img"], Diagnose.SelectNames(sample, Images).Select(e => e.Name));
        Assert.Equal(3, Diagnose.SelectNames(sample, new FileNameFilter("*.h5")).Length);
    }
}
