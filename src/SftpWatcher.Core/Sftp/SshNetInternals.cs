using System.Reflection;
using System.Runtime.CompilerServices;
using Renci.SshNet;
using Renci.SshNet.Sftp;

namespace SftpWatcher.Core.Sftp;

/// <summary>
/// SSH.NET の公開 API に無い SFTP の低水準操作 (OPENDIR / READDIR / CLOSE / LSTAT / REALPATH) を、内部メソッド経由で呼ぶ。
/// </summary>
/// <remarks>
/// <para>
/// 目的は 2 つ。
/// (1) READDIR を先行発行して一覧取得を速くする (SPEC 7.2)。OpenSSH は READDIR 1 回で 100 件しか返さず、
/// 公開 API は応答を待ってから次を送るので、5 万件なら約 500 往復になる。往復遅延 20 ms の回線ではそれだけで 10 秒かかる。
/// 同じハンドルへの READDIR をまとめて先に送っておけば、往復遅延の影響をほぼ消せる。
/// (2) 属性取得を、指定したパスそのものへの LSTAT 1 往復で行う。公開 API の <c>GetAttributesAsync</c> は先に REALPATH を送るので
/// 2 往復になり、しかも最後の要素がシンボリックリンクだとリンク先を見てしまう。
/// </para>
/// <para>
/// SSH.NET は 1 つの接続の上で複数の要求を要求 ID で対応付ける仕組みを内部に持っている。ここでは採用バージョン (2026.0.1) の
/// 内部メソッド 4 つをリフレクションで束縛する。見つからない (ライブラリを更新して内部が変わった) ときは <see cref="TryCreate"/> が
/// null を返し、呼び出し側は公開 API へ戻る。依存はこのクラスだけに閉じ込めてある。
/// </para>
/// <para>
/// 使うのは OPENDIR・READDIR・CLOSE・LSTAT (と、リンクの先を調べる STAT・REALPATH) だけで、いずれも読み取り系の操作である。
/// REALPATH は、フォルダを指すリンクの中へ入る設定 (既定はオフ) のときだけ使う。束縛できなくても、ほかの操作は使える。
/// </para>
/// </remarks>
internal sealed partial class SshNetInternals : IAsyncDisposable
{
    /// <summary>途中で抜けた一覧 (例外・取り消し・呼び出し側の打ち切り) の後始末で、発行済みの要求の回収とクローズを待つ期限。</summary>
    internal static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// 一覧を最後まで読み終えた後のクローズを待つ期限。直前まで応答が届いていた接続なので、応答待ちの既定 (60 秒) と同じだけ待つ。
    /// </summary>
    /// <remarks>
    /// 2026-11-27 の受入で、0.4 Mbit/s の回線で転送のデータが回線を埋めると、正常に終わった一覧の CLOSE の応答が 5 秒を超え、
    /// そのたびに接続を「後始末を確認できなかった」として捨て、受信途中の転送ごとやり直して 1 枚も取れなかった (25 分で 0 枚)。
    /// この期限を 60 秒にすると 4/4 取れた。途中で抜けた一覧は、通信が止まっていることが多いので、張り直しを遅らせないよう 5 秒のまま。
    /// </remarks>
    internal static readonly TimeSpan CloseAfterCompletionTimeout = TimeSpan.FromSeconds(60);

    internal delegate Task<byte[]> OpenDirDelegate(string path, CancellationToken cancellationToken);

    internal delegate Task<KeyValuePair<string, SftpFileAttributes>[]?> ReadDirDelegate(byte[] handle, CancellationToken cancellationToken);

    internal delegate Task CloseDelegate(byte[] handle, CancellationToken cancellationToken);

    private delegate Task<SftpFileAttributes> LStatDelegate(string path, CancellationToken cancellationToken);

    private delegate SftpFileAttributes StatDelegate(string path);

    private delegate Task<KeyValuePair<string, SftpFileAttributes>[]?> RealPathDelegate(string path, bool nullOnError, CancellationToken cancellationToken);

