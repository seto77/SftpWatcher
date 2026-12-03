using System.Globalization;
using SftpWatcher.Core.Sftp;

namespace SftpWatcher.Core;

/// <summary>新しい画像を早く見つける仕組みの、いまの使い方。</summary>
public enum FastDiscoveryMode
{
    /// <summary>使っていない (一覧の取得が速い。ふつうの走査だけ)。</summary>
    Off,

    /// <summary>一覧に時間がかかるので、名前の規則から次の名前を予測して、個別に問い合わせている。</summary>
    Prediction,

    /// <summary>一覧に時間がかかるので、サーバーで名前だけの一覧を取り、新しい名前だけを問い合わせている (名前の予測も併用)。</summary>
    NameListing,

    /// <summary>一覧に時間がかかっているが、名前を予測できない (規則が無い・当たらない・まだ 1 枚も当たっていない)。全体の一覧をふつうの間隔で続けている (予測は続ける)。</summary>
    SlowWithoutShortcut,
}

/// <summary>画面に出す、新しい画像を早く見つける仕組みの状態。</summary>
/// <param name="Mode">いまの使い方。</param>
/// <param name="Text">いまの使い方と理由 (使っていなければ null)。名前の予測か名前だけの一覧を使っている間は、<see cref="WatcherStatus.Adjustments"/> にも同じ文が入る。</param>
/// <param name="NameListingProbe">名前だけの一覧 (サーバーでのコマンド) を、監視の初めに試した結果 (試していなければ null)。</param>
public sealed record FastDiscoveryStatus(FastDiscoveryMode Mode, string? Text, string? NameListingProbe);

/// <summary>新しい画像を早く見つける仕組みの、切り替えの閾値などの値 (試験から差し替えられる)。</summary>
internal sealed record FastDiscoveryTuning
{
    public static FastDiscoveryTuning Default { get; } = new();

    /// <summary>入れる・戻すの判断に使う、直近の全体の一覧の回数 (中央値を取る)。</summary>
    public int Samples { get; init; } = 3;

    /// <summary>入れる: 一覧の時間の中央値が、監視の間隔のこの割合を超えたとき。</summary>
    public double EnterShareOfInterval { get; init; } = 0.5;

