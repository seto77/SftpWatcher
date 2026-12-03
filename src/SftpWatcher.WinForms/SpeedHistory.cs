using System.Globalization;

namespace SftpWatcher.WinForms;

/// <summary>グラフの横軸の範囲 (直近の何分を描くか)。値は分。</summary>
internal enum SpeedRange
{
    OneMinute = 1,
    FiveMinutes = 5,
    TwentyMinutes = 20,
}

/// <summary>グラフの横軸の範囲ごとの、長さ・目盛り・文。</summary>
internal static class SpeedRanges
{
    /// <summary>既定の範囲 (5 分)。</summary>
    public const SpeedRange Default = SpeedRange.FiveMinutes;

    /// <summary>切り替えに並べる順 (長い方から)。</summary>
    public static readonly SpeedRange[] All = [SpeedRange.TwentyMinutes, SpeedRange.FiveMinutes, SpeedRange.OneMinute];

    public static int Minutes(SpeedRange range) => (int)range;

    public static long Ms(SpeedRange range) => Minutes(range) * 60_000L;

    /// <summary>覚えておいた分の数から戻す。知らない値 (この項目が無い古い記録の 0 など) は既定の 5 分。</summary>
    public static SpeedRange FromMinutes(int minutes) => minutes switch
    {
        1 => SpeedRange.OneMinute,
        5 => SpeedRange.FiveMinutes,
        20 => SpeedRange.TwentyMinutes,
        _ => Default,
    };

    /// <summary>縦の目盛りの線で、横軸を何等分するか (20 分は 5 分ごと、5 分は 1 分ごと、1 分は 10 秒ごと)。</summary>
    public static int Divisions(SpeedRange range) => range switch
    {
        SpeedRange.TwentyMinutes => 4,
        SpeedRange.OneMinute => 6,
        _ => 5,
    };

    /// <summary>横軸の左端の文字 (例「5 分前」)。</summary>
    public static string LeftLabel(SpeedRange range) => $"{Minutes(range)} 分前";

    /// <summary>切り替えの文字 (例「5 分」)。</summary>
    public static string ButtonText(SpeedRange range) => $"{Minutes(range)} 分";

    /// <summary>切り替えのツールチップ。</summary>
    public static string ButtonTip(SpeedRange range) => $"直近 {Minutes(range)} 分の受信の速さを描きます。";

    /// <summary>グラフと速さの欄のツールチップ (選んでいる範囲に合わせる)。</summary>
    public static string GraphTip(SpeedRange range) => $"直近 {Minutes(range)} 分の受信の速さです (監視を止めている間は記録しません)。";
}

/// <summary>
/// 受信の速さの記録 (通常表示のグラフに描く分)。画面の更新 (0.5 秒ごと) のたびに 1 点ずつ足し、直近の
/// <see cref="SpanMs"/> (既定は 20 分。選べる一番長い範囲) より古い点は捨てる。描く範囲 (20 分・5 分・1 分) は描くときに選ぶので、
/// 範囲を切り替えても記録は消えない。点の数は決まった大きさの輪 (リングバッファ) に収めるので、夜通し動かしても増え続けない。
/// </summary>
/// <remarks>
/// 時刻は <see cref="Environment.TickCount64"/> (ミリ秒、時計の変更に影響されない) で受け取る。画面の部品からは切り離してあり、単体で試験できる。
/// 監視していない間は点を足さない (グラフは途切れ、古い点は時間とともに左へ流れて消える)。新しい監視を始めたら <see cref="Clear"/> で消す。
/// </remarks>
internal sealed class SpeedHistory
{
    /// <summary>残しておく長さの既定 (20 分。選べる一番長い範囲)。</summary>
    public const long DefaultSpanMs = 20 * 60 * 1000;

    /// <summary>隣り合う点の間がこれより開いていたら、線をつながない (監視を止めていた間・スリープの間など)。</summary>
    public const long GapMs = 3000;

    /// <summary>
    /// 前の点からこれより短い間に足された点は、新しい点にせず、前の点の値を置き換える
    /// (画面の更新が 0.5 秒より細かく重なっても、輪が早く満ちて左端が欠けないように)。
    /// </summary>
    public const long MinStepMs = 250;

    /// <summary>残しておく点の数の既定。20 分を <see cref="MinStepMs"/> ごとに足しても収まる数 (0.5 秒ごとなら 2401 点で足りる)。</summary>
    public const int DefaultCapacity = (int)(DefaultSpanMs / MinStepMs) + 16;

    private readonly long[] _at;
    private readonly float[] _value;
    private int _start;
    private int _count;

