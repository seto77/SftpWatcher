using System.Globalization;
using System.Text;

namespace SftpWatcher.Core;

public sealed partial class LocalFileStore
{
    // ---- 訂正の一覧 ----
    // 完成名のファイルを差し替えるたびに、保存先の作業用フォルダの corrections.tsv へ 1 行足す (機械可読)。
    // 解析の側が「この名前は、前に読んだ後で内容が変わった」と分かるようにするためのもの。
    //   時刻 <TAB> 名前 <TAB> 古い版の SHA-256 <TAB> 新しい版の SHA-256 <TAB> 理由 <TAB> 古い版の退避先 (保存先からの相対パス) <TAB> 操作 ID
    // 操作 ID は、その差し替えの途中の跡 (journal) のファイル名に入っている ID と同じ。既に同じ ID の行があれば足さないので、
    // 書き直しを何度しても、訂正は差し替え 1 回につき 1 行。
    //
    // 書けなかった訂正 (解析ソフトが一覧を開いている、保存先の一時的な不調) は、覚えておき、走査のたびに書き直す
    // (RetryUnwrittenCorrections)。止まるまでに書けなければ、次の起動で書く: 履歴まで書けた差し替えは、記録 (journal) を
    // 「訂正だけが残っている」記録 (replace-<操作 ID>.owed。内容は journal と同じ 1 行) に改名しておく — 途中の跡としては扱わない。
    // 訂正だけが書けなかった実行は、正常に終わったものとして扱う (履歴は全部書けている)。

    /// <summary>訂正の一覧のファイル名 (<c>.sftpwatcher</c> の中)。</summary>
    public const string CorrectionsFileName = "corrections.tsv";

    /// <summary>訂正の理由の文言。「取得した版が途中だった」とは決め付けない (利用者がサーバー側で作り直した場合も、同じ行になる)。</summary>
    public const string ServerUpdatedReason = "取得後にサーバー側で更新";

    /// <summary>共有違反のときに、その場で待ってやり直す回数と間隔 (ミリ秒)。解析ソフトが一覧を一瞬だけ開いている場合のため。</summary>
    private static readonly int[] CorrectionShareRetryMilliseconds = [20, 50, 100];

    private HashSet<string>? _correctionIds;

    /// <summary>書けていない訂正 (操作 ID → 書く内容と、書けたら消す記録のファイル)。</summary>
    private readonly Dictionary<string, OwedCorrection> _unwrittenCorrections = new(StringComparer.Ordinal);

    /// <param name="RecordPath">書けたら消す記録 (.owed)。履歴がまだ書けていないときは null (journal は途中の跡として残し、次の起動で要確認に出す)。</param>
    private sealed record OwedCorrection(string Name, string? OldHash, string? NewHash, string Reason, string OldVersionPath, string? RecordPath);

    /// <summary>訂正の一覧のパス。</summary>
    public string CorrectionsPath => Path.Combine(StateDirectory, CorrectionsFileName);

    /// <summary>
    /// 完成名を差し替えたのに、訂正の一覧にまだ書けていない件数。0 でなければ、解析の側に差し替えが伝わっていない (要対応)。
    /// 書けるようになれば、走査のたびの書き直しで 0 に戻る。
    /// </summary>
    public int UnwrittenCorrectionCount
    {
        get { lock (_gate) { return _unwrittenCorrections.Count; } }
    }

    /// <summary>書けていない訂正を、もう一度書いてみる (走査のたびに呼ぶ)。書けたものは、残していた記録も片付ける。</summary>
    public void RetryUnwrittenCorrections()
    {
        lock (_gate)
        {
            if (_unwrittenCorrections.Count == 0)
            {
                return;
            }

            foreach (var (id, owed) in _unwrittenCorrections.ToArray())
            {
                if (!AppendCorrection(id, owed.Name, owed.OldHash, owed.NewHash, owed.Reason, owed.OldVersionPath))
                {
                    // 一覧そのものに書けない。残りも同じなので、次の機会に。
                    return;
                }

                _unwrittenCorrections.Remove(id);
                if (owed.RecordPath is { } record)
                {
                    DeleteJournal(record);
                }
            }
        }
    }

    /// <summary>
    /// 差し替えの後で、訂正の一覧に書けなかった。覚えておき、走査のたびに書き直す。履歴まで書けていれば、記録 (journal) を
    /// 訂正だけの記録 (.owed) に改名する (止まるまでに書けなくても、次の起動で書く。ファイルの復旧には使わせない)。
    /// </summary>
    private void NoteUnwrittenCorrection(string journal, bool historyWritten, string name, string? oldHash, string? newHash, string reason, string oldVersionPath)
    {
        string? record = null;
        if (historyWritten)
        {
            record = journal;
            var owed = Path.ChangeExtension(journal, ".owed");
            try
            {
                File.Move(journal, owed, overwrite: false);
                record = owed;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 改名もできない。journal のまま残す (次の起動では入れ替えの途中の跡として確認待ちになり、[取り直す] のときに訂正を書いてから消す)。
            }
        }

        lock (_gate)
        {
            _unwrittenCorrections[OperationIdOf(journal)] = new OwedCorrection(name, oldHash, newHash, reason, oldVersionPath, record);
        }
    }

