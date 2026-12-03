using System.Runtime.InteropServices;
using Xunit;

namespace SftpWatcher.WinForms.Tests;

/// <summary>受信の速さのグラフ: 記録 (古い点の捨て方・消去・範囲ごとの取り出しと間引き)、横軸の範囲、目盛りの上限の丸め、数字の書き方。</summary>
public sealed class SpeedHistoryTests
{
    private const double K = SpeedScale.Kilo;
    private const double M = SpeedScale.Mega;

    [Theory]
    [InlineData(0, 10 * K)]                 // 何も受け取っていない: 最小の上限
    [InlineData(5 * K, 10 * K)]
    [InlineData(10 * K, 10 * K)]            // ちょうど切りのよい値は、1 段上へ行かない
    [InlineData(11 * K, 20 * K)]
    [InlineData(30 * K, 50 * K)]
    [InlineData(450 * K, 500 * K)]
    [InlineData(500 * K, 500 * K)]
    [InlineData(501 * K, 1 * M)]            // 500 KB/s を超えたら MB/s の刻み (「1000 KB/s」にはしない)
    [InlineData(1 * M, 1 * M)]
    [InlineData(1.2 * M, 2 * M)]
    [InlineData(3 * M, 5 * M)]
    [InlineData(61.3 * M, 100 * M)]
    [InlineData(100 * M, 100 * M)]
    [InlineData(101 * M, 200 * M)]
    [InlineData(-1, 10 * K)]
    [InlineData(double.NaN, 10 * K)]
    public void 縦軸の上限は_直近の最大以上で一番小さい切りのよい値(double peak, double expected)
    {
        Assert.Equal(expected, SpeedScale.NiceTop(peak), 6);
    }

    [Theory]
    [InlineData(10 * K, "10 KB/s")]
    [InlineData(500 * K, "500 KB/s")]
    [InlineData(1 * M, "1 MB/s")]
    [InlineData(100 * M, "100 MB/s")]
    public void 縦軸の上限の書き方(double top, string expected)
    {
        Assert.Equal(expected, SpeedScale.FormatTop(top));
    }

    [Theory]
    [InlineData(0, "0 KB/s")]
    [InlineData(-5, "0 KB/s")]
    [InlineData(double.NaN, "0 KB/s")]
    [InlineData(850 * K, "850 KB/s")]
    [InlineData(999.6 * K, "1.0 MB/s")]     // 「1000 KB/s」にはしない
    [InlineData(1.2 * M, "1.2 MB/s")]
    [InlineData(61.3 * M, "61.3 MB/s")]
    [InlineData(150 * M, "150 MB/s")]
    public void いまの速さの書き方(double bytesPerSecond, string expected)
    {
        Assert.Equal(expected, SpeedScale.Format(bytesPerSecond));
    }

    [Fact]
    public void 古い点は捨て_左端にかかる線のために範囲の外の点を1つだけ残す()
    {
        var history = new SpeedHistory(spanMs: 5 * 60 * 1000);
        const long start = 1_000_000;
        for (var t = 0L; t <= 10 * 60 * 1000; t += 500)
        {
            history.Add(start + t, t);
        }

        var now = start + 10 * 60 * 1000;

        // 5 分ぶん (0.5 秒ごとに 600 区間 = 601 点)。左端にちょうど点があるので、それより前は残さない。
        Assert.Equal(601, history.Count);
        Assert.Equal(now - history.SpanMs, history[0].At);
        Assert.Equal(now, history[history.Count - 1].At);
        Assert.Equal(10 * 60 * 1000, history.Peak());

        // 左端が点と点の間に来たら、左端より前の 1 点を残す (左端にかかる線を描くため)。
        history.Trim(now + 200);
        var edge = now + 200 - history.SpanMs;
        Assert.Equal(601, history.Count);
        Assert.True(history[0].At < edge);
        Assert.True(history[1].At >= edge);

        // 時間だけ進めても (監視していない間)、範囲を外れた点は捨てる。
        var later = now + 4 * 60 * 1000 + 200;
        history.Trim(later);
        Assert.True(history[0].At < later - history.SpanMs);
        Assert.True(history[1].At >= later - history.SpanMs);
        Assert.Equal(1 + 60 * 2, history.Count);
        history.Trim(now + history.SpanMs + 1);
        Assert.Equal(0, history.Count);
        Assert.Equal(0, history.Peak());
    }

