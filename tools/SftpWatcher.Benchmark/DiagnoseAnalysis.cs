using System.Globalization;
using System.Runtime.CompilerServices;
using SftpWatcher.Core.Sftp;

[assembly: InternalsVisibleTo("SftpWatcher.Core.Tests")]

namespace SftpWatcher.Benchmark;

internal sealed record ListingNumbers(int Responses, int Entries, double WallMs, double SumMs, double? TypicalBatch)
{
    public static ListingNumbers From(DirectorySample sample)
    {
        var replies = sample.Requests.Where(r => r.Entries is { Length: > 0 } && r.Completed.HasValue).ToArray();
        if (replies.Length == 0)
        {
            return new(0, 0, 0, 0, null);
        }

        // EOF の直前の短い応答を、サーバーの通常の返却件数と取り違えない。
        var ordinary = sample.Eof ? replies.SkipLast(1) : replies.AsEnumerable();
        return new(replies.Length, replies.Sum(r => r.Entries!.Length),
            (replies.Max(r => r.Completed!.Value) - replies.Min(r => r.Issued)).TotalMilliseconds,
            replies.Sum(r => (r.Completed!.Value - r.Issued).TotalMilliseconds),
            DiagnoseAnalysis.Percentile(ordinary.Select(r => (double)r.Entries!.Length), 0.5));
    }

    public double? EntriesPerSecond => WallMs > 0 ? 1000 * Entries / WallMs : null;

    /// <summary>
    /// 速度を比べられるだけの標本か。応答 3 回以上が基本。遅いサーバーでは期限内に 2 回しか返らないが、
    /// 合計 1 秒以上かかっているなら数 ms の揺らぎは比に効かないので、2 回でも比べる。
    /// </summary>
    public bool Comparable => Responses >= 3 || (Responses >= 2 && WallMs >= 1000);
}

internal sealed record DiagnosisEvidence(ListingNumbers? Warm, ListingNumbers? Pipeline, double Overlap,
    int Matched, int Links, double? RoundTripMs, double? FileLstatMs, double? LinkStatMs,
    bool PrefixMeasured, bool LocalMeasured)
{
    /// <summary>最初の READDIR の応答が期限までに返らず、一覧を 1 回も読めなかった。</summary>
    public bool ListingStalled { get; init; }

    /// <summary>
    /// <see cref="RoundTripMs"/> が、属性取得を伴う要求 (ディレクトリへの LSTAT) で測ったものか。
    /// その値にはサーバーの属性取得の時間が混ざるので、サーバー側が遅いのか回線が遅いのかを断定できない。
    /// </summary>
    public bool BaselineIncludesStat { get; init; }

    /// <summary><see cref="RoundTripMs"/>・<see cref="FileLstatMs"/>・<see cref="LinkStatMs"/> の中央値を取った標本の数。</summary>
    public int RoundTripSamples { get; init; }

    public int FileLstatSamples { get; init; }

    public int LinkStatSamples { get; init; }
}

internal sealed record Finding(string Candidate, string Status, string Reason);
internal sealed record Diagnosis(double? ResidualMs, double? SecondsForTenThousand, double? Speedup, Finding[] Findings, string Summary);

/// <summary>同じ標本の数字だけから推定する。閾値は現地データで見直せる目安で、複数候補が同時に成立しうる。</summary>
internal static class DiagnoseAnalysis
{
    /// <summary>往復の基準に要る標本の数。CLOSE は一覧 1 回につき 1 回しか測れないので、2 回から使う。</summary>
    public const int MinRoundTripSamples = 2;

    /// <summary>個別の属性取得 (通常ファイルの LSTAT、リンク先の STAT) の中央値を判定に使うのに要る標本の数。</summary>
    public const int MinStatSamples = 6;

    public static double? Percentile(IEnumerable<double> values, double p)
    {
        var sorted = values.Order().ToArray();
        return sorted.Length == 0 ? null : Stats.Percentile(sorted, p);
    }