    /// <param name="spanMs">残しておく長さ (ミリ秒)。</param>
    /// <param name="capacity">残しておく点の数の上限。</param>
    public SpeedHistory(long spanMs = DefaultSpanMs, int capacity = DefaultCapacity)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(spanMs, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 2);
        SpanMs = spanMs;
        _at = new long[capacity];
        _value = new float[capacity];
    }

    public long SpanMs { get; }

    public int Capacity => _at.Length;

    public int Count => _count;

    /// <summary>古い方から数えて <paramref name="index"/> 番目の点。</summary>
    public (long At, double BytesPerSecond) this[int index]
    {
        get
        {
            if ((uint)index >= (uint)_count)
            {
                throw new ArgumentOutOfRangeException(nameof(index));
            }

            var i = (_start + index) % _at.Length;
            return (_at[i], _value[i]);
        }
    }

    /// <summary>
    /// 1 点を足す。負の値・数でない値は 0 として記録する。前の点より古い時刻は無視する (時刻が戻ることは無いはずだが、念のため)。
    /// 前の点から <see cref="MinStepMs"/> より短い間なら、前の点の値を新しい値に置き換える。輪が満ちていたら、一番古い点を上書きする。
    /// </summary>
    public void Add(long atMs, double bytesPerSecond)
    {
        if (_count > 0 && atMs < this[_count - 1].At)
        {
            return;
        }

        var value = double.IsFinite(bytesPerSecond) && bytesPerSecond > 0 ? (float)Math.Min(bytesPerSecond, float.MaxValue) : 0f;
        if (_count > 0 && atMs - this[_count - 1].At < MinStepMs)
        {
            _value[(_start + _count - 1) % _at.Length] = value;
            Trim(atMs);
            return;
        }

        if (_count == _at.Length)
        {
            _start = (_start + 1) % _at.Length;
            _count--;
        }

        var end = (_start + _count) % _at.Length;
        _at[end] = atMs;
        _value[end] = value;
        _count++;
        Trim(atMs);
    }

    /// <summary>
    /// 描く範囲 (いま − <see cref="SpanMs"/>) より古い点を捨てる。ただし、範囲の左端にかかる線を描けるよう、
    /// 左端より前の点を 1 つだけ残す (その次の点が範囲に入っているとき)。
    /// </summary>
    public void Trim(long nowMs)
    {
        var edge = nowMs - SpanMs;
        while (_count > 0)
        {
            var first = _at[_start];
            if (first >= edge)
            {
                return;
            }

            // 2 番目の点が範囲に入っていて、間が途切れていないなら、1 番目は左端の線のために残す。
            if (_count >= 2)
            {
                var second = _at[(_start + 1) % _at.Length];
                if (second > edge && second - first <= GapMs)
                {
                    return;
                }
            }

            _start = (_start + 1) % _at.Length;
            _count--;
        }
    }

    public void Clear()
    {
        _start = 0;
        _count = 0;
    }

    /// <summary>残っている点のうちの最大。点が無ければ 0。</summary>
    public double Peak()
    {
        var peak = 0.0;
        for (var i = 0; i < _count; i++)
        {
            peak = Math.Max(peak, _value[(_start + i) % _at.Length]);
        }

        return peak;
    }

    /// <summary>描く範囲 (いま − <paramref name="viewMs"/> から、いままで) に入る点のうちの最大 (目盛りの上限を決めるのに使う)。点が無ければ 0。</summary>
    public double Peak(long nowMs, long viewMs)
    {
        var peak = 0.0;
        for (var i = FirstVisible(nowMs - viewMs); i < _count; i++)
        {
            peak = Math.Max(peak, _value[(_start + i) % _at.Length]);
        }

        return peak;
    }

    /// <summary>
    /// 左端 <paramref name="edgeMs"/> から描く最初の点の番号 (古い方から数えて)。<see cref="Trim"/> と同じく、左端にかかる線を描けるよう、
    /// 左端より前の点を 1 つだけ含める (その次の点が範囲に入っていて、間が途切れていないとき)。描く点が無ければ <see cref="Count"/>。
    /// </summary>
    public int FirstVisible(long edgeMs)
    {
        // 時刻は古い順に並んでいるので、左端以上の最初の点を二分探索で探す。
        int low = 0, high = _count;
        while (low < high)
        {
            var mid = (low + high) >>> 1;
            if (_at[(_start + mid) % _at.Length] < edgeMs)
            {
                low = mid + 1;
            }
            else
            {
                high = mid;
            }
        }

        if (low > 0 && low < _count)
        {
            var before = _at[(_start + low - 1) % _at.Length];
            var first = _at[(_start + low) % _at.Length];
            if (first > edgeMs && first - before <= GapMs)
            {
                return low - 1;
            }
        }

        return low;
    }

    /// <summary>
    /// 描く点を取り出す (古い順)。範囲は いま − <paramref name="viewMs"/> から いままで (左端にかかる 1 点を含む)。
    /// 点の数が <paramref name="buckets"/> (ふつうは描く幅のピクセル数) より多いときは、範囲を <paramref name="buckets"/> 個に区切り、
    /// 同じ区切りに入る点を 1 点にまとめる (値は最大、時刻は最後の点。速さの山を見落とさないため)。間が途切れている所はまとめない。
    /// </summary>
    /// <param name="at">取り出した点の時刻を書く先。<see cref="Count"/> 以上の長さにする。</param>
    /// <param name="value">取り出した点の値を書く先。<see cref="Count"/> 以上の長さにする。</param>
    /// <returns>取り出した点の数。</returns>
    public int Sample(long nowMs, long viewMs, int buckets, Span<long> at, Span<float> value)
    {
        var edge = nowMs - viewMs;
        var first = FirstVisible(edge);
        var n = _count - first;
        if (n <= 0)
        {
            return 0;
        }

        if (at.Length < n || value.Length < n)
        {
            throw new ArgumentException("書く先が短すぎます。", nameof(at));
        }

        var thin = buckets > 0 && n > buckets;
        var width = Math.Max(1.0, viewMs / (double)Math.Max(1, buckets));
        var written = 0;
        var key = long.MinValue;
        var previous = long.MinValue;
        for (var i = first; i < _count; i++)
        {
            var j = (_start + i) % _at.Length;
            var a = _at[j];
            var v = _value[j];
            var k = (long)Math.Floor((a - edge) / width);
            if (thin && written > 0 && k == key && a - previous <= GapMs)
            {
                at[written - 1] = a;
                value[written - 1] = Math.Max(value[written - 1], v);
            }
            else
            {
                at[written] = a;
                value[written] = v;
                written++;
                key = k;
            }

            previous = a;
        }

        return written;
    }
}

