using System.Globalization;

namespace SftpWatcher.Core;

/// <summary>
/// 名前の規則 1 つ: 頭の文字 + 番号 + 尾の文字 (例: <c>det_</c> + <c>018529</c> + <c>.img</c>)。
/// </summary>
/// <remarks>
/// 番号は、桁をそろえる (頭に 0 を詰める) 幅 <see cref="Width"/> で書く。幅を超えた番号は、そのままの桁で書く
/// (<c>img_9999</c> の次は <c>img_10000</c>)。番号の増え方 (<see cref="Step"/>) は、新しい方の番号の差から決める。
/// </remarks>
internal sealed class NameRule
{
    private readonly HashSet<long> _numbers = [];
    private readonly Dictionary<long, long> _holeSince = [];

    public NameRule(string prefix, string suffix, int width)
    {
        Prefix = prefix;
        Suffix = suffix;
        Width = width;
    }

    public string Prefix { get; }

    public string Suffix { get; }

    /// <summary>番号を書く最小の桁数 (頭に 0 を詰める)。詰めない規則では 1。</summary>
    public int Width { get; }

    /// <summary>いちばん大きい番号。</summary>
    public long Max { get; private set; } = -1;

    /// <summary>番号の増え方 (ふつうは 1)。</summary>
    public int Step { get; private set; } = 1;

    /// <summary>この規則に合う名前の数。</summary>
    public int Count => _numbers.Count;

    /// <summary>この規則に合う名前のうち、いちばん新しい更新日時 (規則の新しさの順位に使う)。</summary>
    public DateTime Newest { get; private set; } = DateTime.MinValue;

    /// <summary>番号から名前を作る。</summary>
    public string Format(long number) => Prefix + number.ToString(CultureInfo.InvariantCulture).PadLeft(Width, '0') + Suffix;

    /// <summary>名前がこの規則に合えば、その番号。</summary>
    public bool TryMatch(string name, out long number)
    {
        number = -1;
        if (name.Length <= Prefix.Length + Suffix.Length
            || !name.StartsWith(Prefix, StringComparison.Ordinal)
            || !name.EndsWith(Suffix, StringComparison.Ordinal))
        {
            return false;
        }

        var digits = name.AsSpan(Prefix.Length, name.Length - Prefix.Length - Suffix.Length);
        if (digits.Length > NameRules.MaxDigits || !IsDigits(digits) || !long.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out number))
        {
            return false;
        }