    public static Diagnosis Evaluate(DiagnosisEvidence e)
    {
        var warm = e.Warm;

        // 標本が 1〜2 回しか無い中央値は、たまたまの 1 回に引きずられる。足りないものは「測れていない」として扱い、断定に使わない。
        var trip = e.RoundTripSamples >= MinRoundTripSamples ? e.RoundTripMs : null;
        var fileStat = e.FileLstatSamples >= MinStatSamples ? e.FileLstatMs : null;
        var linkStat = e.LinkStatSamples >= MinStatSamples ? e.LinkStatMs : null;
        double? residual = warm is { Entries: > 0 } && trip is { } r
            ? (warm.SumMs - warm.Responses * r) / warm.Entries : null;
        double? extrapolated = warm is { Entries: > 0, WallMs: > 0 } ? 10 * warm.WallMs / warm.Entries : null;
        var comparable = e.Overlap >= 0.90 && warm is { Comparable: true } && e.Pipeline is { Comparable: true };
        var speedup = comparable && warm!.EntriesPerSecond is > 0 ? e.Pipeline!.EntriesPerSecond / warm.EntriesPerSecond : null;
        var extraStat = fileStat - trip;

        // 再読でも 1 件あたり 1 ms 以上が往復の外にあり、要求を先に並べても速くならない = 時間はサーバーの側で使われている。
        var serverSlow = residual >= 1 && speedup is > 0 and < 1.25;
        var b = serverSlow && extraStat >= residual * 0.4 && extraStat <= residual * 2.5;
        var c = warm?.TypicalBatch is > 0 and <= 10 && speedup >= 1.35
            && trip * warm.Responses >= 0.30 * warm.SumMs;
        var manyLinks = e.Matched >= 8 && e.Links >= e.Matched * 0.5;
        var a = manyLinks && (trip + linkStat) * e.Links / e.Matched >= 2;
        var f = serverSlow && extraStat < residual * 0.4;
        var hasList = e.Warm is not null;

        // B・C・F は「往復を除いた残り」を根拠にする。往復の基準に属性取得が混ざっているときは、
        // 当てはまっても「観測された」までにとどめ、サーバー側か回線かを断定しない。
        var hit = e.BaselineIncludesStat ? "観測された" : "有力";
        var fewFiles = $"通常ファイルの LSTAT の標本が {e.FileLstatSamples} 回 ({MinStatSamples} 回以上が必要) で、B と F を分けられない。";
        var caveat = e.BaselineIncludesStat ? " 往復の基準が属性取得を含むため、断定しない。" : string.Empty;
        Finding[] findings = [
            new("A リンク追跡", a ? "有力" : e.Links > 0 ? "観測された" : hasList ? "判定保留" : "未測定",
                a ? "リンクが多く、先の照会に時間がかかる。WinSCP の要求数はログで照合。"
                    : manyLinks && linkStat is null ? $"対象中のリンク {e.Links}/{e.Matched}。リンク先の STAT の標本が {e.LinkStatSamples} 回 ({MinStatSamples} 回以上が必要) で、時間を評価できない。"
                    : $"対象中のリンク {e.Links}/{e.Matched}。READLINK は未測定。"),
            new("B 項目ごとの属性取得", b ? hit : residual.HasValue ? "判定保留" : "未測定",
                b ? "一覧の残余と通常ファイルの LSTAT の余分な時間が同じ桁。" + caveat
                    : serverSlow && fileStat is null ? fewFiles
                    : "再読後の LSTAT、同じ範囲の深さ比較の両方が必要。"),
            new("C 少数件の READDIR", c ? hit : warm?.TypicalBatch <= 10 ? "観測された" : hasList ? "判定保留" : "未測定",
                c ? "少数件の応答が続き、先行発行で件/秒が上昇。" + caveat : "終端の端数を除く生の返却件数と速度比で評価。"),
            new("D 転送の飽和", e.PrefixMeasured ? "判定保留" : "未測定", "生成速度と実運転の滞留バイト数が必要。"),
            new("E 保存先・ウイルス対策", e.LocalMeasured ? "判定保留" : "未測定", "書き込み・flush・改名は未測定。"),
            new("F 一覧固有の処理・共有負荷", f ? hit : hasList ? "判定保留" : "未測定",
                serverSlow && fileStat is null ? fewFiles
                    : "名前整形・応答の転送や復号・共有負荷も一覧時間に含まれる。" + (f ? caveat : string.Empty))
        ];
        return new(residual, extrapolated, speedup, findings, Summarize(e, residual, speedup, serverSlow, b || f, a, c));
    }

    /// <summary>候補ごとの判定を、現地で最初に読む 1 行にまとめる。</summary>
    private static string Summarize(DiagnosisEvidence e, double? residual, double? speedup, bool serverSlow, bool split, bool a, bool c)
    {
        static string Ms(double? value) => value?.ToString("0.##", CultureInfo.InvariantCulture) ?? "—";
        if (e.ListingStalled)
        {
            return "READDIR の最初の応答が期限までに返らない。サーバー側の一覧生成が極端に遅いか、応答が届いていない (下の備考を参照)";
        }

        if (e.Warm is null)
        {
            return "判定できない (再読の一覧を測れていない)";
        }

        var parts = new List<string>();
        if (e.BaselineIncludesStat && residual >= 1)
        {
            parts.Add($"一覧が遅い (再読でも 1 件あたり {Ms(residual)} ms が基準の往復の外にある)。往復の基準が属性取得を含むため、サーバー側が遅いのか回線が遅いのかは断定しない");
        }
        else if (serverSlow)
        {
            parts.Add($"サーバー側の一覧生成が遅い (再読でも 1 件あたり {Ms(residual)} ms が往復の外にあり、先行発行でも速くならない。{(split ? "内訳は B・F" : "内訳の B・F は分けられていない")})");
        }
        else if (residual >= 1 && speedup is null)
        {
            parts.Add($"サーバー側の一覧生成が遅い可能性 (再読でも 1 件あたり {Ms(residual)} ms が往復の外にある。標本が少なく、先行発行との比較はできていない)");
        }

        if (c)
        {
            parts.Add(e.BaselineIncludesStat
                ? "少数件ずつの READDIR で、先行発行すると速くなる (C。往復の基準が属性取得を含むため、往復が支配的とは断定しない)"
                : "往復の回数が支配的 (少数件ずつの READDIR。C)");
        }

        if (a)
        {
            parts.Add("リンクの追跡 (A)");
        }

        if (parts.Count > 0)
        {
            return string.Join(" / ", parts);
        }

        if (e.RoundTripSamples < MinRoundTripSamples)
        {
            return $"判定できない (往復の基準の標本が {e.RoundTripSamples} 回で、{MinRoundTripSamples} 回に満たない)";
        }

        return residual < 1
            ? $"一覧の生成は遅くない (往復の外は 1 件あたり {Ms(residual)} ms)。転送 (D) と保存先 (E) は実運転の数字で確かめる"
            : "判定保留 (下の候補ごとの理由を参照)";
    }
}
