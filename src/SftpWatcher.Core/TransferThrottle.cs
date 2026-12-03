namespace SftpWatcher.Core;

/// <summary>
/// 遅い回線で転送が時間切れを繰り返すときに、自動で「控える」ための判定。この Run の間、再接続しても保つ。
/// </summary>
/// <remarks>
/// <para>
/// 何が起きるか (WSL の OpenSSH、帯域 1.6 Mbit/s、8 MB、同時 4 件で確かめた): SSH.NET は 1 件のダウンロードにつき
/// 最大 100 個 (約 3.2 MB) の READ を先行して出す。4 件なら約 13 MB で、この回線では流すだけで約 65 秒かかる。
/// 先行して出した後ろの方の READ は、受信が順調に進んでいても、出してから 60 秒 (応答待ちの既定) で時間切れになる。
/// 実測では、4 件とも約 3.0 MB (92 個目あたり) を受け取った 60 秒の時点で止まり、後始末の CLOSE がさらに 60 秒待って
/// 時間切れになり (表に出る例外は、この CLOSE のもの)、接続を張り直して 4 件とも最初からやり直す。これを繰り返して 1 枚も取れない。
/// </para>
/// <para>
/// 直し方は「控える」方向だけ: (1) 受信が進んでいたのに転送が時間切れになり、1 件も公開できない接続が 2 回続いたら、
/// 同時に転送する数を合計 1 件にする (接続あたりの数も、転送用の接続の本数も 1。監視用の接続は別に残す)。
/// (2) 1 件にしても同じことが 2 回続いたら、転送用の接続の応答待ちを 1 段ずつ延ばす (既定の 2 倍、3 倍まで)。
/// 一覧や認証の期限は変えない。認証の失敗、一覧の遅さ、共有違反、容量不足は、この判定に入れない。
/// 途中で 1 件でも公開できたら、数え直す。回線が一時的に切れただけ (受信の途中で 1 回時間切れ) では、何も変えない。
/// </para>
/// <para>
/// 戻す方向: 控えた後、<see cref="InitialRelaxAfter"/> (10 分) のあいだ、受信が進んでいるのに時間切れになる転送が無く、
/// 1 件以上取得できたら、1 段ずつ戻す (延ばした応答待ちを先に縮め、それから同時に転送する数を設定へ戻す)。
/// 戻した後に、また控えることになったら、次に戻すまでの時間を倍にする (行ったり来たりしすぎないように。上限 <see cref="MaxRelaxAfter"/>)。
/// 戻すのは接続を張り直す境目なので、戻す時刻が来たら、監視の本体が進行中の転送の終わりを待ってから張り直す (<see cref="RelaxDue"/>)。
/// </para>
/// </remarks>
internal sealed class TransferThrottle
{
    /// <summary>同じ失敗が、この回数続いたら 1 段控える。</summary>
    internal const int StrikesPerStep = 2;

    /// <summary>応答待ちを延ばす段の数 (既定の 2 倍、3 倍)。</summary>
    internal const int MaxTimeoutSteps = 2;

    /// <summary>控えた後、時間切れなしでこの時間取得できたら、1 段戻す (最初の値)。</summary>
    internal static readonly TimeSpan InitialRelaxAfter = TimeSpan.FromMinutes(10);

    /// <summary>戻すまでの時間の上限 (戻した後に控え直すたびに倍にしていく)。</summary>
    internal static readonly TimeSpan MaxRelaxAfter = TimeSpan.FromHours(8);

    private readonly object _gate = new();
    private readonly int _configuredTransfers;
    private readonly TimeSpan _baseTimeout;
    private readonly TimeProvider _time;
    private int _strikes;
    private bool _single;
    private int _timeoutStep;
    private int _consecutiveTimeouts;
    private string? _lastStage;

    // 戻す方向: 時間切れの無い期間の始まり、その間に取得できた件数、次に戻すまでの時間、戻した後で控え直したら倍にするための印。
    private long _cleanSince;
    private int _publishedSinceClean;
    private TimeSpan _relaxAfter = InitialRelaxAfter;
    private bool _relaxedBefore;

    public TransferThrottle(int configuredTransfers, TimeSpan baseTimeout, TimeProvider? time = null)
    {
        _configuredTransfers = Math.Max(1, configuredTransfers);
        _baseTimeout = baseTimeout;
        _time = time ?? TimeProvider.System;
        _cleanSince = _time.GetTimestamp();

        // 設定が既に合計 1 件なら、控える余地は応答待ちの延長だけ。
        _single = _configuredTransfers == 1;
    }

