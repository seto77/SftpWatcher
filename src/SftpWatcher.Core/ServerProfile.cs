using System.Globalization;

namespace SftpWatcher.Core;

/// <summary>一覧取得 1 回ぶんの計測 (一覧そのものだけ。リンクの先の問い合わせや、種別不明の確認は含まない)。</summary>
public sealed record ListingMeasurement
{
    /// <summary>データを返した応答の回数 (終端を知らせる応答は数えない)。公開 API による逐次の列挙では分からないので 0。</summary>
    public int Responses { get; init; }

    /// <summary>サーバーが返した項目数 ("." と ".."、対象外の名前も含む)。</summary>
    public int Entries { get; init; }

    /// <summary>最後のデータ応答に入っていた項目数 (端数。平均からは除く)。</summary>
    public int LastResponseEntries { get; init; }

    /// <summary>OPENDIR の往復時間 (サーバーまでの往復の基準に使う)。分からなければ null。</summary>
    public TimeSpan? OpenRoundTrip { get; init; }

    /// <summary>一覧を始めてから、最初のデータ応答が届くまでの時間。分からなければ null。</summary>
    public TimeSpan? FirstResponse { get; init; }

    /// <summary>一覧を始めてから、終端まで読み終えるまでの時間。</summary>
    public TimeSpan Total { get; init; }

    /// <summary>READDIR の先行発行で行われたか。</summary>
    public bool Pipelined { get; init; }

    /// <summary>実際に同時に出していた READDIR の最大数 (逐次なら 1)。</summary>
    public int Depth { get; init; }

    /// <summary>1 応答あたりの平均件数。最後の応答は端数なので除く (応答が 1 回だけならその件数、分からなければ 0)。</summary>
    public double AverageEntriesPerResponse => Responses switch
    {
        >= 2 => (Entries - LastResponseEntries) / (double)(Responses - 1),
        1 => Entries,
        _ => 0,
    };
}

/// <summary>一覧取得の計測から見た、サーバーの性質。</summary>
public enum ServerProfileKind
{
    /// <summary>判定できない (項目が少なすぎる、計測がまだ無い)。</summary>
    Undetermined,

    /// <summary>通常。</summary>
    Normal,

    /// <summary>
    /// 一覧の取得に時間がかかっている (往復の回数では説明できない時間がかかっている)。
    /// サーバーが一覧を作るのが遅いのか、回線が混んでいるのかは、計測からは決められない。
    /// </summary>
    SlowListing,

    /// <summary>サーバーが 1 回の応答で少しずつしか返さない。</summary>
    SmallBatches,

    /// <summary>回線の往復が長い。</summary>
    LongRoundTrip,
}

/// <summary>
/// サーバーの判定。計測だけから決まる純粋な計算で、画像の形式やサーバーの種類の名前には依存しない。
/// </summary>
/// <remarks>
/// 複数の性質が同時に当てはまることがある (往復が長く、しかも少しずつしか返さない、など) ので、性質ごとの真偽を持つ。
/// <see cref="Kind"/> は、文にするときの代表 (少しずつ → 作るのが遅い → 往復が長い → 通常 の順)。
/// </remarks>
public sealed record ServerProfile
{
    /// <summary>「少しずつしか返さない」とみなす、1 応答あたりの平均件数の上限。</summary>
    public const double SmallBatchEntries = 10;

    /// <summary>「少しずつしか返さない」と判定するのに必要な、データ応答の回数。</summary>
    public const int SmallBatchResponses = 3;

    /// <summary>「一覧を作るのが遅い」とみなす、1 件あたりの時間の下限 (1 万件で 10 秒)。</summary>
    public static readonly TimeSpan SlowPerEntry = TimeSpan.FromMilliseconds(1);

    /// <summary>「一覧を作るのが遅い」と判定するとき、往復で説明できる時間 (応答の回数 × 往復時間) が全体に占めてよい割合の上限。</summary>
    public const decimal SlowRoundTripShare = 0.3m;

