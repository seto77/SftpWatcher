using System.Collections.Concurrent;

namespace SftpWatcher.Core;

/// <summary>見張りが区別する、処理の段階。</summary>
public enum ActivityStage
{
    /// <summary>保存先の準備 (排他・履歴の読み込み・前回の続きの片付け)。</summary>
    PreparingLocal,

    /// <summary>サーバーへの接続と認証。</summary>
    Connecting,

    /// <summary>一覧の取得 (対象外の項目を含む応答の受信)。</summary>
    Listing,

    /// <summary>一覧で届いた項目の、手元での処理 (取得の状態との突き合わせ)。通信ではなく、手元の側の時間。</summary>
    ListingLocal,

    /// <summary>一覧の後の、個別の属性の確認 (リンクの先など)。</summary>
    Attributes,

    /// <summary>取得した後の内容の読み直し。</summary>
    ContentRecheck,

    /// <summary>ファイルの受信 (サーバーからの応答待ち)。</summary>
    Receiving,

    /// <summary>受信した内容の、保存先への書き込み。</summary>
    LocalWrite,

    /// <summary>転送の前後の属性の確認。</summary>
    TransferAttributes,

    /// <summary>ディスクへの書き出し (flush)。</summary>
    Flush,

    /// <summary>完成名への改名と、履歴への記録。</summary>
    Publish,

    /// <summary>接続の後始末 (切断・破棄)。</summary>
    Closing,

    /// <summary>保存先の確認 (保存先に届くか、空き容量)。保存先の側の処理。</summary>
    LocalCheck,

    /// <summary>訂正の一覧に書けなかった差し替えの書き直し。保存先の側の処理。</summary>
    CorrectionRetry,

    /// <summary>保存先の後始末 (履歴と排他を閉じる)。保存先の側の処理。</summary>
    ClosingLocal,
}

/// <summary>進行中の処理 1 つの写し (見張りの表示用)。</summary>
/// <param name="Stage">段階。</param>
/// <param name="Connection">どの接続か (「監視用」「転送用 1」など。接続に関係しない処理は「保存先」)。</param>
/// <param name="Subject">対象 (ファイル名など。無ければ null)。</param>
/// <param name="SinceStart">始めてからの時間。</param>
/// <param name="SinceProgress">最後に進んでからの時間。</param>
/// <param name="Bytes">受信したバイト数 (受信の段階だけ。ほかは 0)。</param>
public sealed record ActivitySnapshot(ActivityStage Stage, string Connection, string? Subject, TimeSpan SinceStart, TimeSpan SinceProgress, long Bytes)
{
    /// <summary>段階の、画面に出す名前。</summary>
    public string StageText => ActivityWatch.Describe(Stage);
}

/// <summary>
/// 見張りの記録: いま、何を、いつから待っているか。
/// </summary>
/// <remarks>
/// <para>
/// 処理の側は、待ちに入る前に <see cref="Begin"/> で印を付け、進むたびに <see cref="Activity.Progress()"/> を呼び、終わったら
/// 印を外す (Dispose)。見張り (画面) は <see cref="Snapshot"/> で写しを読む。読む側も書く側も、ロックを取らない
/// (保存先や通信が固まっても、表示は止まらない)。時刻は単調時計 (<see cref="TimeProvider.GetTimestamp"/>) で取る。
/// </para>
/// <para>
/// 印が付いているのは「進むはずの処理」の間だけ。対象が無いときの待ち、走査の休み、認証の入力待ち、容量待ち、
/// 開放待ち、保存先の待機は、印を付けない (進んでいない扱いにしない)。
/// </para>
/// <para>
/// 見張りは、表示と記録だけを行う。打ち切りや再接続はしない (それは <see cref="WatcherController"/> の再接続のループだけが行う)。
/// </para>
/// </remarks>
public sealed class ActivityWatch
{
    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<long, Activity> _active = new();
    private long _nextId;

    public ActivityWatch(TimeProvider? time = null)
    {
        _time = time ?? TimeProvider.System;
    }

    /// <summary>進むはずの処理を始める。終わったら、返された印を Dispose する。</summary>
    public Activity Begin(ActivityStage stage, string connection, string? subject = null)
    {
        var activity = new Activity(this, Interlocked.Increment(ref _nextId), stage, connection, subject, _time.GetTimestamp());
        _active[activity.Id] = activity;
        return activity;
    }

