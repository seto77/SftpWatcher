using System.Globalization;

namespace SftpWatcher.Core;

/// <summary>取得した後で「サーバー側が変わった」と分かり、まだ解決していないもの (履歴に残してある)。</summary>
/// <param name="SizeAtDownload">変わったと分かったときの、手元の版 (取得したときの) 大きさ。</param>
/// <param name="LastWriteTimeUtcAtDownload">同じく、更新日時。</param>
/// <param name="ContentOnly">大きさも更新日時も同じまま、内容の読み直しで違いを見つけたものなら true。</param>
/// <param name="DetectedUtc">変わったと分かった時刻。</param>
public readonly record struct UnresolvedChange(long SizeAtDownload, DateTime LastWriteTimeUtcAtDownload, bool ContentOnly, DateTime DetectedUtc);

/// <summary>「全量が手元の版と同じだった」を、解決として記録できたか (<see cref="LocalFileStore.RecordSame"/>)。</summary>
public enum SameRecording
{
    /// <summary>解決として履歴に書けた (または、記録の要る変化が無かった)。</summary>
    Recorded,

    /// <summary>履歴に書けなかった。変化は未解決のまま (後でもう一度記録を試す)。</summary>
    Unwritten,

    /// <summary>公開が閉じられている (強制中断・保存先の退役)。何も変えていない。</summary>
    Closed,
}

public sealed partial class LocalFileStore
{
    // 履歴の中の、変化の行。どちらも "F" で始まらないので、この行を知らない版のアプリは読み飛ばす。
    //   C <名前> <手元の版の大きさ> <手元の版の更新日時> <分かった時刻> <A=大きさか日時 / S=内容の見本> <サーバー側の大きさ> <サーバー側の更新日時>
    //     取得した後で、サーバー側が変わったと分かった。
    //   S <名前> <確かめた時刻> <SHA-256>
    //     全量を取得して、手元の版と同じ内容だと確かめた (変化は解決)。
    // 解決は、S の行か、新しい版を完成名に置いた記録 (F の行の種類 D) だけ。取り直しを始めた・失敗した・上限に達した・
    // 新しい版を pending に置いた (種類 P・R)、のどれでも、未解決のまま。サーバー側の大きさと日時が元に戻っただけでも、未解決のまま。
    private const string ChangedLine = "C";
    private const string SameLine = "S";

    private readonly Dictionary<string, UnresolvedChange> _unresolvedChanges = new(StringComparer.Ordinal);

    // 「変わった」と覚えたが、履歴に書けていない名前 (書けるようになったら書く)。
    private readonly HashSet<string> _unwrittenChanges = new(StringComparer.Ordinal);

    /// <summary>取得した後で変わったと分かり、まだ解決していないものの件数 (履歴に残っている分)。</summary>
    public int UnresolvedChangeCount
    {
        get { lock (_gate) { return _unresolvedChanges.Count; } }
    }

    /// <summary>
    /// 取得した後で変わったと分かり、まだ解決していないもののうち、監視の対象の名前 (<paramref name="isTarget"/> が true) の件数。
    /// 取得しないことにしたファイルの記録は、数えない (履歴には残す。2026-12-04 作者の依頼)。
    /// </summary>
    public int CountUnresolvedChanges(Func<string, bool> isTarget)
    {
        lock (_gate)
        {
            return _unresolvedChanges.Keys.Count(isTarget);
        }
    }

    /// <summary>ある名前に、解決していない変化の記録があるか。</summary>
    public bool TryGetUnresolvedChange(string name, out UnresolvedChange change)
    {
        lock (_gate)
        {
            return _unresolvedChanges.TryGetValue(name, out change);
        }
    }