    /// <summary>入れる閾値の下限。</summary>
    public TimeSpan EnterMinimum { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>戻す: 一覧の時間の中央値がこれを下回る状態が、<see cref="CalmScans"/> 回続いたとき。</summary>
    public TimeSpan CalmBelow { get; init; } = TimeSpan.FromSeconds(1);

    public int CalmScans { get; init; } = 10;

    /// <summary>安全網の全体の一覧の間隔 (始まりから次の始まりまで): この値と、直近の一覧の時間 × <see cref="SafetyNetFactor"/> の長い方。</summary>
    public TimeSpan SafetyNetMinimum { get; init; } = TimeSpan.FromSeconds(60);

    public double SafetyNetFactor { get; init; } = 3;

    /// <summary>名前の予測と問い合わせを繰り返す間隔。</summary>
    public TimeSpan Tick { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>規則 1 つにつき、いちばん大きい番号の次から問い合わせる件数。</summary>
    public int Ahead { get; init; } = 3;

    /// <summary>番号の抜け (後から届くかもしれない番号) を問い合わせる件数 (新しい方の規則 2 つだけ)。</summary>
    public int Holes { get; init; } = 2;

    /// <summary>抜けを探す範囲 (いちばん大きい番号の手前の、この数の番号)。</summary>
    public int HoleWindow { get; init; } = 8;

    /// <summary>1 つの抜けを問い合わせ続ける時間。</summary>
    public TimeSpan HoleAge { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>同時に出す問い合わせの数。</summary>
    public int Concurrency { get; init; } = 8;

    /// <summary>名前だけの一覧を使う条件: その時間が、全体の一覧の時間のこの割合以下。</summary>
    public double NameListingShare { get; init; } = 0.5;

    /// <summary>名前だけの一覧の間隔: この値と、直近の名前だけの一覧の時間 × <see cref="NameListingDutyFactor"/> の長い方。</summary>
    public TimeSpan NameListingMinimumGap { get; init; } = TimeSpan.FromSeconds(2);

    public double NameListingDutyFactor { get; init; } = 3;

    /// <summary>名前だけの一覧で見つけた新しい名前を、1 回で問い合わせる上限 (残りは次の回か、全体の一覧で)。</summary>
    public int NameListingProbeLimit { get; init; } = 256;

    /// <summary>名前だけの一覧と全体の一覧の名前の違いが、この数を超えたら、照合せずに「合わない」とする。</summary>
    public int VerifyDifferenceLimit { get; init; } = 256;

    /// <summary>名前だけの一覧の期限と上限。</summary>
    public NameListingLimits Limits { get; init; } = NameListingLimits.Default;

    /// <summary>名前だけの一覧に出たのに、通常のファイルとして問い合わせられなかった名前を、問い合わせ直さない時間。</summary>
    public TimeSpan NegativeFor { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>全体の一覧の間隔を空けている間に確かめ直す、取得済みの画像: 新しい順のこの件数と、取得から <see cref="RecheckWithin"/> 以内のもの。</summary>
    public int RecheckNewest { get; init; } = 32;

    public TimeSpan RecheckWithin { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>1 回に確かめ直す上限。</summary>
    public int RecheckLimit { get; init; } = 128;

    /// <summary>
    /// 間隔を空けている間の安全網の一覧で、先に出しておく READDIR の上限 (サーバー側で一覧を作るのが遅いと判定しているときだけ)。
    /// サーバー (OpenSSH の sftp-server も) は 1 本の SFTP セッションの要求を順に処理するので、READDIR を 16 本先に出しておくと、
    /// 名前の問い合わせ (STAT) や完成の確認は、その全部の後ろで待たされる (1 万件・1 件 5 ms の試験で、最大 40 秒あまり)。
    /// サーバー側が遅いときは先に出しても一覧は速くならないので、2 本に抑える。
    /// </summary>
    public int StretchedListingDepth { get; init; } = 2;

    /// <summary>
    /// 全体の一覧で新しく見えた画像のうち、早く見つける仕組みが先に見つけていたものが、この割合に満たなければ「予測が当たらない」とする
    /// (全体の一覧の間隔を空けない)。
    /// </summary>
    public double HitShare { get; init; } = 0.5;
}

/// <summary>
/// 一覧の取得に時間がかかるサーバーで、新しい画像を早く見つける (道 1: 名前の予測、道 2: 名前だけの一覧)。
/// </summary>
/// <remarks>
/// <para>
/// <b>いつ動くか</b>: 直近 3 回の全体の一覧 (READDIR) の時間の中央値が、監視の間隔の半分 (下限 2 秒) を超えたときだけ
/// (2 回しかないうちは、短い方。1 回だけの遅れでは入れない)。中央値が 1 秒を下回る状態が 10 回続いたら戻す。
/// ふつうのサーバーでは、何も問い合わせない (監視の初めに 1 回だけ、名前だけの一覧を試すほかは)。
/// </para>
/// <para>
/// <b>足すだけ</b>: 予測や名前だけの一覧から、「無い」「消えた」とは決めない。見つけた画像は、一覧で見つけたものと同じ経路
/// (<see cref="FileStateTracker.Observe"/>) で追跡に足し、完成の確認は個別確認 (<c>ConfirmLoopAsync</c>) がそのまま行う。
/// </para>
/// <para>
/// <b>安全網</b>: 全体の一覧は止めない。どちらかの道が効いているあいだは、間隔を「60 秒と直近の一覧の時間 × 3 の長い方」に空けて続ける
/// (番号の飛び・順不同・別の規則の名前・消えたファイル・サーバー側の更新は、ここで拾う)。その間は、取得済みの画像の見張りが遅れるので、
/// 直近に取得したもの (新しい順 32 件と、取得から 2 分以内のもの) を、監視の間隔ごとに個別に確かめ直す。
/// 予測が当たらない (全体の一覧で新しく見えた画像の半分以上を、先に見つけていない) ときや、規則が無いとき、
/// 動き始めてから名前の予測でまだ 1 枚も見つけていないときは、間隔を空けない (規則に合わない名前の画像を、空けた間隔の分だけ待たせないため)。
/// </para>
/// <para>
/// <b>名前だけの一覧</b>: 監視の初めの接続で、最初の全体の一覧の直後に 1 回だけ試し、全体の一覧の名前と合うことを確かめる
/// (結果は、この監視の間おぼえる。再接続のたびには試さない)。使うのは、その時間が全体の一覧の半分以下のときだけ
/// (コマンドのたびにログイン用のシェルの準備が走り、時間のかかるサーバーがあるため)。使えていたのに後で失敗したら、
/// この監視の間は使わない。
/// </para>
/// </remarks>
internal sealed partial class FastDiscovery
{
    private readonly WatchOptions _options;
    private readonly FileStateTracker _tracker;
    private readonly FileNameFilter _filter;
    private readonly IWatcherLog _log;
    private readonly TimeProvider _time;
    private readonly string _directory;
    private readonly Func<string, string> _pathOf;
    private readonly Func<RemoteEntry, bool, string, ObserveOutcome> _observe;
    private readonly Action<string, ObserveOutcome> _report;
    private readonly Func<ISftpSession, string, CancellationToken, Task<RemoteEntry?>> _currentAttributes;
    private readonly Action<string, string?> _setAdjustment;
    private readonly object _gate = new();

    // 判定の材料。
    private readonly List<TimeSpan> _listingTimes = [];
    private TimeSpan _median;
    private TimeSpan _lastListing;
    private bool _active;
    private int _calmStreak;

    // 道 1: 名前の規則。
    private NameRules _rules = NameRules.Empty;
    private HashSet<string>? _previousNames;
    private readonly Dictionary<string, long> _discoveredAt = new(StringComparer.Ordinal);
    private bool _predictionMisses;

    // 動き始めてから、名前の予測で新しい画像を 1 枚でも見つけたか (見つけるまでは、全体の一覧の間隔を空けない)。
    private bool _predictionProven;

    // 直近の全体の一覧に、サブフォルダがあったか。この仕組みが探せるのは取得元の直下の名前だけなので、サブフォルダの中の新しい画像は
    // 全体の一覧でしか見つからない。そのあいだは全体の一覧の間隔を空けない (2026-12-03、codex2 s1 B4)。
    private bool _subfolders;

    // 道 2: 名前だけの一覧。
    private NameListingState _nameState = NameListingState.NotTried;
    private NameListingCommand _nameCommand;
    private readonly List<TimeSpan> _nameTimes = [];
    private IReadOnlyList<RemoteEntry>? _verifyAgainst;
    private long _nextNameListingAt;
    private string? _probeNote;
    private readonly Dictionary<string, long> _negative = new(StringComparer.Ordinal);

    private long _nextRecheckAt;
    private FastDiscoveryStatus _status = new(FastDiscoveryMode.Off, null, null);
    private FastDiscoveryMode _loggedMode = FastDiscoveryMode.Off;
    private bool _brokenLogged;
    private bool _broken;

    private enum NameListingState
    {
        NotTried,
        Usable,
        Unusable,
    }

    public FastDiscovery(
        WatchOptions options,
        FileStateTracker tracker,
        IWatcherLog log,
        TimeProvider time,
        string directory,
        Func<string, string> pathOf,
        Func<RemoteEntry, bool, string, ObserveOutcome> observe,
        Action<string, ObserveOutcome> report,
        Func<ISftpSession, string, CancellationToken, Task<RemoteEntry?>> currentAttributes,
        Action<string, string?> setAdjustment)
    {
        _options = options;
        _tracker = tracker;
        _filter = new FileNameFilter(options.FilePattern);
        _log = log;
        _time = time;
        _directory = directory;
        _pathOf = pathOf;
        _observe = observe;
        _report = report;
        _currentAttributes = currentAttributes;
        _setAdjustment = setAdjustment;
    }

    /// <summary>閾値などの値 (試験から差し替える)。</summary>
    public FastDiscoveryTuning Tuning { get; set; } = FastDiscoveryTuning.Default;

    private bool PredictionEnabled => _options.PredictNamesWhenListingSlow;

    private bool NameListingEnabled => _options.NameOnlyListingWhenSlow;

    /// <summary>画面に出す状態。</summary>
    public FastDiscoveryStatus Status
    {
        get
        {
            lock (_gate)
            {
                return _status;
            }
        }
    }

    /// <summary>いまの使い方。</summary>
    public FastDiscoveryMode Mode => Status.Mode;

    /// <summary>入れる閾値: 監視の間隔の半分 (下限 2 秒)。</summary>
    public TimeSpan EnterThreshold
    {
        get
        {
            var share = TimeSpan.FromTicks((long)(_options.ScanInterval.Ticks * Tuning.EnterShareOfInterval));
            return share > Tuning.EnterMinimum ? share : Tuning.EnterMinimum;
        }
    }

    /// <summary>
    /// 次の全体の一覧で、項目 (名前・種類・日時) を集めて渡してほしいか。ふつうのサーバーでは、監視の初めの 1 回 (名前だけの一覧を試す照合用) だけ。
    /// </summary>
    public bool WantsListingEntries
    {
        get
        {
            if (_broken || (!PredictionEnabled && !NameListingEnabled))
            {
                return false;
            }

            lock (_gate)
            {
                return (NameListingEnabled && _nameState == NameListingState.NotTried && _verifyAgainst is null)
                    || _active
                    || _lastListing > EnterThreshold / 2
                    || _median > EnterThreshold / 2;
            }
        }
    }

    /// <summary>早く見つける仕組みが効いていて、全体の一覧の間隔を空けているか。</summary>
    public bool Stretching
    {
        get
        {
            lock (_gate)
            {
                return IsStretching();
            }
        }
    }

    private bool IsStretching() => _active && !_broken && ModeOf() is FastDiscoveryMode.Prediction or FastDiscoveryMode.NameListing;

    private bool _depthLimited;

    /// <summary>
    /// 次の全体の一覧で先に出しておく READDIR の数。間隔を空けていて、しかもサーバー側で一覧を作るのが遅いと判定しているときだけ、
    /// <see cref="FastDiscoveryTuning.StretchedListingDepth"/> に抑える (名前の問い合わせを、一覧の要求の後ろで長く待たせないため)。
    /// 往復の長さが原因で遅いときは、抑えると一覧がさらに遅くなるので、抑えない。
    /// </summary>
    /// <param name="depth">ふつうに使う深さ。</param>
    /// <param name="serverSlow">サーバー側で一覧を作るのが遅いと判定しているか (<see cref="ServerProfile.SlowListing"/>)。</param>
    public int ListingDepth(int depth, bool serverSlow)
    {
        string? changed = null;
        int result;
        lock (_gate)
        {
            var limit = IsStretching() && serverSlow && Tuning.StretchedListingDepth >= 1 && depth > Tuning.StretchedListingDepth;
            if (limit != _depthLimited)
            {
                _depthLimited = limit;
                changed = UpdateStatus(null);
            }

            result = limit ? Tuning.StretchedListingDepth : depth;
        }

        if (changed is not null)
        {
            _log.Info(changed);
        }

        return result;
    }

    /// <summary>安全網の全体の一覧の間隔 (始まりから次の始まりまで)。</summary>
    public TimeSpan SafetyNetInterval
    {
        get
        {
            lock (_gate)
            {
                return SafetyNet();
            }
        }
    }

    private TimeSpan SafetyNet()
    {
        var scaled = TimeSpan.FromTicks((long)(_lastListing.Ticks * Tuning.SafetyNetFactor));
        return scaled > Tuning.SafetyNetMinimum ? scaled : Tuning.SafetyNetMinimum;
    }

    /// <summary>
    /// 走査の後の待ち時間を、安全網の間隔に合わせて延ばす (効いていなければ、そのまま)。
    /// </summary>
    /// <param name="normal">ふつうの待ち。</param>
    /// <param name="scanDuration">直前の走査の時間。</param>
    public TimeSpan StretchWait(TimeSpan normal, TimeSpan scanDuration)
    {
        lock (_gate)
        {
            if (!IsStretching())
            {
                return normal;
            }

            var wait = SafetyNet() - scanDuration;
            return wait > normal ? wait : normal;
        }
    }

    /// <summary>
    /// 全体の一覧を最後まで読めたときに呼ぶ (走査の流れから)。
    /// </summary>
    /// <param name="entries">一覧の項目 (<see cref="WantsListingEntries"/> が true だったときだけ。"." と ".." を含んでよい)。</param>
    /// <param name="listingTime">一覧 1 回分の列挙にかかった時間。</param>
    /// <param name="subfolders">その一覧で、サブフォルダの中も読んだか (読もうとしたか)。</param>
    public void ListingCompleted(IReadOnlyList<RemoteEntry>? entries, TimeSpan listingTime, bool subfolders = false)
    {
        if (!PredictionEnabled && !NameListingEnabled)
        {
            return;
        }

        string? logLine = null;
        string? decision = null;
        string? rulesChange = null;
        string? misses = null;
        lock (_gate)
        {
            _subfolders = subfolders;
            _lastListing = listingTime;
            _listingTimes.Add(listingTime);
            while (_listingTimes.Count > Math.Max(1, Tuning.Samples))
            {
                _listingTimes.RemoveAt(0);
            }

            _median = Median(_listingTimes);
            var wasActive = _active;
            if (!_active)
            {
                if (_listingTimes.Count >= Math.Min(2, Tuning.Samples) && _median > EnterThreshold)
                {
                    _active = true;
                    _calmStreak = 0;
                    _predictionMisses = false;
                    _predictionProven = false;
                    decision = $"早く見つける仕組みに入ります: 一覧 {NameListingScript.Seconds(listingTime)} 秒、直近 {_listingTimes.Count} 回の中央値 {NameListingScript.Seconds(_median)} 秒 > 閾値 {NameListingScript.Seconds(EnterThreshold)} 秒"
                        + $" (名前の予測 {(PredictionEnabled ? "使う" : "使わない設定")}、名前だけの一覧 {(NameListingEnabled ? _nameState.ToString() : "使わない設定")})";
                }
            }
            else
            {
                _calmStreak = _median < Tuning.CalmBelow ? _calmStreak + 1 : 0;
                if (_calmStreak >= Tuning.CalmScans)
                {
                    _active = false;
                    _calmStreak = 0;
                    decision = $"早く見つける仕組みをやめます: 直近 {_listingTimes.Count} 回の中央値 {NameListingScript.Seconds(_median)} 秒 < {Tuning.CalmBelow.TotalSeconds:0.#} 秒が {Tuning.CalmScans} 回続いた";
                }
            }

            if (entries is not null)
            {
                var names = new HashSet<string>(StringComparer.Ordinal);
                var learn = new List<(string, DateTime)>();
                foreach (var entry in entries)
                {
                    if (entry.Kind is RemoteEntryKind.Directory or RemoteEntryKind.Other || !_filter.IsMatch(entry.Name))
                    {
                        continue;
                    }

                    names.Add(entry.Name);
                    learn.Add((entry.Name, entry.LastWriteTimeUtc));
                }

                if (_active && wasActive && _previousNames is not null)
                {
                    // 全体の一覧で新しく見えた画像のうち、早く見つける仕組みが先に見つけていたものの割合 (半分に満たなければ「当たらない」)。
                    var fresh = names.Where(name => !_previousNames.Contains(name)).ToList();
                    if (fresh.Count > 0)
                    {
                        var hits = fresh.Count(_discoveredAt.ContainsKey);
                        _predictionMisses = hits < fresh.Count * Tuning.HitShare;
                        if (hits < fresh.Count)
                        {
                            var outside = fresh.Where(name => !_discoveredAt.ContainsKey(name)).Order(StringComparer.Ordinal).Take(5);
                            misses = $"安全網の一覧で、早く見つける仕組みの外から見つかった新しい名前: {fresh.Count - hits} 件 / 新しく見えた {fresh.Count} 件"
                                + $" (例: {string.Join("、", outside.Select(n => LoginPrompts.Sanitize(n, 80)))})。予測が当たらない扱い: {(_predictionMisses ? "はい" : "いいえ")}";
                        }
                    }
                }

                _previousNames = names;
                var before = RulesText(_rules);
                _rules = PredictionEnabled ? NameRules.Learn(learn) : NameRules.Empty;
                var after = RulesText(_rules);
                if (before != after)
                {
                    rulesChange = $"名前の規則が変わりました: {before} → {after} (対象の名前 {names.Count:N0} 件から学習)";
                }

                if (NameListingEnabled && _nameState != NameListingState.Unusable)
                {
                    _verifyAgainst = entries;
                }
            }

            // 古い「見つけた」記録は捨てる (安全網の一覧を 2 回はさむ程度、覚えておけば足りる)。
            var keep = _time.GetTimestamp() - Ticks(SafetyNet() * 3);
            foreach (var old in _discoveredAt.Where(pair => pair.Value < keep).Select(pair => pair.Key).ToArray())
            {
                _discoveredAt.Remove(old);
            }

            if (wasActive && !_active)
            {
                logLine = $"一覧の取得が速くなりました (直近 {_listingTimes.Count} 回の中央値 {NameListingScript.Seconds(_median)} 秒。{Tuning.CalmBelow.TotalSeconds:0.#} 秒未満が {Tuning.CalmScans} 回続いた) ので、"
                    + "新しい画像を早く見つける仕組みをやめ、全体の一覧を通常の間隔に戻しました。";
            }

            logLine = UpdateStatus(logLine);
        }

        if (decision is not null)
        {
            _log.DetailInfo(decision);
        }

        if (rulesChange is not null)
        {
            _log.DetailInfo(rulesChange);
        }

        if (misses is not null)
        {
            _log.DetailInfo(misses);
        }

        if (logLine is not null)
        {
            _log.Info(logLine);
        }
    }

    /// <summary>いまの使い方を決める (ロックの中で)。</summary>
    private FastDiscoveryMode ModeOf()
    {
        if (!_active || _broken)
        {
            return FastDiscoveryMode.Off;
        }

        if (_subfolders)
        {
            // サブフォルダの中の新しい画像は、この仕組みでは探せない。全体の一覧をふつうの間隔で続ける。
            return FastDiscoveryMode.SlowWithoutShortcut;
        }

        if (NameListingInUse())
        {
            return FastDiscoveryMode.NameListing;
        }

        return PredictionEnabled && _rules.Rules.Count > 0 && !_predictionMisses && _predictionProven ? FastDiscoveryMode.Prediction : FastDiscoveryMode.SlowWithoutShortcut;
    }

    /// <summary>名前だけの一覧を使うか: 使えると確かめてあり、その時間が全体の一覧の時間の半分以下。</summary>
    private bool NameListingInUse() =>
        NameListingEnabled && _nameState == NameListingState.Usable && _nameTimes.Count > 0
        && Median(_nameTimes).Ticks <= _median.Ticks * Tuning.NameListingShare;

    /// <summary>状態の文を作り直す。使い方が変わったら、ログに出す 1 行を返す (ロックの中で)。</summary>
    private string? UpdateStatus(string? pending)
    {
        var mode = ModeOf();
        var c = CultureInfo.InvariantCulture;
        var median = NameListingScript.Seconds(_median);
        var safety = SafetyNet().TotalSeconds.ToString("0", c);
        var why = $"一覧に {median} 秒かかる (直近 {_listingTimes.Count} 回の中央値。閾値 {NameListingScript.Seconds(EnterThreshold)} 秒) ので";
        string? text = mode switch
        {
            FastDiscoveryMode.NameListing =>
                $"{why}、サーバーで名前だけの一覧 ({NameListingScript.Label(_nameCommand)}、{NameListingScript.Seconds(Median(_nameTimes))} 秒) を取り、新しい名前だけを問い合わせています"
                + (PredictionEnabled && _rules.Rules.Count > 0 ? $"。名前の予測 ({_rules.Describe()}) も併せて使います" : string.Empty)
                + $"。全体の一覧は {safety} 秒ごとに続け{DepthNote()}、直近に取得した画像は {_options.ScanInterval.TotalSeconds:0.#} 秒ごとに確かめ直します",
            FastDiscoveryMode.Prediction =>
                $"{why}、名前の予測 ({_rules.Describe()}) で新しい画像を探しています"
                + $"。全体の一覧は {safety} 秒ごとに続け{DepthNote()}、直近に取得した画像は {_options.ScanInterval.TotalSeconds:0.#} 秒ごとに確かめ直します",
            FastDiscoveryMode.SlowWithoutShortcut =>
                $"一覧に {median} 秒かかっています (直近 {_listingTimes.Count} 回の中央値) が、"
                + (_subfolders ? "サブフォルダの中の新しい画像は、全体の一覧でしか見つけられない" : _predictionMisses ? "名前の予測が当たらない" : !PredictionEnabled ? "名前の予測を止める設定になっている" : _rules.Rules.Count == 0 ? "新しい画像の名前の規則が見つからない" : $"名前の予測 ({_rules.Describe()}) で、まだ新しい画像を見つけていない")
                + (NameListingEnabled ? NameListingReason() : string.Empty)
                + "ので、全体の一覧をふつうの間隔で続けています",
            _ => null,
        };

        _status = new FastDiscoveryStatus(mode, text, _probeNote);
        // 調整の知らせ (画面の「自動の調整」) に出すのは、実際に何かを変えているときだけ。名前を予測できずに、ふつうの間隔で
        // 続けているときは、状態 (FastDiscoveryStatus) にだけ出す。
        _setAdjustment("fast-discovery", mode is FastDiscoveryMode.Prediction or FastDiscoveryMode.NameListing ? text : null);
        if (mode == _loggedMode)
        {
            return pending;
        }

        _loggedMode = mode;
        return text is null ? pending : (pending is null ? text + "。" : pending + " " + text + "。");
    }

    private string DepthNote() => _depthLimited ? $" (その一覧で先に出しておく要求は {Tuning.StretchedListingDepth} までに抑え、名前の問い合わせを待たせません)" : string.Empty;

    private string NameListingReason() => _nameState switch
    {
        NameListingState.Usable => $"・名前だけの一覧も全体の一覧の半分より速くない ({NameListingScript.Seconds(Median(_nameTimes))} 秒)",
        NameListingState.Unusable => "・名前だけの一覧も使えない",
        _ => string.Empty,
    };

    /// <summary>早く見つける仕組みの流れ。接続ごとに、走査・個別確認と並べて動かす (止めるまで戻らない)。</summary>
    public async Task RunAsync(ISftpSession session, CancellationToken cancellationToken)
    {
        while (true)
        {
            await Task.Delay(Tuning.Tick, _time, cancellationToken).ConfigureAwait(false);
            if (_broken || (!PredictionEnabled && !NameListingEnabled))
            {
                continue;
            }

            try
            {
                await StepAsync(session, cancellationToken).ConfigureAwait(false);
                MaybeLogQueries();
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not SftpConnectionLostException and not OutOfMemoryException)
            {
                // 想定していない失敗。取得そのもの (全体の一覧) は続くので、この仕組みだけを止めて知らせる。
                lock (_gate)
                {
                    _broken = true;
                    UpdateStatus(null);
                }

                if (!_brokenLogged)
                {
                    _log.DebugException("早く見つける仕組みを止めた原因", ex);
                    _brokenLogged = true;
                    _log.Error($"新しい画像を早く見つける仕組みで、想定していない失敗がありました ({ex.GetType().Name}: {ex.Message})。この監視の間はこの仕組みを止め、全体の一覧を通常の間隔で続けます。");
                }
            }
        }
    }

    /// <summary>1 回分 (試験から直接呼ぶ)。</summary>
    internal async Task StepAsync(ISftpSession session, CancellationToken cancellationToken)
    {
        IReadOnlyList<RemoteEntry>? probeAgainst;
        lock (_gate)
        {
            probeAgainst = NameListingEnabled && _nameState == NameListingState.NotTried ? _verifyAgainst : null;
        }

        if (probeAgainst is not null)
        {
            await ProbeNameListingAsync(session, probeAgainst, cancellationToken).ConfigureAwait(false);
        }

        bool active, names, stretching, subfolders;
        lock (_gate)
        {
            active = _active;
            names = NameListingInUse();
            stretching = IsStretching();
            subfolders = _subfolders;
        }

        // サブフォルダがあるとき (取得元が実験のフォルダで、中に Run のフォルダがあるとき) は、この仕組みを使わない (ModeOf)。
        // 名前だけの一覧と名前の予測は取得元の直下しか見ないので、「*」では Run のフォルダの名前を新しい名前とみなして、
        // 遅いサーバーに問い合わせを重ねるだけになる。
        if (!active || subfolders)
        {
            return;
        }

        var now = _time.GetTimestamp();
        if (names && now >= _nextNameListingAt)
        {
            await RunNameListingAsync(session, cancellationToken).ConfigureAwait(false);
        }

        if (PredictionEnabled)
        {
            await PredictAsync(session, cancellationToken).ConfigureAwait(false);
        }

        if (stretching && now >= _nextRecheckAt)
        {
            _nextRecheckAt = now + Ticks(_options.ScanInterval);
            await RecheckRecentAsync(session, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 監視の初めに 1 回だけ、名前だけの一覧を試す。find で、だめなら ls -f で。全体の一覧の名前と合うことを確かめてから使えるとする。
    /// </summary>
    private async Task ProbeNameListingAsync(ISftpSession session, IReadOnlyList<RemoteEntry> against, CancellationToken cancellationToken)
    {
        var tried = new List<string>();
        NameListingResult? result = null;
        string? problem = null;
        foreach (var command in new[] { NameListingCommand.Find, NameListingCommand.LsF })
        {
            result = await session.ListNamesAsync(_directory, command, Tuning.Limits, cancellationToken).ConfigureAwait(false);
            if (result.Command is { } text)
            {
                tried.Add(text);
            }

            _log.DetailInfo($"名前だけの一覧を試しました: {NameListingScript.Label(command)} → {result.Status} ({NameListingScript.Seconds(result.Elapsed)} 秒、名前 {result.Names.Count:N0} 件)"
                + (result.Detail is { } detail ? $": {DiagnosticText.OneLine(detail, 300)}" : string.Empty)
                + (result.Command is { } sent ? $" コマンド: {DiagnosticText.OneLine(sent, 400)}" : string.Empty));

            if (result.Status == NameListingStatus.ConnectionLost)
            {
                // 名前だけの一覧のせいではない。次の接続で、もう一度試す。
                return;
            }

            if (result.Status == NameListingStatus.Ok)
            {
                problem = await VerifyAsync(session, result.Names, against, cancellationToken).ConfigureAwait(false);
                _log.DetailInfo($"名前だけの一覧と全体の一覧 ({against.Count:N0} 項目) の照合: {problem ?? "一致"}");
                if (problem is null)
                {
                    lock (_gate)
                    {
                        _nameCommand = command;
                    }

                    break;
                }

                // 照合で合わなかった。ls -f の方が合うことはまず無い (改行の扱いが弱い) ので、ここでやめる。
                break;
            }

            problem = result.Detail ?? result.Status.ToString();
            if (result.Status is not (NameListingStatus.Failed or NameListingStatus.Malformed))
            {
                // 返ってこない・断られた・使えない: もう一つのコマンドでも同じなので、試さない。
                break;
            }
        }

        if (result is null)
        {
            return;
        }

        var commands = tried.Count == 0 ? string.Empty : " コマンド: " + string.Join(" / ", tried);
        string note;
        string? changed;
        lock (_gate)
        {
            if (problem is null)
            {
                _nameState = NameListingState.Usable;
                _nameTimes.Clear();
                _nameTimes.Add(result.Elapsed);
                _verifyAgainst = null;
                note = $"名前だけの一覧 ({NameListingScript.Label(_nameCommand)}) は使えます ({NameListingScript.Seconds(result.Elapsed)} 秒、{result.Names.Count:N0} 件。全体の一覧の名前と一致)";
            }
            else
            {
                _nameState = NameListingState.Unusable;
                _verifyAgainst = null;
                note = $"名前だけの一覧は使えません ({problem})";
            }

            _probeNote = note;
            changed = UpdateStatus(null);
        }

        _log.Info($"サーバーで名前だけの一覧 (読み取り専用のコマンド) を試しました: {note}。一覧の取得に時間がかかるときだけ使います。{commands}");
        if (changed is not null)
        {
            _log.Info(changed);
        }
    }

    /// <summary>
    /// 名前だけの一覧と、全体の一覧 (READDIR) の名前の集合が合うかを確かめる。合わなければ理由を返す。
    /// </summary>
    /// <remarks>
    /// 2 つの一覧は取った時刻が違うので、その間に増えた・消えたものは、違っていてよい。違う名前は個別に問い合わせて、
    /// 名前だけの一覧にだけあるものは「いまある」、全体の一覧にだけあるものは「もう無い」ことを確かめる。
    /// 文字コード・隠しファイル・リンクの扱いの違いは、ここで見つかる。
    /// </remarks>
    private async Task<string?> VerifyAsync(ISftpSession session, IReadOnlyList<string> names, IReadOnlyList<RemoteEntry> listing, CancellationToken cancellationToken)
    {
        var fromNames = new HashSet<string>(names, StringComparer.Ordinal);
        if (fromNames.Count != names.Count)
        {
            return "名前だけの一覧に、同じ名前が 2 回出ました";
        }

        var fromListing = new HashSet<string>(listing.Select(e => e.Name).Where(n => n is not ("." or "..")), StringComparer.Ordinal);
        var onlyNames = fromNames.Where(n => !fromListing.Contains(n)).ToList();
        var onlyListing = fromListing.Where(n => !fromNames.Contains(n)).ToList();
        if (onlyNames.Count + onlyListing.Count > Tuning.VerifyDifferenceLimit)
        {
            return $"全体の一覧と名前が {onlyNames.Count + onlyListing.Count:N0} 件違います (名前だけの一覧 {fromNames.Count:N0} 件、全体の一覧 {fromListing.Count:N0} 件)";
        }

        var bad = 0;
        string? example = null;
        var checks = onlyNames.Select(n => (Name: n, ShouldExist: true)).Concat(onlyListing.Select(n => (Name: n, ShouldExist: false))).ToList();
        await Parallel.ForEachAsync(
            checks,
            new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Tuning.Concurrency), CancellationToken = cancellationToken },
            async (check, token) =>
            {
                bool exists;
                if (check.Name.IndexOfAny(['/', '\0']) >= 0)
                {
                    exists = false;
                }
                else
                {
                    try
                    {
                        exists = await session.GetAttributesAsync(_pathOf(check.Name), token).ConfigureAwait(false) is not null;
                    }
                    catch (Exception ex) when (ex is RemoteOperationException or RemoteAccessDeniedException or RemoteNotFoundException)
                    {
                        exists = false;
                    }
                }

                if (exists != check.ShouldExist)
                {
                    Interlocked.Increment(ref bad);
                    Interlocked.CompareExchange(ref example, check.Name, null);
                }
            }).ConfigureAwait(false);

        return bad == 0
            ? null
            : $"全体の一覧と名前が合いません ({bad:N0} 件。例: 「{LoginPrompts.Sanitize(example ?? string.Empty, 60)}」が"
                + (onlyNames.Contains(example ?? string.Empty) ? "名前だけの一覧にだけあり、問い合わせても見つかりません)" : "名前だけの一覧に無いのに、サーバーにあります)");
    }

    /// <summary>名前だけの一覧を 1 回取り、まだ追跡していない名前を問い合わせる。</summary>
    private async Task RunNameListingAsync(ISftpSession session, CancellationToken cancellationToken)
    {
        var command = _nameCommand;
        var result = await session.ListNamesAsync(_directory, command, Tuning.Limits, cancellationToken).ConfigureAwait(false);
        var now = _time.GetTimestamp();
        Interlocked.Increment(ref _nameListings);
        Interlocked.Add(ref _nameListingTicks, result.Elapsed.Ticks);
        Interlocked.Add(ref _nameListingNames, result.Names.Count);
        if (result.Status != NameListingStatus.Ok)
        {
            _log.Debug($"名前だけの一覧が失敗: {result.Status} ({NameListingScript.Seconds(result.Elapsed)} 秒、接続 {(session.IsConnected ? "あり" : "切れた")}): {DiagnosticText.OneLine(result.Detail, 300)}");
            if (result.Status == NameListingStatus.ConnectionLost || !session.IsConnected)
            {
                // 接続が切れた。名前だけの一覧のせいではない (再接続の後も使う)。
                return;
            }

            Disable($"使えていた名前だけの一覧が失敗しました ({result.Detail ?? result.Status.ToString()})");
            return;
        }

        IReadOnlyList<RemoteEntry>? verify;
        string? changed;
        lock (_gate)
        {
            _nameTimes.Add(result.Elapsed);
            while (_nameTimes.Count > Math.Max(1, Tuning.Samples))
            {
                _nameTimes.RemoveAt(0);
            }

            var gap = TimeSpan.FromTicks((long)(result.Elapsed.Ticks * Tuning.NameListingDutyFactor));
            _nextNameListingAt = now + Ticks(gap > Tuning.NameListingMinimumGap ? gap : Tuning.NameListingMinimumGap);
            verify = _verifyAgainst;
            _verifyAgainst = null;
            changed = UpdateStatus(null);
        }

        if (changed is not null)
        {
            _log.Info(changed);
        }

        if (verify is not null && await VerifyAsync(session, result.Names, verify, cancellationToken).ConfigureAwait(false) is { } problem)
        {
            Disable(problem);
            return;
        }

        var fresh = new List<string>();
        lock (_gate)
        {
            foreach (var name in result.Names.OrderByDescending(n => n, StringComparer.Ordinal))
            {
                if (fresh.Count >= Tuning.NameListingProbeLimit)
                {
                    break;
                }

                if (_filter.IsMatch(name) && !_tracker.IsKnown(name) && !IsNegative(name, now) && name.IndexOfAny(['/', '\\', '\0']) < 0)
                {
                    fresh.Add(name);
                }
            }
        }

        Interlocked.Add(ref _nameListingFresh, fresh.Count);
        await ProbeNamesAsync(session, fresh, rememberMissing: true, predicted: false, cancellationToken).ConfigureAwait(false);
    }

    private void Disable(string reason)
    {
        string? line;
        lock (_gate)
        {
            _nameState = NameListingState.Unusable;
            _verifyAgainst = null;
            _probeNote = $"名前だけの一覧は使えません ({reason})";
            line = UpdateStatus(null);
        }

        _log.Warn($"{reason}。この監視の間は、名前だけの一覧を使いません" + (line is null ? "。" : $"。{line}"));
    }

    /// <summary>名前の規則から次の名前を予測して問い合わせる。</summary>
    private async Task PredictAsync(ISftpSession session, CancellationToken cancellationToken)
    {
        var now = _time.GetTimestamp();
        var candidates = new List<string>();
        lock (_gate)
        {
            for (var i = 0; i < _rules.Rules.Count; i++)
            {
                var rule = _rules.Rules[i];
                foreach (var name in rule.Candidates(Tuning.Ahead, i < 2 ? Tuning.Holes : 0, Tuning.HoleWindow, Tuning.HoleAge, now, _time.TimestampFrequency).ToList())
                {
                    if (!_filter.IsMatch(name))
                    {
                        continue;
                    }

                    if (_tracker.IsKnown(name))
                    {
                        // 一覧か名前だけの一覧で、既に見つけている (指定の日時より前と分かったものを含む)。規則の番号を進める。
                        _rules.Note(name, DateTime.MinValue);
                        continue;
                    }

                    if (IsNegative(name, now))
                    {
                        continue;
                    }

                    if (!candidates.Contains(name, StringComparer.Ordinal))
                    {
                        candidates.Add(name);
                    }
                }
            }
        }

        Interlocked.Increment(ref _predictRounds);
        Interlocked.Add(ref _predictCandidates, candidates.Count);
        await ProbeNamesAsync(session, candidates, rememberMissing: false, predicted: true, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// 名前を個別に問い合わせ、通常のファイル (またはそれを指すリンク) なら追跡に足す。無ければ何も決めない。
    /// </summary>
    /// <param name="rememberMissing">見つからなかった名前を、しばらく問い合わせ直さない (名前だけの一覧で見えた名前のとき)。</param>
    /// <param name="predicted">名前の予測から来た名前か (見つかれば、予測が効くと分かる)。</param>
    private async Task ProbeNamesAsync(ISftpSession session, IReadOnlyList<string> names, bool rememberMissing, bool predicted, CancellationToken cancellationToken)
    {
        if (names.Count == 0)
        {
            return;
        }

        await Parallel.ForEachAsync(
            names,
            new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Tuning.Concurrency), CancellationToken = cancellationToken },
            async (name, token) =>
            {
                var path = _pathOf(name);
                RemoteEntry? found = null;
                var viaLink = false;
                var useless = false;
                try
                {
                    // リンクかどうかを知るため、まずたどらない問い合わせ (LSTAT)。リンクなら、先を問い合わせる (STAT)。
                    var self = await session.GetAttributesAsync(path, token).ConfigureAwait(false);
                    if (self is { Kind: RemoteEntryKind.File } file)
                    {
                        found = file with { Name = name };
                    }
                    else if (self is { Kind: RemoteEntryKind.Symlink } && _options.FollowSymlinks)
                    {
                        var target = await session.GetTargetAttributesAsync(path, token).ConfigureAwait(false);
                        if (target is { Kind: RemoteEntryKind.File } pointed)
                        {
                            found = pointed with { Name = name };
                            viaLink = true;
                        }
                        else
                        {
                            useless = true;
                        }
                    }
                    else
                    {
                        // 無い、フォルダなど、リンクを取らない設定のリンク、種類の分からないもの: 全体の一覧に任せる。
                        useless = self is not null || rememberMissing;
                    }
                }
                catch (Exception ex) when (ex is RemoteOperationException or RemoteAccessDeniedException or RemoteNotFoundException)
                {
                    useless = rememberMissing;
                }

                if (found is { } entry)
                {
                    // 一覧で見つけたのと同じ経路で、追跡に足す (完成の確認は、個別確認がそのまま行う)。
                    _observe(entry, viaLink, predicted ? "名前の予測" : "名前だけの一覧");
                    Interlocked.Increment(ref predicted ? ref _predictFound : ref _listingFound);
                    string? changed = null;
                    lock (_gate)
                    {
                        _discoveredAt[name] = _time.GetTimestamp();
                        _rules.Note(name, entry.LastWriteTimeUtc);
                        if (predicted && !_predictionProven)
                        {
                            _predictionProven = true;
                            changed = UpdateStatus(null);
                        }
                    }

                    if (changed is not null)
                    {
                        _log.Info(changed);
                    }
                }
                else if (useless)
                {
                    lock (_gate)
                    {
                        _negative[name] = _time.GetTimestamp() + Ticks(Tuning.NegativeFor);
                    }
                }
            }).ConfigureAwait(false);
    }

    private bool IsNegative(string name, long now)
    {
        if (!_negative.TryGetValue(name, out var until))
        {
            return false;
        }

        if (now < until)
        {
            return true;
        }

        _negative.Remove(name);
        return false;
    }

    /// <summary>直近に取得した画像を、個別に確かめ直す (全体の一覧の間隔を空けている間、取得の後の書き足しに早く気付くため)。</summary>
    private async Task RecheckRecentAsync(ISftpSession session, CancellationToken cancellationToken)
    {
        var tickets = _tracker.TakeRecentCompleted(Tuning.RecheckNewest, Tuning.RecheckWithin, Tuning.RecheckLimit);
        if (tickets.Count == 0)
        {
            return;
        }

        Interlocked.Add(ref _recentRechecks, tickets.Count);

        await Parallel.ForEachAsync(
            tickets,
            new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Tuning.Concurrency), CancellationToken = cancellationToken },
            async (ticket, token) =>
            {
                RemoteEntry? observed;
                try
                {
                    observed = await _currentAttributes(session, ticket.File.Name, token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is RemoteOperationException or RemoteAccessDeniedException or RemoteNotFoundException)
                {
                    return;
                }

                _report(ticket.File.Name, _tracker.ApplyRecentRecheck(ticket, observed));
            }).ConfigureAwait(false);
    }

    /// <summary>試験用: いま使っている規則。</summary>
    internal NameRules Rules
    {
        get
        {
            lock (_gate)
            {
                return _rules;
            }
        }
    }

    /// <summary>試験用: 早く見つける仕組みが動いているか (一覧が遅いと判定しているか)。</summary>
    internal bool Active
    {
        get
        {
            lock (_gate)
            {
                return _active;
            }
        }
    }

    private long Ticks(TimeSpan span) => (long)(span.TotalSeconds * _time.TimestampFrequency);

    /// <summary>中央値 (2 件なら短い方。1 回だけの遅れで入れないため)。</summary>
    internal static TimeSpan Median(IReadOnlyList<TimeSpan> values)
    {
        if (values.Count == 0)
        {
            return TimeSpan.Zero;
        }

        var sorted = values.Order().ToArray();
        return sorted.Length % 2 == 1 ? sorted[sorted.Length / 2] : sorted[(sorted.Length / 2) - 1];
    }
}
