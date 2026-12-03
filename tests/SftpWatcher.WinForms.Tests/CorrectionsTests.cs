using SftpWatcher.Core;
using SftpWatcher.Core.Tests;
using Xunit;

namespace SftpWatcher.WinForms.Tests;

/// <summary>訂正の一覧 (入れ替えた画像の記録) の読み方と、切り戻しに使う情報を確かめる。</summary>
public sealed class CorrectionsTests : IDisposable
{
    private readonly TempDirectory _dir = new();

    public void Dispose() => _dir.Dispose();

    // Core が書く形 (先頭 2 行は注釈。タブ区切り: 時刻・名前・旧 SHA・新 SHA・理由・古い版の退避先・操作 ID)。
    private const string Sample =
        "# SftpWatcher corrections v1\n"
        + "# timeUtc\tname\toldSha256\tnewSha256\treason\toldVersionMovedTo\toperationId\n"
        + "2026-11-26T01:12:03.0000000Z\tdet_000012.img\t0123456789abcdef0123\tfedcba9876543210fedc\t取得後にサーバー側で更新\t.sftpwatcher\\replaced\\det_000012.img.20261126-101203\top-1\n"
        + "2026-11-26T02:00:00.0000000Z\tdet_000040.img\t-\taaaaaaaabbbbbbbb\t取得後にサーバー側で更新\t.sftpwatcher\\replaced\\det_000040.img.x\top-2\n"
        + "broken line without tabs\n"
        + "not-a-time\tx.img\ta\tb\tc\td\te\n"
        + "\n"
        + "2026-11-26T03:30:00.0000000Z\tdet_000012.img\tfedcba9876543210fedc\t1111111122222222\t取得後にサーバー側で更新\t.sftpwatcher\\replaced\\det_000012.img.y\top-3\n";

    [Fact]
    public void 訂正の一覧は_注釈と崩れた行を飛ばして読む()
    {
        var list = CorrectionList.Parse(Sample);
        Assert.Equal(3, list.Count);
        var first = list[0];
        Assert.Equal(new DateTime(2026, 11, 26, 1, 12, 3, DateTimeKind.Utc), first.TimeUtc);
        Assert.Equal(DateTimeKind.Utc, first.TimeUtc.Kind);
        Assert.Equal("det_000012.img", first.Name);
        Assert.Equal("取得後にサーバー側で更新", first.Reason);
        Assert.Equal(@".sftpwatcher\replaced\det_000012.img.20261126-101203", first.OldVersionPath);
        Assert.Equal("01234567", Correction.Short(first.OldSha));
        Assert.Equal("-", Correction.Short(list[1].OldSha));

        // [一覧をコピー]: 名前だけを、1 行に 1 つ (同じ画像が 2 回入れ替わっていても、名前は 1 回)。
        Assert.Equal("det_000012.img\r\ndet_000040.img", CorrectionList.NamesText(list));
        Assert.Empty(CorrectionList.Parse(string.Empty));
    }

    [Fact]
    public void 訂正の一覧のファイルは_保存先の作業用フォルダから読み_無ければ空()
    {
        var local = Path.Combine(_dir.Path, "data");
        var path = CorrectionList.PathFor(local);
        Assert.Equal(Path.Combine(local, ".sftpwatcher", "corrections.tsv"), path);
        Assert.Empty(CorrectionList.Read(path));

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, Sample);

