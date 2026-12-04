using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace SftpWatcher.Core;

/// <summary>ローカルに既にあるファイルが、これから取ろうとするリモートのファイルとどういう関係にあるか。</summary>
public enum ExistingLocalFile
{
    /// <summary>同じ名前のものは無い。ダウンロードしてよい。</summary>
    None,

    /// <summary>このアプリが過去に取得した記録があり、ローカルにも変わらずに残っている。</summary>
    CompletedByHistory,

    /// <summary>
    /// 履歴は無いが、同じ名前で、サイズも更新日時もリモートと同じファイルがある。未検証のまま取得済みとして扱える。
    /// </summary>
    /// <remarks>
    /// サイズだけでは判断しない。検出器の画像はどの露光でも同じサイズになるので、別の Run の同名ファイルを
    /// 「取得済み」と取り違えると、新しい Run の画像を永久に取りに行かなくなる。このアプリ (や WinSCP) は取得時に
    /// ローカルの更新日時をリモートに合わせるので、日時まで一致していれば同じファイルとみなせる。
    /// </remarks>
    SameWithoutHistory,

    /// <summary>同じ名前で、サイズまたは更新日時の違うファイルがある。黙って上書きしない。</summary>
    Different,

    /// <summary>大文字小文字だけが違う名前のファイルがある。Windows では同じファイルを指してしまう。</summary>
    CaseCollision,

    /// <summary>
    /// このアプリの取得の記録が無い、同じ名前・同じ大きさの既存ファイルがある。取得した内容 (全量の SHA-256) と見比べてから採用する。
    /// </summary>
    VerifyContents,
}

/// <summary>転送した内容と、保存先の既存の同名ファイルを見比べた結果 (<see cref="LocalFileStore.VerifyExistingAsync"/>)。</summary>
public enum ExistingVerification
{
    /// <summary>内容が一致した。既存ファイルを取得済みとして記録した。</summary>
    Match,

    /// <summary>内容が違う、または通常のファイルとして読めない (フォルダ、リンク)。既存ファイルは残し、利用者の確認を待つ。</summary>
    Mismatch,

    /// <summary>既存ファイルが無くなっていた。見比べる相手が無いので、普通に確定してよい (確定は上書きしない)。</summary>
    Missing,

    /// <summary>他のプログラムが使用中で読めなかった。一致とも不一致とも言えないので、後でもう一度確かめる。</summary>
    Busy,
}

/// <summary>取り直した新しい版を、どこへ置いたか。</summary>
public enum RefetchPlacement
{
    /// <summary>古い方を退避して、完成名に置いた (古い方が無かった・完成名が既に新しい版だった、も含む)。</summary>
    Replaced,

    /// <summary>
    /// 手を引いた: 完成名の古い方を確かめられない (ほかのソフトが開いている・内容が履歴と違う・置き換えに失敗した)。
    /// 新しい版は <c>.sftpwatcher\pending</c> に置き、完成名は古い版のまま、利用者の確認を待つ (自動では試し直さない)。
    /// </summary>
    Withdrawn,
}

/// <summary>取り直した新しい版の確定の結果。</summary>
/// <param name="Path">新しい版を置いたパス (完成名、または pending の中)。</param>
/// <param name="Placement">どこへ置いたか。</param>
/// <param name="OldMovedTo">古い方を退避した先 (置き換えたとき)。</param>
/// <param name="Note">要確認に出す文 (手を引いたときの理由と場所、入れ替えの直前に保存された版を退避したとき)。無ければ null。</param>
public readonly record struct RefetchResult(string Path, RefetchPlacement Placement, string? OldMovedTo, string? Note);

/// <summary>履歴 1 件。</summary>
public readonly record struct HistoryRecord(long Size, DateTime LastWriteTimeUtc);

/// <summary>
/// 保存先フォルダの扱いをまとめる: 安全なパスの検証、一時ファイル、完成名への確定、取得履歴、空き容量。
/// </summary>
/// <remarks>
/// <para>
/// 保存先フォルダの中に、このアプリ専用の隠しフォルダ <c>.sftpwatcher</c> を作り、履歴と一時ファイルをそこに置く。
/// 転送中のファイルは <c>.sftpwatcher\tmp</c> の中の、他と重ならない名前で作るので、保存先フォルダに途中のファイルが見えることがない。
/// 同じボリュームの中なので、完成名への改名は一瞬で終わり、途中の状態が完成名で見えることもない。
/// </para>
/// <para>
/// 履歴は接続先・リモートディレクトリごとに別のファイルにするので、別の Run の履歴と混ざらない。
/// 履歴は追記だけの単純なテキストで、途中で切れた行や形の合わない行は読み飛ばす。
/// 履歴を書けなくなっても、取得そのものは続ける (履歴の無いファイルは、次回の起動時にリモートと見比べて採用し直せる)。
/// </para>
/// </remarks>
public sealed partial class LocalFileStore : IDisposable
{
    public const string StateDirectoryName = ".sftpwatcher";

    private const int MaxRehashOnStartup = 20;

    /// <summary>
    /// 起動のとき、更新日時が履歴と合わない取得済みのファイルの内容を確かめるのに、最初の 20 件を超えて使ってよい時間。
    /// これを過ぎても確かめきれなかった分は、取得済みに戻さず、照合待ちに回す。
    /// </summary>
    internal TimeSpan StartupRehashBudget { get; set; } = TimeSpan.FromSeconds(5);

    private static readonly char[] InvalidChars = Path.GetInvalidFileNameChars();

    // ファイルシステムによっては更新日時の刻みが粗い (FAT は 2 秒)。その分だけ食い違いを許す。
    private static readonly TimeSpan TimeTolerance = TimeSpan.FromSeconds(2);

    private readonly object _gate = new();
    private readonly object _spaceGate = new();
    private long _reservedBytes;

    // 予約から、実際のディスクの消費へ移った量の累計 (空き容量を尋ねている間の変化を補正するのに使う)。
    private long _consumedBytes;
    /// <summary>
    /// 取得元の識別子。持ち主の確認で、別の書き方を同じ取得元と判定したときは、持ち主の識別子 (保存先を使い始めたときの書き方) に替わる。
    /// </summary>
    private string _sourceIdentity;

    // 保存先にある全ファイル (名前の大文字小文字を区別しない — NTFS の見え方に合わせる)。
    // Size が負のものは、ファイルはまだ無いが名前だけ押さえてある印。
    private readonly Dictionary<string, (string ActualName, long Size, DateTime LastWriteTimeUtc)> _localFiles = new(StringComparer.OrdinalIgnoreCase);

    // 履歴にあり、かつローカルに変わらずに実在するもの。
    private readonly Dictionary<string, HistoryRecord> _completed = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTime?> _completedUtc = new(StringComparer.Ordinal);

    internal DateTime? GetCompletedUtc(string name)
    {
        lock (_gate) { return _completedUtc.GetValueOrDefault(name); }
    }

    // このアプリがダウンロードしたファイルの、取得時の SHA-256 (履歴の種類 D のもの)。
    // 取り直しのときに「ローカルにあるのは、たしかに自分が取得したままのファイルか」を確かめるのに使う。
    private readonly Dictionary<string, string> _downloadedHashes = new(StringComparer.Ordinal);

    // 起動時の照合で、取得した後に内容が変わっていたと分かった名前。
    // たまたまサイズと日時がリモートと合っても、取得済みとして採用し直さない。
    private readonly HashSet<string> _modifiedLocally = new(StringComparer.Ordinal);

    // 失効した候補の ID (pending の中のファイル名)。以前の版が履歴に書いた X の行を読む (その候補は、利用者の確認待ちにもしない)。
    private readonly HashSet<string> _invalidatedCandidates = new(StringComparer.Ordinal);

    private const string InvalidatedLine = "X";

    /// <summary>
    /// 完成名にあるファイルが、このアプリが取得したままのもので、その内容 (SHA-256) が <paramref name="sha256"/> と同じか。
    /// 履歴の記録だけでなく、いまのファイルの内容も読んで確かめる (読んでいる間も、ほかのプログラムは開ける)。
    /// </summary>
    public bool HasDownloadedContent(string name, string sha256)
    {
        if (ParentProblem(name) is not null)
        {
            // 保存先の中のフォルダがリンクなどに変わっている。その先のファイルを手元の版とはみなさない
            // (取り直しの確定へ進み、そこで手を引いて、確かめた新しい版を残す。codex2 s3 A4)。
            return false;
        }

        string? known;
        lock (_gate)
        {
            if (!_downloadedHashes.TryGetValue(name, out known))
            {
                return false;
            }
        }

        return string.Equals(known, sha256, StringComparison.Ordinal)
            && string.Equals(HashFileShared(GetFinalPath(name)), sha256, StringComparison.Ordinal);
    }

    /// <summary>取り直した新しい版のうち、入れ替えなかったもの (利用者の確認待ち) を置くフォルダ (<c>.sftpwatcher\pending</c>)。</summary>
    public string PendingDirectory => Path.Combine(StateDirectory, "pending");

    /// <summary>
    /// 内容の確かめの結果。「今は読めない」を「違う」と分けて返す — ウイルス対策ソフトなどが一時的に開いているだけのファイルを、
    /// 壊れた・書き換えられたと扱って、取得済みの新しい版を捨てたり、自動の差し替えを止めたりしないため (A1)。
    /// </summary>
    private enum ContentCheck
    {
        /// <summary>大きさと SHA-256 が記録どおり。</summary>
        Match,

        /// <summary>読めたが、大きさか SHA-256 が違う (または、比べる相手の SHA-256 が無い)。</summary>
        Mismatch,

        /// <summary>ファイルが無い。</summary>
        Missing,

        /// <summary>ほかのプログラムが開いていて (共有違反・ロック)、今は読めない。</summary>
        Busy,

        /// <summary>そのほかの理由 (権限・装置の一時的な不調) で、今は読めない。</summary>
        Unreadable,
    }

    /// <summary>今は読めない (待てば読めるかもしれない) という結果か。</summary>
    private static bool CannotReadNow(ContentCheck check) => check is ContentCheck.Busy or ContentCheck.Unreadable;

    /// <summary>
    /// 内容を確かめたファイル。ほかのプログラムが書き込めない形 (共有は読み取りと削除だけ) で開いたままにしてある
    /// (閉じるまで、ほかのプログラムは中身を書き換えられない)。
    /// </summary>
    private sealed class VerifiedFile(FileStream stream, string hash) : IDisposable
    {
        /// <summary>確かめた内容の SHA-256 (読んだ実体のもの)。</summary>
        public string Hash { get; } = hash;

        public void Dispose() => stream.Dispose();
    }

