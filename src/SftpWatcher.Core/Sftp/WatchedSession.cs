using System.Runtime.CompilerServices;

namespace SftpWatcher.Core.Sftp;

/// <summary>
/// 接続を包んで、通信の待ちに見張りの印 (<see cref="ActivityWatch"/>) を付ける。動作は変えない。
/// </summary>
/// <remarks>
/// 接続ごとに 1 つ作るので、進み具合は接続ごとに別々に記録される (1 つの接続が進んでも、別の接続の時計は戻らない)。
/// 一覧は、対象外の項目を含めて 1 件届くたびに「進んだ」とする (対象の画像が 1 枚も無い長い一覧でも、進んでいると分かる)。
/// ファイルの受信は、転送の側 (<see cref="DownloadWorker"/>) が受信バイトごとに記録するので、ここでは印を付けない。
/// 接続の途中で人の入力 (ホスト鍵の確認、質問への答え) を待つ間と、サーバーの案内の後で承認などを待つ間は、
/// 「進むはずの処理」ではないので、印を外す (入力待ちを、通信が進まない時間に数えない)。
/// </remarks>
internal sealed class WatchedSession : ISftpSession
{
    private readonly ActivityWatch _watch;
    private readonly object _sync = new();
    private Activity? _connecting;
    private bool _inConnect;

    public WatchedSession(ISftpSession inner, ActivityWatch watch, string connection)
    {
        Inner = inner;
        _watch = watch;
        Connection = connection;
    }

    private WatchedSession(ActivityWatch watch, string connection)
    {
        Inner = null!;
        _watch = watch;
        Connection = connection;
    }

    /// <summary>
    /// 接続を作って包む。人の入力を待つ受け口 (ホスト鍵の確認・質問・案内) も包み、その間は接続の印を外す。
    /// </summary>
    public static WatchedSession Create(ISftpSessionFactory factory, ConnectionSettings settings, ActivityWatch watch, string connection, IWatcherLog? log = null)
    {
        var session = new WatchedSession(watch, connection) { _log = log ?? NullLog.Instance };
        var hostKey = settings.UnknownHostKeyHandler;
        var prompt = settings.InteractivePromptHandler;
        var notice = settings.AuthenticationNoticeHandler;
        session.Inner = factory.Create(settings with
        {
            // 受け口が無い (null) ことには意味がある (確認できないので拒否する、など) ので、無いものは無いままにする。
            UnknownHostKeyHandler = hostKey is null ? null : key => session.WhileWaitingForPerson(() => hostKey(key)),
            InteractivePromptHandler = prompt is null ? null : question => session.WhileWaitingForPerson(() => prompt(question)),
            AuthenticationNoticeHandler = notice is null ? null : shown =>
            {
                notice(shown);
                if (shown.IsBanner)
                {
                    session.TouchConnecting();
                }
                else
                {
                    // 「スマートフォンで承認してください」のような案内の後は、人の操作を待っていることがある。
                    // 次に進む (質問が来る、接続が終わる) まで、印を外しておく。応答が来ないままなら、認証の側の期限で失敗する。
                    session.SuspendConnecting();
                }
            },
        });
        return session;
    }

    /// <summary>包んでいる接続。</summary>
    public ISftpSession Inner { get; private set; }

    /// <summary>見張りの記録に出す、接続の呼び名。</summary>
    public string Connection { get; set; }

    public bool IsConnected => Inner.IsConnected;

    public HostKeyInfo? HostKey => Inner.HostKey;

    public string? InitialDirectory => Inner.InitialDirectory;

    public bool LastListingWasPipelined => Inner.LastListingWasPipelined;

    public ListingMeasurement? LastListing => Inner.LastListing;

    public bool UsedInteractiveInput => Inner.UsedInteractiveInput;

    public bool HumanActionLikely => Inner.HumanActionLikely;

    public async Task ConnectAsync(CancellationToken cancellationToken)
    {
        lock (_sync)
        {
            _inConnect = true;
            _connecting = _watch.Begin(ActivityStage.Connecting, Connection);
        }

        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        _log.Debug($"接続 {Connection}: 張り始めます");
        try
        {
            await Inner.ConnectAsync(cancellationToken).ConfigureAwait(false);
            _connectedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            var waited = Volatile.Read(ref _personTicks);
            _log.Debug($"接続 {Connection}: 張りました ({DiagnosticText.Ms(System.Diagnostics.Stopwatch.GetElapsedTime(started))}"
                + (waited > 0 ? $"、うち人の入力・承認を待った時間 {DiagnosticText.Ms(TimeSpan.FromTicks(waited))}" : string.Empty)
                + $"、質問に答えて入った {DiagnosticText.YesNo(Inner.UsedInteractiveInput)}、承認を待ったらしい {DiagnosticText.YesNo(Inner.HumanActionLikely)})");
        }
        catch (Exception ex)
        {
            _log.Debug($"接続 {Connection}: 張れませんでした ({DiagnosticText.Ms(System.Diagnostics.Stopwatch.GetElapsedTime(started))}): {DiagnosticText.Kind(ex)}: {DiagnosticText.OneLine(ex.Message, 300)}");
            throw;
        }
        finally
        {
            lock (_sync)
            {
                _inConnect = false;
                _connecting?.Dispose();
                _connecting = null;
            }
        }
    }