    [Fact]
    public void 途切れた前の点は_範囲の外に出たら残さない()
    {
        var history = new SpeedHistory(spanMs: 10_000);
        history.Add(0, 5);
        history.Add(500, 5);

        // 止めていた間 (20 秒) の後に再開した。
        history.Add(20_500, 7);
        history.Add(21_000, 7);
        Assert.Equal(2, history.Count);
        Assert.Equal(20_500, history[0].At);
        Assert.Equal(7, history.Peak());
    }

    [Fact]
    public void 点の数は上限を超えず_満ちたら古い方から上書きする()
    {
        var history = new SpeedHistory(spanMs: long.MaxValue / 4, capacity: 8);
        for (var i = 0; i < 20; i++)
        {
            history.Add(i * 500, i);
        }

        Assert.Equal(8, history.Count);
        for (var i = 0; i < 8; i++)
        {
            Assert.Equal((12 + i) * 500L, history[i].At);
            Assert.Equal(12 + i, history[i].BytesPerSecond);
        }

        Assert.Equal(19, history.Peak());
    }

    [Fact]
    public void 記録は20分ぶん持ち_それより古い点は捨てる()
    {
        var history = new SpeedHistory();
        Assert.Equal(20 * 60 * 1000, history.SpanMs);
        Assert.True(history.Capacity >= 20 * 60 * 2 + 1, $"20 分ぶんを持てません: {history.Capacity} 点");

        // 0.5 秒ごとに 30 分足す。残るのは直近 20 分 (2400 区間 = 2401 点)。
        const long start = 1_000_000;
        for (var t = 0L; t <= 30 * 60 * 1000; t += 500)
        {
            history.Add(start + t, t);
        }

        var now = start + 30 * 60 * 1000;
        Assert.Equal(2401, history.Count);
        Assert.Equal(now - 20 * 60 * 1000, history[0].At);
        Assert.Equal(now, history[history.Count - 1].At);
    }

    [Theory]
    [InlineData(20, 2401)]
    [InlineData(5, 601)]
    [InlineData(1, 121)]
    public void 範囲ごとに_描く点は範囲の中と_左端にかかる1点だけ(int minutes, int inRange)
    {
        var range = SpeedRanges.FromMinutes(minutes);
        var history = new SpeedHistory();
        const long start = 1_000_000;
        for (var t = 0L; t <= 25 * 60 * 1000; t += 500)
        {
            history.Add(start + t, t);
        }

        var now = start + 25 * 60 * 1000;
        var view = SpeedRanges.Ms(range);

        // 左端にちょうど点がある: それより前は描かない。
        Assert.Equal(history.Count - inRange, history.FirstVisible(now - view));
        Assert.Equal(now - view, history[history.FirstVisible(now - view)].At);

        // 左端が点と点の間: 左端より前の 1 点を含める。
        var shifted = now + 200;
        var first = history.FirstVisible(shifted - view);
        Assert.True(history[first].At < shifted - view);
        Assert.True(history[first + 1].At >= shifted - view);

        // 縦軸の上限は、範囲の中の最大から (古い大きな値は、短い範囲の上限に効かない)。
        Assert.Equal(25 * 60 * 1000, history.Peak(now, view));
        var at = new long[history.Count];
        var value = new float[history.Count];
        Assert.Equal(inRange, history.Sample(now, view, buckets: 0, at, value));
        Assert.Equal(now - view, at[0]);
        Assert.Equal(now, at[inRange - 1]);
    }

    [Fact]
    public void 範囲の中の最大は_範囲の外の大きな値を数えない()
    {
        var history = new SpeedHistory();
        history.Add(0, 90 * M);              // 19 分前の山
        for (var at = 500L; at <= 19 * 60 * 1000; at += 500)
        {
            history.Add(at, 1 * M);
        }

        var now = 19 * 60 * 1000L;
        Assert.Equal(90 * M, history.Peak(now, SpeedRanges.Ms(SpeedRange.TwentyMinutes)));
        Assert.Equal(1 * M, history.Peak(now, SpeedRanges.Ms(SpeedRange.FiveMinutes)));
        Assert.Equal(1 * M, history.Peak(now, SpeedRanges.Ms(SpeedRange.OneMinute)));
        Assert.Equal(100 * M, SpeedScale.NiceTop(history.Peak(now, SpeedRanges.Ms(SpeedRange.TwentyMinutes))));
        Assert.Equal(1 * M, SpeedScale.NiceTop(history.Peak(now, SpeedRanges.Ms(SpeedRange.FiveMinutes))));
    }