        // Core が書き足している最中 (書き込みで開いたまま) でも、読める。
        using (new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read))
        {
            Assert.Equal(3, CorrectionList.Read(path).Count);
        }
    }

    [Fact]
    public void 訂正の一覧の画面は_新しいものを上に_人が読める表で出す() => Sta.Run(() =>
    {
        using var dialog = new CorrectionsDialog(CorrectionList.Parse(Sample), @"D:\Data\123456");
        Assert.Equal(3, dialog.List.Items.Count);
        var top = dialog.List.Items[0];
        Assert.Equal("det_000012.img", top.SubItems[1].Text);

        // 同じ画像が 2 回入れ替わっている: 上の行 (新しい方) が、いまの版だと分かる。
        Assert.Equal("2 回のうち 2 回目 (いまの版)", top.SubItems[2].Text);
        Assert.Equal("取得後にサーバー側で更新", top.SubItems[3].Text);
        Assert.Equal(@".sftpwatcher\replaced\det_000012.img.y", top.SubItems[4].Text);
        Assert.Equal("fedcba98 → 11111111", top.SubItems[5].Text);
        Assert.Equal("(確認用の値)", dialog.List.Columns[5].Text);
        Assert.Equal("1 回 (いまの版)", dialog.List.Items[1].SubItems[2].Text);
        Assert.Equal("2 回のうち 1 回目", dialog.List.Items[2].SubItems[2].Text);
        Assert.Equal(new DateTime(2026, 11, 26, 3, 30, 0, DateTimeKind.Utc).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"), top.Text);
    });

    [Fact]
    public void 切り戻しに使う情報は_通信が止まっていても出せ_秘密を含まない()
    {
        var now = new DateTime(2026, 11, 26, 7, 0, 0, DateTimeKind.Utc);
        var options = new WatchOptions
        {
            Connection = new ConnectionSettings { Host = "xhpcfep", UserName = "tanaka", Password = "SECRET-PASSWORD" },
            RemoteDirectory = "/xustrg0/2026A8001/123456",
            LocalDirectory = @"D:\Data\123456",
        };
        var context = new StatusContext
        {
            Host = "xhpcfep", Identity = options.Connection.Identity, RemoteDirectory = options.RemoteDirectory, LocalDirectory = options.LocalDirectory,
            Options = options, Corrections = 2,
        };
        var status = new WatcherStatus
        {
            State = WatcherState.Stopping,
            Counts = default(TrackerCounts) with { Completed = 240, Queued = 21, VerificationPending = 18, NeedsAttention = 1, Unpublished = 1 },
            LastSuccessfulScanUtc = now.AddSeconds(-40),
            LastNewArrivalSavedUtc = now.AddMinutes(-2),
            RefetchHeldForUser = 1,
        };
        var text = StatusPresenter.Handover(status, context, now);

        Assert.DoesNotContain("Run:", text); // 取得元のフォルダの名前に「Run」と札を付けない (標準の取得元は実験のフォルダ)。
        Assert.Contains("取得元: tanaka@xhpcfep:22  /xustrg0/2026A8001/123456", text);
        Assert.Contains(@"ファイルが入るフォルダ: D:\Data\123456", text);
        Assert.Contains("状態: 停止処理中", text);
        Assert.Contains($"最後のサーバー確認: {now.AddSeconds(-40).ToLocalTime():yyyy-MM-dd HH:mm:ss}", text);
        Assert.Contains("取得済 240 件 / まだ取得していない 3 件 / 照合待ち 18 件 / 差し替え待ち 1 件 / 要確認 1 件 (合計 263 件)", text);
        Assert.Contains(@"訂正の一覧 (入れ替えた画像 2 枚): D:\Data\123456\.sftpwatcher\corrections.tsv", text);
        Assert.Contains(@"差し替え待ちの新しい版: D:\Data\123456\.sftpwatcher\pending", text);
        Assert.DoesNotContain("SECRET", text);

        // 止まった後・まだ始めていないときも、出せる。
        Assert.Contains("状態: 停止完了", StatusPresenter.Handover(status with { State = WatcherState.Stopped }, context, now));
        Assert.Contains("状態: 監視していません", StatusPresenter.Handover(null, new StatusContext(), now));

        // [詳細・ログ] にも、同じ内容が入っている。
        Assert.Contains("―― WinSCP に戻すための情報 (", StatusPresenter.Build(status, context, now).Details);
    }

    [Fact]
    public void 切り戻しの情報には_まだ取得していない画像の名前を_新しい順に先頭_20_件と総数で出す()
    {
        var now = new DateTime(2026, 11, 26, 7, 0, 0, DateTimeKind.Utc);
        var context = new StatusContext { Host = "xhpcfep", Identity = "tanaka@xhpcfep:22", RemoteDirectory = "/xustrg0/2026A8001/123456", LocalDirectory = @"D:\Data\123456" };
        var status = new WatcherStatus { State = WatcherState.Watching, Counts = default(TrackerCounts) with { Completed = 240, Queued = 37 } };

        // Core は、求めた件数まで (ここでは 25 件) を新しい順に返す。画面は先頭の 20 件だけを出す。
        var files = Enumerable.Range(0, 25)
            .Select(i => new NotFetchedFile($"det_{100 - i:000000}.img", 31_457_280, now.AddSeconds(-i), FileState.Queued, IsRefetch: i == 1))
            .ToList();
        var taken = now.AddSeconds(-3);
        var text = StatusPresenter.Handover(status, context with { NotFetched = new NotFetchedSnapshot(new NotFetchedList(files, 37), taken) }, now);

        Assert.DoesNotContain("この版では、一覧を出せません", text);
        Assert.Contains($"まだ取得していない画像: 37 件 (新しい順に先頭の 20 件。{taken.ToLocalTime():HH:mm:ss} 時点)", text);
        Assert.Contains("  det_000100.img", text);
        Assert.Contains("  det_000081.img", text);
        Assert.DoesNotContain("det_000080.img", text);
        Assert.Contains("  … ほか 17 件", text);
        Assert.Contains("det_000099.img", text);
        Assert.Single(text.Split('\n'), line => line.Contains("(取り直し中。保存先には古い版)", StringComparison.Ordinal));
        Assert.Contains(text.Split('\n'), line => line.Contains("det_000099.img", StringComparison.Ordinal) && line.Contains("(取り直し中。保存先には古い版)", StringComparison.Ordinal));

        // 1 件も無い / 時間内に読めなかった / まだ読んでいない、を言い分ける (黙って空にしない)。
        Assert.Contains("まだ取得していない画像: なし", StatusPresenter.Handover(status, context with { NotFetched = new NotFetchedSnapshot(NotFetchedList.Empty, taken) }, now));
        Assert.Contains("時間内に読めませんでした", StatusPresenter.Handover(status, context with { NotFetched = new NotFetchedSnapshot(null, taken) }, now));
        Assert.Contains("[WinSCP に戻すための情報をコピー] を押すと、名前の一覧も写します", StatusPresenter.Handover(status, context, now));
    }
}