    private IWatcherLog _log = NullLog.Instance;
    private long _connectedAt;
    private long _personTicks;

    public async IAsyncEnumerable<RemoteEntry> ListDirectoryAsync(string path, int pipelineDepth, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var activity = _watch.Begin(ActivityStage.Listing, Connection, path);
        await foreach (var entry in Inner.ListDirectoryAsync(path, pipelineDepth, cancellationToken).ConfigureAwait(false))
        {
            // 項目が届いた。ここから次を求められるまでは、受け取った側 (手元) の処理の時間。
            activity.Enter(ActivityStage.ListingLocal);
            yield return entry;

            // 受け取った側が次を求めた。ここからは、サーバーの次の応答を待つ時間。
            activity.Enter(ActivityStage.Listing);
        }
    }

    public async Task<RemoteEntry?> GetAttributesAsync(string path, CancellationToken cancellationToken)
    {
        using var activity = _watch.Begin(ActivityStage.Attributes, Connection, path);
        return await Inner.GetAttributesAsync(path, cancellationToken).ConfigureAwait(false);
    }

    public async Task<RemoteEntry?> GetTargetAttributesAsync(string path, CancellationToken cancellationToken)
    {
        using var activity = _watch.Begin(ActivityStage.Attributes, Connection, path);
        return await Inner.GetTargetAttributesAsync(path, cancellationToken).ConfigureAwait(false);
    }

    public async Task<string?> GetRealPathAsync(string path, CancellationToken cancellationToken)
    {
        using var activity = _watch.Begin(ActivityStage.Attributes, Connection, path);
        return await Inner.GetRealPathAsync(path, cancellationToken).ConfigureAwait(false);
    }

    public Task DownloadAsync(string path, Stream output, CancellationToken cancellationToken) => Inner.DownloadAsync(path, output, cancellationToken);

    public async Task<byte[][]?> ReadRangesAsync(string path, IReadOnlyList<(long Offset, int Length)> ranges, CancellationToken cancellationToken)
    {
        using var activity = _watch.Begin(ActivityStage.ContentRecheck, Connection, path);
        return await Inner.ReadRangesAsync(path, ranges, cancellationToken).ConfigureAwait(false);
    }

    // 名前だけの一覧は、自分で期限を持つ (SFTP の要求ではないので、通信の見張りの印は付けない)。
    public Task<NameListingResult> ListNamesAsync(string directory, NameListingCommand command, NameListingLimits limits, CancellationToken cancellationToken) =>
        Inner.ListNamesAsync(directory, command, limits, cancellationToken);

    public async ValueTask DisposeAsync()
    {
        using var activity = _watch.Begin(ActivityStage.Closing, Connection, "接続を閉じる");
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            await Inner.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.DetailWarn($"接続 {Connection}: 閉じる処理で例外 ({DiagnosticText.Kind(ex)}: {DiagnosticText.OneLine(ex.Message, 300)})");
            throw;
        }

        var connected = Volatile.Read(ref _connectedAt);
        _log.Debug($"接続 {Connection}: 閉じました ({DiagnosticText.Ms(System.Diagnostics.Stopwatch.GetElapsedTime(started))}"
            + (connected > 0 ? $"、張ってから {DiagnosticText.Seconds(System.Diagnostics.Stopwatch.GetElapsedTime(connected))})" : "、張れていなかった)"));
    }

    private T WhileWaitingForPerson<T>(Func<T> ask)
    {
        SuspendConnecting();
        var asked = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            return ask();
        }
        finally
        {
            Interlocked.Add(ref _personTicks, System.Diagnostics.Stopwatch.GetElapsedTime(asked).Ticks);
            // 答えが返った。ここからは、また、サーバーの応答を待つ時間。
            lock (_sync)
            {
                if (_inConnect && _connecting is null)
                {
                    _connecting = _watch.Begin(ActivityStage.Connecting, Connection);
                }
            }
        }
    }

    private void SuspendConnecting()
    {
        lock (_sync)
        {
            _connecting?.Dispose();
            _connecting = null;
        }
    }

    private void TouchConnecting()
    {
        lock (_sync)
        {
            _connecting?.Progress();
        }
    }
}