    /// <summary>控えているか (同時の数を設定より抑えている、または応答待ちを延ばしている)。_gate を握って呼ぶ。</summary>
    private bool Throttled => (_single && _configuredTransfers > 1) || _timeoutStep > 0;

    /// <summary>次に戻すまでの時間 (戻した後に控え直すたびに倍になる)。</summary>
    public TimeSpan RelaxAfter
    {
        get
        {
            lock (_gate)
            {
                return _relaxAfter;
            }
        }
    }

    /// <summary>
    /// 控えていて、<see cref="RelaxAfter"/> のあいだ時間切れなしで取得できたので、1 段戻してよいか
    /// (監視の本体が見て、進行中の転送の終わりを待ってから <see cref="Relax"/> を呼び、接続を張り直す)。
    /// </summary>
    public bool RelaxDue
    {
        get
        {
            lock (_gate)
            {
                return Throttled && _publishedSinceClean > 0 && _time.GetElapsedTime(_cleanSince) >= _relaxAfter;
            }
        }
    }

    /// <summary>1 段戻す (延ばした応答待ちを先に縮め、それから同時に転送する数を設定へ戻す)。</summary>
    /// <returns>戻した内容 (ログ用)。戻すものが無ければ null。</returns>
    public string? Relax()
    {
        lock (_gate)
        {
            if (!Throttled)
            {
                return null;
            }

            var clean = _time.GetElapsedTime(_cleanSince);
            string what;
            if (_timeoutStep > 0)
            {
                _timeoutStep--;
                what = $"転送用の接続の応答待ちを {(_baseTimeout * (1 + _timeoutStep)).TotalSeconds:F0} 秒に戻します";
            }
            else
            {
                _single = false;
                what = $"同時に転送する数を、設定の {_configuredTransfers} 件に戻します";
            }

            _strikes = 0;
            _cleanSince = _time.GetTimestamp();
            _publishedSinceClean = 0;
            _relaxedBefore = true;
            return $"転送の時間切れが {clean.TotalMinutes:F0} 分起きていないので、控えていた調整を 1 段戻します: {what} (接続を張り直して効かせます。"
                + "また時間切れが続けば、もう一度控え、次に戻すまでの時間を倍にします)。";
        }
    }

    /// <summary>1 段控えた (_gate を握って呼ぶ)。戻した後で控え直したのなら、次に戻すまでの時間を倍にする。</summary>
    private void Stepped()
    {
        if (_relaxedBefore)
        {
            _relaxedBefore = false;
            _relaxAfter = _relaxAfter * 2 > MaxRelaxAfter ? MaxRelaxAfter : _relaxAfter * 2;
        }

        _cleanSince = _time.GetTimestamp();
        _publishedSinceClean = 0;
    }

    /// <summary>同時に転送する数を、合計 1 件に抑えているか。</summary>
    public bool SingleTransfer
    {
        get
        {
            lock (_gate)
            {
                return _single;
            }
        }
    }

    /// <summary>
    /// 回線が遅いので、同時に転送する数を設定より実際に減らしているか (<see cref="SingleTransfer"/> と違い、設定が最初から合計 1 件のときは false)。
    /// 「遅いので控えている」と説明してよいのは、このときだけ。
    /// </summary>
    public bool ConcurrencyReduced
    {
        get
        {
            lock (_gate)
            {
                return _single && _configuredTransfers > 1;
            }
        }
    }

    /// <summary>転送用の接続の応答待ち (延ばしていなければ、設定の値)。</summary>
    public TimeSpan TransferOperationTimeout
    {
        get
        {
            lock (_gate)
            {
                return _baseTimeout * (1 + _timeoutStep);
            }
        }
    }

    /// <summary>
    /// 受信が進んでいたのに転送が時間切れになり、1 件も公開できなかった接続が、続けて何回あったか (公開できたら 0 に戻る)。
    /// 控える段を進めても戻さないので、「時間切れの繰り返しで、公開 0 件」が続いていることの表示に使える。
    /// </summary>
    public int ConsecutiveTimeouts
    {
        get
        {
            lock (_gate)
            {
                return _consecutiveTimeouts;
            }
        }
    }

    /// <summary>
    /// 1 件、取得できた。「時間切れの繰り返しで、公開 0 件」の表示を、接続の終わりを待たずに消す
    /// (控えるかどうかの判定は、従来どおり接続の終わりに行う)。
    /// </summary>
    public void NotePublished()
    {
        lock (_gate)
        {
            _consecutiveTimeouts = 0;
            _publishedSinceClean++;
        }
    }

