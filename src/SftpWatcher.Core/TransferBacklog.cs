namespace SftpWatcher.Core;

/// <summary>新しい画像の転送待ちについての見立て (<see cref="TransferBacklogJudge"/> が 5 秒ごとに決める)。</summary>
public enum TransferBacklogState
{
    /// <summary>新しい画像は、ほとんど待たずに転送されている (転送待ちの最長が 60 秒以下)。</summary>
    None,

    /// <summary>
    /// 新しい画像が 60 秒を超えて転送を待っているが、待ちが減っているとも増えているとも言えない
    /// (接続してから 60 秒たっていない、横ばい、再試行の分が戻ってきて減っていない、など)。原因や設定の変更までは案内しない。
    /// </summary>
    Waiting,

    /// <summary>
    /// 転送待ちが減っている: 直近 60 秒に 1 枚以上保存でき、その数が新しく転送待ちに入った数を上回り、
    /// しかも転送待ちの件数そのものが 60 秒前より少ない。「減っている」と言えるのは、このときだけ (追い付くとまでは言わない)。
    /// </summary>
    CatchingUp,

    /// <summary>
    /// 直近の 60 秒の窓 2 つの両方で、転送待ちが増え、新しく転送待ちに入った数が保存できた数を上回った。
    /// 生成が速すぎるとは限らない (溜まっていた分を 2 回に分けて見つけた、なども当たる) ので、事実だけを言う。
    /// </summary>
    FallingBehind,
}

/// <summary>
/// 転送待ちが増えているときに添える、分かっている事情。同時転送数を上げる値はどれでも案内しない
/// (増えた原因を Q・N・P からは決められないので。上げることは、説明書の「転送待ちが増え続けるとき」の選択肢として説明するだけ)。
/// </summary>
public enum TransferAdviceKind
{
    /// <summary>添える事情は無い (回線と保存先の様子を確かめるよう言うだけ)。</summary>
    None,

    /// <summary>回線が遅いので、アプリが実際に転送を 1 件に控えている (設定が最初から 1 件のときは当たらない)。</summary>
    Throttled,

    /// <summary>監視と転送を 1 本の接続で行っていて、同時に転送する数が既に上限 (2 件)。</summary>
    SharedConnection,

    /// <summary>直近 2 分に 1 枚も保存できていない (大きな画像の転送中、または転送が進んでいない)。</summary>
    NothingSaved,
}

/// <summary>転送待ちの見立てと、その根拠の値。</summary>
public sealed record TransferBacklog
{
    public static readonly TransferBacklog None = new();

    public TransferBacklogState State { get; init; }

    /// <summary>新しい画像の転送待ちの件数 (照合のための取得・取り直し・転送中・再試行の時刻待ちは含まない)。</summary>
    public int Queued { get; init; }

    /// <summary>
    /// 60 秒前の転送待ちの件数。60 秒ぶんの観測が無ければ null (60 秒前の近くの観測が無いときも。採取が飛んだ後の古い観測を「1 分前」としない)。
    /// </summary>
    public int? QueuedMinuteAgo { get; init; }

    /// <summary>監視を始めた後に見つけた画像のうち、転送待ちで最も長く待っているものの待ち時間。</summary>
    public TimeSpan LongestNewWait { get; init; }

    /// <summary><see cref="SavedLastMinute"/>・<see cref="ArrivedLastMinute"/> を数えた長さ (ふつうは 60 秒。接続の直後は、観測できた間だけ)。</summary>
    public TimeSpan Observed { get; init; }

    /// <summary>直近 60 秒に保存できた件数 (通常の取得。60 秒ぶんの観測が無ければ、観測できた間の件数)。</summary>
    public int SavedLastMinute { get; init; }

    /// <summary>直近 60 秒に、新しく転送待ちに入った件数 (同じ画像の再試行は数えない)。</summary>
    public int ArrivedLastMinute { get; init; }

    /// <summary><see cref="TransferBacklogState.FallingBehind"/> のときに添える、分かっている事情。</summary>
    public TransferAdviceKind Advice { get; init; }