    [Fact]
    public void 点が描く幅より多いときは_区切りごとに最大の1点へまとめ_途切れはまとめない()
    {
        var history = new SpeedHistory();
        const long now = 20 * 60 * 1000 + 1_000_000;
        for (var at = now - 20 * 60 * 1000; at <= now; at += 500)
        {
            // 10 分前から 9 分前までは止めていた (線が途切れる)。12 分前に 1 点だけの山。
            if (at > now - 10 * 60 * 1000 && at < now - 9 * 60 * 1000)
            {
                continue;
            }

            history.Add(at, at == now - 12 * 60 * 1000 ? 80 * M : 10 * M);
        }

        var at2 = new long[history.Count];
        var value = new float[history.Count];
        var count = history.Sample(now, SpeedRanges.Ms(SpeedRange.TwentyMinutes), buckets: 480, at2, value);

        // 区切り (480) に、途切れで分かれる分 (1) と、左端・右端の端数を足した数より多くならない。
        Assert.InRange(count, 400, 480 + 3);
        Assert.Equal(80 * M, value.Take(count).Max());
        Assert.Equal(now, at2[count - 1]);
        var gaps = 0;
        for (var i = 1; i < count; i++)
        {
            Assert.True(at2[i] > at2[i - 1], "時刻が古い順に並んでいません。");
            if (at2[i] - at2[i - 1] > SpeedHistory.GapMs)
            {
                gaps++;
            }
        }

        Assert.Equal(1, gaps);

        // 点が幅より少なければ、まとめない (1 分の範囲は 121 点)。
        Assert.Equal(121, history.Sample(now, SpeedRanges.Ms(SpeedRange.OneMinute), buckets: 480, at2, value));
    }

    [Fact]
    public void 短い間に重ねて足した点は_前の点の値を置き換える()
    {
        var history = new SpeedHistory();
        history.Add(1000, 1 * M);
        history.Add(1100, 2 * M);
        history.Add(1200, 3 * M);
        Assert.Equal(1, history.Count);
        Assert.Equal((1000L, 3 * M), history[0]);
        history.Add(1250, 4 * M);
        Assert.Equal(2, history.Count);
    }

    [Theory]
    [InlineData(20, "20 分前", "20 分", 4)]
    [InlineData(5, "5 分前", "5 分", 5)]
    [InlineData(1, "1 分前", "1 分", 6)]
    public void 範囲ごとの目盛りと文字(int minutes, string left, string button, int divisions)
    {
        var range = SpeedRanges.FromMinutes(minutes);
        Assert.Equal(left, SpeedRanges.LeftLabel(range));
        Assert.Equal(button, SpeedRanges.ButtonText(range));
        Assert.Equal(divisions, SpeedRanges.Divisions(range));
        Assert.Equal($"直近 {(int)range} 分の受信の速さを描きます。", SpeedRanges.ButtonTip(range));
        Assert.Equal($"直近 {(int)range} 分の受信の速さです (監視を止めている間は記録しません)。", SpeedRanges.GraphTip(range));
        Assert.Equal(range, SpeedRanges.FromMinutes((int)range));
    }

    [Theory]
    [InlineData(0)]     // 範囲を覚える前の記録
    [InlineData(7)]
    [InlineData(-1)]
    public void 知らない分の数は_既定の5分として読む(int minutes)
    {
        Assert.Equal(SpeedRange.FiveMinutes, SpeedRanges.FromMinutes(minutes));
        Assert.Equal(SpeedRange.FiveMinutes, SpeedRanges.Default);
    }

    [Fact]
    public void 範囲を切り替えても記録は消えない() => Sta.Run(() =>
    {
        var history = new SpeedHistory();
        for (var at = 0L; at <= 20 * 60 * 1000; at += 500)
        {
            history.Add(at, 5 * M);
        }

        using var graph = new SpeedGraph { Size = new Size(480, 76), History = history };
        using var bitmap = new Bitmap(480, 76);
        Assert.Equal(SpeedRange.FiveMinutes, graph.Range);
        foreach (var range in new[] { SpeedRange.OneMinute, SpeedRange.TwentyMinutes, SpeedRange.FiveMinutes, SpeedRange.TwentyMinutes })
        {
            graph.Range = range;
            graph.DrawToBitmap(bitmap, new Rectangle(0, 0, 480, 76));
            Assert.Equal(2401, history.Count);
            Assert.Equal(range, graph.Range);
        }
    });

    [Fact]
    public void 消すと空になり_また足せる()
    {
        var history = new SpeedHistory();
        history.Add(1000, 3 * M);
        history.Add(1500, 4 * M);
        history.Clear();
        Assert.Equal(0, history.Count);
        Assert.Equal(0, history.Peak());

        // 消した後は、前の時刻より古い時刻でも足せる (別の監視の記録として始め直す)。
        history.Add(500, 1 * M);
        Assert.Equal(1, history.Count);
        Assert.Equal(1 * M, history.Peak());
    }