    /// <summary>判定の材料の値 (詳しいログ用の 1 行。接続が終わるたびに書く)。</summary>
    public string Describe()
    {
        lock (_gate)
        {
            return $"合計 1 件に抑える {(_single && _configuredTransfers > 1 ? "はい" : "いいえ")} (設定 {_configuredTransfers} 件)、応答待ちの段 {_timeoutStep}/{MaxTimeoutSteps} "
                + $"({(_baseTimeout * (1 + _timeoutStep)).TotalSeconds:0} 秒)、続けて数えた時間切れ {_strikes}/{StrikesPerStep}、公開 0 件の接続の連続 {_consecutiveTimeouts}、"
                + $"時間切れの無い期間 {_time.GetElapsedTime(_cleanSince).TotalMinutes:0.0} 分 (その間の取得 {_publishedSinceClean} 件、戻すまで {_relaxAfter.TotalMinutes:0} 分)";
        }
    }

    /// <summary>いま行っている調整と理由 (画面用の 1 行)。調整していなければ null。</summary>
    public string? Note
    {
        get
        {
            lock (_gate)
            {
                var parts = new List<string>();
                if (_single && _configuredTransfers > 1)
                {
                    parts.Add($"同時に転送する数を {_configuredTransfers} 件から 1 件に抑えています");
                }

                if (_timeoutStep > 0)
                {
                    parts.Add($"転送の応答待ちを {_baseTimeout.TotalSeconds:F0} 秒から {(_baseTimeout * (1 + _timeoutStep)).TotalSeconds:F0} 秒に延ばしています");
                }

                if (parts.Count == 0)
                {
                    return null;
                }

                return "回線が遅く、受信が進んでいるのに転送が時間切れを繰り返したので、" + string.Join("。また、", parts)
                    + $" (時間切れの段階: {_lastStage ?? "受信の途中"})。時間切れなしで {_relaxAfter.TotalMinutes:F0} 分取得できたら、1 段ずつ戻します。";
            }
        }
    }

    /// <summary>
    /// 接続 1 回ぶん (張ってから畳むまで) の結果を知らせる。
    /// </summary>
    /// <param name="timeoutWithProgress">受信が進んでいたのに、転送が応答待ちの時間切れで失敗したか。</param>
    /// <param name="published">この接続の間に公開 (取得済みに) できた件数。</param>
    /// <param name="stage">時間切れの段階 (記録用)。</param>
    /// <param name="canExtendTimeout">転送用の接続の応答待ちを延ばせるか (監視と転送が同じ接続のときは、一覧の期限まで変わるので延ばさない)。</param>
    /// <returns>調整を変えたときは、その説明 (ログ用)。変えなければ null。</returns>
    public string? NoteGeneration(bool timeoutWithProgress, int published, string? stage, bool canExtendTimeout)
    {
        lock (_gate)
        {
            if (timeoutWithProgress)
            {
                // 受信が進んでいるのに時間切れになった転送があった。戻すための「時間切れの無い期間」は、ここから数え直す
                // (取得もできていた接続でも。回線がまだ遅いことの証拠なので)。
                _cleanSince = _time.GetTimestamp();
                _publishedSinceClean = 0;
            }

            if (published > 0)
            {
                // 取得は進んでいる。遅くても、控える理由は無い。
                _strikes = 0;
                _consecutiveTimeouts = 0;
                return null;
            }

            if (!timeoutWithProgress)
            {
                // 別の理由の失敗 (回線断、認証、一覧の遅さなど) は、数えもしないし、数え直しもしない。
                return null;
            }

            _lastStage = stage ?? _lastStage;
            _consecutiveTimeouts++;
            if (++_strikes < StrikesPerStep)
            {
                return null;
            }

            _strikes = 0;
            if (!_single)
            {
                _single = true;
                Stepped();
                return _configuredTransfers > 1
                    ? $"受信が進んでいるのに転送が時間切れになり、1 件も取得できない接続が {StrikesPerStep} 回続きました。回線が遅いようです。"
                        + $"同時に転送する数を {_configuredTransfers} 件から 1 件に抑えます (この監視の間、再接続しても保ちます)。"
                    : $"受信が進んでいるのに転送が時間切れになり、1 件も取得できない接続が {StrikesPerStep} 回続きました。回線が遅いようです (同時に転送する数は、既に 1 件です)。";
            }

            if (canExtendTimeout && _timeoutStep < MaxTimeoutSteps)
            {
                _timeoutStep++;
                Stepped();
                return $"同時に転送する数を 1 件にしても、受信が進んでいるのに転送が時間切れになります。転送用の接続の応答待ちを {(_baseTimeout * (1 + _timeoutStep)).TotalSeconds:F0} 秒に延ばします (一覧と認証の期限は変えません)。";
            }

            return null;
        }
    }
}