    /// <summary>進行中の処理の写し。進んでいない時間の長い順。</summary>
    public IReadOnlyList<ActivitySnapshot> Snapshot()
    {
        var now = _time.GetTimestamp();
        var list = new List<ActivitySnapshot>();
        foreach (var activity in _active.Values)
        {
            list.Add(activity.ToSnapshot(_time, now));
        }

        list.Sort((a, b) => b.SinceProgress.CompareTo(a.SinceProgress));
        return list;
    }

    /// <summary>いちばん長く進んでいない処理。進行中の処理が無ければ null。</summary>
    public ActivitySnapshot? Longest()
    {
        var now = _time.GetTimestamp();
        Activity? longest = null;
        var oldest = long.MaxValue;
        foreach (var activity in _active.Values)
        {
            var last = activity.LastProgressAt;
            if (last < oldest)
            {
                oldest = last;
                longest = activity;
            }
        }

        return longest?.ToSnapshot(_time, now);
    }

    internal long Now => _time.GetTimestamp();

    internal void Remove(Activity activity) => _active.TryRemove(activity.Id, out _);

    /// <summary>段階の、画面に出す名前。</summary>
    public static string Describe(ActivityStage stage) => stage switch
    {
        ActivityStage.PreparingLocal => "保存先の準備",
        ActivityStage.Connecting => "接続と認証",
        ActivityStage.Listing => "一覧の取得",
        ActivityStage.ListingLocal => "一覧の項目の処理",
        ActivityStage.Attributes => "属性の確認",
        ActivityStage.ContentRecheck => "内容の読み直し",
        ActivityStage.Receiving => "ファイルの受信",
        ActivityStage.LocalWrite => "保存先への書き込み",
        ActivityStage.TransferAttributes => "転送の前後の属性の確認",
        ActivityStage.Flush => "ディスクへの書き出し",
        ActivityStage.Publish => "完成名への改名と記録",
        ActivityStage.Closing => "接続の後始末",
        ActivityStage.LocalCheck => "保存先の確認",
        ActivityStage.CorrectionRetry => "訂正の一覧の書き直し",
        ActivityStage.ClosingLocal => "保存先の後始末",
        _ => stage.ToString(),
    };
}

/// <summary>進行中の処理 1 つの印。進むたびに <see cref="Progress()"/> を呼び、終わったら Dispose する。</summary>
public sealed class Activity : IDisposable
{
    private readonly ActivityWatch _watch;
    private readonly long _startedAt;
    private long _lastProgressAt;
    private long _bytes;
    private int _stage;
    private int _disposed;

    internal Activity(ActivityWatch watch, long id, ActivityStage stage, string connection, string? subject, long now)
    {
        _watch = watch;
        Id = id;
        _stage = (int)stage;
        Connection = connection;
        Subject = subject;
        _startedAt = now;
        _lastProgressAt = now;
    }

    internal long Id { get; }

    public string Connection { get; }

    public string? Subject { get; }

    public ActivityStage Stage => (ActivityStage)Volatile.Read(ref _stage);

    /// <summary>受信したバイト数。</summary>
    public long Bytes => Interlocked.Read(ref _bytes);

    internal long LastProgressAt => Interlocked.Read(ref _lastProgressAt);

    /// <summary>最後に進んでからの時間。</summary>
    public TimeSpan SinceProgress(TimeProvider time) => time.GetElapsedTime(LastProgressAt);

    /// <summary>進んだ (応答が届いた、1 件処理した、など)。</summary>
    public void Progress() => Interlocked.Exchange(ref _lastProgressAt, _watch.Now);

    /// <summary>受信が進んだ。</summary>
    public void Progress(long bytes)
    {
        Interlocked.Add(ref _bytes, bytes);
        Progress();
    }

    /// <summary>次の段階へ進んだ (進んだ扱いにする)。</summary>
    public void Enter(ActivityStage stage)
    {
        Volatile.Write(ref _stage, (int)stage);
        Progress();
    }

    internal ActivitySnapshot ToSnapshot(TimeProvider time, long now) =>
        new(Stage, Connection, Subject, time.GetElapsedTime(_startedAt, now), Elapsed(time, LastProgressAt, now), Bytes);

    // 写しを取る間にも進むので、「いま」より後の時刻になることがある。負の時間にしない。
    private static TimeSpan Elapsed(TimeProvider time, long from, long now) => from >= now ? TimeSpan.Zero : time.GetElapsedTime(from, now);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _watch.Remove(this);
        }
    }
}