        // 書き方まで同じものだけ (桁のそろえ方が違う名前は、別のもの)。
        return string.Equals(Format(number), name, StringComparison.Ordinal);
    }

    /// <summary>番号を加える。</summary>
    public void Add(long number, DateTime modifiedUtc)
    {
        _numbers.Add(number);
        Max = Math.Max(Max, number);
        if (modifiedUtc > Newest)
        {
            Newest = modifiedUtc;
        }
    }

    public bool Contains(long number) => _numbers.Contains(number);

    /// <summary>番号の増え方を、新しい方の 32 件の差のうち、いちばん多いものに決める (同数なら小さい方。2 回以上現れなければ 1)。</summary>
    public void DecideStep()
    {
        var recent = _numbers.Order().TakeLast(33).ToArray();
        var counts = new Dictionary<long, int>();
        for (var i = 1; i < recent.Length; i++)
        {
            var diff = recent[i] - recent[i - 1];
            counts[diff] = counts.GetValueOrDefault(diff) + 1;
        }

        var best = counts.Where(pair => pair.Value >= 2 && pair.Key is > 0 and <= 1000)
            .OrderByDescending(pair => pair.Value).ThenBy(pair => pair.Key).Select(pair => pair.Key).FirstOrDefault();
        Step = best > 0 ? (int)best : 1;
    }

    /// <summary>
    /// 問い合わせる名前の候補: いちばん大きい番号の次から <paramref name="ahead"/> 件と、その手前の抜け (後から届くかもしれない番号) を
    /// <paramref name="holes"/> 件まで。抜けは、気付いてから <paramref name="holeAge"/> の間だけ問い合わせる (飛ばされた番号を問い合わせ続けない)。
    /// </summary>
    public IEnumerable<string> Candidates(int ahead, int holes, int holeWindow, TimeSpan holeAge, long now, long frequency)
    {
        if (Max < 0)
        {
            yield break;
        }

        for (var i = 1; i <= ahead; i++)
        {
            var next = Max + ((long)Step * i);
            if (next >= 0 && next.ToString(CultureInfo.InvariantCulture).Length <= NameRules.MaxDigits)
            {
                yield return Format(next);
            }
        }

        if (holes <= 0)
        {
            yield break;
        }

        // 抜けの見張り: 窓の外へ出たもの・埋まったものは忘れる。
        var low = Max - ((long)Step * holeWindow);
        foreach (var gone in _holeSince.Keys.Where(n => n <= low || n >= Max || _numbers.Contains(n)).ToArray())
        {
            _holeSince.Remove(gone);
        }

        var given = 0;
        for (var n = Max - Step; n > low && n >= 0 && given < holes; n -= Step)
        {
            if (_numbers.Contains(n))
            {
                continue;
            }

            if (!_holeSince.TryGetValue(n, out var since))
            {
                _holeSince[n] = since = now;
            }

            if (now - since <= (long)(holeAge.TotalSeconds * frequency))
            {
                given++;
                yield return Format(n);
            }
        }
    }

    /// <summary>画面とログ用の書き方 (例: <c>det_######.img</c>)。</summary>
    public string Describe() => Prefix + (Width >= 2 ? new string('#', Width) : "<番号>") + Suffix;

    internal static bool IsDigits(ReadOnlySpan<char> text)
    {
        foreach (var c in text)
        {
            if (c is < '0' or > '9')
            {
                return false;
            }
        }

        return text.Length > 0;
    }
}

/// <summary>
/// 手元に届いた (一覧で見えた) 名前から、名前の規則を学ぶ。規則に合わない名前は無視する (全体の一覧が拾う)。
/// </summary>
/// <remarks>
/// <para>
/// 名前の中の数字の並び (途切れない数字の列) ごとに、「その前の文字」と「その後の文字」が同じ名前を集める。
/// 集まりが <see cref="MinMembers"/> 件以上あり、桁のそろえ方に矛盾が無ければ、規則とする。
/// 頭の文字が違えば別の規則になる (2 台の検出器)。番号は、桁の数が増えてもよい (<c>img_9999</c> → <c>img_10000</c>)。
/// </para>
/// <para>
/// 規則は、合う名前の更新日時の新しい順に並べ、上位 <see cref="MaxRules"/> 個だけを使う。いちばん新しい規則より
/// <see cref="StaleAge"/> 以上古い規則は使わない (終わった実験の続きを問い合わせ続けない)。
/// </para>
/// </remarks>
internal sealed class NameRules
{
    /// <summary>規則とみなすのに必要な名前の数。</summary>
    public const int MinMembers = 3;

    /// <summary>番号として扱う桁数の上限 (long に収まる)。</summary>
    public const int MaxDigits = 18;

    /// <summary>使う規則の数の上限。</summary>
    public const int MaxRules = 4;

    /// <summary>いちばん新しい規則より、これだけ古い規則は使わない。</summary>
    public static readonly TimeSpan StaleAge = TimeSpan.FromHours(1);

    private NameRules(IReadOnlyList<NameRule> rules) => Rules = rules;

    /// <summary>使う規則 (新しい順)。</summary>
    public IReadOnlyList<NameRule> Rules { get; }

    public static NameRules Empty { get; } = new([]);

