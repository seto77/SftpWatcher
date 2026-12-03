using SftpWatcher.Core.Sftp;

namespace SftpWatcher.Core;

/// <summary>
/// 早く見つける仕組みの詳しいログ: 切り替えの判断・名前の規則の変化・問い合わせの要約・名前だけの一覧の結果・安全網の一覧で予測の外から見つかった名前。
/// </summary>
/// <remarks>
/// 問い合わせ (名前の予測・名前だけの一覧・直近の確かめ直し) は 1 秒ごとに回るので、1 回ずつは書かず、
/// <see cref="QuerySummaryInterval"/> ごとに 1 行にまとめる (何も問い合わせていない間は書かない)。
/// </remarks>
internal sealed partial class FastDiscovery
{
    /// <summary>問い合わせの要約を書く間隔。</summary>
    internal static readonly TimeSpan QuerySummaryInterval = TimeSpan.FromMinutes(1);

    // 問い合わせの数 (並行して増える。要約を書くたびに 0 に戻す)。
    private int _predictRounds;
    private int _predictCandidates;
    private int _predictFound;
    private int _listingFound;
    private int _nameListings;
    private int _nameListingNames;
    private int _nameListingFresh;
    private long _nameListingTicks;
    private int _recentRechecks;
    private long _querySince;
    private bool _queryStarted;

    /// <summary>名前の規則の書き方 (変わったかを見るため。番号の進み具合は入れない)。</summary>
    private static string RulesText(NameRules rules) =>
        rules.Rules.Count == 0 ? "なし" : string.Join(" / ", rules.Rules.Select(r => $"{r.Describe()} (歩幅 {r.Step})"));

    /// <summary>走査の要約に添える 1 句 (動いていないうえ、一覧も速いなら null)。_gate を取る。</summary>
    internal string? DiagnosticBrief()
    {
        if (!PredictionEnabled && !NameListingEnabled)
        {
            return null;
        }

        lock (_gate)
        {
            if (!_active && _median <= EnterThreshold / 2 && !_broken)
            {
                return null;
            }

            return $"早く見つける仕組み: {ModeOf()} (一覧の中央値 {NameListingScript.Seconds(_median)} 秒、閾値 {NameListingScript.Seconds(EnterThreshold)} 秒、"
                + $"規則 {(_rules.Rules.Count == 0 ? "なし" : _rules.Describe())}、名前だけの一覧 {_nameState}{(_broken ? "、止めた" : string.Empty)})";
        }
    }

    /// <summary>問い合わせの要約を、間隔が過ぎていれば 1 行で書く (流れの 1 回分の終わりに呼ぶ)。</summary>
    private void MaybeLogQueries()
    {
        var now = _time.GetTimestamp();
        if (!_queryStarted)
        {
            _queryStarted = true;
            _querySince = now;
            return;
        }

        if (_time.GetElapsedTime(_querySince, now) < QuerySummaryInterval)
        {
            return;
        }

        var span = _time.GetElapsedTime(_querySince, now);
        _querySince = now;
        var rounds = Interlocked.Exchange(ref _predictRounds, 0);
        var candidates = Interlocked.Exchange(ref _predictCandidates, 0);
        var found = Interlocked.Exchange(ref _predictFound, 0);
        var listingFound = Interlocked.Exchange(ref _listingFound, 0);
        var listings = Interlocked.Exchange(ref _nameListings, 0);
        var names = Interlocked.Exchange(ref _nameListingNames, 0);
        var fresh = Interlocked.Exchange(ref _nameListingFresh, 0);
        var ticks = Interlocked.Exchange(ref _nameListingTicks, 0);
        var rechecks = Interlocked.Exchange(ref _recentRechecks, 0);
        if (rounds + listings + rechecks == 0)
        {
            return;
        }

        _log.Debug($"早く見つける仕組みの問い合わせ (直近 {span.TotalSeconds:0} 秒): 名前の予測 {rounds} 回で候補 {candidates} 件を問い合わせ、見つけた {found} 件"
            + (listings > 0
                ? $"。名前だけの一覧 {listings} 回 (平均 {DiagnosticText.Ms(TimeSpan.FromTicks(ticks / listings))}、名前 平均 {names / listings} 件、まだ追跡していない名前 {fresh} 件を問い合わせ、見つけた {listingFound} 件)"
                : string.Empty)
            + (rechecks > 0 ? $"。直近に取得した画像の確かめ直し {rechecks} 件" : string.Empty));
    }
}
