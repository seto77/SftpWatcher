using Microsoft.Extensions.Time.Testing;
using SftpWatcher.Core;

namespace SftpWatcher.Core.Tests;

/// <summary>
/// 取り直し (自動も、利用者が指示したものも) の完成の確認を、追跡だけを相手にした試験で通すための道具。
/// 取り直しは、ふつうの取得より厳しく確かめる: 30 秒以上変化が無く、その始めと終わりで、サーバー側の内容の見本が同じであること。
/// </summary>
internal static class RefetchChecks
{
    /// <summary>
    /// 取り直しで安定待ちにあるもの全部に、サーバー側の内容の見本 (いつも同じ) を読んだことにする。
    /// </summary>
    /// <returns>最後に反映した結果 (読むものが無ければ <see cref="ObserveOutcome.None"/>)。</returns>
    public static ObserveOutcome ApplyProbes(FileStateTracker tracker)
    {
        var outcome = ObserveOutcome.None;
        IReadOnlyList<RefetchProbeTicket> tickets;
        while ((tickets = tracker.TakeRefetchProbes()).Count > 0)
        {
            foreach (var ticket in tickets)
            {
                outcome = tracker.ApplyRefetchProbe(ticket, [new ContentSample(0, 1, "same")]);
            }
        }

        return outcome;
    }

    /// <summary>
    /// 完成の確認を通す: 待ちの始めの見本 → 31 秒 → サーバー側をもう一度観測 → 終わりの見本 (同じ)。
    /// </summary>
    /// <param name="tracker">追跡。</param>
    /// <param name="time">試験の時計。</param>
    /// <param name="observe">サーバー側の、いまの状態を観測させる操作 (大きさと更新日時は、取り直しを始めたときのまま)。</param>
    /// <returns>終わりの見本を反映した結果 (転送待ちへ進めば <see cref="ObserveOutcome.Queued"/>)。</returns>
    public static ObserveOutcome Pass(FileStateTracker tracker, FakeTimeProvider time, Action observe)
    {
        ApplyProbes(tracker);
        time.Advance(TimeSpan.FromSeconds(31));
        observe();
        return ApplyProbes(tracker);
    }
}