    private static readonly FieldInfo? SessionField =
        typeof(SftpClient).GetField("_sftpSession", BindingFlags.Instance | BindingFlags.NonPublic);

    private readonly OpenDirDelegate _openDir;
    private readonly ReadDirDelegate _readDir;
    private readonly CloseDelegate _close;
    private readonly LStatDelegate _lstat;
    private readonly StatDispatcher<SftpFileAttributes>? _stat;
    private readonly RealPathDelegate? _realPath;

    private SshNetInternals(OpenDirDelegate openDir, ReadDirDelegate readDir, CloseDelegate close, LStatDelegate lstat, StatDelegate? stat, RealPathDelegate? realPath)
    {
        _openDir = openDir;
        _readDir = readDir;
        _close = close;
        _lstat = lstat;
        _stat = stat is null ? null : new StatDispatcher<SftpFileAttributes>(path => stat(path));
        _realPath = realPath;
    }

    /// <summary>試験用: SSH.NET の内部メソッドの代わりに、渡した関数で作る (一覧と後始末の動きを確かめるため)。</summary>
    internal static SshNetInternals ForTests(OpenDirDelegate openDir, ReadDirDelegate readDir, CloseDelegate close) =>
        new(openDir, readDir, close, (_, _) => Task.FromException<SftpFileAttributes>(new NotSupportedException()), stat: null, realPath: null);

    /// <summary>リンクをたどる属性取得 (STAT) を使えるか。</summary>
    public bool CanStat => _stat is not null;

    /// <summary>パスの正規の形の問い合わせ (REALPATH) を使えるか。</summary>
    public bool CanRealPath => _realPath is not null;

    /// <summary>直近の <see cref="TryCreate"/> が失敗した理由 (ログ用)。</summary>
    public static string? UnavailableReason { get; private set; }

    /// <summary>
    /// 一覧取得の後始末 (発行済みの要求の回収とハンドルのクローズ) を確認できなかった。
    /// 接続の上に宙に浮いた要求やハンドルが残っている恐れがあるので、この接続は使い続けずに張り直すこと。
    /// </summary>
    public bool Tainted { get; private set; }

    /// <summary>接続済みのクライアントから作る。内部の形が想定と違えば null を返す。</summary>
    public static SshNetInternals? TryCreate(SftpClient client)
    {
        try
        {
            var session = SessionField?.GetValue(client);
            if (session is null)
            {
                UnavailableReason = "SftpClient の内部セッションを取得できません。";
                return null;
            }

            var type = session.GetType();
            var openDir = Bind<OpenDirDelegate>(type, session, "RequestOpenDirAsync", typeof(string), typeof(CancellationToken));
            var readDir = Bind<ReadDirDelegate>(type, session, "RequestReadDirAsync", typeof(byte[]), typeof(CancellationToken));
            var close = Bind<CloseDelegate>(type, session, "RequestCloseAsync", typeof(byte[]), typeof(CancellationToken));
            var lstat = Bind<LStatDelegate>(type, session, "RequestLStatAsync", typeof(string), typeof(CancellationToken));
            if (openDir is null || readDir is null || close is null || lstat is null)
            {
                UnavailableReason = "SSH.NET の内部メソッドの形が想定と違います。";
                return null;
            }

            // リンクをたどる STAT は、非同期の版が内部に無いので同期の版を束縛する (呼ぶ側で別スレッドに載せる)。
            var stat = Bind<StatDelegate>(type, session, "RequestStat", typeof(string));

            // REALPATH は、フォルダを指すリンクの中へ入る設定のときだけ使う。束縛できなければ、その設定でも入らないだけ。
            var realPath = Bind<RealPathDelegate>(type, session, "RequestRealPathAsync", typeof(string), typeof(bool), typeof(CancellationToken));
            return new SshNetInternals(openDir, readDir, close, lstat, stat, realPath);
        }
        catch (Exception ex) when (ex is ArgumentException or MemberAccessException or TargetInvocationException or NotSupportedException)
        {
            UnavailableReason = ex.Message;
            return null;
        }
    }