    /// <summary>
    /// 直近の 60 秒の窓 2 つの両方で、増加の条件が成り立っている (「この 2 分は」と言える)。
    /// <see cref="TransferBacklogState.FallingBehind"/> に入るときは必ず true。入った後は直近の窓 1 つだけで保つので、
    /// 前の窓が減少に転じていれば false (そのときは「直近の 1 分も」とだけ言う。r4-out.md A3)。
    /// </summary>
    public bool RisingInBothWindows { get; init; }
}

/// <summary>判定に使う、ある時点の値。</summary>
/// <param name="At">観測した時刻 (判定を始めてからの経過)。</param>
/// <param name="Queued">新しい画像の転送待ちの件数。</param>
/// <param name="Arrived">新しく転送待ちに入った件数の累計 (同じ画像の再試行は数えない)。</param>
/// <param name="Saved">通常の取得で保存した件数の累計 (<see cref="WatcherMetrics.FilesDownloaded"/>)。</param>
/// <param name="LongestNewWait">監視を始めた後に見つけた画像の、転送待ちの最長。</param>
public readonly record struct TransferSample(TimeSpan At, int Queued, long Arrived, long Saved, TimeSpan LongestNewWait);

/// <summary>
/// 新しい画像の転送待ちが「減っている」のか「増えている」のかを、Core で 1 回だけ決める。
/// 画面・ログ・知らせは、この結果だけを使う (転送待ちの長さだけで「追いついていません」と断定しない)。
/// </summary>
/// <remarks>
/// <para>
/// Q (転送待ちの件数)・N (転送待ちに初めて入った累計)・P (通常の保存の累計) から言えるのは、保存の進み方と件数の増減だけで、
/// 「追い付く」「生成が速すぎる」「同時転送数を上げれば効く」までは言えない (再試行の戻り・取り直し・名前の一覧で分けて見つけた分などが混ざる)。
/// 2026-11-26 の一晩の運転では、開始の直後に古い順で 5 万枚を取っている間に「同時転送数を 2 から 4 に」と出た。
/// </para>
/// <para>
/// 規則 (秒数は <see cref="Window"/> などの定数):
/// 1. 新しい画像の転送待ちの最長が 60 秒以下なら、何もない (None)。
/// 2. 直近 60 秒の窓 2 つ (60〜120 秒前→60 秒前、60 秒前→いま) の両方で、転送待ちの件数が増え、かつ新しく転送待ちに入った数が
///    保存できた数を上回ったら、増えている (FallingBehind)。一度だけの大量の発見 (開始の直後など) は、窓 1 つでしか増えないので当たらない。
///    増えている間は、直近の窓で増加の条件が外れるか、最長の待ちが 30 秒未満の観測が 2 回続けば、解除して判定し直す。
/// 3. 直近 60 秒に 1 枚以上保存でき、その数が新しく転送待ちに入った数を上回り、転送待ちの件数も 60 秒前より少なければ、減っている (CatchingUp)。
///    件数が減っていなければ (再試行の分が戻ってきた、など)、減っているとは言わない。
/// 4. それ以外 (観測が 60 秒に満たない、横ばい、保存が進んでいない) は、待ちがあるとだけ言う (Waiting)。
/// </para>
/// <para>
/// 観測は、保存先の不調などで件数を時間内に読めなかった回は使わない (呼び出し側が渡さない)。停止・再接続 (接続が変わったら、短い再接続でも)・
/// 保存先の待機・空き不足をまたいで窓をつながない (呼び出し側が <see cref="Reset"/> する)。
/// 採取が <see cref="MaxGap"/> を超えて飛んだら、それまでの観測を捨てて窓を取り直す。窓の端 (60 秒前・120 秒前) には、
/// その時刻から <see cref="Slack"/> 以内の観測だけを使う (古い観測を「1 分前」として比べない。r4-out.md A3)。
/// </para>
/// </remarks>
public sealed class TransferBacklogJudge
{
    /// <summary>新しい画像がこれより長く転送を待っていたら、見立てを始める。</summary>
    public static readonly TimeSpan Threshold = TimeSpan.FromSeconds(60);

    /// <summary>増減を見る窓の長さ。</summary>
    public static readonly TimeSpan Window = TimeSpan.FromSeconds(60);

    /// <summary>増えている判定を早めに解除する、最長の待ちの値 (これ未満が 2 回続いたら)。</summary>
    public static readonly TimeSpan ClearBelow = TimeSpan.FromSeconds(30);