    /// <summary>1 件あたりの時間を論じるのに必要な項目数 (これより少ないと、固定の手間が支配して意味を持たない)。</summary>
    public const int MinimumEntries = 100;

    /// <summary>「回線の往復が長い」とみなす往復時間の下限。</summary>
    public static readonly TimeSpan LongRoundTripThreshold = TimeSpan.FromMilliseconds(100);

    public ServerProfileKind Kind { get; init; }

    public bool SlowListing { get; init; }

    public bool SmallBatches { get; init; }

    public bool LongRoundTrip { get; init; }

    /// <summary>判定に使った計測。</summary>
    public ListingMeasurement? Listing { get; init; }

    /// <summary>判定に使った往復時間 (走査をまたいだ最小値)。</summary>
    public TimeSpan? RoundTrip { get; init; }

    /// <summary>
    /// 一覧の取得に時間がかかっている (1 件あたり 1 ms 以上) が、往復時間か応答の回数を計測できないので、原因を判定できない。
    /// 公開 API による逐次の列挙のときに起きる。「通常」とは表示しないが、原因が分からないので、自動の調整の根拠にもしない
    /// (<see cref="SlowListing"/> は false のまま)。
    /// </summary>
    public bool UnexplainedSlowListing { get; init; }

    /// <summary>1 万件あたりの一覧の時間 (この走査の実測からの換算)。項目が無ければ null。</summary>
    public TimeSpan? PerTenThousand => Listing is { Entries: > 0 } listing
        ? TimeSpan.FromTicks((long)(listing.Total.Ticks * (10000.0 / listing.Entries)))
        : null;

    /// <summary>計測から判定する。</summary>
    /// <param name="listing">直近の一覧取得の計測。無ければ判定できない。</param>
    /// <param name="roundTrip">サーバーまでの往復時間の基準 (OPENDIR の往復の、走査をまたいだ最小値)。分からなければ null。</param>
    public static ServerProfile Classify(ListingMeasurement? listing, TimeSpan? roundTrip)
    {
        if (listing is null)
        {
            return new ServerProfile { Kind = ServerProfileKind.Undetermined, RoundTrip = roundTrip };
        }

        var longRoundTrip = roundTrip is { } rtt && rtt >= LongRoundTripThreshold;

        // 少しずつ: 端数を除いた平均が 10 件以下の応答が、3 回以上続いた。
        var smallBatches = listing.Responses >= SmallBatchResponses
            && listing.AverageEntriesPerResponse is > 0 and <= SmallBatchEntries;

        // 作るのが遅い: 1 件あたり 1 ms 以上かかり、しかも往復の回数ではその時間を説明できない。
        // 往復時間か応答の回数が分からないとき (公開 API による逐次の列挙) は、説明できないとは言い切れないので判定しない。
        var slow = false;
        if (listing.Entries >= MinimumEntries && listing.Responses > 0 && roundTrip is { } known
            && listing.Total.Ticks >= SlowPerEntry.Ticks * (long)listing.Entries)
        {
            // 境目で丸めの誤差に左右されないよう、10 進で比べる。
            var explained = (decimal)known.Ticks * listing.Responses;
            slow = explained <= listing.Total.Ticks * SlowRoundTripShare;
        }

        // 時間はかかっているが、説明に要る計測 (往復時間・応答の回数) が無い。原因は決めずに、時間がかかっていることだけを伝える。
        var unexplained = listing.Entries >= MinimumEntries
            && listing.Total.Ticks >= SlowPerEntry.Ticks * (long)listing.Entries
            && (listing.Responses <= 0 || roundTrip is null);

        return new ServerProfile
        {
            Kind = KindOf(smallBatches, slow, longRoundTrip, unexplained, listing),
            UnexplainedSlowListing = unexplained,
            SlowListing = slow,
            SmallBatches = smallBatches,
            LongRoundTrip = longRoundTrip,
            Listing = listing,
            RoundTrip = roundTrip,
        };
    }