    private static T? Bind<T>(Type type, object target, string name, params Type[] parameters)
        where T : Delegate
    {
        var method = type.GetMethod(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, binder: null, parameters, modifiers: null);
        return method is null ? null : (T?)Delegate.CreateDelegate(typeof(T), target, method, throwOnBindFailure: false);
    }

    /// <summary>リンクをたどった先を、要求数に合わせた専用スレッドで調べる。</summary>
    public Task<SftpFileAttributes> StatAsync(string path, CancellationToken cancellationToken) =>
        (_stat ?? throw new NotSupportedException("STAT を使えません。")).RunAsync(path, cancellationToken);

    public ValueTask DisposeAsync() => _stat?.DisposeAsync() ?? ValueTask.CompletedTask;

    /// <summary>
    /// STAT の受付を止めて待っている側を解放し、STAT 用スレッドの終了を <paramref name="limit"/> だけ待つ。
    /// 接続を閉じる「前」に呼ぶこと (<see cref="StatDispatcher{T}.StopAsync"/> を参照)。
    /// </summary>
    /// <returns>期限内に全スレッドを回収できたら true。</returns>
    public Task<bool> StopStatAsync(TimeSpan limit) => _stat?.StopAsync(limit) ?? Task.FromResult(true);

    /// <summary>指定したパスそのものの属性を 1 往復で取る (リンクはたどらない)。</summary>
    public Task<SftpFileAttributes> LStatAsync(string path, CancellationToken cancellationToken) => _lstat(path, cancellationToken);

    /// <summary>
    /// パスの正規の形 (絶対パス) を 1 往復で問い合わせる (REALPATH)。サーバーが失敗を返したときは、SSH.NET の例外になる。
    /// 答えが空のときは null。
    /// </summary>
    public async Task<string?> RealPathAsync(string path, CancellationToken cancellationToken)
    {
        var request = _realPath ?? throw new NotSupportedException("REALPATH を使えません。");
        var answer = await request(path, false, cancellationToken).ConfigureAwait(false);
        return answer is { Length: > 0 } ? answer[0].Key : null;
    }