    /// <summary>
    /// ファイルを、ほかのプログラムが書き込めない形で開いて、大きさと全量の SHA-256 を確かめる。一致したら、開いたまま <paramref name="held"/> に返す
    /// (閉じるまで、内容は書き換えられない。別名に書いて置き換える形の保存や、消して作り直すことはできるので、置き換えた後で退避先の内容を確かめる)。
    /// </summary>
    /// <param name="size">期待する大きさ (null なら確かめない)。</param>
    /// <param name="hash">期待する SHA-256 (null なら、比べる相手が無いので Mismatch)。</param>
    private static ContentCheck OpenVerified(string path, long? size, string? hash, out VerifiedFile? held)
    {
        held = null;
        FileStream? stream = null;
        try
        {
            stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 1 << 20, FileOptions.SequentialScan);
            if (hash is null || (size is { } expected && stream.Length != expected))
            {
                return ContentCheck.Mismatch;
            }

            var actual = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
            if (!string.Equals(actual, hash, StringComparison.Ordinal))
            {
                return ContentCheck.Mismatch;
            }

            held = new VerifiedFile(stream, actual);
            stream = null;
            return ContentCheck.Match;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return ContentCheck.Missing;
        }
        catch (IOException ex) when (IsSharingViolation(ex))
        {
            return ContentCheck.Busy;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ContentCheck.Unreadable;
        }
        finally
        {
            stream?.Dispose();
        }
    }

    /// <summary>あるファイルの内容が、記録した大きさと SHA-256 のとおりか (開いたままにはしない)。</summary>
    private static ContentCheck CheckContent(string path, long? size, string? hash)
    {
        var check = OpenVerified(path, size, hash, out var held);
        held?.Dispose();
        return check;
    }

    private int _replacedCount;
    private long _replacedBytes;

    /// <summary>退避した古い版を置くフォルダ (<c>.sftpwatcher\replaced</c>)。このアプリは、ここのファイルを自動では消さない。</summary>
    public string ReplacedDirectory => Path.Combine(StateDirectory, "replaced");

    /// <summary>
    /// 退避した古い版 (<see cref="ReplacedDirectory"/>) の件数。起動のときに数え、その後は退避するたびに足す
    /// (監視の間に利用者が片付けた分は、次の起動まで反映しない)。
    /// </summary>
    public int ReplacedCount
    {
        get { lock (_gate) { return _replacedCount; } }
    }

    /// <summary>退避した古い版の、合計の大きさ (バイト)。</summary>
    public long ReplacedBytes
    {
        get { lock (_gate) { return _replacedBytes; } }
    }

    // 名前ごとの、自動で取り直した回数と、最後に取り直した時刻 (履歴の注釈の行に残したもの。再起動しても数え直さないため)。
    private readonly Dictionary<string, (int Count, DateTime LastUtc)> _autoRefetchRecords = new(StringComparer.Ordinal);

    // 履歴の中の、自動の取り直しの回数の行。注釈 (#) の形にしてあるので、この行を知らない版のアプリや、別の取得元からの
    // 読み取り (名前の持ち主を調べる) は、読み飛ばす。同じ名前の行が複数あれば、最後のものを採る。
    private const string AutoRefetchLinePrefix = "# auto-refetch\t";

    /// <summary>履歴に残っている、名前ごとの自動の取り直しの回数と、最後に取り直した時刻。</summary>
    public IReadOnlyList<(string Name, int Count, DateTime LastUtc)> GetAutoRefetchCounts()
    {
        lock (_gate)
        {
            return [.. _autoRefetchRecords.Select(pair => (pair.Key, pair.Value.Count, pair.Value.LastUtc))];
        }
    }

    /// <summary>ある名前を自動で取り直した回数を、履歴に残す (履歴を書けなくても例外は出さない)。</summary>
    public void NoteAutoRefetchCount(string name, int count, DateTime utcNow)
    {
        lock (_gate)
        {
            _autoRefetchRecords[name] = (count, utcNow);
            if (_historyWriter is not { } writer)
            {
                return;
            }

            try
            {
                StartHistoryLine(writer);
                writer.Write(AutoRefetchLinePrefix);
                writer.Write(name);
                writer.Write('\t');
                writer.Write(count.ToString(CultureInfo.InvariantCulture));
                writer.Write('\t');
                writer.Write(utcNow.ToString("O", CultureInfo.InvariantCulture));
                writer.Write('\n');
                writer.Flush();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
            {
                NoteHistoryFailure(ex);
            }
        }
    }

    /// <summary>
    /// 起動時に、前回の実行が取り直しの置き換えの途中で終わっていたのを復旧した内容 (ログ用。無ければ空)。
    /// </summary>
    public IReadOnlyList<string> RecoveryNotes { get; private set; } = [];

    /// <summary>置き換えの各段階の直後に呼ばれる (その時点でプロセスが落ちた場合の試験用)。</summary>
    internal Action<string>? ReplaceStageHook { get; set; }

    /// <summary>[取り直す] の片付け (<see cref="ReleaseHeld"/>) の始めに、名前を渡して呼ばれる (片付けの間に、ほかの処理が進む場合の試験用)。</summary>
    internal Action<string>? ReleaseHeldHook { get; set; }

    /// <summary>退避先などの名前に付ける日時の文字列を差し替える (試験用)。</summary>
    internal Func<string>? StampOverride { get; set; }

    private readonly HashSet<string> _foreignNames = new(StringComparer.OrdinalIgnoreCase);
    public int ForeignCandidateCount => _foreignNames.Count;
    public long ForeignCandidateBytes { get; private set; }

    private FileStream? _lock;
    private StreamWriter? _historyWriter;
    private string? _historyProblem;
    private bool _historyProblemReported;

    private readonly Func<long> _availableSpace;

    public LocalFileStore(string localDirectory, string sourceIdentity) : this(localDirectory, sourceIdentity, null) { }

    internal LocalFileStore(string localDirectory, string sourceIdentity, Func<long>? availableSpace)
    {
        Directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(localDirectory));
        _sourceIdentity = sourceIdentity;
        _availableSpace = availableSpace ?? (() => GetAvailableFreeSpace(Directory));
        StateDirectory = Path.Combine(Directory, StateDirectoryName);
        TempDirectory = Path.Combine(StateDirectory, "tmp");
        HistoryPath = HistoryPathFor(sourceIdentity);
    }

    /// <summary>取得元の識別子から決まる、取得の履歴のパス。</summary>
    private string HistoryPathFor(string identity) =>
        Path.Combine(StateDirectory, $"history-{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)), 0, 6).ToLowerInvariant()}.tsv");

    /// <summary>保存先フォルダ (絶対パス)。</summary>
    public string Directory { get; }

    public string StateDirectory { get; }

    public string TempDirectory { get; }

    /// <summary>
    /// 取得の履歴のパス。<see cref="Initialize"/> の持ち主の確認で、別の書き方を同じ取得元と判定したときは、持ち主の履歴のパスに替わる
    /// (履歴のファイルは、いまのホスト名の文字列からではなく、持ち主の記録から決める)。
    /// </summary>
    public string HistoryPath { get; private set; }

    /// <summary>履歴にはあったが、ローカルから消えていた (またはサイズが変わっていた) 件数。再取得の候補になる。</summary>
    public int HistoryEntriesWithoutLocalFile { get; private set; }

    /// <summary>履歴にあるが、ローカルのファイルの内容が取得時と違っていた件数 (取得済みとは扱わない)。</summary>
    public int LocallyModified { get; private set; }

    /// <summary>
    /// 更新日時が履歴と合わないファイルが多すぎて、内容の照合を省いた (このファイルシステムでは日時を保てないとみなした)。
    /// </summary>
    public bool SkippedContentCheck { get; private set; }

    /// <summary>同じ保存先を過去に使った、別の取得元 (接続先とリモートディレクトリ)。取り違えの注意を促すために使う。</summary>
    public IReadOnlyList<string> OtherSources { get; private set; } = [];

    /// <summary>履歴と突き合わせて取得済みと確認できた件数。</summary>
    public int CompletedCount
    {
        get
        {
            lock (_gate)
            {
                return _completed.Count;
            }
        }
    }

    /// <summary>
    /// 保存先を用意し、履歴を読み、ローカルを 1 回だけ走査して突き合わせる。
    /// 同じ保存先を別の SftpWatcher が使っているときは <see cref="IOException"/>。
    /// </summary>
    /// <summary>詳しいログ (差し替えの各段階など。null なら書かない)。</summary>
    internal IWatcherLog? Log { get; init; }

    /// <summary>直近の <see cref="Initialize"/> の内訳 (段階ごとの時間と件数。詳しいログ用)。</summary>
    internal string? PreparationSummary { get; private set; }

    public void Initialize()
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();

        // 続ける Run の保存先か (保存先 ID) を、何かを作る前に照合する (別の媒体に、フォルダも排他のファイルも作らない)。
        CheckExpectedDestination();
        System.IO.Directory.CreateDirectory(Directory);

        // 順序: 排他 → 持ち主の確認 → その持ち主の復旧 (途中で終わった置き換え) → 掃除。
        // 持ち主を確かめる前には、保存先の中のものを何も動かさない — 別の取得元の作業物を、自分のものとして復旧・掃除しないため。

        // 作業用のフォルダがリンク (再解析ポイント) にすり替わっていたら、保存先の外へ書いてしまうので使わない。
        // 親を確かめてから子を作る (確かめる前に、リンクの先へフォルダを作ってしまわないように)。
        var stateDir = CreateRealDirectory(StateDirectory);

        // 二重起動で同じ保存先へ同時に書かないよう、排他のロックファイルを開いたままにする。
        try
        {
            _lock = new FileStream(Path.Combine(StateDirectory, "lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException ex) when (IsSharingViolation(ex))
        {
            throw new DestinationInUseException(Directory, ex);
        }
        catch (IOException ex)
        {
            // 共有違反のほかの失敗 (媒体のエラー、パスが無くなった、など)。「使用中」とは言い換えず、元の内容を伝える。
            throw new IOException($"保存先 {Directory} の作業用フォルダを開けません: {ex.Message}", ex);
        }

        var locked = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            EstablishOwner();
        }
        catch
        {
            // この保存先は使わない。排他を手放す (持ち主の取得元が、すぐに使えるように)。
            _lock.Dispose();
            _lock = null;
            throw;
        }

        _prepareTimes.Clear();
        _prepareTimes.Add(("排他", System.Diagnostics.Stopwatch.GetElapsedTime(started, locked)));
        _prepareTimes.Add(("持ち主の確認", System.Diagnostics.Stopwatch.GetElapsedTime(locked)));
        try
        {
            PrepareOwnedDestination(stateDir);
            PreparationSummary = string.Join("、", _prepareTimes.Select(t => $"{t.Stage} {DiagnosticText.Ms(t.Took)}"))
                + $"、保存先のファイル {DiagnosticText.Count(_preparedLocalFiles)} 件、片付けた一時ファイル {_preparedLeftovers} 件";
        }
        catch
        {
            // 準備の途中で失敗した。呼び出し側が後始末 (Dispose) をしなくても、履歴と排他を握ったままにしない
            // (直してからもう一度始めたときに、「使用中」と誤って伝えないように)。
            _historyWriter?.Dispose();
            _historyWriter = null;
            _lock?.Dispose();
            _lock = null;
            throw;
        }
    }

    /// <summary>持ち主を確かめた後の準備: 途中で終わった置き換えの復旧、掃除、履歴と保存先の突き合わせ。</summary>
    private void PrepareOwnedDestination(DirectoryInfo stateDir)
    {
        var tempDir = CreateRealDirectory(TempDirectory);
        if (File.Exists(HistoryPath) && (File.GetAttributes(HistoryPath) & FileAttributes.ReparsePoint) != 0)
        {
            throw new IOException($"{HistoryPath} がリンクになっています。安全のため使用しません。");
        }

        if (OperatingSystem.IsWindows())
        {
            stateDir.Attributes |= FileAttributes.Hidden;
        }

        // 訂正だけが残っている記録 (.owed) を、訂正の一覧に書く。それから、前回の入れ替えの途中の跡 (journal) を探す。
        // 跡は自動では直さない (何も動かさず、要確認に出す)。一時ファイルの掃除より前に探す — 跡の指す新しい版を、掃除で消さないため。
        var stage = System.Diagnostics.Stopwatch.GetTimestamp();
        RecoverOwedCorrections();
        FindInterruptedReplacements();
        MeasureReplaced();
        _prepareTimes.Add(("入れ替えの途中の跡の確認", System.Diagnostics.Stopwatch.GetElapsedTime(stage)));
        stage = System.Diagnostics.Stopwatch.GetTimestamp();
        _preparedLeftovers = 0;

        // 前回の強制終了などで取り残された途中のファイルを片付ける。完成扱いにはせず、最初から取り直す。
        // 消すのは、このアプリが作る形の名前 (32 桁の 16 進数 + .part) のものだけ。それ以外のファイルには触れない。
        // 途中の跡が指す一時ファイル (検証済みの新しい版) は消さない。読めない跡があれば、何を指しているか分からないので、1 つも消さない。
        foreach (var leftover in tempDir.EnumerateFiles("*.part"))
        {
            if (!_journalUnreadable && TempNamePattern().IsMatch(leftover.Name) && !_journalFiles.Contains(leftover.FullName))
            {
                try
                {
                    leftover.Delete();
                    _preparedLeftovers++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // 消せなくても害は無い (次の起動で、もう一度試す)。
                }
            }
        }

        // 作業用フォルダに残った、このアプリの書きかけ: 持ち主の記録の書きかけ (owner.json.new) と、保存先に書けるかを確かめたときのファイル (probe-*.tmp)。
        foreach (var leftover in stateDir.EnumerateFiles(OwnerFileName + ".new").Concat(stateDir.EnumerateFiles("probe-*.tmp")))
        {
            try
            {
                leftover.Delete();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 消せなくても害は無い。
            }
        }

        _prepareTimes.Add(("一時ファイルの片付け", System.Diagnostics.Stopwatch.GetElapsedTime(stage)));
        IReadOnlyList<string> skippedFolders;
        lock (_gate)
        {
            _localFiles.Clear();
            _completed.Clear();

            stage = System.Diagnostics.Stopwatch.GetTimestamp();
            foreach (var (name, file) in EnumerateLocalFiles(Directory, out skippedFolders))
            {
                _localFiles[name] = (name, file.Length, file.LastWriteTimeUtc);
            }

            _preparedLocalFiles = _localFiles.Count;
            _prepareTimes.Add(("保存先のファイルの一覧", System.Diagnostics.Stopwatch.GetElapsedTime(stage)));
            stage = System.Diagnostics.Stopwatch.GetTimestamp();

            // 実行中の印が残っていれば、前回の実行は正常に終わっていない。履歴を読む前に確かめておく。
            // ただし、同じ実行の中での作り直しで、前の保存先が記録を書き残さずに使い終えたのなら、残った印は「正常に閉じた」を
            // 書けなかった (媒体が外れていた) だけ。正常に終わったものとして扱う。
            var marker = File.Exists(RunningMarkerPath);
            RestartedWithinRun = marker && MarkerIsTrustedOwnRun();
            PreviousRunUnclean = marker && !RestartedWithinRun;
            var unverified = Reconcile();
            _prepareTimes.Add(("履歴の読み込みと照合", System.Diagnostics.Stopwatch.GetElapsedTime(stage)));
            stage = System.Diagnostics.Stopwatch.GetTimestamp();
            OtherSources = ReadOtherSources(unverified);
            OpenHistoryForAppend();
            PlaceRunningMarker();
            MarkRecheckRecords();
            _prepareTimes.Add(("履歴を開き、実行中の印を置く", System.Diagnostics.Stopwatch.GetElapsedTime(stage)));
        }

        if (skippedFolders.Count > 0)
        {
            var examples = string.Join("、", skippedFolders.Take(3).Select(folder => Path.Combine(Directory, LocalRelative(folder))));
            RecoveryNotes = [.. RecoveryNotes, $"保存先の中のフォルダ {skippedFolders.Count:N0} 個を読めませんでした (例: {examples})。そのフォルダの中へは、取得できないことがあります。権限を確かめてください。"];
        }

        // 起動時の知らせは、1 件ずつログに出る。同じ形の知らせが大量に並んで、ほかの知らせを流してしまわないよう、件数を抑える。
        if (RecoveryNotes.Count > MaxRecoveryNotes)
        {
            RecoveryNotes = [.. RecoveryNotes.Take(MaxRecoveryNotes),
                $"起動時の知らせが多いため、残りの {RecoveryNotes.Count - MaxRecoveryNotes:N0} 件は省きました。"];
        }
    }

    /// <summary>起動時の知らせ (<see cref="RecoveryNotes"/>) の件数の上限。</summary>
    internal const int MaxRecoveryNotes = 20;

    // 準備の内訳 (Initialize の中だけで使う)。
    private readonly List<(string Stage, TimeSpan Took)> _prepareTimes = [];
    private int _preparedLocalFiles;
    private int _preparedLeftovers;

    /// <summary>取り直しの置き換え・差し替えの段階を通った (試験の差し込みと、詳しいログ)。</summary>
    private void ReplaceStage(string stage, string name, string? detail = null)
    {
        ReplaceStageHook?.Invoke(stage);
        Log?.Debug($"差し替えの段階: {name}: {StageText(stage)}{(detail is null ? string.Empty : " (" + detail + ")")}");
    }

    private static string StageText(string stage) => stage switch
    {
        "journaled" => "途中の跡 (journal) を書いた",
        "placed" => "新しい版を完成名に置き、古い版を退避先 (replaced) へ移した",
        "recorded" => "取得を履歴に記録した",
        "corrected" => "訂正の一覧に書いた",
        "withdrawn" => "手を引いた (新しい版は pending、完成名は古い版のまま)",
        _ => stage,
    };

    /// <summary>
    /// pending にあるのに、どの確認待ちにも途中の跡にも当たらないファイル (取り直しの途中で終了した、片付けられなかった前の候補) を数えて知らせる。
    /// 起動のときは、動かさない・消さない。読めない跡があれば、何を指しているか分からないので、数えない (読めない跡の知らせが出ている)。
    /// </summary>
    private void NoteUnreferencedCandidates()
    {
        try
        {
            var kept = System.IO.Directory.Exists(TempDirectory) ? System.IO.Directory.GetFiles(TempDirectory, "*" + KeptSuffix).Length : 0;
            if (kept > 0)
            {
                // 前に、確かめたが入れ替えられなかった新しい版 (要確認で場所を知らせた)。履歴には書いていないので、ここで数だけ知らせる。
                RecoveryNotes = [.. RecoveryNotes, $"{TempDirectory} に、前に入れ替えられなかった新しい版が {kept:N0} 件あります (このアプリは動かしません。要らなければ消してください)。"];
            }

            if (_journalUnreadable || !System.IO.Directory.Exists(PendingDirectory))
            {
                return;
            }

            var waiting = new HashSet<string>(_held.Values.Select(held => held.Candidate).OfType<string>(), StringComparer.OrdinalIgnoreCase);
            var count = System.IO.Directory.GetFiles(PendingDirectory).Count(path => !waiting.Contains(Path.GetFileName(path)) && !_journalFiles.Contains(path));
            if (count > 0)
            {
                RecoveryNotes = [.. RecoveryNotes, $"{PendingDirectory} に、どの確認待ちにも当たらない新しい版が {count:N0} 件あります (このアプリは動かしません)。"];
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 数えられなくても、取得には関係しない。
        }
    }

    /// <summary>見本が、この大きさのファイルのものか (位置が、大きさの中に収まっているか)。</summary>
    private static bool SamplesBelongTo(ContentSample[] samples, long size) =>
        samples.All(sample => sample.Offset >= 0 && sample.Offset + sample.Length <= size);

    /// <summary>退避した古い版の件数と合計の大きさを数える (起動のとき)。</summary>
    private void MeasureReplaced()
    {
        var count = 0;
        var bytes = 0L;
        try
        {
            var folder = new DirectoryInfo(ReplacedDirectory);
            if (folder.Exists)
            {
                foreach (var file in folder.EnumerateFiles())
                {
                    count++;
                    bytes += file.Length;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 数えられなくても、取得には関係しない。
        }

        lock (_gate)
        {
            _replacedCount = count;
            _replacedBytes = bytes;
        }
    }

    /// <summary>退避先へ 1 件移したことを、総量に足す。</summary>
    private void NoteParked(string path)
    {
        try
        {
            var length = new FileInfo(path).Length;
            lock (_gate)
            {
                _replacedCount++;
                _replacedBytes += length;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 大きさを読めなかった。退避した量の表示が、その分だけ少なくなる (次の起動で数え直す)。
        }
    }

    /// <summary>
    /// 保存先の中のファイルを、サブフォルダも含めて列挙する。名前は保存先からの相対パス (区切りは '/')。
    /// 作業用フォルダ (<see cref="StateDirectoryName"/>) と、リンク (ジャンクションなど) になっているフォルダの中は見ない。
    /// 保存先そのものを読めないときは例外のまま (これまでどおり)。中のフォルダを読めないときは、飛ばして <paramref name="skipped"/> に入れる。
    /// </summary>
    internal static List<(string Name, FileInfo File)> EnumerateLocalFiles(string root, out IReadOnlyList<string> skipped)
    {
        var files = new List<(string Name, FileInfo File)>();
        var unreadable = new List<string>();
        var folders = new Stack<(DirectoryInfo Folder, string Prefix, int Depth)>();
        folders.Push((new DirectoryInfo(root), string.Empty, 0));
        while (folders.TryPop(out var item))
        {
            List<FileSystemInfo> children;
            try
            {
                children = [.. item.Folder.EnumerateFileSystemInfos()];
            }
            catch (Exception ex) when (item.Depth > 0 && ex is IOException or UnauthorizedAccessException)
            {
                unreadable.Add(item.Prefix.TrimEnd('/'));
                continue;
            }

            foreach (var child in children)
            {
                if (child is FileInfo file)
                {
                    files.Add((item.Prefix + file.Name, file));
                }
                else if (child is DirectoryInfo folder
                    && (folder.Attributes & FileAttributes.ReparsePoint) == 0
                    && item.Depth < RemoteFolders.MaxDepth
                    // 作業用フォルダは、どの深さでも数えない。
                    && !string.Equals(folder.Name, StateDirectoryName, StringComparison.OrdinalIgnoreCase)
                    // 作業用フォルダのある下のフォルダは、別の取得元の保存先 (0.1.0 で Run のフォルダを取得元にしたときなど)。
                    // その中の画像は、この保存先のものとして数えない・採用しない (codex2 s2 A2)。
                    && !IsOtherDestination(folder))
                {
                    folders.Push((folder, item.Prefix + folder.Name + "/", item.Depth + 1));
                }
            }
        }

        skipped = unreadable;
        return files;

        static bool IsOtherDestination(DirectoryInfo folder) =>
            System.IO.Directory.Exists(Path.Combine(folder.FullName, StateDirectoryName));
    }

    private static DirectoryInfo CreateRealDirectory(string path)
    {
        var info = new DirectoryInfo(path);
        if (!info.Exists)
        {
            info.Create();
            info.Refresh();
        }

        if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new IOException($"{path} がリンクになっています。安全のため使用しません。");
        }

        return info;
    }

    [GeneratedRegex("^[0-9a-f]{32}\\.part$")]
    private static partial Regex TempNamePattern();

    [GeneratedRegex("^history-[0-9a-f]{12}\\.tsv$")]
    private static partial Regex HistoryNamePattern();

    /// <summary>履歴とローカルの実体を突き合わせ、今も取得済みと言えるものだけを残す。</summary>
    private HashSet<string> Reconcile()
    {
        var unverified = new HashSet<string>(StringComparer.Ordinal);
        // 同じ名前が複数回あれば、最後の記録を採る。
        var latest = new Dictionary<string, (HistoryRecord Record, string? Hash, string? Alternate, char Kind)>(StringComparer.Ordinal);
        _downloadedHashes.Clear();
        _modifiedLocally.Clear();
        _autoRefetchRecords.Clear();
        _unresolvedChanges.Clear();
        _invalidatedCandidates.Clear();
        ResetRecheckRecords();
        var lastPublished = new Dictionary<string, (HistoryRecord Record, string? Hash, char Kind, ContentSample[]? Samples)>(StringComparer.Ordinal);
        _lastClosedUtc = null;
        var keptSamples = new Dictionary<string, ContentSample[]>(StringComparer.Ordinal);
        DateTime? lastRecordUtc = null;
        void KeepRowSamples(string name, ContentSample[]? samples)
        {
            if (samples is null)
            {
                keptSamples.Remove(name);
            }
            else
            {
                keptSamples[name] = samples;
            }
        }

        foreach (var (name, record, kind, hash, completedUtc, alternate) in ReadHistory(
            HistoryPath, (name, count, at) => _autoRefetchRecords[name] = (count, at), ApplyHistoryEvent, KeepRowSamples))
        {
            if (completedUtc is { } at && (lastRecordUtc is null || at > lastRecordUtc))
            {
                lastRecordUtc = at;
            }

            NoteHistoryRowForRecheck(name);
            NoteHistoryRowOrder(name);

            // 見本は、その行の版のものだけを使う (読み手は、この行を返す前に、この行の見本 — 無ければ null — を知らせてくる)。
            // 大きさに収まらない見本 (壊れた行) は、使わない。
            if (keptSamples.TryGetValue(name, out var kept) && (kept.Length == 0 || !SamplesBelongTo(kept, record.Size)))
            {
                keptSamples.Remove(name);
            }

            if (kind == 'D')
            {
                // 新しい版を完成名に置いた記録。それより前の「変わった」は、これで解決。
                _unresolvedChanges.Remove(name);
            }

            if (alternate is null)
            {
                // 完成名に置いた版の、最後の記録 (候補が失効した・無くなったときに、取得済みの版をここへ戻す)。
                lastPublished[name] = (record, hash, kind, keptSamples.GetValueOrDefault(name));
            }

            latest[name] = (record, hash, alternate, kind);
            _completedUtc[name] = completedUtc;
            if (kind == 'A' && hash is null)
            {
                unverified.Add(name);
            }
            else
            {
                unverified.Remove(name);
            }

            if (kind is 'R' or 'P')
            {
                // 取り直した版を pending に置いた記録。完成名のファイルには触れていないので、それについて覚えていること
                // (自分が取得したときのハッシュ) はそのまま残す。
            }
            else if (kind is 'D' or 'A' && hash is not null)
            {
                // D: ダウンロードした内容。A + SHA: 全量を取得して、既存ファイルと一致することを確かめた内容。
                // どちらも「完成名のファイルは、この SHA-256 の内容のはず」と言えるので、後の差し替えのときに照合の相手にできる。
                // SHA の無い A (大きさと日時だけで採用した、以前の記録) は、相手にしない。
                _downloadedHashes[name] = hash;
            }
            else
            {
                _downloadedHashes.Remove(name);
            }
        }

        // 取り直した版を pending に置いた記録 (R: 利用者の確認待ち。P: 暫定版の「開放されしだい入れ替える」)。どちらも利用者の確認待ちとして扱い、
        // 自動では動かさない (P も、自動では入れ替えない。[取り直す] で 1 回だけ試す)。完成名にある版は、その前の記録の版。
        // pending のファイルが無い (利用者が片付けた)・失効した候補なら、確認待ちにはしない (その名前の変化は未解決のままなので、取り直しの対象になる)。
        foreach (var (name, (_, _, alternate, _)) in latest.ToArray())
        {
            if (alternate is null)
            {
                continue;
            }

            var candidatePath = Path.Combine(PendingDirectory, alternate);
            // あるかどうかを確かめられない (権限・媒体の不調) ときも、無いと決めずに確認待ちに戻す (自動で取り直させない)。
            if (!_invalidatedCandidates.Contains(alternate) && ProbeFile(candidatePath) != false)
            {
                _held[name] = _held.TryGetValue(name, out var interrupted)
                    ? interrupted with { Candidate = alternate }
                    : new HeldName($"サーバー側で更新された新しい版を取得しましたが、入れ替えていません。保存先の {name} を見てから [取り直す] を押してください。"
                        + $"  新しい版: {candidatePath}  新しい版のファイルを動かすか消すと、次に監視を始めたときに確認待ちが外れます。", alternate, []);
            }

            // 見本も、完成名にある版のものに戻す (候補の見本を、完成名の版のものとして使わない)。
            keptSamples.Remove(name);
            if (lastPublished.TryGetValue(name, out var published))
            {
                latest[name] = (published.Record, published.Hash, null, published.Kind);
                if (published.Samples is { } publishedSamples)
                {
                    keptSamples[name] = publishedSamples;
                }
            }
            else
            {
                latest.Remove(name);
            }
        }

        var missing = 0;
        var doubtful = new List<(string Name, HistoryRecord Record, string? Hash)>();
        foreach (var (name, (record, hash, _, _)) in latest)
        {
            if (!_localFiles.TryGetValue(name, out var local) || local.ActualName != name || local.Size != record.Size)
            {
                // ローカルから消えた、またはサイズが変わった。履歴は信用せず、リモートと突き合わせてやり直す。
                missing++;
            }
            else if ((local.LastWriteTimeUtc - record.LastWriteTimeUtc).Duration() <= TimeTolerance)
            {
                _completed[name] = record;
            }
            else
            {
                // サイズは同じだが更新日時が違う。取得した後で、同じ大きさの別の内容に差し替わったかもしれない。
                doubtful.Add((name, record, hash));
            }
        }

        // 日時の合わないものは、履歴に残した SHA-256 と今の内容 (手元のファイルの全量) を比べて確かめる。
        // サーバーから取り直す必要は無い。最初の 20 件は必ず確かめ、それを超える分は、時間の予算 (StartupRehashBudget) の中で確かめる。
        // 確かめきれなかった分を「最初の 20 件が合っていたから」と大きさだけで取得済みに戻すことは、しない —
        // 21 件目だけ、人が同じ大きさの別の画像に替えているかもしれない。取得済みにはせず、照合待ち (全量を取得して見比べる) に回す。
        var modified = 0;
        var verified = 0;
        var leftUnchecked = 0;
        var unreadable = 0;
        var rehashStarted = System.Diagnostics.Stopwatch.GetTimestamp();
        foreach (var (name, record, hash) in doubtful)
        {
            if (hash is null
                || (verified + modified >= MaxRehashOnStartup && System.Diagnostics.Stopwatch.GetElapsedTime(rehashStarted) >= StartupRehashBudget))
            {
                // 履歴に SHA-256 が無い (照合の相手が無い)、または時間切れ。取得済みには戻さない。
                leftUnchecked++;
                continue;
            }

            var check = CheckContent(GetFinalPath(name), record.Size, hash);
            if (check == ContentCheck.Match)
            {
                _completed[name] = record;
                verified++;
            }
            else if (CannotReadNow(check))
            {
                // 今は読めない (ほかのプログラムが開いている)。書き換えられたとは決めず、取得済みにもしない。照合待ちに回す (A1)。
                unreadable++;
            }
            else
            {
                // 内容が変わっている。取得済みとは扱わず、あとでサイズと日時がリモートと合っても採用し直さない。
                _modifiedLocally.Add(name);
                modified++;
            }
        }

        if (unreadable > 0)
        {
            RecoveryNotes = [.. RecoveryNotes, $"保存先のファイル {unreadable:N0} 件は、ほかのプログラムが開いているなどで、起動のときに内容を確かめられませんでした。"
                + "取得済みとは扱いません。照合待ち (サーバーから全量を取得して、手元の内容と見比べる) か、取得した後で変わったと記録してあるものは要確認 (上書きしない) にします。対象は一覧で見てください。"];
        }

        if (leftUnchecked > 0)
        {
            RecoveryNotes = [.. RecoveryNotes, $"保存先のファイルの更新日時が、取得時の記録と食い違っているものが多く、{leftUnchecked:N0} 件は、起動のときには内容を確かめきれませんでした。"
                + "取得済みとは扱いません。照合待ち (サーバーから全量を取得して、手元の内容と見比べる) か、取得した後で変わったと記録してあるものは要確認 (上書きしない) にします。対象は一覧で見てください。"];
        }

        NoteUnreferencedCandidates();
        PlanRechecksOnStart(keptSamples, lastRecordUtc);
        HistoryEntriesWithoutLocalFile = missing;
        LocallyModified = modified;
        return unverified;
    }

    private static string? HashFile(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan);
            return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private void OpenHistoryForAppend()
    {
        var stream = new FileStream(HistoryPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
        try
        {
            var isNew = stream.Length == 0;
            var needsNewLine = false;
            if (!isNew)
            {
                // 前回、行の途中で書き込みが切れていたら、次の記録がその行につながってしまう。先に改行を足す。
                stream.Seek(-1, SeekOrigin.End);
                needsNewLine = stream.ReadByte() != '\n';
            }

            stream.Seek(0, SeekOrigin.End);
            _historyWriter = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            if (isNew)
            {
                _historyWriter.Write("# SftpWatcher history v2\n");
                _historyWriter.Write("# source: " + _sourceIdentity + "\n");
                _historyWriter.Write("# F\tname\tsize\tmtimeUtcTicks\tcompletedUtc\tkind(D=downloaded,A=adopted,R=refetched; new version held in pending for the user; P from older versions is read as R)\tsha256[\tfile in pending (P,R only)]\n");
                _historyWriter.Write("# lines starting with \"# auto-refetch\": name, number of automatic re-fetches so far, time of the last one (the last line for a name wins)\n");
                _historyWriter.Write("# C\tname\tsizeAtDownload\tmtimeUtcTicksAtDownload\tdetectedUtc\treason(A=size or mtime,S=content samples)\tremoteSize\tremoteMtimeUtcTicks = the server-side file changed after it was fetched (unresolved until a later D line or an S line for the name)\n");
                _historyWriter.Write("# S\tname\tcheckedUtc\tsha256 = the whole file was fetched again and has the same content as the local version (resolves C)\n");
                _historyWriter.Write("# F lines may have a 9th field: content samples of that version (offset:length:sha256;...); the 8th field is then the file in pending, or \"-\"\n");
            }
            else if (needsNewLine)
            {
                _historyWriter.Write('\n');
            }

            _historyWriter.Flush();
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    private List<string> ReadOtherSources(HashSet<string> unverified)
    {
        var others = new List<string>();
        _foreignNames.Clear();
        var unknownNames = false;
        foreach (var path in System.IO.Directory.EnumerateFiles(StateDirectory, "history-*.tsv"))
        {
            if (string.Equals(path, HistoryPath, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            try
            {
                using var reader = File.OpenText(path);
                if (reader.ReadLine() != "# SftpWatcher history v2")
                {
                    unknownNames = true;
                }

                while (reader.ReadLine() is { } line)
                {
                    if (line.StartsWith("# source: ", StringComparison.Ordinal))
                    {
                        others.Add(line["# source: ".Length..]);
                    }
                    else if (line.Length > 0 && line[0] != '#')
                    {
                        // 別の履歴では所有の可能性だけを調べる。末尾が壊れていても名前が読めれば照合対象。
                        var end = line.IndexOf('\t', Math.Min(2, line.Length));
                        if (!line.StartsWith("F\t", StringComparison.Ordinal) || end <= 2)
                        {
                            unknownNames = true;
                            continue;
                        }

                        var name = line[2..end];
                        if (_localFiles.ContainsKey(name) && (!_completed.ContainsKey(name) || unverified.Contains(name)))
                        {
                            _foreignNames.Add(name);
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                unknownNames = true;
            }
        }

        if (unknownNames)
        {
            // 読めない履歴があると、そこにある名前を除外できない。
            _foreignNames.UnionWith(_localFiles.Keys.Where(name => !_completed.ContainsKey(name) || unverified.Contains(name)));
        }

        // 旧版がメタデータだけで採用していた記録も、この取得元で一度照合し直す。
        foreach (var name in unverified)
        {
            if (_foreignNames.Contains(name))
            {
                _completed.Remove(name);
            }
        }

        ForeignCandidateBytes = _foreignNames.Sum(name => _localFiles[name].Size);
        return others;
    }

    /// <summary>履歴を読む。形の合わない行 (強制終了で途中まで書かれた行など) は読み飛ばす。</summary>
    /// <param name="path">履歴ファイル。</param>
    /// <param name="onAutoRefetch">自動の取り直しの回数の行 (名前・回数・最後に取り直した時刻) を見つけるたびに呼ぶ。</param>
    /// <param name="onEvent">変化の行 (C: 取得後に変わった、S: 同じと確かめた) を見つけるたびに、タブで分けた項目を渡して呼ぶ。</param>
    /// <param name="onSamples">取得の行ごとに、名前と、その行に残っていた内容の見本 (取得したときの、先頭・中央・末尾の SHA-256。無ければ null) を渡して呼ぶ。</param>
    internal static IEnumerable<(string Name, HistoryRecord Record, char Kind, string? Hash, DateTime? CompletedUtc, string? Alternate)> ReadHistory(
        string path, Action<string, int, DateTime>? onAutoRefetch = null, Action<string[]>? onEvent = null, Action<string, ContentSample[]?>? onSamples = null)
    {
        if (!File.Exists(path))
        {
            yield break;
        }

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        while (reader.ReadLine() is { } line)
        {
            // 記録の行は必ず "F" とタブで始まる。ファイル名が何で始まっていても、注釈の行 (#) と紛れない。
            // 種類 P・R (取り直した版を pending に置いた) の行だけは、8 番目に pending の中のファイル名が付く。古い版のアプリは、この行を読み飛ばす。
            var parts = line.Split('\t');
            if (parts[0] is ChangedLine or SameLine or InvalidatedLine)
            {
                onEvent?.Invoke(parts);
                continue;
            }

            if (line.StartsWith(ClosedLinePrefix, StringComparison.Ordinal) || line.StartsWith("# recheck-", StringComparison.Ordinal))
            {
                // 正常に閉じた時刻と、取得後の内容の読み直しの記録 (LocalFileStore.Session.cs)。
                onEvent?.Invoke(parts);
                continue;
            }

            if (line.StartsWith(AutoRefetchLinePrefix, StringComparison.Ordinal))
            {
                if (onAutoRefetch is not null
                    && parts.Length == 4
                    && parts[1].Length > 0
                    && int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var count)
                    && DateTime.TryParseExact(parts[3], "O", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at)
                    && at.Kind == DateTimeKind.Utc)
                {
                    onAutoRefetch(parts[1], count, at);
                }

                continue;
            }

            // 項目の数: 7 = これまでの形の D・A。8 = P・R (8 番目は pending の中のファイル名)。
            // 9 = 内容の見本つき (8 番目は pending の中のファイル名、無ければ "-"。9 番目が見本)。これまでの形の行も、そのまま読める。
            var hasAlternate = parts.Length >= 8 && parts[7] != "-";
            if (parts.Length is 7 or 8 or 9
                && parts[0] == "F"
                && parts[1].Length > 0
                && (parts[5] is "D" or "A" ? !hasAlternate && parts.Length != 8 : parts[5] is "R" or "P" && hasAlternate && parts[7].Length > 0 && parts[7].IndexOfAny(InvalidChars) < 0)
                && long.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var size)
                && long.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
                && ticks is >= 0 and <= 3155378975999999999
                && (parts[6] == "-" || IsSha256Hex(parts[6])))
            {
                // 古い履歴で取得時刻が読めなくても、サイズと更新日時の照合は使える。
                DateTime? completedUtc = DateTime.TryParseExact(parts[4], "O", CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind, out var when) && when.Kind == DateTimeKind.Utc ? when : null;
                // 見本は、行ごとに知らせる (この行に無ければ null — 前の行の見本を、この行の版のものとして使わせない)。
                onSamples?.Invoke(parts[1], parts.Length == 9 ? DecodeSamples(parts[8]) : null);

                yield return (parts[1], new HistoryRecord(size, new DateTime(ticks, DateTimeKind.Utc)), parts[5][0], parts[6] == "-" ? null : parts[6], completedUtc,
                    hasAlternate ? parts[7] : null);
            }
        }
    }

    private static bool IsSha256Hex(string value)
    {
        if (value.Length != 64)
        {
            return false;
        }

        foreach (var c in value)
        {
            if (!(char.IsAsciiDigit(c) || c is >= 'a' and <= 'f'))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// リモートのファイル名を、そのままローカルのファイル名として安全に使えるか検証する。
    /// 使えないときは理由を返す (保存先の外へ書き出さない・Windows が黙って別名にしてしまう名前を避ける)。
    /// サブフォルダの中のファイルは、取得元からの相対パス (区切りは '/'、例 <c>123456/data_000001.img</c>) で受け取り、
    /// 保存先の中の同じ構造のフォルダに置く。フォルダの名前も 1 つずつ、ファイル名と同じ決まりで確かめる。
    /// </summary>
    public string? ValidateName(string name)
    {
        if (string.IsNullOrEmpty(name) || name is "." or "..")
        {
            return "名前が空、または特殊な名前です。";
        }

        var segments = name.Split('/');
        if (segments.Length > RemoteFolders.MaxDepth + 1)
        {
            return "フォルダの階層が深すぎます。";
        }

        foreach (var segment in segments)
        {
            if (segment.Length == 0 || segment is "." or "..")
            {
                return "名前が空、または特殊な名前です。";
            }

            if (segment.Length > 240)
            {
                return "名前が長すぎます。";
            }

            // パス区切り、ドライブや代替データストリームを表す ':'、制御文字などはここで弾かれる。
            if (segment.IndexOfAny(InvalidChars) >= 0)
            {
                return "Windows のファイル名に使えない文字 (パス区切りなど) を含みます。";
            }

            if (WindowsNames.Problem(segment) is { } problem)
            {
                return problem;
            }

            // 作業用フォルダの名前は、どの深さのフォルダにも使わない (下の段にあれば、別の保存先の作業用フォルダとみなすため)。
            if (string.Equals(segment, StateDirectoryName, StringComparison.OrdinalIgnoreCase))
            {
                return "このアプリの作業用フォルダと同じ名前です。";
            }
        }

        // 念のため、組み立てたパスが保存先の中の、その名前のとおりの場所に収まることを確かめる。
        var expected = GetFinalPath(name);
        var full = Path.GetFullPath(expected);
        var relative = LocalRelative(name);
        if (!string.Equals(full, expected, StringComparison.OrdinalIgnoreCase)
            || !full.EndsWith(relative, StringComparison.Ordinal)
            || !full.StartsWith(Directory, StringComparison.OrdinalIgnoreCase))
        {
            return "保存先フォルダの外を指す名前です。";
        }

        return null;
    }

    /// <summary>名前 (取得元からの相対パス、区切りは '/') の、保存先の中のパス。</summary>
    public string GetFinalPath(string name) => Path.Combine(Directory, LocalRelative(name));

    /// <summary>取得元からの相対パスを、Windows の区切りに直す。</summary>
    private static string LocalRelative(string name) => name.Replace('/', Path.DirectorySeparatorChar);

    /// <summary>
    /// 相対パスの名前を、1 つのファイル名にする (pending と replaced に置く版の名前。'/' を '_' に替える)。
    /// 同じになった名前は <see cref="FreeName"/> が -2, -3, … を付けて分ける。
    /// 長くなりすぎたら、後ろ (ファイル名を含む) の 200 文字を残す — 日時 (20 文字)・重なりの番号・".released" を足しても、
    /// Windows の 1 要素の上限 (255 文字) を超えないため (codex2 s2 B)。
    /// </summary>
    private static string FlatName(string name)
    {
        const int Limit = 200;
        var flat = name.Replace('/', '_');
        return flat.Length <= Limit ? flat : flat[^Limit..];
    }

    /// <summary>
    /// サブフォルダの中のファイルの、保存先の中のフォルダを確かめる (作らない)。使えなければ理由 (「〜ので」に続く形)、使えれば null。
    /// 使わないもの: リンク (ジャンクションなど) になっているフォルダ (保存先の外へ書き出さないため)、
    /// 別の保存先 (作業用フォルダがある。0.1.0 で Run のフォルダを取得元にしたときの保存先など) のフォルダ、
    /// 大文字小文字だけが違う名前で既にあるフォルダ (別の Run の画像を、同じフォルダに混ぜないため)。
    /// </summary>
    private string? ParentProblem(string name)
    {
        var slash = name.LastIndexOf('/');
        if (slash < 0)
        {
            return null;
        }

        var current = Directory;
        foreach (var segment in name[..slash].Split('/'))
        {
            var parent = current;
            current = Path.Combine(current, segment);
            if (!System.IO.Directory.Exists(current))
            {
                // ここから下は、まだ無い (これから作る)。
                return null;
            }

            if (FolderProblem(parent, segment, current) is { } problem)
            {
                return problem;
            }
        }

        return null;
    }

    /// <summary>保存先の中の、既にあるフォルダ 1 つを確かめる (<see cref="ParentProblem"/>)。</summary>
    private static string? FolderProblem(string parent, string segment, string current)
    {
        if ((new DirectoryInfo(current).Attributes & FileAttributes.ReparsePoint) != 0)
        {
            return $"保存先の中のフォルダ {current} がリンク (ジャンクションなど) になっている";
        }

        if (System.IO.Directory.Exists(Path.Combine(current, StateDirectoryName)))
        {
            return $"保存先の中のフォルダ {current} は、別の取得元の保存先になっている (作業用フォルダ {StateDirectoryName} がある)";
        }

        // Windows は大文字小文字を区別しないので、綴りの違うフォルダが既にあると、そこへ入ってしまう。実際の綴りを確かめる。
        var actual = new DirectoryInfo(parent).EnumerateDirectories(segment).FirstOrDefault()?.Name;
        if (actual is not null && !string.Equals(actual, segment, StringComparison.Ordinal))
        {
            return $"保存先に、大文字小文字だけが違う名前のフォルダ {Path.Combine(parent, actual)} がある (Windows では同じフォルダになる)";
        }

        return null;
    }

    /// <summary>
    /// サブフォルダの中のファイルなら、保存先の中にそのフォルダを (上から順に) 作る。
    /// 使えないフォルダ (<see cref="ParentProblem"/>) なら <see cref="LocalFolderRefusedException"/>。
    /// 作った後で確かめる (2 つの転送が、綴りの違うフォルダを同時に作ろうとしても、どちらか一方だけが使う)。
    /// </summary>
    private void EnsureParentDirectory(string name)
    {
        var slash = name.LastIndexOf('/');
        if (slash < 0)
        {
            return;
        }

        EnsureFolderChain(name[..slash], $"{GetFinalPath(name)} を置きません。");
    }

    /// <summary>
    /// 保存先の中のフォルダを、上から 1 段ずつ作り、作った後で確かめる (<see cref="FolderProblem"/>)。使えない段があれば
    /// <see cref="LocalFolderRefusedException"/> (その下は作らない)。保存先そのもの (根) が無ければ作らない
    /// (USB を抜いた後に、同じドライブ文字の別の媒体へ、保存先ごと作らないため)。
    /// </summary>
    private void EnsureFolderChain(string folder, string refusal)
    {
        if (!System.IO.Directory.Exists(Directory))
        {
            throw new DirectoryNotFoundException($"保存先 {Directory} がありません。");
        }

        var current = Directory;
        foreach (var segment in folder.Split('/'))
        {
            var parent = current;
            current = Path.Combine(current, segment);
            System.IO.Directory.CreateDirectory(current);
            if (FolderProblem(parent, segment, current) is { } problem)
            {
                throw new LocalFolderRefusedException($"{problem}ので、{refusal}");
            }
        }
    }

    /// <summary>
    /// サーバー側のフォルダ (取得元からの相対パス、区切りは '/') を、中が空でも、保存先の中の同じ場所に作る (フォルダ構造を写す。
    /// 2026-12-03 作者の指示)。作れた・既にあったら null、作らなかったら理由。ファイルの親を作るときと同じ守りを通す
    /// (名前の検査 <see cref="ValidateName"/>、リンクになっているフォルダ・別の保存先・大文字小文字だけが違うフォルダの中には作らない)。
    /// 保存先に届かない・閉じたときは <see cref="LocalDestinationUnavailableException"/> (何も作らない)。
    /// </summary>
    public string? EnsureFolder(string folder)
    {
        if (ValidateName(folder) is { } invalid)
        {
            return invalid;
        }

        using var ticket = EnterPublishOrNull() ?? throw new LocalDestinationUnavailableException("保存先を閉じています。");
        if (!System.IO.Directory.Exists(Directory) || !System.IO.Directory.Exists(StateDirectory))
        {
            throw new LocalDestinationUnavailableException("保存先に届きません (ドライブが外れているか、共有が切れています)。");
        }

        try
        {
            EnsureFolderChain(folder, $"フォルダ {GetFinalPath(folder)} を作りません。");
            return null;
        }
        catch (LocalFolderRefusedException ex)
        {
            return ex.Message;
        }
        catch (DirectoryNotFoundException)
        {
            throw new LocalDestinationUnavailableException("保存先に届きません (ドライブが外れているか、共有が切れています)。");
        }
    }

    /// <summary>これから取ろうとするファイルについて、ローカルの既存ファイルとの関係を調べる。</summary>
    public ExistingLocalFile Classify(string name, long remoteSize, DateTime remoteLastWriteTimeUtc)
    {
        lock (_gate)
        {
            if (_completed.ContainsKey(name))
            {
                return ExistingLocalFile.CompletedByHistory;
            }

            if (!_localFiles.TryGetValue(name, out var local))
            {
                return ExistingLocalFile.None;
            }

            if (local.Size < 0)
            {
                // ClaimLocalName で名前だけ押さえた状態。ファイルはまだ無い
                // (リモート名どうしの大文字小文字の衝突は、ClaimLocalName の側で判定する)。
                return ExistingLocalFile.None;
            }

            if (local.ActualName != name)
            {
                return ExistingLocalFile.CaseCollision;
            }

            if (_modifiedLocally.Contains(name) || _unresolvedChanges.ContainsKey(name))
            {
                // 手元で変わった、または取得した後でサーバー側が変わったと記録してある (起動のときに、手元の版を照合できなかった)。
                // 同じ大きさでも、照合して採用する道には入れない — 要確認に出し、上書きしない (安定待ちに入れると、日時の指定で追跡から外れうる)。
                return ExistingLocalFile.Different;
            }

            if (local.Size != remoteSize)
            {
                // 大きさが違えば、内容は必ず違う。取得して見比べるまでもない。
                return ExistingLocalFile.Different;
            }

            // このアプリの取得の記録が無い既存ファイル (ほかの道具が置いた、別の取得元でも使った名前、履歴の 1 行が欠けた、など)。
            // 大きさと更新日時がサーバーと同じでも、それだけでは取得済みにしない — 検出器の画像は、別の Run の同名のものでも
            // 同じ大きさ・同じ日時になりうる。全量を取得して SHA-256 を見比べてから採用する。
            // 更新日時が違っていても (日時を保たない道具で取得した、など)、大きさが同じなら照合の対象にする。
            return ExistingLocalFile.VerifyContents;
        }
    }

    /// <summary>
    /// 保存先にあって、このアプリの取得の記録が無いファイルのうち、条件に合うものを数える
    /// (サーバーの一覧に無い、手元だけの名前を数えるのに使う)。
    /// </summary>
    public int CountUnrecordedLocalFiles(Func<string, bool> predicate)
    {
        lock (_gate)
        {
            var count = 0;
            foreach (var (name, local) in _localFiles)
            {
                if (local.Size >= 0 && !_completed.ContainsKey(name) && predicate(name))
                {
                    count++;
                }
            }

            return count;
        }
    }

    public bool TryGetCompleted(string name, out HistoryRecord record)
    {
        lock (_gate)
        {
            return _completed.TryGetValue(name, out record);
        }
    }

    /// <summary>
    /// 大文字小文字だけが違うリモート名どうしの衝突を調べるため、このローカル名を使うリモート名を登録する。
    /// 既に別のリモート名 (または既存のローカルファイル) が同じローカル名を使っていれば、その名前を返す。
    /// </summary>
    public string? ClaimLocalName(string name)
    {
        lock (_gate)
        {
            if (_localFiles.TryGetValue(name, out var existing))
            {
                return existing.ActualName == name ? null : existing.ActualName;
            }

            _localFiles[name] = (name, -1, default);
            return null;
        }
    }

    /// <summary>
    /// <see cref="ClaimLocalName"/> で押さえた名前を手放す (取得する前にリモートから消えたファイルの分)。
    /// 実際にファイルがある名前には何もしない。
    /// </summary>
    public void ReleaseLocalName(string name)
    {
        lock (_gate)
        {
            if (_localFiles.TryGetValue(name, out var existing) && existing.ActualName == name && existing.Size < 0)
            {
                _localFiles.Remove(name);
            }
        }
    }

    /// <summary>
    /// 転送した内容と保存先の既存ファイルを見比べる。一致すれば、そのハンドルを閉じる前に採用を記録する。
    /// </summary>
    /// <remarks>
    /// 既存ファイルには触れない (読むだけ)。「無い」と「使用中」は「不一致」と区別して返す —
    /// 無いなら普通に確定すればよく、使用中なら後でもう一度確かめればよいので、どちらも要確認にする理由が無い。
    /// それ以外の入出力エラー (権限、装置のエラーなど) は例外のまま呼び出し側へ流す。
    /// </remarks>
    public async Task<ExistingVerification> VerifyExistingAsync(string name, long size, DateTime modified, string hash, CancellationToken token)
    {
        var path = GetFinalPath(name);
        if (ParentProblem(name) is not null)
        {
            // 使えないフォルダ (リンク・別の取得元の保存先・綴りの違うフォルダ) の中のファイルは、採用しない
            // (無いものとして確定へ進み、そこで要確認になる。codex2 s2 A2)。
            return ExistingVerification.Missing;
        }

        try
        {
            if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            {
                return ExistingVerification.Mismatch;
            }

            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (stream.Length != size || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            {
                return ExistingVerification.Mismatch;
            }

            var actual = await SHA256.HashDataAsync(stream, token).ConfigureAwait(false);
            if (!string.Equals(Convert.ToHexStringLower(actual), hash, StringComparison.OrdinalIgnoreCase))
            {
                return ExistingVerification.Mismatch;
            }

            token.ThrowIfCancellationRequested();
            using var publishing = EnterPublish();
            Record(name, size, modified, 'A', hash);
            return ExistingVerification.Match;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            // 起動した後で、利用者が移動または削除した。押さえてある名前 (_localFiles) はそのままにする —
            // 呼び出し側がこの名前で確定するまで、大文字小文字だけが違う別の名前に使わせないため。
            return ExistingVerification.Missing;
        }
        catch (IOException ex) when (IsSharingViolation(ex))
        {
            return ExistingVerification.Busy;
        }
    }

    /// <summary>他のプログラムが開いている・範囲をロックしているために読めなかったか (待てば読めるようになる失敗)。</summary>
    private static bool IsSharingViolation(IOException ex)
    {
        const int errorSharingViolation = unchecked((int)0x80070020);
        const int errorLockViolation = unchecked((int)0x80070021);
        return ex.HResult is errorSharingViolation or errorLockViolation;
    }

    /// <summary>履歴の無い既存ファイルを、未検証のまま取得済みとして記録する。</summary>
    public void Adopt(string name, long size, DateTime lastWriteTimeUtc)
    {
        using var publishing = EnterPublish();
        Record(name, size, lastWriteTimeUtc, 'A', sha256: null);
    }

    /// <summary>
    /// 保存先にあるファイルの今の実体が、指定の名前・サイズ・更新日時のとおりかを、ディスクを読んで確かめる。
    /// (起動時に覚えた一覧ではなく、今の状態を見る。監視中に利用者がファイルを動かしているかもしれないため。)
    /// </summary>
    /// <returns>無ければ None、合っていれば SameWithoutHistory、違えば Different。</returns>
    public ExistingLocalFile CheckLocalFileNow(string name, long size, DateTime lastWriteTimeUtc)
    {
        FileInfo info;
        try
        {
            info = new FileInfo(GetFinalPath(name));
            if (!info.Exists)
            {
                // 無くなっていた。覚えていた一覧からも外す (同じ名前をダウンロードできるように)。
                lock (_gate)
                {
                    _localFiles.Remove(name);
                }

                return System.IO.Directory.Exists(info.FullName) ? ExistingLocalFile.Different : ExistingLocalFile.None;
            }

            var same = (info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0
                       && string.Equals(info.Name, name[(name.LastIndexOf('/') + 1)..], StringComparison.Ordinal)
                       && info.Length == size
                       && (info.LastWriteTimeUtc - lastWriteTimeUtc).Duration() <= TimeTolerance;
            return same ? ExistingLocalFile.SameWithoutHistory : ExistingLocalFile.Different;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ExistingLocalFile.Different;
        }
    }

    /// <summary>
    /// 保存先にある、この名前のファイルの、いまの大きさ (ディスクを読む)。無ければ -1。通常のファイルでなければ -2。
    /// </summary>
    public long GetLocalFileSizeNow(string name)
    {
        try
        {
            var info = new FileInfo(GetFinalPath(name));
            if (!info.Exists)
            {
                return System.IO.Directory.Exists(info.FullName) ? -2 : -1;
            }

            return (info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0 ? info.Length : -2;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return -2;
        }
    }

    /// <summary>保存先に <paramref name="requiredBytes"/> を書けるだけの空きがあるか。分からないときは true。</summary>
    public bool HasFreeSpace(long requiredBytes, long reserve, out long available)
    {
        available = QueryAvailableSpace(out var consumedBefore);
        lock (_spaceGate)
        {
            return SpaceFits(requiredBytes, reserve, AdjustForConsumed(available, consumedBefore));
        }
    }

    /// <summary>
    /// 空き容量を OS に尋ねる。ロックの外で行う — 保存先がネットワーク上だと応答が滞ることがあり、
    /// ロックを握ったまま待つと、書き込みのたびに同じロックを取るほかの転送まで止めてしまう。
    /// </summary>
    /// <param name="consumedBefore">尋ねる直前の「予約からディスクの消費へ移った量」。尋ねている間の変化を後で補正するのに使う。</param>
    private long QueryAvailableSpace(out long consumedBefore)
    {
        lock (_spaceGate)
        {
            consumedBefore = _consumedBytes;
        }

        return _availableSpace();
    }

    /// <summary>
    /// 空き容量を尋ねてからロックを取るまでの間に、ほかの転送がディスクを消費した分 (その分は予約からもう外れている) を、
    /// 尋ねた値から引く。引かないと、同じ量を「空き」と「予約の減り」の両方で数え、空きを多く見積もってしまう。ロックの中で呼ぶこと。
    /// </summary>
    private long AdjustForConsumed(long available, long consumedBefore) =>
        available < 0 ? available : Math.Max(0, available - (_consumedBytes - consumedBefore));

    private bool SpaceFits(long bytes, long reserve, long available)
    {
        if (bytes < 0 || reserve < 0 || bytes > long.MaxValue - _reservedBytes)
        {
            return false;
        }

        return available < 0 || (available >= reserve && available - reserve >= _reservedBytes
            && bytes <= available - reserve - _reservedBytes);
    }

    internal SpaceReservation? ReserveSpace(long bytes, long reserve, out long available)
    {
        available = QueryAvailableSpace(out var consumedBefore);
        lock (_spaceGate)
        {
            if (!SpaceFits(bytes, reserve, AdjustForConsumed(available, consumedBefore)))
            {
                return null;
            }

            _reservedBytes += bytes;
            return new SpaceReservation(this, bytes);
        }
    }

    /// <summary>
    /// これから書く分の空き容量の予約。同じ保存先のワーカーで共有する合計 (<see cref="_reservedBytes"/>) に数え、
    /// ディスクの空きから実際に引かれた分 (書き込み、または一時ファイルの事前確保) と、転送をやめたときの残りを返す。
    /// </summary>
    internal sealed class SpaceReservation(LocalFileStore store, long bytes) : IDisposable
    {
        // 予約のうち、まだディスクの空きから引かれていない分 (= 合計に数えている分)。
        private long _held = bytes;

        /// <summary>予定サイズのうち、まだ書いていない量 (予定を超える書き込みの打ち切りに使う)。</summary>
        public long Remaining { get; private set; } = bytes;

        /// <summary>
        /// 一時ファイルに、書く前から確保されている領域の大きさを知らせる。その分はもうディスクの空きから引かれているので、
        /// 予約の合計から外す (外さないと、同時に走るほかの転送から見て、同じ量を二重に引くことになる)。
        /// </summary>
        public void NoteAllocated(long allocatedBytes)
        {
            lock (store._spaceGate)
            {
                Consume(Math.Min(_held, Math.Max(0, allocatedBytes)));
            }
        }

        public void Written(int count)
        {
            lock (store._spaceGate)
            {
                // 確保済みの領域へ書いている間は、空きは減らない。確保した分を書き切った先から、予約を消費へ移す。
                Remaining -= count;
                if (_held > Remaining)
                {
                    Consume(_held - Math.Max(0, Remaining));
                }
            }
        }

        private void Consume(long amount)
        {
            _held -= amount;
            store._reservedBytes -= amount;
            store._consumedBytes += amount;
        }

        public void Dispose()
        {
            lock (store._spaceGate)
            {
                store._reservedBytes -= _held;
                _held = 0;
                Remaining = 0;
            }
        }
    }

    /// <summary>
    /// 開いているファイルに、ディスク上で確保されている領域の大きさ (バイト)。分からなければ 0。
    /// </summary>
    /// <remarks>
    /// 一時ファイルは予定サイズを事前に確保して作る (<see cref="CreateTemp"/>) が、確保が実際に効くかどうかは
    /// ファイルシステムによる。効いたと決めつけず、作った後の実際の値を尋ねる。分からないとき (Windows 以外など) は 0 を返し、
    /// 予約は全量のまま残る (二重に数えるが、空きを少なく見積もる安全な側)。
    /// </remarks>
    internal static long GetAllocatedBytes(FileStream stream)
    {
        if (!OperatingSystem.IsWindows())
        {
            return 0;
        }

        try
        {
            const int fileStandardInfo = 1;
            return GetFileInformationByHandleEx(stream.SafeFileHandle, fileStandardInfo, out var info, (uint)Marshal.SizeOf<FileStandardInfo>())
                ? Math.Max(0, info.AllocationSize)
                : 0;
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or NotSupportedException or EntryPointNotFoundException)
        {
            return 0;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileStandardInfo
    {
        public long AllocationSize;
        public long EndOfFile;
        public uint NumberOfLinks;
        public byte DeletePending;
        public byte Directory;
    }

    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(Microsoft.Win32.SafeHandles.SafeFileHandle file, int infoClass, out FileStandardInfo info, uint size);

    /// <summary>
    /// 転送用の一時ファイルを、このアプリ専用のフォルダに、他と重ならない名前で新しく作る。
    /// 既存のファイルを開くことは無い。
    /// </summary>
    public FileStream CreateTemp(long expectedSize, out string tempPath)
    {
        tempPath = Path.Combine(TempDirectory, Guid.NewGuid().ToString("N") + ".part");
        return new FileStream(tempPath, new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.Read,
            BufferSize = 0, // 呼び出し側が大きな塊で書くので、二重のバッファは持たない
            Options = FileOptions.Asynchronous | FileOptions.SequentialScan,
            PreallocationSize = Math.Max(0, expectedSize),
        });
    }

    public static void DeleteTemp(string? tempPath)
    {
        if (tempPath is null)
        {
            return;
        }

        try
        {
            File.Delete(tempPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 残っても完成扱いにはならず、次回の起動時に片付けられる。
        }
    }

    /// <summary>
    /// 書き終えて閉じた一時ファイルを完成名へ改名して確定し、履歴に記録する。
    /// </summary>
    /// <remarks>
    /// 完成名のファイルが既にあれば、上書きせず <see cref="IOException"/> を投げる (判定と改名は OS が一体で行うので、
    /// 直前に他のプログラムが同じ名前のファイルを作っていても壊さない)。
    /// 例外が出るのは改名までの失敗だけである。改名に成功した後で履歴を書けなかった場合は、例外にせず
    /// <see cref="TakeHistoryProblem"/> で知らせる — 画像そのものは正しく保存できているので、名前の衝突と取り違えさせない。
    /// </remarks>
    public string Commit(string tempPath, string name, long size, DateTime lastWriteTimeUtc, string? sha256, ContentSample[]? samples = null)
    {
        // 公開区間に入る (閉じられていたら、何も動かさずに PublishingClosedException)。
        using var publishing = EnterPublish();
        return CommitCore(tempPath, name, size, lastWriteTimeUtc, sha256, samples);
    }

    /// <summary>通常の確定の中身 (公開区間に入った後で呼ぶ)。</summary>
    private string CommitCore(string tempPath, string name, long size, DateTime lastWriteTimeUtc, string? sha256, ContentSample[]? samples)
    {
        var final = GetFinalPath(name);

        try
        {
            // 更新日時は、完成名で見えるようになる前に合わせておく。
            File.SetLastWriteTimeUtc(tempPath, lastWriteTimeUtc);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentOutOfRangeException)
        {
            // 日時を合わせられなくても、内容は正しいので続ける。
        }

        // サブフォルダの中のファイルは、保存先の中に同じ構造のフォルダを作って置く。
        EnsureParentDirectory(name);
        File.Move(tempPath, final, overwrite: false);
        Record(name, size, lastWriteTimeUtc, 'D', sha256, samples: samples);
        return final;
    }

    /// <summary>
    /// 取得した後でサーバー側が変わったファイルを取り直したときの確定。「1 回だけ試し、だめなら手を引く」(docs/design/refetch-simple.md)。
    /// 新しい内容は、既に一時ファイルへ取得・検証済みであること。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 完成名の古い版が、このアプリの取得したまま (履歴の SHA-256 と同じ) なら、新しい版を pending へ移し、途中の跡 (journal) を書いてから、
    /// OS の 1 回の置き換え (<see cref="File.Replace(string, string, string, bool)"/>) で、新しい版を完成名に、古い版を <c>replaced</c> へ移す。
    /// 古い版は消さない。履歴と訂正の一覧をディスクまで書いてから、跡を消す。
    /// </para>
    /// <para>
    /// 何か普通でないこと (古い版を開けない・無い内容の記録・内容が履歴と違う・置き換えの失敗) があれば、手を引く: 新しい版は pending に残し、
    /// 完成名は古い版のまま、履歴に「利用者の確認待ち」(R) を書いて、要確認で知らせる。自動では試し直さない (利用者の [取り直す] でだけ、もう 1 回試す)。
    /// </para>
    /// </remarks>
    public RefetchResult CommitRefetched(string tempPath, string name, long size, DateTime lastWriteTimeUtc, string? sha256, ContentSample[]? samples = null)
    {
        try
        {
            File.SetLastWriteTimeUtc(tempPath, lastWriteTimeUtc);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentOutOfRangeException)
        {
            // 日時を合わせられなくても、内容は正しいので続ける。
        }

        // 新しい版が、受け取ったときの内容のままか (確かめていない内容を完成名に置かない)。確かめられなければ手を引く (自動では取り直さない)。
        if (CheckContent(tempPath, size, sha256) != ContentCheck.Match)
        {
            return HoldWithoutCandidate(tempPath, name, "取得した内容を確かめられないので", "[取り直す] を押すと、もう 1 回取得します。");
        }

        // 保存先の中のフォルダが、取得した後でリンク (ジャンクションなど) や別の保存先に変わっていたら、入れ替えない (保存先の外を書き換えないため)。
        if (ParentProblem(name) is { } parentProblem)
        {
            // 検証済みの新しい版は消さずに残す (次の取り直しまでにサーバー側が変わっても、この版を回収できるように。codex2 s2 A5)。
            return HoldWithoutCandidate(tempPath, name, parentProblem + "ので", "保存先のフォルダを確かめてから、[取り直す] を押してください。", keepVerified: true);
        }

        var final = GetFinalPath(name);
        string? knownHash;
        lock (_gate)
        {
            _downloadedHashes.TryGetValue(name, out knownHash);
        }

        // 1. 完成名の古い版を、ほかのプログラムが書き込めない形で開き、SHA-256 が履歴の値と同じかを確かめる (置き換える直前まで開いておく)。
        var oldCheck = OpenVerified(final, null, knownHash, out var old);
        using (old)
        {
            // 完成名に、もう新しい版と同じ内容があるか (入れ替えの途中の跡を、利用者が [取り直す] で片付けた後、など)。あれば、何も動かさず記録だけする。
            var alreadyNew = oldCheck == ContentCheck.Match
                ? string.Equals(knownHash, sha256, StringComparison.Ordinal)
                : oldCheck == ContentCheck.Mismatch && CheckContent(final, size, sha256) == ContentCheck.Match;

            // ここまで (全量のハッシュ) は、公開区間の外。ここから先 (移動・置き換え・記録) が、公開。
            using var publishing = EnterPublish();
            if (oldCheck == ContentCheck.Missing)
            {
                // 古い版が無くなっていた。ふつうに確定する (完成名は上書きしない)。
                return new RefetchResult(CommitCore(tempPath, name, size, lastWriteTimeUtc, sha256, samples), RefetchPlacement.Replaced, null, null);
            }

            if (alreadyNew)
            {
                DeleteTemp(tempPath);
                Record(name, size, lastWriteTimeUtc, 'D', sha256, samples: samples);
                return new RefetchResult(final, RefetchPlacement.Replaced, null, null);
            }

            // 2. 新しい版を pending へ移す (手を引くときも、途中で終了したときも、新しい版はここにある)。退避先は、移す前に用意する
            // (用意できないときに、どの記録からも指されない版を pending に残さない)。移せなければ手を引く (自動では取り直さない)。
            string pendingPath;
            var parked = string.Empty;
            try
            {
                if (old is not null)
                {
                    parked = FreeName(CreateRealDirectory(ReplacedDirectory).FullName, $"{FlatName(name)}.{Stamp()}");
                }

                pendingPath = MoveToPending(tempPath, name);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return HoldWithoutCandidate(tempPath, name, $"保存先の中へ移せないので ({ex.Message.TrimEnd('。', '.')})",
                    "保存先の空きと書き込みの権限を見てから、[取り直す] を押してください。", keepVerified: true);
            }

            if (old is null)
            {
                var why = CannotReadNow(oldCheck) ? $"ほかのソフトが {name} を開いていたので、入れ替えていません。閉じてから [取り直す] を押してください。"
                    : knownHash is null ? $"取得の履歴に {name} の内容の記録が無いので、入れ替えていません。保存先の {name} を別の場所へ移してから [取り直す] を押すと、新しい版を置きます。"
                    : $"保存先の {name} の内容が取得の履歴と違うので、入れ替えていません。保存先の {name} を別の場所へ移してから [取り直す] を押すと、新しい版を置きます。";
                return Withdraw(pendingPath, name, size, lastWriteTimeUtc, sha256, samples, why, journal: null);
            }

            // 3. 途中の跡を、ディスクまで書く。
            var oldHash = old.Hash;
            string journal;
            try
            {
                journal = WriteReplaceJournal(name, Path.GetFileName(parked), Path.GetFileName(pendingPath), size, lastWriteTimeUtc, sha256, oldHash);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return Withdraw(pendingPath, name, size, lastWriteTimeUtc, sha256, samples,
                    $"入れ替えの途中の跡を書けないので ({ex.Message.TrimEnd('。', '.')})、入れ替えていません。保存先の空きと書き込みの権限を見てください。", journal: null);
            }

            ReplaceStage("journaled", name, Path.GetFileName(journal));

            // 4. 置き換え 1 回: 古い版を閉じ、新しい版を完成名に、古い版を退避先へ。
            old.Dispose();
            try
            {
                File.Replace(pendingPath, final, parked, ignoreMetadataErrors: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
                // 手を引く。何も動いていなければ、跡は要らない。動いたかもしれなければ、跡を残す (次の起動でも要確認に出る)。
                var untouched = File.Exists(pendingPath) && File.Exists(final) && !File.Exists(parked);
                if (untouched)
                {
                    DeleteJournal(journal);
                }

                var why = ex is IOException io && IsSharingViolation(io)
                    ? $"ほかのソフトが {name} を開いていたので、入れ替えていません。閉じてから [取り直す] を押してください。"
                    : $"{name} を入れ替えられませんでした ({ex.Message.TrimEnd('。', '.')})。{name}{(untouched ? string.Empty : $" と {parked}")} を見てください。";
                return Withdraw(pendingPath, name, size, lastWriteTimeUtc, sha256, samples, why, untouched ? null : journal);
            }

            ReplaceStage("placed", name);
            try
            {
                // 置き換えは、古い版の属性 (代替ストリームなど) を新しい版へ写す。その書き込みで更新日時が今の時刻になることがあるので、合わせ直す。
                File.SetLastWriteTimeUtc(final, lastWriteTimeUtc);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentOutOfRangeException)
            {
                // 日時を合わせられなくても、内容は正しいので続ける。
            }

            NoteParked(parked);

            // 5. 退避した版を確かめる。違えば、確かめてから置き換えるまでの間に、ほかのソフトが保存し直した。その版は退避先に残す (消していない)。
            // その名前は利用者の確認待ちにする (片付けられるまで、サーバー側でまた変わっても自動では取り直さない)。測れなかった SHA は書かない。
            var parkedHash = HashFileShared(parked);
            string? notice = null;
            if (!string.Equals(parkedHash, oldHash, StringComparison.Ordinal))
            {
                notice = (parkedHash is null
                    ? $"{name} を新しい版に入れ替えましたが、退避した版を読めないので、入れ替えの直前に確かめた版と同じかを確かめていません。{parked} を見てください。"
                    : $"{name} を新しい版に入れ替えましたが、入れ替えの直前に保存された版を退避しました。{parked} を見てください。")
                    + "この監視を続けている間は、サーバー側でまた変わっても、自動では取り直しません。";
                lock (_gate)
                {
                    _held[name] = new HeldName(notice, null, []);
                }
            }

            // 6. 取得の履歴 (D) と訂正の一覧をディスクまで書き、それから跡を消す。履歴に書けなければ、跡を残す (次の起動で要確認に出す)。
            var recorded = Record(name, size, lastWriteTimeUtc, 'D', sha256, samples: samples, toDisk: true);
            ReplaceStage("recorded", name);
            var corrected = AppendCorrection(OperationIdOf(journal), name, parkedHash, sha256, ServerUpdatedReason, parked);
            ReplaceStage("corrected", name, corrected ? "書けた" : "書けなかった。走査のたびに書き直す");
            if (!corrected)
            {
                // 訂正の一覧に書けなかった。覚えておき、走査のたびに書き直す (履歴まで書けていれば、跡を訂正だけの記録 .owed にする)。
                NoteUnwrittenCorrection(journal, recorded, name, parkedHash, sha256, ServerUpdatedReason, parked);
            }
            else if (recorded)
            {
                DeleteJournal(journal);
            }

            return new RefetchResult(final, RefetchPlacement.Replaced, parked, notice);
        }
    }

    /// <summary>
    /// 手を引く: 新しい版を pending に置いたまま、完成名は古い版のままにする。履歴に「利用者の確認待ち」(R) を書き、要確認に出す。
    /// 自動では試し直さない (<see cref="HeldNote"/> のある名前は、自動の取り直しの対象にしない)。
    /// </summary>
    private RefetchResult Withdraw(string pendingPath, string name, long size, DateTime lastWriteTimeUtc, string? sha256, ContentSample[]? samples, string why, string? journal)
    {
        var note = $"サーバー側で更新された新しい版を取得しましたが、{why}  新しい版: {pendingPath}";
        var held = new HeldName(note, Path.GetFileName(pendingPath), journal is null ? [] : [(journal, pendingPath)]);
        lock (_gate)
        {
            _held[name] = held;
        }

        // 確認待ちの印 (R) は、ディスクまで書く (電源断で消えると、次の起動で確認待ちが外れる)。書けなければ、そう知らせる。
        if (!Record(name, size, lastWriteTimeUtc, 'R', sha256, Path.GetFileName(pendingPath), samples, toDisk: true))
        {
            note += "  履歴に書けないので、監視を始め直すと、自動でもう一度試すことがあります。";
            lock (_gate)
            {
                _held[name] = held with { Note = note };
            }
        }

        ReplaceStage("withdrawn", name, why);
        return new RefetchResult(pendingPath, RefetchPlacement.Withdrawn, null, note);
    }

    /// <summary>
    /// 手を引く (新しい版を pending に置けない・確かめられない): 完成名は古い版のまま、利用者の確認待ちにする。
    /// 履歴には書かない (pending に版が無いので、次の起動では確認待ちにならない)。
    /// 確かめられなかった一時ファイルは片付ける。確かめた新しい版 (<paramref name="keepVerified"/>) は消さずに、一時フォルダの中で
    /// 起動のときの掃除に当たらない名前へ変えて残し、場所を知らせる (サーバー側がまた変わっても、取得できていた版を失わない)。
    /// </summary>
    private RefetchResult HoldWithoutCandidate(string tempPath, string name, string why, string advice, bool keepVerified = false)
    {
        string? kept = null;
        if (keepVerified && ProbeFile(tempPath) != false)
        {
            kept = tempPath;
            try
            {
                // 短い名前にする (元の名前に日時を足すと、長い名前では 1 要素の上限を超えて改名できない)。.part でないので、起動のときの掃除に当たらない。
                var to = FreeName(TempDirectory, $"{Path.GetFileNameWithoutExtension(tempPath)}{KeptSuffix}");
                File.Move(tempPath, to, overwrite: false);
                kept = to;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                // 名前を変えられない。そのまま残す (次の起動の掃除で消えることがある)。
            }
        }
        else
        {
            DeleteTemp(tempPath);
        }

        var note = $"サーバー側で更新された新しい版を取得しましたが、{why}、入れ替えていません。{name} は古い版のままです。{advice}"
            + (kept is null ? string.Empty : $"  新しい版: {kept}")
            + (kept is not null && kept == tempPath ? "  この新しい版は、次に監視を始めたときに消えることがあります。残すときは、その前に別の場所へコピーしてください。" : string.Empty);
        lock (_gate)
        {
            _held[name] = new HeldName(note, null, []);
        }

        ReplaceStage("withdrawn", name, why);
        return new RefetchResult(GetFinalPath(name), RefetchPlacement.Withdrawn, null, note);
    }

    /// <summary>新しい版を pending へ、まだ無い名前で移す (上書きしない)。移した先のパスを返す。</summary>
    private string MoveToPending(string path, string name)
    {
        var to = FreeName(CreateRealDirectory(PendingDirectory).FullName, $"{FlatName(name)}.{Stamp()}");
        File.Move(path, to, overwrite: false);
        return to;
    }

    /// <summary>フォルダの中で、まだ無い名前 (あれば -2, -3, … を付ける)。</summary>
    private static string FreeName(string folder, string fileName)
    {
        var path = Path.Combine(folder, fileName);
        for (var n = 2; File.Exists(path); n++)
        {
            path = Path.Combine(folder, $"{fileName}-{n}");
        }

        return path;
    }

    private string Stamp() => StampOverride?.Invoke() ?? DateTime.Now.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture);

    /// <summary>
    /// ファイルがあるか。あれば true、無いと確かめられたら false、確かめられない (権限・媒体の不調・フォルダだった) なら null
    /// (<see cref="File.Exists(string?)"/> は、確かめられないときも false を返すので、無いと取り違えないために使う)。
    /// </summary>
    // 確かめたが入れ替えられなかった新しい版を、一時フォルダに残すときの拡張子 (起動のときの掃除は *.part だけを消す)。
    private const string KeptSuffix = ".kept";

    private static bool? ProbeFile(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.Directory) == 0 ? true : null;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>ファイルの SHA-256。ほかのプログラムの読み書き・改名を妨げない形で読む。読めなければ null。</summary>
    private static string? HashFileShared(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 20, FileOptions.SequentialScan);
            return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>利用者の確認待ちの名前 1 件: 要確認に出す文、pending の中の新しい版、入れ替えの途中の跡 (journal と、それが指す新しい版)。</summary>
    private sealed record HeldName(string Note, string? Candidate, IReadOnlyList<(string Journal, string NewVersion)> Journals);

    // 利用者の確認待ちの名前 (手を引いた・入れ替えの途中の跡がある)。自動では取り直さない・動かさない。[取り直す] で外す (ReleaseHeld)。
    private readonly Dictionary<string, HeldName> _held = new(StringComparer.OrdinalIgnoreCase);

    // 入れ替えは済んだが、確かめてほしいこと (退避した版が、直前に確かめた版と違った)・読めない跡。名前 (跡なら記録のファイル名) → 文。この実行の間、要確認に出す。
    private readonly Dictionary<string, string> _notices = new(StringComparer.OrdinalIgnoreCase);

    // 残っている途中の跡が指す新しい版 (tmp・pending の中の絶対パス)。起動のときの掃除で消さない・片付けない。
    private readonly HashSet<string> _journalFiles = new(StringComparer.OrdinalIgnoreCase);

    // この起動で、読めない途中の跡があった (何を指しているか分からないので、一時ファイルも pending も片付けない)。
    private bool _journalUnreadable;

    /// <summary>この名前が利用者の確認待ちなら、要確認に出す文。そうでなければ null (自動の取り直しの対象にしてよい)。</summary>
    public string? HeldNote(string name)
    {
        lock (_gate)
        {
            return _held.TryGetValue(name, out var held) ? held.Note : null;
        }
    }

    /// <summary>
    /// 利用者が [取り直す] を押した: 確認待ちを片付ける (この後、1 回だけ試す)。新しい版のファイルは消さない
    /// (pending の前の新しい版も、入れ替えの途中の跡が指す新しい版も、replaced へ <c>*.released</c> として移す)。入れ替えの途中の跡は、
    /// 置き換えまで進んでいたなら、訂正の一覧に書いてから消す。
    /// 1 つでも片付けられなければ、確認待ちのまま残す (要確認の文もそのまま。取り直しは始めない)。
    /// </summary>
    /// <remarks>保存先のファイルを動かすので、取得の状態のロックの外で呼ぶ。</remarks>
    /// <returns>確認待ちでなかった、または片付けられたら true。片付けられなかったら false。</returns>
    public bool ReleaseHeld(string name)
    {
        ReleaseHeldHook?.Invoke(name);
        HeldName? held;
        lock (_gate)
        {
            if (!_held.TryGetValue(name, out held))
            {
                return true;
            }
        }

        // 片付けも公開の 1 つ (保存先を閉じた後・退役した後の古い確認の画面から、ファイルを動かさない)。
        using var publishing = EnterPublishOrNull();
        if (publishing is null)
        {
            return false;
        }

        // 前の新しい版は、消さずに replaced へ移す (確認待ちを片付けた印。次の起動で、履歴の R から確認待ちに戻さない)。
        // あるかどうかを確かめられない (権限・媒体の不調) ときは、無いと決めずに手を引く。
        var candidatePath = held.Candidate is { } c ? Path.Combine(PendingDirectory, c) : null;
        var candidateThere = candidatePath is null ? false : ProbeFile(candidatePath);
        if (candidateThere is null)
        {
            return false;
        }

        if (candidateThere == true && held.Candidate is { } candidate)
        {
            try
            {
                var to = FreeName(CreateRealDirectory(ReplacedDirectory).FullName, $"{candidate}.released");
                File.Move(Path.Combine(PendingDirectory, candidate), to, overwrite: false);
                NoteParked(to);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }

        // 入れ替えの途中の跡: 訂正の一覧に書く (要るなら) → 跡の指す新しい版を、消さずに replaced へ移す → 跡を消す。
        // 新しい版を tmp・pending に残すと、どの記録からも指されないまま残る (tmp なら、次の起動の掃除で消える)。
        foreach (var (journal, newVersion) in held.Journals)
        {
            if (!CorrectBeforeRelease(journal))
            {
                return false;
            }

            var newThere = ProbeFile(newVersion);
            if (newThere is null)
            {
                return false;
            }

            try
            {
                if (newThere == true)
                {
                    var to = FreeName(CreateRealDirectory(ReplacedDirectory).FullName, $"{Path.GetFileName(newVersion)}.released");
                    File.Move(newVersion, to, overwrite: false);
                    NoteParked(to);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }

            if (!DeleteJournal(journal))
            {
                return false;
            }

            lock (_gate)
            {
                _journalFiles.Remove(newVersion);
            }
        }

        // 片付けている間に、同じ名前が新しく確認待ちになっていたら (別の取り直しが手を引いた、など)、それは外さない。
        lock (_gate)
        {
            if (!_held.TryGetValue(name, out var current) || !ReferenceEquals(current, held))
            {
                return false;
            }

            _held.Remove(name);
        }

        return true;
    }

    /// <summary>
    /// 入れ替えの途中の跡を消す前に: 置き換えまで進んでいた (退避先がある、または完成名がもう新しい版) なら、訂正の一覧に書く
    /// (同じ操作 ID の行があれば、書き足さない)。SHA-256 は測ったものだけを書く: 古い版は退避先の実物、新しい版は完成名がそれと同じときだけ。
    /// </summary>
    /// <returns>跡を消してよければ true (書けた・書く必要が無い・跡がもう無い)。書けない・跡を読めないなら false。</returns>
    private bool CorrectBeforeRelease(string journal)
    {
        switch (ProbeFile(journal))
        {
            case false:
                return true;
            case null:
                return false;
        }

        ReplaceJournalEntry? entry;
        try
        {
            entry = ReadReplaceJournal(journal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }

        if (entry is not { } read)
        {
            return false;
        }

        // 退避先の名前は、置き換えの前には無かった名前 (FreeName) で、置き換えだけがそこへ古い版を移す。
        // 退避先が無く、完成名も新しい版でなければ、置き換えの前で止まった (完成名は古い版のまま)。訂正は要らない。
        // 退避先があっても、完成名が新しい版とは限らない (置き換えの途中の失敗・以前の版の 2 回の改名の途中)。そのときは新しい SHA を書かない。
        var parked = Path.Combine(ReplacedDirectory, read.ParkedName);
        if (ProbeFile(parked) is not { } parkedExists)
        {
            return false;
        }

        var final = GetFinalPath(read.Name);
        var finalHash = read.Hash is null ? null : HashFileShared(final);
        if (read.Hash is not null && finalHash is null && ProbeFile(final) != false)
        {
            // 完成名はあるが読めない (ほかのソフトが共有なしで開いている、など)。新しい版かどうか分からないので、跡を消さない。
            return false;
        }

        var finalIsNew = read.Hash is not null && string.Equals(finalHash, read.Hash, StringComparison.Ordinal);
        if (!parkedExists && !finalIsNew)
        {
            return true;
        }

        return AppendCorrection(OperationIdOf(journal), read.Name, parkedExists ? HashFileShared(parked) : null, finalIsNew ? read.Hash : null, read.Reason, parked);
    }

    /// <summary>入れ替えについて、利用者の確認が要るもの (確認待ちの名前と、確かめてほしいこと)。画面の知らせ用に、名前と文を返す。</summary>
    /// <param name="max">返す数の上限。</param>
    /// <param name="isTarget">
    /// 監視の対象の名前か (取得するファイルの名前・取得しないファイルの名前の条件)。対象でない名前の確認待ちは返さない
    /// (取得しないことにしたファイルを「要確認」に残さない。2026-12-04 作者の依頼)。記録そのものを読めないといった、名前に結び付かない知らせは、いつも返す。
    /// null なら絞らない。
    /// </param>
    public IReadOnlyList<(string Name, string Note)> GetReplaceAttention(int max = 20, Func<string, bool>? isTarget = null)
    {
        lock (_gate)
        {
            return [.. _held.Where(pair => isTarget is null || isTarget(pair.Key)).Select(pair => (pair.Key, pair.Value.Note))
                .Concat(_notices.Where(pair => !_held.ContainsKey(pair.Key)).Select(pair => (pair.Key, pair.Value)))
                .OrderBy(item => item.Key, StringComparer.Ordinal)
                .Take(max)];
        }
    }

    /// <summary>確認待ちの名前の新しい版が、pending にあるか (保存先にあるのは古い版)。入れ替えの途中の跡だけなら false。</summary>
    public bool HasHeldCandidate(string name)
    {
        lock (_gate)
        {
            return _held.TryGetValue(name, out var held) && held.Candidate is not null;
        }
    }

    /// <summary>保存先にある、この名前のファイルの大きさと更新日時 (起動のときに見たもの)。無ければ大きさ 0。</summary>
    public HistoryRecord GetLocalVersion(string name)
    {
        lock (_gate)
        {
            return _localFiles.TryGetValue(name, out var local) && local.Size >= 0 && local.ActualName == name
                ? new HistoryRecord(local.Size, local.LastWriteTimeUtc)
                : new HistoryRecord(0, DateTime.MinValue);
        }
    }

    /// <summary>
    /// 起動のとき: 前回の入れ替えの途中の跡 (journal) を探す。<b>何も動かさない</b>。跡のある名前は利用者の確認待ちにして、要確認に出す
    /// (自動の取り直しの対象にしない。[取り直す] で跡を消して、1 回だけ試す)。暫定版 (64fa739) の v1〜v3 の跡も、同じに扱う。
    /// 読めない跡があれば、一時ファイルと pending を片付けない (何を指しているか分からない)。
    /// </summary>
    private void FindInterruptedReplacements()
    {
        var notes = new List<string>();
        _held.Clear();
        _notices.Clear();
        _journalFiles.Clear();
        _journalUnreadable = false;
        foreach (var path in System.IO.Directory.EnumerateFiles(StateDirectory, "replace-*.journal"))
        {
            ReplaceJournalEntry? entry;
            try
            {
                entry = ReadReplaceJournal(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                entry = null;
            }

            if (entry is not { } read)
            {
                _journalUnreadable = true;
                var unreadable = $"画像の入れ替えの途中の記録 {path} を読めません。.sftpwatcher の一時ファイルと pending は、片付けずに残しています。"
                    + $"記録と {ReplacedDirectory} を見て、確かめ終えたら記録を消してください。";
                _notices[Path.GetFileName(path)] = unreadable;
                notes.Add(unreadable);
                continue;
            }

            var newVersion = NewVersionPathOf(read);
            _journalFiles.Add(newVersion);
            var files = $"退避先: {Path.Combine(ReplacedDirectory, read.ParkedName)}  新しい版: {newVersion}  記録: {path}";
            var note = $"前回、画像の入れ替えの途中で終了しました。次のファイルを確かめてください。  保存先の画像: {GetFinalPath(read.Name)}  {files}"
                + "  確かめたら [取り直す] を押してください (入れ替えが済んでいれば、訂正の一覧に書きます)。サーバー側に画像が無いときは、確かめてから記録を消してください。";
            _held[read.Name] = _held.TryGetValue(read.Name, out var earlier)
                ? earlier with { Note = $"{earlier.Note}  同じ画像の別の記録: {files}", Journals = [.. earlier.Journals, (path, newVersion)] }
                : new HeldName(note, null, [(path, newVersion)]);
            notes.Add($"{read.Name}: {note}");
        }

        RecoveryNotes = notes;
    }

    /// <summary>記録 (journal) の新しい版のある場所。</summary>
    private string NewVersionPathOf(ReplaceJournalEntry entry) => Path.Combine(entry.InPending ? PendingDirectory : TempDirectory, entry.NewName);

    private const string ReplaceJournalHeaderV1 = "replace v1";
    private const string ReplaceJournalHeader = "replace v2";
    private const string ReplaceJournalHeaderV3 = "replace v3";

    /// <summary>
    /// 途中の跡 (置き換えの記録) を書く (ディスクまで書き出す)。1 件の置き換えにつき 1 ファイルで、履歴と訂正の一覧に書けたら消す。
    /// 内容は 1 行 (v3): 書いた取得元の履歴ファイル名・書いた時刻・完成名・退避先のファイル名・新しい版のある場所 (pending) とファイル名・
    /// 大きさ・更新日時・新しい版の SHA-256・古い版の SHA-256・訂正の理由。ファイル名の 32 桁が、この置き換えの操作 ID (訂正の一覧と同じ)。
    /// </summary>
    private string WriteReplaceJournal(string name, string parkedName, string newName, long size, DateTime lastWriteTimeUtc, string? sha256, string? oldSha256)
    {
        var path = Path.Combine(StateDirectory, $"replace-{Guid.NewGuid():N}.journal");
        var line = string.Join('\t', ReplaceJournalHeaderV3, Path.GetFileName(HistoryPath), DateTime.UtcNow.Ticks.ToString(CultureInfo.InvariantCulture),
            name, parkedName, "pending", newName,
            size.ToString(CultureInfo.InvariantCulture), lastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture), sha256 ?? "-",
            oldSha256 ?? "-", ServerUpdatedReason) + "\n";
        try
        {
            using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            stream.Write(Encoding.UTF8.GetBytes(line));
            stream.Flush(flushToDisk: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 書き切れなかった跡は、まだ何も動かしていないので要らない。残すと、次の起動から「読めない跡」になって片付けを止める。
            DeleteJournal(path);
            throw;
        }

        return path;
    }

    /// <returns>消せた (もう無い) なら true。消せなくても、何も動かさない (次の起動で、跡として要確認に出る)。</returns>
    private static bool DeleteJournal(string path)
    {
        try
        {
            File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>途中の跡 1 件の内容。</summary>
    private readonly record struct ReplaceJournalEntry(
        string? Owner, long CreatedTicks, string Name, string ParkedName, bool InPending, string NewName, long Size, DateTime LastWriteTimeUtc, string? Hash)
    {
        /// <summary>古い版の SHA-256 (v3 の記録だけが持つ)。</summary>
        public string? OldHash { get; init; }

        /// <summary>訂正の理由 (v3 の記録だけが持つ)。</summary>
        public string Reason { get; init; } = ServerUpdatedReason;
    }

    /// <summary>途中の跡を読む (v1〜v3)。形が合わなければ null。</summary>
    private ReplaceJournalEntry? ReadReplaceJournal(string journal)
    {
        var parts = File.ReadAllText(journal, Encoding.UTF8).TrimEnd('\n', '\r').Split('\t');

        // 以前の形 (7 項目): 新しい版は一時ファイル。書いた取得元と時刻は載っていない。
        if (parts.Length == 7 && parts[0] == ReplaceJournalHeaderV1)
        {
            parts = [ReplaceJournalHeader, string.Empty, "0", parts[1], parts[2], "tmp", parts[3], parts[4], parts[5], parts[6]];
        }

        // v3 (12 項目): v2 の後に、古い版の SHA-256 と、訂正の理由。
        string? oldHash = null;
        var reason = ServerUpdatedReason;
        if (parts.Length == 12 && parts[0] == ReplaceJournalHeaderV3)
        {
            oldHash = IsSha256Hex(parts[10]) ? parts[10] : null;
            reason = parts[11].Length > 0 ? parts[11] : ServerUpdatedReason;
            parts = [ReplaceJournalHeader, .. parts[1..10]];
        }

        if (parts.Length != 10
            || parts[0] != ReplaceJournalHeader
            || !long.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var created)
            || ValidateName(parts[3]) is not null
            || parts[4].Length == 0 || parts[4].IndexOfAny(InvalidChars) >= 0
            || parts[5] is not ("tmp" or "pending")
            || parts[6].Length == 0 || parts[6].IndexOfAny(InvalidChars) >= 0
            || (parts[5] == "tmp" && !TempNamePattern().IsMatch(parts[6]))
            || !long.TryParse(parts[7], NumberStyles.None, CultureInfo.InvariantCulture, out var size)
            || !long.TryParse(parts[8], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
            || ticks is < 0 or > 3155378975999999999)
        {
            return null;
        }

        return new ReplaceJournalEntry(
            HistoryNamePattern().IsMatch(parts[1]) ? parts[1] : null, created, parts[3], parts[4], parts[5] == "pending", parts[6], size,
            new DateTime(ticks, DateTimeKind.Utc), IsSha256Hex(parts[9]) ? parts[9] : null)
        {
            OldHash = oldHash,
            Reason = reason,
        };
    }

    // 履歴への書き込みが失敗した後は、行の途中まで媒体に届いているかもしれない。次に書く行が、その続きにならないよう、先に改行を足す
    // (起動時にも、最後の行が途中で切れていないかを確かめている。こちらは、同じ実行の中で失敗した後の分)。
    private bool _historyTorn;

    /// <summary>履歴に 1 行を書き始める前に呼ぶ (_gate を握って)。前の書き込みが失敗していたら、改行を足す。</summary>
    private void StartHistoryLine(StreamWriter writer)
    {
        if (_historyTorn)
        {
            _historyTorn = false;
            writer.Write('\n');
        }
    }

    /// <summary>履歴への書き込みの失敗を覚える (_gate を握って)。</summary>
    private void NoteHistoryFailure(Exception ex)
    {
        _historyProblem ??= ex.Message;
        _historyTorn = true;
    }

    /// <summary>取得済みとして覚え、履歴に追記する。履歴を書けなくても例外は出さない。</summary>
    /// <param name="name">リモートの名前 (完成名)。</param>
    /// <param name="size">取得した内容の大きさ。</param>
    /// <param name="lastWriteTimeUtc">取得した内容の、リモートでの更新日時。</param>
    /// <param name="kind">
    /// D: ダウンロードして完成名に置いた。A: 既存ファイルを採用した。R: 取り直した版を pending に置き、利用者の確認を待っている
    /// (以前の版の P も、読むときは同じに扱う)。
    /// </param>
    /// <param name="sha256">取得した内容の SHA-256 (分からなければ null)。</param>
    /// <param name="alternate">種類 R のとき、pending の中のファイル名。</param>
    /// <param name="toDisk">ディスクまで書き出してから「書けた」とするか (入れ替えの後の D。途中の跡を消す前に要る)。</param>
    /// <returns>履歴に書けたら true。</returns>
    private bool Record(string name, long size, DateTime lastWriteTimeUtc, char kind, string? sha256, string? alternate = null, ContentSample[]? samples = null, bool toDisk = false)
    {
        lock (_gate)
        {
            var completedUtc = DateTime.UtcNow;
            if (kind == 'D')
            {
                // 新しい版を完成名に置いた。「取得後に変わった」の記録があれば、これで解決 (pending に置いただけでは、解決にしない)。
                _unresolvedChanges.Remove(name);
            }

            if (kind is 'R' or 'P' && alternate is not null)
            {
                // 新しい版は pending にある。完成名のファイルには触れていないので、それについて覚えていること (取得済みの版・内容) は変えない。
            }
            else
            {
                _completedUtc[name] = completedUtc;
                _completed[name] = new HistoryRecord(size, lastWriteTimeUtc);
                _modifiedLocally.Remove(name);
                _localFiles[name] = (name, size, lastWriteTimeUtc);
                if (kind is 'D' or 'A' && sha256 is not null)
                {
                    _downloadedHashes[name] = sha256;
                }
                else
                {
                    _downloadedHashes.Remove(name);
                }
            }

            if (_historyWriter is not { } writer)
            {
                return false;
            }

            try
            {
                StartHistoryLine(writer);
                WriteHistoryLine(writer, name, size, lastWriteTimeUtc, completedUtc, kind, sha256, alternate, samples);
                if (toDisk)
                {
                    FlushHistoryToDisk(writer, kind.ToString());
                }

                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
            {
                // 画像は保存できている。履歴だけが書けなかった (容量不足など)。
                // 次回の起動時、このファイルは「履歴の無い既存ファイル」としてリモートと見比べられ、同じなら採用される。
                NoteHistoryFailure(ex);
                return false;
            }
        }
    }

    private static void WriteHistoryLine(StreamWriter writer, string name, long size, DateTime lastWriteTimeUtc, DateTime completedUtc, char kind, string? sha256, string? alternate, ContentSample[]? samples = null)
    {
        writer.Write("F\t");
        writer.Write(name);
        writer.Write('\t');
        writer.Write(size.ToString(CultureInfo.InvariantCulture));
        writer.Write('\t');
        writer.Write(lastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture));
        writer.Write('\t');
        writer.Write(completedUtc.ToString("O", CultureInfo.InvariantCulture));
        writer.Write('\t');
        writer.Write(kind);
        writer.Write('\t');
        writer.Write(sha256 ?? "-");
        var waiting = kind is 'R' or 'P' && alternate is not null;
        if (waiting || samples is { Length: > 0 })
        {
            writer.Write('\t');
            writer.Write(waiting ? alternate : "-");
        }

        if (samples is { Length: > 0 })
        {
            // 取得したときの内容の見本。停止・再開をまたいで、取得した後の内容の読み直しをやり直すために残す。
            writer.Write('\t');
            writer.Write(EncodeSamples(samples));
        }

        writer.Write('\n');
        writer.Flush();
    }

    /// <summary>
    /// 履歴を書けなかったことを、まだ知らせていなければ 1 回だけ返す (ログに出すため)。問題が無ければ null。
    /// </summary>
    public string? TakeHistoryProblem()
    {
        lock (_gate)
        {
            if (_historyProblem is null || _historyProblemReported)
            {
                return null;
            }

            _historyProblemReported = true;
            return _historyProblem;
        }
    }

    /// <summary>保存先に書き込めることを、小さな試し書きで確かめる (接続テスト用)。</summary>
    public static void ProbeWritable(string directory)
    {
        System.IO.Directory.CreateDirectory(directory);
        var probe = Path.Combine(directory, $".sftpwatcher-probe-{Guid.NewGuid():N}.tmp");
        using (new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose))
        {
        }
    }

    /// <summary>空き容量 (バイト)。取得できなければ -1。</summary>
    public static long GetAvailableFreeSpace(string directory)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                // DriveInfo は UNC パスを扱えないので、フォルダを直接渡せる API を使う。
                return GetDiskFreeSpaceExW(directory, out var available, out _, out _) ? (long)Math.Min(available, long.MaxValue) : -1;
            }

            return new DriveInfo(Path.GetPathRoot(directory)!).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return -1;
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceExW(string directoryName, out ulong freeBytesAvailable, out ulong totalBytes, out ulong totalFreeBytes);

    public void Dispose()
    {
        // 以後の公開を閉じ、公開区間に入っている操作が終わるのを待ってから、履歴と排他を手放す
        // (入場済みの件数が 0 になるまで、保存先を次の実行に渡さない)。
        ClosePublishing();
        WaitForPublishingToDrain(TimeSpan.FromSeconds(30));

        // 履歴を閉じるのに失敗しても、排他ロックは必ず手放す (次の監視が同じ保存先を開けるように)。
        try
        {
            lock (_gate)
            {
                // 正常に閉じるときだけ、閉じた時刻を履歴に残して、実行中の印を消す。
                CloseSession();
                var writer = _historyWriter;
                _historyWriter = null;
                writer?.Dispose();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
            // 正常に閉じた記録を残せなかった。実行中の印が残るので、次の起動は「正常に終わっていない」として扱う。
        }
        finally
        {
            _lock?.Dispose();
            _lock = null;
        }
    }
}

/// <summary>Windows でファイル名・フォルダ名として使うと問題になる名前の判定。</summary>
public static class WindowsNames
{
    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$",
        "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "COM¹", "COM²", "COM³",
        "LPT0", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9", "LPT¹", "LPT²", "LPT³",
    };

    /// <summary>名前に問題があればその理由、無ければ null。使えない文字の検査は含まない。</summary>
    public static string? Problem(string name)
    {
        if (name.Length > 0 && name[^1] is '.' or ' ')
        {
            return "末尾がドットまたは空白です (Windows では別の名前になってしまいます)。";
        }

        var dot = name.IndexOf('.');
        var stem = (dot < 0 ? name : name[..dot]).TrimEnd(' ');
        return ReservedNames.Contains(stem) ? "Windows の予約名です。" : null;
    }
}

/// <summary>
/// サブフォルダの中のファイルを、保存先の中のそのフォルダに置けない (リンクになっている・別の保存先のフォルダ・大文字小文字だけが違うフォルダがある)。
/// 書き込みの失敗とは分け、そのファイルを要確認にする (試し直しても変わらないため)。
/// </summary>
public sealed class LocalFolderRefusedException(string message) : IOException(message);