    [Fact]
    public void 負の値と数でない値は0として記録し_時刻が戻った点は無視する()
    {
        var history = new SpeedHistory();
        history.Add(1000, -3);
        history.Add(1500, double.NaN);
        history.Add(2000, double.PositiveInfinity);
        history.Add(1800, 9 * M);
        Assert.Equal(3, history.Count);
        Assert.Equal(0, history.Peak());
        Assert.Throws<ArgumentOutOfRangeException>(() => history[3]);
    }
}

[CollectionDefinition(nameof(GuiResourceCollection), DisableParallelization = true)]
public sealed class GuiResourceCollection
{
}

/// <summary>
/// 描画を何度繰り返しても、プロセスの GDI と USER の資源の数が増えないこと (夜通しの運転で、0.5 秒ごとに描き直すため)。
/// 窓は開かず、オフスクリーンの画像へ描く。ほかの試験が同時に資源を作ると数がぶれるので、並べて走らせない。
/// </summary>
[Collection(nameof(GuiResourceCollection))]
public sealed class SpeedGraphResourceTests
{
    private const uint GdiObjects = 0;
    private const uint UserObjects = 1;

    [DllImport("user32.dll")]
    private static extern uint GetGuiResources(IntPtr process, uint flags);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    private static (uint Gdi, uint User) Count()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        var process = GetCurrentProcess();
        return (GetGuiResources(process, GdiObjects), GetGuiResources(process, UserObjects));
    }

    private static SpeedHistory Filled(long now)
    {
        var history = new SpeedHistory();
        for (var at = now - history.SpanMs; at <= now; at += 500)
        {
            // 途中に止めていた間 (線が途切れる所) と、0 の続く所を入れる (1 分の範囲にも入るよう、直近にも)。
            if ((at > now - 200_000 && at < now - 180_000) || (at > now - 40_000 && at < now - 35_000))
            {
                continue;
            }

            history.Add(at, at > now - 100_000 && at < now - 80_000 ? 0 : 40 * SpeedScale.Mega * (1 + Math.Sin(at / 7000.0) * 0.2));
        }

        return history;
    }

    [Theory]
    [InlineData(20)]
    [InlineData(5)]
    [InlineData(1)]
    public void 描画を1万回繰り返しても_GDIとUSERの数が増えない(int minutes) => Sta.Run(
        () =>
        {
            var range = SpeedRanges.FromMinutes(minutes);
            var now = 10_000_000L;
            var history = Filled(now);
            using var renderer = new SpeedGraphRenderer();
            using var bitmap = new Bitmap(480, 76);
            using var font = new Font("Yu Gothic UI", 9f);
            var bounds = new Rectangle(0, 0, bitmap.Width, bitmap.Height);

            void DrawOnce(long at, SpeedHistory? shown)
            {
                using var graphics = Graphics.FromImage(bitmap);
                graphics.Clear(SystemColors.Control);
                renderer.Draw(graphics, bounds, font, shown, at, MainForm.SpeedEmptyText, range);
            }

            // 最初の数回で作られる、使い回しの資源 (書体の写しなど) は数えない。
            for (var i = 0; i < 50; i++)
            {
                DrawOnce(now, history);
                DrawOnce(now, null);
            }

            var before = Count();
            for (var i = 0; i < 10_000; i++)
            {
                // 画面の更新と同じく、0.5 秒ごとに 1 点足しては描く (古い点は捨てられていく)。空の記録も時々描く。
                now += 500;
                history.Add(now, i % 97 == 0 ? 0 : 30 * SpeedScale.Mega + i);
                DrawOnce(now, i % 500 == 0 ? new SpeedHistory() : history);
            }

            var after = Count();
            Assert.True(after.Gdi <= before.Gdi + 2, $"GDI の数が増えました: {before.Gdi} → {after.Gdi}");
            Assert.True(after.User <= before.User + 2, $"USER の数が増えました: {before.User} → {after.User}");
            Assert.True(history.Count <= 2402, $"記録が増え続けています: {history.Count} 点");
        },
        timeoutSeconds: 120);

    [Fact]
    public void 部品の描き直しを繰り返しても_GDIとUSERの数が増えない() => Sta.Run(
        () =>
        {
            // 画面には出さない (親の無い部品の、見えない窓)。描き直しの経路 (OnPaint) を、画像へ描かせて通す。
            var now = Environment.TickCount64;
            using var graph = new SpeedGraph { Size = new Size(480, 76), History = Filled(now), EmptyText = MainForm.SpeedEmptyText };
            using var bitmap = new Bitmap(480, 76);
            var ranges = new[] { SpeedRange.TwentyMinutes, SpeedRange.FiveMinutes, SpeedRange.OneMinute };
            for (var i = 0; i < 20; i++)
            {
                graph.Range = ranges[i % 3];
                graph.DrawToBitmap(bitmap, new Rectangle(0, 0, 480, 76));
            }

            var before = Count();
            for (var i = 0; i < 2000; i++)
            {
                // 範囲の切り替えも、描き直しの合間に混ぜる。
                graph.Range = ranges[i / 100 % 3];
                graph.History!.Add(Environment.TickCount64, 20 * SpeedScale.Mega);
                graph.DrawToBitmap(bitmap, new Rectangle(0, 0, 480, 76));
            }

            var after = Count();
            Assert.True(after.Gdi <= before.Gdi + 2, $"GDI の数が増えました: {before.Gdi} → {after.Gdi}");
            Assert.True(after.User <= before.User + 2, $"USER の数が増えました: {before.User} → {after.User}");
        },
        timeoutSeconds: 120);

    [Fact]
    public void 描いた画像に_線の色と目盛りの文字が出る() => Sta.Run(() =>
    {
        var now = 10_000_000L;
        var history = new SpeedHistory();
        for (var at = now - 60_000; at <= now; at += 500)
        {
            history.Add(at, 40 * SpeedScale.Mega);
        }

        using var renderer = new SpeedGraphRenderer();
        using var bitmap = new Bitmap(480, 76);
        using var font = new Font("Yu Gothic UI", 9f);
        using (var graphics = Graphics.FromImage(bitmap))
        {
            graphics.Clear(SystemColors.Control);
            renderer.Draw(graphics, new Rectangle(0, 0, 480, 76), font, history, now, string.Empty);
        }

        // 右端の近く (直近) には線がある (上限 50 MB/s の 8 割の高さ)。左の方 (1 分より前) には何も無い。
        var plot = SpeedGraphRenderer.PlotArea(new Rectangle(0, 0, 480, 76), font);
        bool Colored(int x) => Enumerable.Range(plot.Top + 2, plot.Height - 4).Any(y => IsLine(bitmap.GetPixel(x, y)));
        Assert.True(Colored(plot.Right - 20), "直近の線が描かれていません。");
        Assert.False(Colored(plot.Left + 120), "記録の無い所に線があります。");
    });

    [Theory]
    [InlineData(20)]
    [InlineData(5)]
    [InlineData(1)]
    public void 範囲ごとに_左下の文字と線の位置が変わる(int minutes) => Sta.Run(() =>
    {
        var range = SpeedRanges.FromMinutes(minutes);
        // 直近 30 秒だけ記録がある。範囲が短いほど、線は左まで伸びる。
        var now = 10_000_000L;
        var history = new SpeedHistory();
        for (var at = now - 30_000; at <= now; at += 500)
        {
            history.Add(at, 40 * SpeedScale.Mega);
        }

        using var renderer = new SpeedGraphRenderer();
        using var bitmap = new Bitmap(480, 76);
        using var font = new Font("Yu Gothic UI", 9f);
        using (var graphics = Graphics.FromImage(bitmap))
        {
            graphics.Clear(SystemColors.Control);
            renderer.Draw(graphics, new Rectangle(0, 0, 480, 76), font, history, now, string.Empty, range);
        }

        var plot = SpeedGraphRenderer.PlotArea(new Rectangle(0, 0, 480, 76), font);
        bool Colored(int x) => Enumerable.Range(plot.Top + 2, plot.Height - 4).Any(y => IsLine(bitmap.GetPixel(x, y)));

        // 30 秒は、1 分の範囲なら幅の半分、5 分なら 1/10、20 分なら 1/40。
        var fraction = 30_000.0 / SpeedRanges.Ms(range);
        var leftEnd = plot.Right - (int)(plot.Width * fraction);
        Assert.True(Colored(Math.Min(plot.Right - 3, leftEnd + 4)), "記録のある所に線がありません。");
        Assert.False(Colored(Math.Max(plot.Left + 2, leftEnd - 8)), "記録の無い所に線があります。");

        // 左下の文字は、範囲に合わせる。
        Assert.Equal(SpeedRanges.LeftLabel(range), $"{(int)range} 分前");
    });

    private static bool IsLine(Color c) => c.R > 120 && c.R < 200 && c.G < 120 && c.B < 60;
}