    /// <summary>
    /// ディレクトリを列挙する。応答 1 回分 (100 件程度) ずつまとめて返す。
    /// </summary>
    /// <param name="maxDepth">先行発行する READDIR の上限。</param>
    /// <param name="timings">計測の書き込み先 (時刻と件数を記録するだけで、列挙の動作は変えない)。要らなければ null。</param>
    public async IAsyncEnumerable<KeyValuePair<string, SftpFileAttributes>[]> ReadDirectoryAsync(
        string path,
        int maxDepth,
        [EnumeratorCancellation] CancellationToken cancellationToken,
        ListingTimings? timings = null)
    {
        var startedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        byte[] handle;
        try
        {
            handle = await _openDir(path, cancellationToken).ConfigureAwait(false);
            if (timings is not null)
            {
                timings.OpenRoundTrip = System.Diagnostics.Stopwatch.GetElapsedTime(startedAt);
                timings.Opened = true;
            }
        }
        catch (OperationCanceledException)
        {
            // OPENDIR を送った後、ハンドルを受け取る前に中断した。サーバー側でハンドルが開いたかどうか分からず、
            // 閉じる手段も無い。この接続は張り直してもらう。
            Tainted = true;
            throw;
        }

        var pending = new Queue<Task<KeyValuePair<string, SftpFileAttributes>[]?>>();
        var completed = false;   // 終端まで読み、発行した要求の応答もすべて受け取った
        try
        {
            // まず 2 件をまとめて出す。小さいディレクトリ (応答 1 回で全部が返る) では、1 件目がデータ、2 件目が終端になり、往復 1 回で読み終わる
            // (1 件ずつ出すと、終端を確かめるのに、もう 1 往復かかる)。Run のフォルダが何千個も並ぶ形で、フォルダ 1 個あたりの往復が
            // 4 回から 3 回に減る (2026-12-03)。最初にまとめて出した要求の応答を見終えるまでは、次の要求を出さない
            // (2 件目が終端なのに、その前に余分な要求を出して、その応答を待つ 1 往復を足さないため)。その後は、応答が来るたびに倍にする
            // (大きいディレクトリで無駄な要求を出さないよう、少しずつ増やすのは、これまでと同じ)。
            var depth = Math.Min(Math.Max(1, maxDepth), 2);
            var held = -1; // 最初にまとめて出した要求のうち、まだ応答を見ていない数 (-1 は、まだ出していない)
            var reachedEnd = false;
            while (true)
            {
                if (held <= 0)
                {
                    while (!reachedEnd && pending.Count < depth)
                    {
                        pending.Enqueue(_readDir(handle, cancellationToken));
                    }

                    if (held < 0)
                    {
                        held = pending.Count;
                    }
                }

                if (pending.Count == 0)
                {
                    completed = true;
                    break;
                }

                if (timings is not null && pending.Count > timings.MaxDepth)
                {
                    timings.MaxDepth = pending.Count;
                }

                var files = await pending.Dequeue().ConfigureAwait(false);
                if (held > 0)
                {
                    held--;
                }

                if (files is null)
                {
                    // 終端。新しい要求は出さないが、既に出した要求の応答は最後まで受け取る。
                    // サーバーが要求を順不同に処理しても項目を取りこぼさないため (OpenSSH は順に処理するので、残りはすべて終端になる)。
                    if (timings is not null && !reachedEnd)
                    {
                        timings.Total = System.Diagnostics.Stopwatch.GetElapsedTime(startedAt);
                        timings.Completed = true;
                    }

                    reachedEnd = true;
                    continue;
                }

                if (timings is not null)
                {
                    timings.FirstResponse ??= System.Diagnostics.Stopwatch.GetElapsedTime(startedAt);
                    timings.Responses++;
                    timings.Entries += files.Length;
                    timings.LastResponseEntries = files.Length;
                    if (reachedEnd)
                    {
                        // 終端の後に届いたデータ (順不同に処理するサーバー)。全体の時間はここまで延びる。
                        timings.Total = System.Diagnostics.Stopwatch.GetElapsedTime(startedAt);
                    }
                }

                if (!reachedEnd && held == 0)
                {
                    depth = Math.Min(maxDepth, depth * 2);
                }

                yield return files;
            }
        }
        finally
        {
            await CleanUpAsync(handle, pending, completed).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 途中で抜けた場合 (例外・キャンセル・呼び出し側の打ち切り) も含めて、発行済みの要求を回収してからハンドルを閉じる。
    /// 回収またはクローズを期限内に確認できなければ <see cref="Tainted"/> を立てる。
    /// クローズの期限は、最後まで読み終えた一覧なら <see cref="CloseAfterCompletionTimeout"/>、途中で抜けた一覧なら <see cref="DrainTimeout"/>。
    /// </summary>
    private async Task CleanUpAsync(byte[] handle, Queue<Task<KeyValuePair<string, SftpFileAttributes>[]?>> pending, bool completed)
    {
        if (pending.Count > 0)
        {
            // 呼び出し側のキャンセルで待ちは既に解けているはずだが、解けていないものは期限まで待つ。
            // 例外はここで観測しておく (未観測例外にしない)。
            var all = Task.WhenAll(pending);
            try
            {
                await all.WaitAsync(DrainTimeout).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                Tainted = true;
                _ = all.ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // 個々の要求の失敗 (キャンセルを含む) は、列挙の本体が既に呼び出し側へ伝えている。
            }
        }

        try
        {
            // 呼び出し側がキャンセルしていても、ハンドルは閉じる。
            using var closeTimeout = new CancellationTokenSource(completed ? CloseAfterCompletionTimeout : DrainTimeout);
            await _close(handle, closeTimeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 閉じたことを確認できなかった。接続が切れているなら接続と一緒に無くなるが、
            // 生きているならハンドルが残るので、この接続は張り直してもらう。
            Tainted = true;
        }
    }
}

/// <summary>一覧取得 1 回ぶんの計測 (先行発行の列挙の中で書き込む)。</summary>
internal sealed class ListingTimings
{
    /// <summary>OPENDIR の往復時間。</summary>
    public TimeSpan OpenRoundTrip;

    /// <summary>OPENDIR が通った (この後の失敗は、READDIR かクローズのもの)。</summary>
    public bool Opened;

    /// <summary>始めてから最初のデータ応答までの時間。</summary>
    public TimeSpan? FirstResponse;

    /// <summary>始めてから終端 (最後のデータ) までの時間。</summary>
    public TimeSpan Total;

    /// <summary>データを返した応答の回数と、その項目数の合計、最後の応答の項目数。</summary>
    public int Responses;
    public int Entries;
    public int LastResponseEntries;

    /// <summary>同時に出していた READDIR の最大数。</summary>
    public int MaxDepth;

    /// <summary>終端まで読み終えたか (途中で失敗・中断したものは判定に使わない)。</summary>
    public bool Completed;
}

/// <summary>同期 STAT の実行と待機を分離し、接続を閉じるときに専用スレッドを回収する。</summary>
internal sealed class StatDispatcher<T>(Func<string, T> request, int limit = 16) : IAsyncDisposable
{
    private readonly object _gate = new();
    private readonly System.Collections.Concurrent.BlockingCollection<Action> _queue = [];
    private readonly CancellationTokenSource _shutdown = new();
    private readonly List<Task> _workers = [];
    private Task? _stopping;
    private int _outstanding;

    public Task<T> RunAsync(string path, CancellationToken token)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_stopping is not null, this);
            token.ThrowIfCancellationRequested();
            if (_workers.Count < limit && _workers.Count <= _outstanding)
            {
                _workers.Add(Task.Factory.StartNew(Consume, CancellationToken.None,
                    TaskCreationOptions.LongRunning, TaskScheduler.Default));
            }

            var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _shutdown.Token);
            var registration = linked.Token.Register(() => done.TrySetCanceled(linked.Token));
            _outstanding++;
            _queue.Add(() =>
            {
                try
                {
                    if (!done.Task.IsCompleted)
                    {
                        done.TrySetResult(request(path));
                    }
                }
                catch (Exception ex)
                {
                    done.TrySetException(ex);
                }
                finally
                {
                    registration.Dispose();
                    linked.Dispose();
                    lock (_gate) { _outstanding--; }
                }
            });
            return done.Task;
        }
    }

    private void Consume()
    {
        foreach (var action in _queue.GetConsumingEnumerable())
        {
            action();
        }
    }

    /// <summary>受付を止めて待っている側を解放し、専用スレッドがすべて終わるまで待つ (期限なし)。</summary>
    public ValueTask DisposeAsync() => new(BeginStop());

    /// <summary>
    /// 受付を止めて待っている側を解放し、専用スレッドの終了を <paramref name="limit"/> だけ待つ。
    /// </summary>
    /// <remarks>
    /// 応答待ちの同期 STAT は、こちらからは起こせない。通信が生きていれば往復 1 回で戻るので、短い期限で足りる。
    /// 期限を過ぎても戻らないもの (応答の来ない接続) は待たずに置いていく — 専用スレッドは背景スレッドで、
    /// 要求が (通信側のタイムアウトで) 戻りしだい自分で終わり、残りの後始末もそこで行われる。
    /// 待っていた側は受付を止めた時点でキャンセルとして解放済みなので、置いていっても誰も固まらない。
    /// </remarks>
    /// <returns>期限内に全スレッドを回収できたら true。</returns>
    public async Task<bool> StopAsync(TimeSpan limit)
    {
        var stopping = BeginStop();
        try
        {
            await stopping.WaitAsync(limit).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    private Task BeginStop()
    {
        lock (_gate)
        {
            if (_stopping is null)
            {
                _queue.CompleteAdding();
                _shutdown.Cancel();
                _stopping = ReapAsync();
            }

            return _stopping;
        }
    }

    private async Task ReapAsync()
    {
        await Task.WhenAll(_workers).ConfigureAwait(false);
        _queue.Dispose();
        _shutdown.Dispose();
    }
}