/// <summary>受信の速さの目盛りと、数字の書き方。</summary>
internal static class SpeedScale
{
    public const double Kilo = 1024;
    public const double Mega = 1024 * 1024;

    /// <summary>目盛りの上限の最小 (ほとんど何も受け取っていないときに、わずかな揺れを大きく見せすぎない)。</summary>
    public const double MinimumTop = 10 * Kilo;

    private static readonly double[] Steps = [1, 2, 5];

    /// <summary>
    /// 縦軸の上限。<paramref name="peak"/> (バイト/秒) 以上で一番小さい、切りのよい値 (1・2・5 × 10 のべき)。
    /// 500 KB/s までは KB/s の刻み、それより上は MB/s の刻み (1 MB/s、2 MB/s、5 MB/s、10 MB/s …)。
    /// </summary>
    public static double NiceTop(double peak)
    {
        var target = double.IsFinite(peak) ? Math.Max(peak, MinimumTop) : MinimumTop;
        var unit = target <= 500 * Kilo ? Kilo : Mega;
        var scaled = target / unit;
        for (var power = 1.0; ; power *= 10)
        {
            foreach (var step in Steps)
            {
                // 割り算の誤差で、ちょうど切りのよい値が 1 段上へ行かないように、わずかに許す。
                if (step * power >= scaled * (1 - 1e-9))
                {
                    return step * power * unit;
                }
            }

            if (power > 1e12)
            {
                return target;
            }
        }
    }

    /// <summary>いまの速さの数字 (例「1.2 MB/s」「850 KB/s」)。</summary>
    public static string Format(double bytesPerSecond)
    {
        var value = double.IsFinite(bytesPerSecond) && bytesPerSecond > 0 ? bytesPerSecond : 0;
        var kilo = value / Kilo;
        if (kilo < 999.5)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{kilo:F0} KB/s");
        }

        var mega = value / Mega;
        return mega < 99.95
            ? string.Create(CultureInfo.InvariantCulture, $"{mega:F1} MB/s")
            : string.Create(CultureInfo.InvariantCulture, $"{mega:F0} MB/s");
    }

    /// <summary>縦軸の上限の書き方 (例「100 MB/s」「20 KB/s」)。<see cref="NiceTop"/> の値を渡す。</summary>
    public static string FormatTop(double top) => top >= Mega
        ? string.Create(CultureInfo.InvariantCulture, $"{top / Mega:0.##} MB/s")
        : string.Create(CultureInfo.InvariantCulture, $"{top / Kilo:0.##} KB/s");
}