    /// <summary>
    /// 取得した後で、サーバー側が変わったと分かった。履歴に残す (停止・再開をまたいでも、変わったものとして扱い続けるため)。
    /// 既に未解決の記録がある名前には、重ねて書かない。
    /// </summary>
    /// <returns>履歴に書けた (または、既に記録がある) なら true。書けなかったら false。</returns>
    public bool RecordChanged(string name, long sizeAtDownload, DateTime lastWriteTimeUtcAtDownload, bool contentOnly, long remoteSize, DateTime remoteLastWriteTimeUtc)
    {
        lock (_gate)
        {
            if (_unresolvedChanges.TryGetValue(name, out var change))
            {
                if (!_unwrittenChanges.Contains(name))
                {
                    return true;
                }
            }
            else
            {
                change = new UnresolvedChange(sizeAtDownload, lastWriteTimeUtcAtDownload, contentOnly, DateTime.UtcNow);
                _unresolvedChanges[name] = change;
            }

            // 前に書けなかったものは、ここでもう一度書いてみる。
            var written = WriteEventLine(string.Join('\t', ChangedLine, name,
                change.SizeAtDownload.ToString(CultureInfo.InvariantCulture),
                change.LastWriteTimeUtcAtDownload.Ticks.ToString(CultureInfo.InvariantCulture),
                change.DetectedUtc.ToString("O", CultureInfo.InvariantCulture),
                change.ContentOnly ? "S" : "A",
                remoteSize.ToString(CultureInfo.InvariantCulture),
                remoteLastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture)));
            if (written)
            {
                _unwrittenChanges.Remove(name);
            }
            else
            {
                _unwrittenChanges.Add(name);
            }

            return written;
        }
    }

    // 「同じと確かめた」(S の行) を、履歴に書けていない名前 (名前 → 書くはずの行)。書けるまで、変化は未解決のまま。
    private readonly Dictionary<string, string> _unwrittenSames = new(StringComparer.Ordinal);

    /// <summary>
    /// 変わったと記録してあったものについて、全量を取得して、手元の版と同じ内容だと確かめた。変化を解決として、履歴に残す。
    /// </summary>
    /// <remarks>
    /// 解決にするのは、S の行をディスクまで書けてから (2026-11-27、codex2 r6 B)。以前は、書けなくてもメモリの上だけ解決にして成功を返していた
    /// ので、その窓では解決済み、起動し直すと古い C の行から再び未解決になり、余分に取り直していた。書けなければ未解決のまま覚えておき、
    /// 同じ呼び出しでもう一度書いてみる (追跡の側が、走査のたびに呼ぶ)。
    /// </remarks>
    /// <returns>
    /// <see cref="SameRecording.Recorded"/>: 解決として記録した (または、記録の要る変化が無かった)。
    /// <see cref="SameRecording.Unwritten"/>: 履歴に書けなかった。未解決のまま (後でもう一度呼ぶ)。
    /// <see cref="SameRecording.Closed"/>: 公開が閉じられていて、何も変えていない。
    /// </returns>
    public SameRecording RecordSame(string name)
    {
        // 変化の解決も、公開の 1 つ (公開区間に入ってから記録する)。
        if (PublishingClosed)
        {
            return SameRecording.Closed;
        }

        using var publishing = EnterPublishOrNull();
        if (publishing is null)
        {
            return SameRecording.Closed;
        }

        lock (_gate)
        {
            if (!_unresolvedChanges.ContainsKey(name))
            {
                _unwrittenSames.Remove(name);
                return SameRecording.Recorded;
            }

            if (!_unwrittenSames.ContainsKey(name))
            {
                // 「変わった」の行を書けていなかった (_unwrittenChanges) ときも、S の行は書く — その行は、ディスクまでは届かなかっただけで、
                // ファイルには入っているかもしれない (後で正常に閉じれば、ディスクに届く)。S の行は、対になる C が無くても害は無い。
                _downloadedHashes.TryGetValue(name, out var hash);
                _unwrittenSames[name] = string.Join('\t', SameLine, name, DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture), hash ?? "-");
            }

            return FlushSame(name) ? SameRecording.Recorded : SameRecording.Unwritten;
        }
    }

    /// <summary>書けていない S の行を、書いてみる (_gate を握って呼ぶ)。書けたら、変化を解決にする。書けた (書くものが無い) なら true。</summary>
    private bool FlushSame(string name)
    {
        if (!_unwrittenSames.TryGetValue(name, out var line))
        {
            return true;
        }

        if (!WriteEventLine(line))
        {
            return false;
        }

        _unwrittenSames.Remove(name);
        _unwrittenChanges.Remove(name);
        _unresolvedChanges.Remove(name);
        return true;
    }

    /// <summary>
    /// 書けていない「同じと確かめた」(S) の行を捨てる (確かめた後で、サーバー側がまた変わった)。変化の記録 (C) は、未解決のまま残す。
    /// S の行は、ディスクまで届かなかっただけで、ファイルには入っているかもしれない (後で正常に閉じれば届き、次の起動で C を打ち消す)。
    /// そのため、C の行を後ろに書き直す (S の後の C で、未解決に戻る)。
    /// </summary>
    /// <returns>C の行を書けた (または、書く必要が無い) なら true。書けなければ false (後で <see cref="RecordChanged"/> で書き直す)。</returns>
    public bool DiscardUnwrittenSame(string name, long remoteSize, DateTime remoteLastWriteTimeUtc)
    {
        lock (_gate)
        {
            if (!_unwrittenSames.Remove(name) || !_unresolvedChanges.TryGetValue(name, out var change))
            {
                return true;
            }

            _unwrittenChanges.Add(name);
            return RecordChanged(name, change.SizeAtDownload, change.LastWriteTimeUtcAtDownload, change.ContentOnly, remoteSize, remoteLastWriteTimeUtc);
        }
    }

    /// <summary>試験用: S の行を書けずに、解決を保留している件数。</summary>
    internal int UnwrittenSameCount
    {
        get { lock (_gate) { return _unwrittenSames.Count; } }
    }

    /// <summary>
    /// 履歴に、変化・解決の行を 1 行足し、ディスクまで書き出す (_gate を握って呼ぶ)。書けなくても例外は出さない。
    /// ディスクまで書き出せなかったら、書けなかったものとする (呼び出し側が、解決や取り直しを保留する。2026-11-27、codex2 r6 A6)。
    /// </summary>
    private bool WriteEventLine(string line)
    {
        if (_historyWriter is not { } writer)
        {
            return false;
        }

        try
        {
            StartHistoryLine(writer);
            writer.Write(line);
            writer.Write('\n');
            FlushHistoryToDisk(writer, line[..line.IndexOf('\t')]);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
            NoteHistoryFailure(ex);
            return false;
        }
    }

    /// <summary>履歴を読んでいるときに、変化の行 (C・S) を反映する。</summary>
    private void ApplyHistoryEvent(string[] parts)
    {
        if (ApplyRecheckEvent(parts))
        {
            return;
        }

        if (parts[0] == ChangedLine
            && parts.Length == 8
            && parts[1].Length > 0
            && long.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var size)
            && long.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
            && ticks is >= 0 and <= 3155378975999999999
            && DateTime.TryParseExact(parts[4], "O", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var detected))
        {
            _unresolvedChanges[parts[1]] = new UnresolvedChange(size, new DateTime(ticks, DateTimeKind.Utc), parts[5] == "S", detected);
        }
        else if (parts[0] == SameLine && parts.Length == 4 && parts[1].Length > 0)
        {
            _unresolvedChanges.Remove(parts[1]);
        }
        else if (parts[0] == InvalidatedLine && parts.Length == 4 && parts[2].Length > 0)
        {
            // 失効した候補 (pending の中のファイル名)。以前の版が書いた行 (いまの版は書かない)。その候補は、利用者の確認待ちにもしない。
            _invalidatedCandidates.Add(parts[2]);
        }
        else if (parts.Length == 2 && parts[0] == "# closed"
            && DateTime.TryParseExact(parts[1], "O", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var closed))
        {
            // 前の実行が、正常に閉じた時刻。
            _lastClosedUtc = closed;
        }
    }
}
