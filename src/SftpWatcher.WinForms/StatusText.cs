namespace SftpWatcher.WinForms;

/// <summary>
/// 小窓に出す文字の整形 (経過時間、大きさ、長いパスや名前の省略)。画面を持たない純粋な関数だけを置く。
/// </summary>
/// <remarks>
/// 省略は「どこを残すと取り違えに気付けるか」で決めている: 取得元はサーバーと末尾の課題・Run、保存先はドライブと末尾のフォルダ、
/// 画像の名前は末尾の番号と拡張子。幅は文字数ではなく、全角を 2・半角を 1 と数えた見た目の幅で測る。
/// </remarks>
public static partial class StatusText
{
    private const string Ellipsis = "…";

    public static string FormatBytes(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / (double)(1L << 30):F1} GB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):F0} MB",
        >= 1L << 10 => $"{bytes / (double)(1L << 10):F0} KB",
        _ => $"{bytes} B",
    };

    /// <summary>「6秒前」「1分24秒前」「2時間5分前」「3日前」のような経過の表示。負の値 (時計のずれ) は 0 秒として扱う。</summary>
    public static string FormatElapsed(TimeSpan elapsed)
    {
        if (elapsed < TimeSpan.Zero)
        {
            elapsed = TimeSpan.Zero;
        }

        var seconds = (long)elapsed.TotalSeconds;
        return seconds switch
        {
            < 60 => $"{seconds}秒前",
            < 3600 => $"{seconds / 60}分{seconds % 60}秒前",
            < 86400 => $"{seconds / 3600}時間{seconds % 3600 / 60}分前",
            < 86400 * 2 => $"1日{seconds % 86400 / 3600}時間前",
            _ => $"{seconds / 86400}日前",
        };
    }

    /// <summary>続いている時間 (「45 秒」「12 分」「4 時間 20 分」「2 日 3 時間」)。</summary>
    public static string FormatDuration(TimeSpan duration)
    {
        if (duration < TimeSpan.Zero)
        {
            duration = TimeSpan.Zero;
        }

        var seconds = (long)duration.TotalSeconds;
        return seconds switch
        {
            < 60 => $"{seconds} 秒",
            < 3600 => $"{seconds / 60} 分",
            < 86400 => $"{seconds / 3600} 時間 {seconds % 3600 / 60} 分",
            _ => $"{seconds / 86400} 日 {seconds % 86400 / 3600} 時間",
        };
    }

    /// <summary>
    /// 日付つきの時刻。今日のものは時刻だけ、それ以外は月日も付ける (前回の Run の時刻を、今日のものと取り違えないため)。
    /// </summary>
    public static string FormatClockTime(DateTime local, DateTime nowLocal) =>
        local.Date == nowLocal.Date ? local.ToString("HH:mm:ss") : local.ToString("M/d HH:mm");

    /// <summary>見た目の幅 (全角 2・半角 1)。</summary>
    public static int DisplayWidth(string text)
    {
        var width = 0;
        foreach (var c in text)
        {
            width += IsWide(c) ? 2 : 1;
        }

        return width;
    }

    // \u5168\u89D2\u3068\u3057\u3066\u6570\u3048\u308B\u306E\u306F\u3001\u304B\u306A\u30FB\u6F22\u5B57\u30FB\u5168\u89D2\u306E\u8A18\u53F7\u3002\u300C\u2026\u300D\u306A\u3069\u306E\u4E00\u822C\u306E\u8A18\u53F7 (U+2000 \u53F0) \u3068\u534A\u89D2\u30AB\u30CA\u306F\u3001\u534A\u89D2\u3068\u3057\u3066\u6570\u3048\u308B\u3002
    private static bool IsWide(char c) => c >= 0x1100 && c is not ((>= '\u2000' and <= '\u206F') or (>= '\uFF61' and <= '\uFF9F'));

    /// <summary>先頭から、見た目の幅が <paramref name="width"/> に収まるところまでを取る。</summary>
    private static string TakeWidth(string text, int width)
    {
        var used = 0;
        for (var i = 0; i < text.Length; i++)
        {
            used += IsWide(text[i]) ? 2 : 1;
            if (used > width)
            {
                return text[..i];
            }
        }

        return text;
    }

    /// <summary>末尾から、見た目の幅が <paramref name="width"/> に収まるところまでを取る。</summary>
    private static string TakeWidthFromEnd(string text, int width)
    {
        var used = 0;
        for (var i = text.Length - 1; i >= 0; i--)
        {
            used += IsWide(text[i]) ? 2 : 1;
            if (used > width)
            {
                return text[(i + 1)..];
            }
        }

        return text;
    }

    /// <summary>長い文字列の中央を「…」に置き換えて、見た目の幅を <paramref name="maxWidth"/> 以下にする。</summary>
    public static string EllipsizeMiddle(string text, int maxWidth)
    {
        if (DisplayWidth(text) <= maxWidth)
        {
            return text;
        }

        var room = Math.Max(2, maxWidth - 1);
        var tail = room / 2;
        return TakeWidth(text, room - tail) + Ellipsis + TakeWidthFromEnd(text, tail);
    }

    /// <summary>
    /// 長い画像の名前を、末尾の番号と拡張子を残して省略する (連番のどこまで取れたかが、省略しても読めるように)。
    /// </summary>
    public static string ShortenFileName(string name, int maxWidth)
    {
        if (DisplayWidth(name) <= maxWidth)
        {
            return name;
        }

        // 残す末尾: 拡張子と、その直前の数字の並び。
        var dot = name.LastIndexOf('.');
        var tailStart = dot > 0 ? dot : name.Length;
        while (tailStart > 0 && char.IsAsciiDigit(name[tailStart - 1]))
        {
            tailStart--;
        }

        var tail = name[tailStart..];
        var room = Math.Max(2, maxWidth - 1);
        if (DisplayWidth(tail) > room - 2)
        {
            // 番号と拡張子だけで幅を使い切る。先頭を少し残して、あとは末尾を優先する。
            return TakeWidth(name, 2) + Ellipsis + TakeWidthFromEnd(name, room - 2);
        }

        return TakeWidth(name, room - DisplayWidth(tail)) + Ellipsis + tail;
    }

    /// <summary>リモートのフォルダの、最後の名前 (Run の番号など)。ルートなら「/」。</summary>
    public static string RunName(string remoteDirectory)
    {
        var trimmed = remoteDirectory.Trim().TrimEnd('/');
        return trimmed.Length == 0 ? "/" : trimmed[(trimmed.LastIndexOf('/') + 1)..];
    }

    /// <summary>
    /// リモートのフォルダのパスの中にある、課題番号らしい名前 (年 4 桁 + A か B + 数字 4〜5 桁。例: <c>2026A8001</c>)。無ければ空。
    /// </summary>
    /// <remarks>
    /// 同じ番号の Run を取り違えないよう、最小表示で Run の番号に添える。パスの決まった位置 (最後から 2 番目など) を使うと、
    /// 施設のフォルダの構成によっては <c>run</c> のような、区別に使えない名前を出してしまうので、形で探す。
    /// それらしいものが無ければ、何も添えない (幅を、役に立たない文字に使わない)。
    /// </remarks>
    public static string ProposalName(string remoteDirectory)
    {
        var segments = remoteDirectory.Trim().Split('/', StringSplitOptions.RemoveEmptyEntries);

        // Run のフォルダそのもの (最後の名前) は除き、Run に近い方から探す。
        for (var i = segments.Length - 2; i >= 0; i--)
        {
            if (ProposalPattern().IsMatch(segments[i]))
            {
                return segments[i];
            }
        }

        return string.Empty;
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"^(?:19|20)\d{2}[ABab]\d{4,5}$", System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex ProposalPattern();

    /// <summary>
    /// 取得元 (サーバーとフォルダ) を、サーバーの名前と末尾の 2 階層 (課題と Run) を残して省略する。
    /// 例: <c>xhpcfep… / … / 2026A8001 / 123456</c>
    /// </summary>
    public static string ShortenRemote(string host, string path, int maxWidth)
    {
        var full = $"{host}:{path}";
        if (DisplayWidth(full) <= maxWidth)
        {
            return full;
        }

        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var dot = host.IndexOf('.');
        var shortHost = dot > 0 ? host[..dot] + Ellipsis : host;
        for (var keep = Math.Min(2, segments.Length); keep >= 1; keep--)
        {
            var middle = segments.Length > keep ? $" / {Ellipsis}" : string.Empty;
            var candidate = $"{shortHost}{middle} / {string.Join(" / ", segments[^keep..])}";
            if (DisplayWidth(candidate) <= maxWidth)
            {
                return candidate;
            }
        }

        // それでも収まらない (Run の名前そのものが長い)。末尾を優先して残す。
        var last = segments.Length > 0 ? segments[^1] : path;
        return EllipsizeMiddle($"{shortHost} / {Ellipsis} / {last}", maxWidth);
    }

    /// <summary>
    /// 保存先を、ドライブ (または共有名) と末尾の 2 階層を残して省略する。例: <c>D:\…\2026A8001\123456</c>
    /// </summary>
    public static string ShortenLocal(string path, int maxWidth)
    {
        if (DisplayWidth(path) <= maxWidth)
        {
            return path;
        }

        string root;
        try
        {
            root = Path.GetPathRoot(path) ?? string.Empty;
        }
        catch (ArgumentException)
        {
            root = string.Empty;
        }

        var rest = path[root.Length..].Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        var prefix = root.TrimEnd('\\', '/');
        for (var keep = Math.Min(2, rest.Length); keep >= 1; keep--)
        {
            var middle = rest.Length > keep ? $@"\{Ellipsis}" : string.Empty;
            var candidate = $@"{prefix}{middle}\{string.Join('\\', rest[^keep..])}";
            if (DisplayWidth(candidate) <= maxWidth)
            {
                return candidate;
            }
        }

        return EllipsizeMiddle(path, maxWidth);
    }
}
