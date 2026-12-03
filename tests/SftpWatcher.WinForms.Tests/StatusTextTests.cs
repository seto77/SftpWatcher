using Xunit;

namespace SftpWatcher.WinForms.Tests;

/// <summary>小窓に出す文字の整形 (経過時間、長いパスや名前の省略)。</summary>
public sealed class StatusTextTests
{
    [Theory]
    [InlineData(0, "0秒前")]
    [InlineData(6, "6秒前")]
    [InlineData(59, "59秒前")]
    [InlineData(60, "1分0秒前")]
    [InlineData(84, "1分24秒前")]
    [InlineData(3599, "59分59秒前")]
    [InlineData(3600, "1時間0分前")]
    [InlineData(7500, "2時間5分前")]
    [InlineData(86400, "1日0時間前")]
    [InlineData(100000, "1日3時間前")]
    [InlineData(86400 * 3 + 5, "3日前")]
    [InlineData(-30, "0秒前")] // 時計のずれで、未来の時刻になっていても負の値は出さない
    public void 経過時間の表示(int seconds, string expected)
    {
        Assert.Equal(expected, StatusText.FormatElapsed(TimeSpan.FromSeconds(seconds)));
    }

    [Fact]
    public void 時刻は_今日のものは時刻だけ_別の日のものは月日を付ける()
    {
        var now = new DateTime(2026, 11, 26, 9, 0, 0);
        Assert.Equal("08:59:30", StatusText.FormatClockTime(new DateTime(2026, 11, 26, 8, 59, 30), now));
        Assert.Equal("11/25 16:35", StatusText.FormatClockTime(new DateTime(2026, 11, 25, 16, 35, 10), now));
    }

    [Theory]
    [InlineData(0, "0 B")]
    [InlineData(1023, "1023 B")]
    [InlineData(2048, "2 KB")]
    [InlineData(29495296, "28 MB")]
    [InlineData(1610612736, "1.5 GB")]
    public void 大きさの表示(long bytes, string expected)
    {
        Assert.Equal(expected, StatusText.FormatBytes(bytes));
    }

    [Fact]
    public void 見た目の幅は_全角を_2_と数える()
    {
        Assert.Equal(6, StatusText.DisplayWidth("abc123"));
        Assert.Equal(6, StatusText.DisplayWidth("保存先"));
        Assert.Equal(9, StatusText.DisplayWidth("Run 番号1"));
    }

    [Fact]
    public void 中央の省略()
    {
        Assert.Equal("short", StatusText.EllipsizeMiddle("short", 10));
        var text = StatusText.EllipsizeMiddle("abcdefghijklmnopqrstuvwxyz", 11);
        Assert.Equal("abcde…vwxyz", text);
        Assert.True(StatusText.DisplayWidth(text) <= 11);

        // 全角が混じっていても、見た目の幅を超えない。
        var wide = StatusText.EllipsizeMiddle("取得元のフォルダの名前がとても長い場合", 16);
        Assert.Contains("…", wide);
        Assert.True(StatusText.DisplayWidth(wide) <= 16);
    }

    [Theory]
    [InlineData("det_018529.img", 20, "det_018529.img")]
    [InlineData("sample_lysozyme_run123456_det_018529.img", 20, "sample_ly…018529.img")]
    [InlineData("very_long_name_without_number.cbf", 16, "very_long_n….cbf")]
    [InlineData("0000000000000000000000001.img", 12, "00…00001.img")]
    public void 画像の名前は_末尾の番号と拡張子を残して省略する(string name, int width, string expected)
    {
        var text = StatusText.ShortenFileName(name, width);
        Assert.Equal(expected, text);
        Assert.True(StatusText.DisplayWidth(text) <= width);
    }

    [Theory]
    [InlineData("/xustrg0/2026A8001/123456", "123456")]
    [InlineData("/xustrg0/2026A8001/123456/", "123456")]
    [InlineData("  /data/run1  ", "run1")]
    [InlineData("/", "/")]
    [InlineData("", "/")]
    public void Run_の名前は_取得元のフォルダの最後の名前(string remote, string expected)
    {
        Assert.Equal(expected, StatusText.RunName(remote));
    }

    [Fact]
    public void 取得元は_サーバーと末尾の課題と_Run_を残して省略する()
    {
        const string host = "xhpcfep.hpc.spring8.or.jp";
        const string path = "/xustrg0/SACLA/2026A8001/detector/run/123456";

        // 収まるなら省略しない。
        Assert.Equal($"{host}:{path}", StatusText.ShortenRemote(host, path, 100));

        // 収まらないとき: サーバーの名前の先頭と、末尾の 2 階層を残す。
        Assert.Equal("xhpcfep… / … / run / 123456", StatusText.ShortenRemote(host, path, 40));

        // さらに狭いとき: 末尾の 1 階層 (Run) は必ず残す。
        Assert.Equal("xhpcfep… / … / 123456", StatusText.ShortenRemote(host, path, 22));

        // 階層が浅ければ、間の「…」は入れない。
        Assert.Equal("xhpcfep… / data / run1", StatusText.ShortenRemote(host, "/data/run1", 24));

        foreach (var width in new[] { 12, 16, 20, 30, 50 })
        {
            Assert.True(StatusText.DisplayWidth(StatusText.ShortenRemote(host, path, width)) <= width);
        }
    }

    [Fact]
    public void 保存先は_ドライブと末尾のフォルダを残して省略する()
    {
        const string path = @"D:\SACLA\Experiments\2026\Data\2026A8001\123456";
        Assert.Equal(path, StatusText.ShortenLocal(path, 100));
        Assert.Equal(@"D:\…\2026A8001\123456", StatusText.ShortenLocal(path, 30));
        Assert.Equal(@"D:\…\123456", StatusText.ShortenLocal(path, 14));

        // 共有フォルダ (UNC) は、サーバーと共有の名前を残す。
        Assert.Equal(@"\\nas01\share\…\2026A8001\123456", StatusText.ShortenLocal(@"\\nas01\share\beamtime\raw\2026A8001\123456", 36));

        foreach (var width in new[] { 10, 14, 20, 30 })
        {
            Assert.True(StatusText.DisplayWidth(StatusText.ShortenLocal(path, width)) <= width);
        }
    }
}
