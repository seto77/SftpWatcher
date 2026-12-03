namespace SftpWatcher.Core.Sftp;

/// <summary>すべての子区間が同じ単調時計の起点を使う。後始末で時計をリセットしない。</summary>
internal sealed class ProbeDeadline(TimeProvider clock, long start, TimeSpan limit)
{
    public static ProbeDeadline Start(TimeSpan duration, TimeProvider? time = null)
    {
        var clock = time ?? TimeProvider.System;
        return new(clock, clock.GetTimestamp(), duration);
    }

    public TimeSpan Elapsed => clock.GetElapsedTime(start);
    public TimeSpan Remaining => TimeSpan.FromTicks(Math.Max(0, (limit - Elapsed).Ticks));
    public ProbeDeadline Limit(TimeSpan duration) => new(clock, start, TimeSpan.FromTicks(Math.Min(limit.Ticks, (Elapsed + duration).Ticks)));
    public ProbeDeadline Reserve(TimeSpan duration) => new(clock, start, limit - duration);

    public CancellationTokenSource Timer()
    {
        var remaining = Remaining;
        var timer = new CancellationTokenSource(remaining, clock);
        if (remaining == TimeSpan.Zero)
        {
            timer.Cancel();
        }

        return timer;
    }
}

/// <summary>時刻はコマンド開始からの経過時間。未回収と EOF (正常な空応答) を区別する。</summary>
internal sealed record ProbeRequest(TimeSpan Issued, int Outstanding, TimeSpan? Completed = null,
    RemoteEntry[]? Entries = null, bool Eof = false, Exception? Error = null, int? OutstandingAfter = null);

internal sealed class DirectorySample(int depth)
{
    public int Depth { get; } = depth;
    public List<ProbeRequest> Requests { get; } = [];
    public TimeSpan? Open { get; set; }
    public TimeSpan? Close { get; set; }
    /// <summary>期限のために新しい READDIR の発行をやめた。届いた分は有効な標本で、失敗ではない。</summary>
    public bool TimedOut { get; set; }
    public bool DiscardSession { get; set; }
    public Exception? Error { get; set; }

    /// <summary>発行した要求の回収かハンドルのクローズを確認できなかった、または失敗した。数字を比較に使えない。</summary>
    public bool Partial => Error is not null || DiscardSession;

    /// <summary>応答 (NAME または EOF) を受け取れた要求の数。次の標本の発行数の上限に使う。</summary>
    public int Answered => Requests.Count(r => r.Completed.HasValue && r.Error is null);
    public bool Eof => Requests.Any(r => r.Eof);
}

/// <summary>診断専用の小さい READDIR 標本。通常の監視の列挙経路には計時を持ち込まない。</summary>
internal static class DirectoryProbe
{
    public static async Task<DirectorySample> RunAsync(int depth, int maxRequests, ProbeDeadline issue,
        ProbeDeadline finish, Func<CancellationToken, Task<byte[]>> open,
        Func<byte[], CancellationToken, Task<RemoteEntry[]?>> read, Func<byte[], CancellationToken, Task> close)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(depth, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(depth, 4);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxRequests, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxRequests, 12);
        var sample = new DirectorySample(depth);
        using var send = issue.Timer();
        var collect = finish.Reserve(TimeSpan.FromMilliseconds(300));
        using var drain = collect.Timer();
        using var cleanup = finish.Timer();
        byte[]? handle = null;
        var pending = new Dictionary<int, Task<ProbeRequest>>();
        var outstanding = 0;
        var longest = TimeSpan.Zero;

        async Task<ProbeRequest> ReadOneAsync(ProbeRequest request, byte[] directory)
        {
            try
            {
                var entries = await read(directory, drain.Token).WaitAsync(drain.Token).ConfigureAwait(false);
                return request with { Completed = finish.Elapsed, Entries = entries, Eof = entries is null,
                    OutstandingAfter = Interlocked.Decrement(ref outstanding) };
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return request with { Completed = finish.Elapsed, Error = ex, OutstandingAfter = Interlocked.Decrement(ref outstanding) };
            }
        }

        void Collect()
        {
            foreach (var (index, task) in pending.ToArray())
            {
                if (!task.IsCompletedSuccessfully)
                {
                    continue;
                }

                var reply = task.Result;
                sample.Requests[index] = reply;
                sample.Error ??= reply.Error;
                pending.Remove(index);
                if (reply.Error is null && reply.Completed is { } completed && completed - reply.Issued > longest)
                {
                    longest = completed - reply.Issued;
                }
            }
        }

        // 遅いサーバーでは、期限の直前に出した要求が期限までに返らず、接続ごと捨てることになる。
        // この標本で見た最長の応答時間 (先行発行の順番待ちを含む) に余裕を足しても回収の期限に収まるときだけ、次を出す。
        bool CanFinishAnother() => longest == TimeSpan.Zero || collect.Remaining.Ticks >= longest.Ticks * 1.15;

        var began = finish.Elapsed;
        try
        {
            send.Token.ThrowIfCancellationRequested();
            handle = await open(send.Token).WaitAsync(send.Token).ConfigureAwait(false);
            sample.Open = finish.Elapsed - began;
            while (true)
            {
                Collect();
                if (sample.Error is not null || sample.Eof || sample.Requests.Count >= maxRequests)
                {
                    break;
                }

                if (issue.Remaining == TimeSpan.Zero || !CanFinishAnother())
                {
                    sample.TimedOut = true;
                    break;
                }

                if (pending.Count == depth)
                {
                    try
                    {
                        await Task.WhenAny(pending.Values).WaitAsync(send.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (send.IsCancellationRequested)
                    {
                        // 発行の期限。遅いサーバーではここが普通の終わり方なので、失敗にしない。
                        // 出してある要求は、下の後始末で回収の期限まで待つ。
                        sample.TimedOut = true;
                        break;
                    }

                    continue;
                }

                var index = sample.Requests.Count;
                var request = new ProbeRequest(finish.Elapsed, Interlocked.Increment(ref outstanding));
                sample.Requests.Add(request);
                pending.Add(index, ReadOneAsync(request, handle));
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            sample.TimedOut = ex is OperationCanceledException or TimeoutException;
            sample.Error = ex;
            sample.DiscardSession = handle is null && sample.TimedOut;
        }
        finally
        {
            try
            {
                await Task.WhenAll(pending.Values).WaitAsync(drain.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                sample.TimedOut = sample.DiscardSession = true;
            }

            Collect();
            if (drain.IsCancellationRequested && sample.Requests.Any(r => r.Completed is null || r.Error is OperationCanceledException))
            {
                sample.TimedOut = sample.DiscardSession = true;
            }

            if (handle is not null)
            {
                began = finish.Elapsed;
                try
                {
                    cleanup.Token.ThrowIfCancellationRequested();
                    await close(handle, cleanup.Token).WaitAsync(cleanup.Token).ConfigureAwait(false);
                    sample.Close = finish.Elapsed - began;
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    sample.Error ??= ex;
                    sample.DiscardSession = true;
                }
            }
        }

        return sample;
    }
}