    /// <summary>名前 (と更新日時) から学ぶ。</summary>
    public static NameRules Learn(IEnumerable<(string Name, DateTime ModifiedUtc)> names)
    {
        var groups = new Dictionary<(string Prefix, string Suffix), Group>();
        foreach (var (name, modified) in names)
        {
            var i = 0;
            while (i < name.Length)
            {
                if (name[i] is < '0' or > '9')
                {
                    i++;
                    continue;
                }

                var start = i;
                while (i < name.Length && name[i] is >= '0' and <= '9')
                {
                    i++;
                }

                var length = i - start;
                if (length > MaxDigits)
                {
                    continue;
                }

                var key = (name[..start], name[i..]);
                if (!groups.TryGetValue(key, out var group))
                {
                    groups[key] = group = new Group();
                }

                group.Add(name.AsSpan(start, length), modified);
            }
        }

        var rules = new List<NameRule>();
        foreach (var ((prefix, suffix), group) in groups)
        {
            if (group.Members.Count < MinMembers || group.Width is not { } width)
            {
                continue;
            }

            var rule = new NameRule(prefix, suffix, width);
            foreach (var (number, modified) in group.Members)
            {
                rule.Add(number, modified);
            }

            rule.DecideStep();
            rules.Add(rule);
        }

        if (rules.Count == 0)
        {
            return Empty;
        }

        var ordered = rules.OrderByDescending(r => r.Newest).ThenByDescending(r => r.Count).ThenBy(r => r.Prefix, StringComparer.Ordinal).ToList();
        var newest = ordered[0].Newest;
        return new NameRules([.. ordered.Where(r => newest - r.Newest <= StaleAge).Take(MaxRules)]);
    }

    /// <summary>見つけた名前を、合う規則に加える (いちばん大きい番号を進める)。合う規則が無ければ false。</summary>
    public bool Note(string name, DateTime modifiedUtc)
    {
        var matched = false;
        foreach (var rule in Rules)
        {
            if (rule.TryMatch(name, out var number))
            {
                rule.Add(number, modifiedUtc);
                matched = true;
            }
        }

        return matched;
    }

    /// <summary>画面とログ用の書き方 (例: 「det_######.img ほか 1 種類」)。</summary>
    public string Describe() => Rules.Count switch
    {
        0 => "規則なし",
        1 => Rules[0].Describe(),
        _ => $"{Rules[0].Describe()} ほか {Rules.Count - 1} 種類",
    };

    private sealed class Group
    {
        private int _padded = -1;
        private bool _conflict;
        private int _shortest = int.MaxValue;
        private int _shortestUnpadded = int.MaxValue;

        public Dictionary<long, DateTime> Members { get; } = [];

        /// <summary>桁のそろえ方 (矛盾していれば null)。</summary>
        public int? Width
        {
            get
            {
                if (_conflict)
                {
                    return null;
                }

                if (_padded > 0)
                {
                    // 0 を詰めた名前の桁より短い、詰めていない名前があれば矛盾 (img_7 と img_0008 が混ざっている)。
                    return _shortestUnpadded < _padded ? null : _padded;
                }

                // 0 を詰めた名前が無い。いちばん短い桁を幅にする (それより上の番号は、どちらの書き方でも同じ)。
                return _shortest == int.MaxValue ? null : _shortest;
            }
        }

        public void Add(ReadOnlySpan<char> digits, DateTime modified)
        {
            if (!long.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var number))
            {
                return;
            }

            if (digits.Length > 1 && digits[0] == '0')
            {
                if (_padded < 0)
                {
                    _padded = digits.Length;
                }
                else if (_padded != digits.Length)
                {
                    _conflict = true;
                }
            }
            else
            {
                _shortestUnpadded = Math.Min(_shortestUnpadded, digits.Length);
            }

            _shortest = Math.Min(_shortest, digits.Length);
            Members[number] = Members.TryGetValue(number, out var known) && known > modified ? known : modified;
        }
    }
}