    /// <summary>窓の端として使える観測の遅れ (観測の間隔 5 秒のゆらぎと、件数を読めずに見送った回の分)。</summary>
    public static readonly TimeSpan Slack = TimeSpan.FromSeconds(15);

    /// <summary>観測の間がこれより空いたら (処理の詰まり・スリープなど)、それまでの観測を捨てて窓を取り直す。</summary>
    public static readonly TimeSpan MaxGap = TimeSpan.FromSeconds(30);

    private readonly IWatcherLog _log;
    private readonly WatchOptions _options;
    private readonly List<TransferSample> _samples = [];
    private TransferBacklogState _state;
    private int _shortWaits;

    // この「待ち」のひと続き (None を出てから戻るまで) の中で、ログに書いた見立て。同じ見立てを繰り返し書かない。
    private readonly HashSet<TransferBacklogState> _logged = [];

    public TransferBacklogJudge(WatchOptions options, IWatcherLog? log = null)
    {
        _options = options;
        _log = log ?? NullLog.Instance;
    }

    /// <summary>いまの見立て。</summary>
    public TransferBacklogState State => _state;

    /// <summary>観測を捨てる (停止・再接続・保存先の待機・空き不足のとき。窓をまたいでつながない)。ログは書かない。</summary>
    public void Reset()
    {
        _samples.Clear();
        _state = TransferBacklogState.None;
        _shortWaits = 0;
        _logged.Clear();
    }

    /// <summary>1 回の観測を足して、見立てを返す。</summary>
    /// <param name="sample">いまの値 (時刻は前回より後であること)。</param>
    /// <param name="shared">監視と転送を 1 本の接続で行っているか。</param>
    /// <param name="throttled">回線が遅いので、アプリが実際に転送を 1 件に控えているか (設定が最初から 1 件なら false)。</param>
    public TransferBacklog Observe(TransferSample sample, bool shared, bool throttled)
    {
        if (_samples.Count > 0 && sample.At - _samples[^1].At > MaxGap)
        {
            // 採取が長く飛んだ。前の観測と比べると、その間の出来事をまとめて「直近 1 分」と言ってしまうので、窓を取り直す。
            _log.Debug($"転送待ちの見立て: 観測の間が {(sample.At - _samples[^1].At).TotalSeconds:0} 秒空いたので、窓を取り直します");
            _samples.Clear();
        }

        _samples.Add(sample);

        // 窓 2 つぶんと、観測の間隔のゆらぎの分だけ残す。
        var keep = sample.At - (Window + Window + Slack);
        var drop = 0;
        while (drop < _samples.Count - 1 && _samples[drop + 1].At <= keep)
        {
            drop++;
        }

        if (drop > 0)
        {
            _samples.RemoveRange(0, drop);
        }

        var minuteAgo = At(sample.At - Window);
        var twoMinutesAgo = At(sample.At - Window - Window);
        var previous = _state;
        _state = Decide(sample, minuteAgo, twoMinutesAgo);

        // 1 分前の観測が無ければ、直近 1 分の中で最も古い観測から数える (それより古い観測で「直近 1 分」の数を水増ししない)。
        var basis = minuteAgo ?? _samples.First(s => s.At >= sample.At - Window);
        var result = new TransferBacklog
        {
            State = _state,
            Queued = sample.Queued,
            QueuedMinuteAgo = minuteAgo?.Queued,
            LongestNewWait = sample.LongestNewWait,
            Observed = sample.At - basis.At,
            SavedLastMinute = (int)Math.Max(0, sample.Saved - basis.Saved),
            ArrivedLastMinute = (int)Math.Max(0, sample.Arrived - basis.Arrived),
            RisingInBothWindows = minuteAgo is { } a && twoMinutesAgo is { } b && Rising(b, a) && Rising(a, sample),
        };
        if (_state == TransferBacklogState.FallingBehind)
        {
            var savedRecently = sample.Saved - (twoMinutesAgo ?? _samples[0]).Saved;
            result = result with { Advice = AdviceFor(shared, throttled, savedRecently) };
        }

        if (_state != previous)
        {
            Note(previous, result);
        }

        return result;
    }