    /// <summary>
    /// 訂正の一覧に 1 行足す (ディスクまで書き出す)。同じ操作 ID の行が既にあれば、何もしない。
    /// </summary>
    /// <returns>一覧に載っている (いま書けた、または既にあった) なら true。書けなかったら false。</returns>
    private bool AppendCorrection(string operationId, string name, string? oldHash, string? newHash, string reason, string oldVersionPath)
    {
        lock (_gate)
        {
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    return AppendCorrectionOnce(operationId, name, oldHash, newHash, reason, oldVersionPath);
                }
                catch (IOException ex) when (IsSharingViolation(ex) && attempt < CorrectionShareRetryMilliseconds.Length)
                {
                    // ほかのプログラムが、一瞬だけ開いている。少し待ってやり直す (待つのは合わせて 0.2 秒まで。残りは走査のたびの書き直しで)。
                    Thread.Sleep(CorrectionShareRetryMilliseconds[attempt]);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // 書けなかった。呼び出し側が覚えて、後で書き直す (履歴の失敗とは扱わない — 実行を「正常に終わっていない」にしない)。
                    return false;
                }
            }
        }
    }

    private bool AppendCorrectionOnce(string operationId, string name, string? oldHash, string? newHash, string reason, string oldVersionPath)
    {
        // ほかのプログラム (解析ソフト・tail) が書き込みを許して開いていても書けるよう、読み書きの共有を許して開く。
        using var stream = new FileStream(CorrectionsPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);
        if (_correctionIds is null)
        {
            // 途中で読めなくなったときに、欠けた一覧を「読めた」ことにしないよう、読み終えてから入れる。
            var ids = new HashSet<string>(StringComparer.Ordinal);
            using (var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 4096, leaveOpen: true))
            {
                while (reader.ReadLine() is { } line)
                {
                    var parts = line.Split('\t');
                    if (parts.Length == 7 && !line.StartsWith('#'))
                    {
                        ids.Add(parts[6]);
                    }
                }
            }

            _correctionIds = ids;
        }

        if (_correctionIds.Contains(operationId))
        {
            return true;
        }

        var text = new StringBuilder();
        if (stream.Length == 0)
        {
            text.Append("# SftpWatcher corrections v1\n");
            text.Append("# timeUtc\tname\toldSha256\tnewSha256\treason\toldVersionMovedTo\toperationId\n");
        }
        else
        {
            // 前の行が途中で切れていたら (書いている最中に電源が落ちた、など)、次の行がその続きにならないよう、先に改行を足す。
            stream.Seek(-1, SeekOrigin.End);
            if (stream.ReadByte() != '\n')
            {
                text.Append('\n');
            }
        }

        stream.Seek(0, SeekOrigin.End);

        text.Append(string.Join('\t',
            DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture), name, oldHash ?? "-", newHash ?? "-", reason,
            Path.GetRelativePath(Directory, oldVersionPath), operationId));
        text.Append('\n');
        stream.Write(Encoding.UTF8.GetBytes(text.ToString()));
        stream.Flush(flushToDisk: true);
        _correctionIds.Add(operationId);
        return true;
    }

    /// <summary>
    /// 起動のとき: 訂正だけが残っている記録 (.owed) から、訂正の一覧に書く。書けたら記録を消す。書けなければ、実行中に書き直す。
    /// </summary>
    private void RecoverOwedCorrections()
    {
        // 差し替えた順 (記録を書いた時刻の順) に書く。解析の側が、同じ名前の訂正を古い順に読めるように。
        var owedRecords = new List<(string Path, ReplaceJournalEntry Entry)>();
        foreach (var path in System.IO.Directory.EnumerateFiles(StateDirectory, "replace-*.owed").ToArray())
        {
            try
            {
                // 形が合わないものは、消さずに残す (訂正の唯一の手がかりかもしれない)。
                if (ReadReplaceJournal(path) is { } read)
                {
                    owedRecords.Add((path, read));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 読めない。次の起動で。
            }
        }

        foreach (var (path, read) in owedRecords.OrderBy(record => record.Entry.CreatedTicks))
        {
            // 古い版の SHA-256 は、退避先の実物を測ったもの (記録にあるのは置き換える前に確かめた値で、その後に保存し直されていることがある)。
            var id = OperationIdOf(path);
            var parked = Path.Combine(ReplacedDirectory, read.ParkedName);
            var parkedHash = HashFileShared(parked);
            if (AppendCorrection(id, read.Name, parkedHash, read.Hash, read.Reason, parked))
            {
                DeleteJournal(path);
            }
            else
            {
                lock (_gate)
                {
                    _unwrittenCorrections[id] = new OwedCorrection(read.Name, parkedHash, read.Hash, read.Reason, parked, path);
                }
            }
        }
    }

    /// <summary>差し替えの記録 (journal・.owed) のファイル名から、操作 ID を取り出す。</summary>
    private static string OperationIdOf(string journalPath) => Path.GetFileNameWithoutExtension(journalPath)["replace-".Length..];
}