    private static ServerProfileKind KindOf(bool smallBatches, bool slow, bool longRoundTrip, bool unexplainedSlow, ListingMeasurement listing) =>
        smallBatches ? ServerProfileKind.SmallBatches
        : slow ? ServerProfileKind.SlowListing
        : longRoundTrip ? ServerProfileKind.LongRoundTrip
        : unexplainedSlow ? ServerProfileKind.Undetermined
        : listing.Entries >= MinimumEntries ? ServerProfileKind.Normal
        : ServerProfileKind.Undetermined;

    /// <summary>
    /// 「時間がかかっている」「少しずつしか返さない」を、呼び出し側が確かめた値 (何回か続けて観測したもの) に置き換えた判定。
    /// 1 回の計測だけでは決めない性質を、計測の数字はそのままに差し替えるために使う。
    /// </summary>
    public ServerProfile WithConfirmed(bool slowListing, bool smallBatches) =>
        Listing is null
            ? this
            : this with
            {
                SlowListing = slowListing,
                SmallBatches = smallBatches,
                Kind = KindOf(smallBatches, slowListing, LongRoundTrip, UnexplainedSlowListing, Listing),
            };

    /// <summary>判定を 1 行の文にする (ログと画面用)。</summary>
    /// <param name="links">直近の走査で対象になったシンボリックリンクの件数。</param>
    /// <param name="discoveryDelay">新しい画像が見つかるまでの最大の時間の見積もり (一覧の取得に時間がかかっているときに添える)。</param>
    public string Describe(int links = 0, TimeSpan? discoveryDelay = null)
    {
        var c = CultureInfo.InvariantCulture;
        var facts = new List<string>();
        if (PerTenThousand is { } scaled && Listing is { } listing)
        {
            facts.Add(listing.Entries >= MinimumEntries
                ? string.Create(c, $"1 万件の一覧 {Seconds(scaled)} 秒")
                : string.Create(c, $"{listing.Entries:N0} 件の一覧 {Seconds(listing.Total)} 秒"));
            if (listing.Responses > 0)
            {
                facts.Add(string.Create(c, $"1 応答 {listing.AverageEntriesPerResponse:0.#} 件"));
            }
        }

        if (RoundTrip is { } rtt)
        {
            facts.Add(string.Create(c, $"往復 {rtt.TotalMilliseconds:0} ms"));
        }

        facts.Add(string.Create(c, $"リンク {links:N0} 件"));
        var detail = string.Join("、", facts);
        var delay = discoveryDelay is { } wait ? string.Create(c, $"。新しい画像の発見まで最大約 {wait.TotalSeconds:0} 秒かかります") : string.Empty;
        var also = new List<string>();
        if (Kind != ServerProfileKind.SlowListing && SlowListing)
        {
            also.Add("一覧の取得にも時間がかかる");
        }

        if (Kind != ServerProfileKind.LongRoundTrip && LongRoundTrip)
        {
            also.Add("回線の往復も長い");
        }

        var extra = also.Count > 0 ? "・" + string.Join("・", also) : string.Empty;
        return Kind switch
        {
            ServerProfileKind.Normal => $"サーバーの判定: 通常 ({detail})",
            ServerProfileKind.SlowListing => $"サーバーの判定: 一覧の取得に時間がかかっています{extra} (サーバー側か、回線の混雑。{detail}){delay}",
            ServerProfileKind.SmallBatches => $"サーバーの判定: 少しずつしか返さない{extra} ({detail}){delay}",
            ServerProfileKind.LongRoundTrip => $"サーバーの判定: 回線の往復が長い ({detail})",
            _ when UnexplainedSlowListing =>
                $"サーバーの判定: 原因は判定できませんが、一覧の取得に時間がかかっています (往復時間か応答の回数を計測できない一覧の方式のため。{detail}){delay}",
            _ => $"サーバーの判定: 判定できません (項目が少なすぎます。{detail})",
        };

        static string Seconds(TimeSpan span) =>
            span.TotalSeconds >= 10 ? span.TotalSeconds.ToString("0", CultureInfo.InvariantCulture) : span.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture);
    }
}
