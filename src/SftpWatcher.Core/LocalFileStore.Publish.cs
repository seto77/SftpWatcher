namespace SftpWatcher.Core;

/// <summary>
/// 保存先への公開 (完成名へ置く操作) が閉じられている。強制中断・保存先の退役の後で、古い転送が公開しようとしたときに出る。
/// このとき、完成名・履歴・pending のどれも変えていない。
/// </summary>
public sealed class PublishingClosedException(string directory)
    : IOException($"保存先 {directory} への公開は、閉じられています (強制中断、または保存先の退役)。この転送は公開しません。")
{
    /// <summary>公開を閉じてある保存先フォルダ (絶対パス)。</summary>
    public string DestinationDirectory { get; } = directory;
}

public sealed partial class LocalFileStore
{
    // ---- 公開区間の入口 ----
    // 完成名へ置く操作 (通常の確定、全量が一致した既存ファイルの採用、手動・自動の差し替え、pending への配置と公開、変化の解決) は、
    // どれも、直前にここで「入場」する。「入場」と「以後の入場を閉じる」を同じ排他で順序付けるので、
    //   - 閉じるのが先なら、その操作は何も動かさずにやめる (PublishingClosedException)。
    //   - 入場が先なら、その 1 件の改名と記録を最後まで行う。閉じる側は、入場済みの件数が 0 になるのを待てる。
    // 転送の側の最後の「打ち切りの確認」と、完成名への改名の間には、すき間がある。確認を通った直後に強制中断が入っても、
    // ここで閉じてあれば、その転送は公開しない。通信や、長いハッシュの計算は、入場の外で行う (この排他は、数を数えるあいだだけ握る)。
    private readonly object _publishGate = new();
    private bool _publishClosed;
    private int _publishing;

    /// <summary>公開が閉じられているか。</summary>
    public bool PublishingClosed
    {
        get { lock (_publishGate) { return _publishClosed; } }
    }

    /// <summary>いま公開区間に入っている操作の数。</summary>
    public int PublishingInProgress
    {
        get { lock (_publishGate) { return _publishing; } }
    }

    /// <summary>
    /// 以後の公開を閉じる (強制中断・保存先の退役のとき)。既に公開区間に入っている操作は、最後まで行わせる —
    /// 終わるのを <see cref="WaitForPublishingToDrain"/> で待ってから、保存先を次の実行に渡すこと。開き直す操作は無い
    /// (同じ保存先で続けるときは、新しい <see cref="LocalFileStore"/> を作って <see cref="Initialize"/> する)。
    /// </summary>
    public void ClosePublishing()
    {
        lock (_publishGate)
        {
            _publishClosed = true;
            Monitor.PulseAll(_publishGate);
        }
    }

    /// <summary>公開区間に入っている操作が無くなるのを待つ。</summary>
    /// <param name="timeout">待つ時間の上限。</param>
    /// <returns>無くなったら true。時間内に無くならなければ false。</returns>
    public bool WaitForPublishingToDrain(TimeSpan timeout)
    {
        var deadline = Environment.TickCount64 + (long)Math.Max(0, timeout.TotalMilliseconds);
        lock (_publishGate)
        {
            while (_publishing > 0)
            {
                var remaining = deadline - Environment.TickCount64;
                if (remaining <= 0 || !Monitor.Wait(_publishGate, (int)Math.Min(remaining, int.MaxValue)))
                {
                    return _publishing == 0;
                }
            }

            return true;
        }
    }

    /// <summary>公開区間に入っている操作が無くなるのを待つ (待つ間、呼び出したスレッドをふさがない)。</summary>
    public Task<bool> WaitForPublishingToDrainAsync(TimeSpan timeout) => Task.Run(() => WaitForPublishingToDrain(timeout));

    /// <summary>公開区間に入る。閉じられていたら <see cref="PublishingClosedException"/>。返したものを Dispose すると、出る。</summary>
    private PublishTicket EnterPublish()
    {
        lock (_publishGate)
        {
            if (_publishClosed)
            {
                throw new PublishingClosedException(Directory);
            }

            _publishing++;
        }

        return new PublishTicket(this);
    }

    /// <summary>公開区間に入る。閉じられていたら null (例外にしない)。</summary>
    private IDisposable? EnterPublishOrNull()
    {
        lock (_publishGate)
        {
            if (_publishClosed)
            {
                return null;
            }

            _publishing++;
        }

        return new PublishTicket(this);
    }

    private readonly struct PublishTicket(LocalFileStore store) : IDisposable
    {
        public void Dispose()
        {
            lock (store._publishGate)
            {
                store._publishing--;
                Monitor.PulseAll(store._publishGate);
            }
        }
    }
}