    private TransferBacklogState Decide(TransferSample now, TransferSample? minuteAgo, TransferSample? twoMinutesAgo)
    {
        if (_state == TransferBacklogState.FallingBehind)
        {
            _shortWaits = now.LongestNewWait < ClearBelow ? _shortWaits + 1 : 0;
            if (_shortWaits < 2 && minuteAgo is { } recent && Rising(recent, now))
            {
                return TransferBacklogState.FallingBehind;
            }

            // 解除して、判定し直す。
            _shortWaits = 0;
        }

        if (now.LongestNewWait <= Threshold)
        {
            return TransferBacklogState.None;
        }

        if (minuteAgo is { } a && twoMinutesAgo is { } b && Rising(b, a) && Rising(a, now))
        {
            return TransferBacklogState.FallingBehind;
        }

        if (minuteAgo is { } start && Draining(start, now))
        {
            return TransferBacklogState.CatchingUp;
        }

        return TransferBacklogState.Waiting;
    }

    /// <summary>転送待ちが増え、新しく入った数が保存できた数を上回った。</summary>
    private static bool Rising(TransferSample from, TransferSample to) =>
        to.Queued > from.Queued && to.Arrived - from.Arrived > to.Saved - from.Saved;

    /// <summary>
    /// 保存が進み、保存できた数が新しく入った数を上回り、転送待ちの件数も減った。消えた・要確認に回っただけでは当たらない
    /// (保存が要る)。再試行の分が戻ってきて件数が減っていないときも当たらない (件数の減りが要る)。
    /// </summary>
    private static bool Draining(TransferSample from, TransferSample to)
    {
        var saved = to.Saved - from.Saved;
        return saved > 0 && saved > to.Arrived - from.Arrived && to.Queued < from.Queued;
    }

    /// <summary>
    /// その時刻かそれより前の、最も新しい観測。無ければ null。その時刻から <see cref="Slack"/> より前の観測しか無いときも null
    /// (古い観測を、窓の端として使わない)。
    /// </summary>
    private TransferSample? At(TimeSpan when)
    {
        for (var i = _samples.Count - 1; i >= 0; i--)
        {
            if (_samples[i].At <= when)
            {
                return _samples[i].At >= when - Slack ? _samples[i] : null;
            }
        }

        return null;
    }

    private TransferAdviceKind AdviceFor(bool shared, bool throttled, long savedRecently) =>
        throttled ? TransferAdviceKind.Throttled
        : savedRecently <= 0 ? TransferAdviceKind.NothingSaved
        : shared && _options.TransferConcurrency >= WatcherController.MaxSingleConnectionTransfers ? TransferAdviceKind.SharedConnection
        : TransferAdviceKind.None;

    private void Note(TransferBacklogState previous, TransferBacklog now)
    {
        var before = now.QueuedMinuteAgo is { } q0 ? $" (1 分前 {q0:N0} 件)" : string.Empty;
        var detail = $"新しい画像の転送待ち {now.Queued:N0} 件{before}、新着の最長待ち {now.LongestNewWait.TotalSeconds:0} 秒、"
            + $"直近 {now.Observed.TotalSeconds:0} 秒に保存 {now.SavedLastMinute:N0} 件・転送待ちに加わった {now.ArrivedLastMinute:N0} 件";
        _log.Debug($"転送待ちの見立て: {previous} → {now.State} ({detail})");
        if (now.State == TransferBacklogState.None)
        {
            if (_logged.Count > 0)
            {
                _log.Info("新しい画像の転送待ちは、1 分以内に戻りました。");
            }

            _logged.Clear();
            return;
        }

        if (!_logged.Add(now.State))
        {
            return;
        }

        var older = _options.TransferOrder == TransferOrder.OldestFirst ? TransferAdvice.OldestFirstNote : string.Empty;
        switch (now.State)
        {
            case TransferBacklogState.CatchingUp:
                _log.Info($"新しい画像の転送待ちが減っています ({detail})。{older}");
                break;
            case TransferBacklogState.Waiting:
                _log.Info($"新しい画像が 1 分を超えて転送を待っています ({detail})。{older}");
                break;
            case TransferBacklogState.FallingBehind:
                _log.Warn($"{TransferAdvice.RisingSentence(now)} ({detail})。{TransferAdvice.Describe(now)}");
                break;
        }
    }
}
