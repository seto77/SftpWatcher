namespace SftpWatcher.Core;

/// <summary>取得済みの画像を、全体の一覧を待たずに確かめ直すための引換券。</summary>
/// <param name="File">対象。</param>
/// <param name="CompletionEpoch">選んだときの、取得の回 (問い合わせている間に取り直しが始まったら、結果を捨てる)。</param>
internal readonly record struct RecentRecheckTicket(TrackedFile File, int CompletionEpoch);

/// <summary>新しい画像を早く見つける仕組み (<see cref="FastDiscovery"/>) のための口。</summary>
public sealed partial class FileStateTracker
{
    /// <summary>この名前を追跡しているか (一覧か、早く見つける仕組みで、既に見つけている)。</summary>
    internal bool IsTracked(string name)
    {
        lock (_gate)
        {
            return _files.ContainsKey(name);
        }
    }

    /// <summary>
    /// 取得済みのうち、直近に取得したもの (新しい順に <paramref name="newest"/> 件) と、取得から <paramref name="within"/> 以内のもの。
    /// 全体の一覧の間隔を空けている間に、取得した後でサーバー側が書き足したことに早く気付くため、個別に確かめ直す。
    /// </summary>
    /// <remarks>
    /// 全体の一覧は、取得済みの画像の大きさと日時も毎回見比べる。間隔を空けている間はその見張りが遅れるので、取得の直後
    /// (書き足しが起きやすいとき) のものだけを、個別に問い合わせて補う。変化の扱いは、一覧で見つけたときと同じ。
    /// </remarks>
    internal IReadOnlyList<RecentRecheckTicket> TakeRecentCompleted(int newest, TimeSpan within, int limit)
    {
        var utcNow = _time.GetUtcNow().UtcDateTime;
        lock (_gate)
        {
            var heap = new PriorityQueue<TrackedFile, long>();
            var chosen = new List<TrackedFile>();
            foreach (var file in _files.Values)
            {
                if (file.State != FileState.Completed || file.CompletedUtc is not { } completedUtc)
                {
                    continue;
                }

                if (utcNow - completedUtc <= within)
                {
                    chosen.Add(file);
                }
                else if (newest > 0)
                {
                    if (heap.Count < newest)
                    {
                        heap.Enqueue(file, completedUtc.Ticks);
                    }
                    else if (heap.TryPeek(out _, out var oldest) && completedUtc.Ticks > oldest)
                    {
                        heap.EnqueueDequeue(file, completedUtc.Ticks);
                    }
                }
            }

            // 取得から日の浅いものが上の件数に足りなければ、その次に新しいものを足す。
            var extra = heap.UnorderedItems.OrderByDescending(item => item.Priority).Select(item => item.Element);
            var tickets = new List<RecentRecheckTicket>();
            foreach (var file in chosen.OrderByDescending(f => f.CompletedUtc).Concat(extra.Take(Math.Max(0, newest - chosen.Count))))
            {
                if (tickets.Count >= limit)
                {
                    break;
                }

                tickets.Add(new RecentRecheckTicket(file, file.CompletionEpoch));
            }

            return tickets;
        }
    }

    /// <summary>
    /// 取得済みの画像を個別に確かめ直した結果を反映する。取得したときと大きさか更新日時が違えば、一覧で見つけたときと同じく
    /// 「取得した後で変わった」として扱う。問い合わせられなかった・無かったときは、何も決めない (消えたかどうかは、全体の一覧で決める)。
    /// </summary>
    /// <param name="ticket"><see cref="TakeRecentCompleted"/> が返した引換券。</param>
    /// <param name="observed">いまの属性 (リンクは、たどった先)。通常のファイルとして読めなければ null。</param>
    internal ObserveOutcome ApplyRecentRecheck(RecentRecheckTicket ticket, RemoteEntry? observed)
    {
        try
        {
            lock (_gate)
            {
                _route = "直近の確かめ直し";
                try
                {
                    return ApplyRecentRecheckLocked(ticket, observed);
                }
                finally
                {
                    _route = null;
                }
            }
        }
        finally
        {
            FlushNotes();
        }
    }

    private ObserveOutcome ApplyRecentRecheckLocked(RecentRecheckTicket ticket, RemoteEntry? observed)
    {
        {
            var file = ticket.File;
            if (observed is not { Kind: RemoteEntryKind.File } entry
                || !_files.TryGetValue(file.Name, out var current)
                || !ReferenceEquals(current, file)
                || file.State != FileState.Completed
                || file.CompletionEpoch != ticket.CompletionEpoch)
            {
                return ObserveOutcome.None;
            }

            // 一覧で見たときと同じ扱い (ObserveKnown の取得済みの分岐)。
            file.RemoteSizeNow = entry.Size;
            file.RemoteLastWriteTimeUtcNow = entry.LastWriteTimeUtc;
            ResumeHeldRefetch(file, entry.Size);
            if (entry.Size != file.Size || entry.LastWriteTimeUtc != file.LastWriteTimeUtc)
            {
                return NoteChangedAfterCompletion(file, entry) ? ObserveOutcome.ChangedAfterCompletion : ObserveOutcome.None;
            }

            return ObserveOutcome.None;
        }
    }
}
