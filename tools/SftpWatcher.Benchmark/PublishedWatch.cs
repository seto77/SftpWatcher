using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace SftpWatcher.Benchmark;

/// <summary>
/// 生成器の記録 1 行: 名前・大きさ・SHA-256・書き終えた時刻・書き方の種類。
/// 同じ名前の行が複数あれば、書き終えた時刻の順に、その名前の「版」を表す (利用者がサーバー側で同じ名前を作り直した)。
/// </summary>
public readonly record struct GeneratedFile(string Name, long Size, string Hash, DateTime FinishedUtc, string Kind);

/// <summary>
/// 保存先の完成フォルダ直下 (解析ソフトが読む場所) を見張り、生成器の記録と独立に照合する。<c>live</c> と <c>watch-local</c> の合否の判定に使う。
/// </summary>
/// <remarks>
/// <para>
/// 判定は、完成名のファイルの内容だけで行う。取得したアプリの通知や内部の状態 (どこへ置いたか、取り直したか) は使わない —
/// 「途中の版を早く完成名に出し、正しい版は後から別の場所 (<c>.sftpwatcher\pending</c>) に届いた」1 枚について、
/// 速かった時刻と正しかった内容を、別々の版から取ってしまわないため。
/// </para>
/// <para>
/// 名前ごとに、完成名に見えた内容 (SHA-256) の移り変わりを、見えた時刻つきで覚える。判定のときに、生成器の記録と突き合わせる:
/// 最初に何かが現れた時刻、正しい内容が初めて現れた時刻、誤った内容 (生成器のどの版とも違う) が見えていた時間。
/// 「正 → 誤 → 正」と動いたものも、誤った版を公開したものとして数える。
/// </para>
/// <para>
/// 見張る名前は、生成器の記録に載った名前と、<see cref="Expect"/> で先に渡した予定の名前。生成器は、書き終えてから記録に行を足す。
/// 記録に載った名前だけを見張ると、「途中の版が完成名に出て、正しい版に変わってから、初めて記録に載る」順序を見逃すので、
/// 小さい正しさの試験では、予定の名前を先に渡す。
/// </para>
/// <para>
/// 内容の読み直し (SHA-256) は、ふつうは、完成名のファイルの大きさか更新日時が変わったときに行う。それに加えて、
/// 大きさも日時も同じまま入れ替わる場合に備えて、次のときにも読み直す: 取得したアプリが「置いた」と知らせてきたとき /
/// 別のファイルに入れ替わったとき (ファイルの識別子が変わった。見張る名前が多いときは、正しいと確かめていないものだけ調べる) /
/// 正しいと確かめていないものを、前に読んでから <see cref="RecheckEvery"/> たったとき。
/// 読めなかったときは「観測できず」と残す (誤り 0 とは言わない)。
/// </para>
/// </remarks>
public sealed class PublishedWatch(string localDirectory)
{
    /// <summary>完成名に見えた内容 1 つ。<see cref="Length"/> が負なら、ファイルが無くなっていた。<see cref="Hash"/> が null なら、読めなかった。</summary>
    private readonly record struct Seen(DateTime At, long Length, string? Hash);

    private sealed class NameState
    {
        public readonly List<Seen> Log = [];
        public (long Length, long Ticks) Signature = (-1, -1);
        public ulong Identity;
        public DateTime LastHashedUtc;
        public bool Unobserved;
    }

    /// <summary>正しいと確かめていない完成名を、大きさも日時も変わらなくても読み直す間隔。</summary>
    public static readonly TimeSpan RecheckEvery = TimeSpan.FromSeconds(5);

    // これより多くの名前を見張るときは、正しいと確かめてあるものについては、ファイルの識別子を毎回は調べない (名前ごとにファイルを開くため)。
    private const int IdentityWatchLimit = 500;

    private readonly Dictionary<string, NameState> _states = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<(string Name, DateTime Utc)> _hints = new();
    private readonly HashSet<string> _expected = new(StringComparer.Ordinal);

    /// <summary>完成名に何かが現れた名前の数。</summary>
    public int AppearedCount
    {
        get { lock (_states) { return _states.Values.Count(s => s.Log.Count > 0); } }
    }

    /// <summary>ある名前が、完成名に (内容はともかく) 現れたことがあるか。</summary>
    public bool HasAppeared(string name)
    {
        lock (_states) { return _states.TryGetValue(name, out var state) && state.Log.Count > 0; }
    }

    /// <summary>
    /// これから生成される予定の名前を、先に渡す (生成器の記録に載る前から見張る)。見張りは、取得を始める前に動かしておく。
    /// </summary>
    public void Expect(IEnumerable<string> names)
    {
        lock (_states)
        {
            _expected.UnionWith(names);
        }
    }

    /// <summary>
    /// 「この名前の完成名のファイルが、この時刻に置かれた (置き換わった)」という手掛かりを渡す (取得したアプリの通知など)。
    /// 次の <see cref="Observe"/> で、その名前を、大きさや日時が同じでも読み直し、渡した時刻のこととして覚える。
    /// 内容の正しさは、あくまで完成名のファイルを読んで決める。
    /// </summary>
    public void Hint(string name, DateTime utc) => _hints.Enqueue((name, utc));

    /// <summary>完成フォルダ直下を 1 回見る。見張っている名前について、いま完成名に見える内容を確かめ、変わっていれば時刻つきで覚える。</summary>
    public void Observe(IReadOnlyList<GeneratedFile> manifest, DateTime utcNow)
    {
        Dictionary<string, DateTime>? hinted = null;
        while (_hints.TryDequeue(out var hint))
        {
            (hinted ??= new(StringComparer.Ordinal))[hint.Name] = hint.Utc;
        }

        var versions = manifest.ToLookup(entry => entry.Name, StringComparer.Ordinal);
        string[] names;
        lock (_states)
        {
            names = [.. _expected.Union(versions.Select(group => group.Key), StringComparer.Ordinal)];
        }

        var watchIdentityOfAll = names.Length <= IdentityWatchLimit;
        foreach (var name in names)
        {
            var wasHinted = hinted is not null && hinted.ContainsKey(name);
            var stamp = wasHinted && hinted![name] <= utcNow ? hinted[name] : utcNow;
            Check(name, [.. versions[name]], stamp, wasHinted, watchIdentityOfAll);
        }
    }

    private void Check(string name, GeneratedFile[] known, DateTime stamp, bool forced, bool watchIdentityOfAll)
    {
        NameState state;
        lock (_states)
        {
            if (!_states.TryGetValue(name, out state!))
            {
                _states[name] = state = new NameState();
            }
        }

        var info = new FileInfo(Path.Combine(localDirectory, name));
        (long Length, long Ticks) signature;
        try
        {
            if (!info.Exists)
            {
                lock (_states)
                {
                    if (state.Log.Count > 0 && state.Log[^1].Length >= 0)
                    {
                        // 現れていたものが、完成名から消えた。
                        state.Log.Add(new Seen(stamp, -1, null));
                        state.Signature = (-1, -1);
                    }
                }

                return;
            }

            signature = (info.Length, info.LastWriteTimeUtc.Ticks);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 大きさと日時を読めなかった (置き換えの最中、など)。この間の内容は、観測できていない — 「誤り 0」で通さないよう、印を残す。
            lock (_states)
            {
                state.Unobserved = true;
            }

            return;
        }

        Seen? last;
        bool unchanged;
        lock (_states)
        {
            last = state.Log.Count > 0 ? state.Log[^1] : null;
            unchanged = signature == state.Signature;
        }

        // 生成器の記録に、この大きさの版が載った。「大きさが違うので読まなかった」ものは、読み直す。
        var sizeOnly = last?.Hash?.StartsWith("size:", StringComparison.Ordinal) == true;
        forced |= sizeOnly && known.Any(entry => entry.Size == signature.Length);
        var settled = last?.Hash is { } shown && known.Any(entry => string.Equals(entry.Hash, shown, StringComparison.OrdinalIgnoreCase));
        if (unchanged && !forced)
        {
            // 大きさも更新日時も、前に確かめたときと同じ。
            if (settled && !watchIdentityOfAll)
            {
                return;
            }

            var same = FileIdentity(info.FullName) == state.Identity;
            if (same && (settled || sizeOnly || stamp - state.LastHashedUtc < RecheckEvery))
            {
                return;
            }
        }

        // 生成器のどの版とも大きさが違えば、内容は必ず違う。読まずに、誤った版とする。
        var hash = known.Length > 0 && known.All(entry => entry.Size != signature.Length)
            ? "size:" + signature.Length.ToString(System.Globalization.CultureInfo.InvariantCulture)
            : Hash(info.FullName);
        var identity = FileIdentity(info.FullName);
        lock (_states)
        {
            if (hash is null)
            {
                // 読めなかった (置き換えの最中、ほかのプログラムが排他で開いている)。この間の内容は、観測できていない。
                state.Unobserved = true;
                if (state.Log.Count == 0)
                {
                    state.Log.Add(new Seen(stamp, signature.Length, null));
                }

                return;
            }

            state.Signature = signature;
            state.Identity = identity;
            state.LastHashedUtc = stamp;
            if (state.Log.Count > 0 && state.Log[^1] is { Hash: null, Length: >= 0 } unread)
            {
                // 現れたときには読めなかった。いま読めた内容を、そのときの内容として扱う (観測できなかった、という印は残す)。
                state.Log[^1] = unread with { Length = signature.Length, Hash = hash };
            }
            else if (state.Log.Count == 0 || !string.Equals(state.Log[^1].Hash, hash, StringComparison.Ordinal))
            {
                state.Log.Add(new Seen(stamp, signature.Length, hash));
            }
        }
    }

    /// <summary>
    /// ファイルの識別子 (ボリュームの中で、そのファイルの実体を指す番号)。名前が同じでも、別のファイルと入れ替わると変わる。
    /// 分からなければ 0。
    /// </summary>
    private static ulong FileIdentity(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            return 0;
        }

        try
        {
            using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return GetFileInformationByHandle(handle, out var information)
                ? ((ulong)information.FileIndexHigh << 32) | information.FileIndexLow
                : 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public long CreationTime;
        public long LastAccessTime;
        public long LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(Microsoft.Win32.SafeHandles.SafeFileHandle file, out ByHandleFileInformation information);

    private static string? Hash(string path)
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

    /// <summary>
    /// 最終の判定。いま完成名にあるファイルを 1 件ずつ読み直して生成器の記録と照合し、見張りの記録 (内容の移り変わり) から時刻を出す。
    /// </summary>
    /// <param name="manifest">生成器の記録。同じ名前の行が複数あれば、その名前の版 (書き終えた順)。</param>
    /// <param name="pendingDirectory">
    /// 取得したアプリが、完成名に置けなかった新しい版を置く場所 (<c>.sftpwatcher\pending</c>)。完成名が正しくない名前について、
    /// 正しい版がここにだけあるかを調べる (あっても未公開で、合格にはしない)。無ければ null。
    /// </param>
    /// <param name="utcNow">いまの時刻 (誤った版を公開したままのものの、公開していた時間の終わりに使う)。</param>
    /// <param name="isTarget">
    /// 完成フォルダ直下の、生成器の記録に無いファイルのうち、「余分な画像」として不合格にするものの条件 (対象のパターンに合う名前)。
    /// 渡さなければ、製品が作るファイルを除く全部。
    /// </param>
    /// <param name="productFiles">取得したアプリが、完成フォルダ直下に作ってよいファイルの名前 (余分とは数えない)。</param>
    public PublishedSummary Judge(
        IReadOnlyList<GeneratedFile> manifest,
        string? pendingDirectory,
        DateTime utcNow,
        Func<string, bool>? isTarget = null,
        IEnumerable<string>? productFiles = null)
    {
        var summary = new PublishedSummary();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in manifest.GroupBy(entry => entry.Name, StringComparer.Ordinal))
        {
            names.Add(group.Key);
            summary.Generated++;
            GeneratedFile[] versions = [.. group.OrderBy(entry => entry.FinishedUtc)];
            var latest = versions[^1];
            Seen[] log;
            var unobserved = false;
            lock (_states)
            {
                if (_states.TryGetValue(group.Key, out var state))
                {
                    log = [.. state.Log];
                    unobserved = state.Unobserved;
                }
                else
                {
                    log = [];
                }
            }

            // いまの完成名: 最後の版と同じ内容か。
            var path = Path.Combine(localDirectory, group.Key);
            var published = File.Exists(path);
            var correct = published && new FileInfo(path).Length == latest.Size && string.Equals(Hash(path), latest.Hash, StringComparison.OrdinalIgnoreCase);
            if (correct)
            {
                summary.Correct++;
            }
            else
            {
                (published ? summary.WrongNames : summary.MissingNames).Add(group.Key);
                if (pendingDirectory is not null && Directory.Exists(pendingDirectory)
                    && Directory.EnumerateFiles(pendingDirectory, group.Key + ".*").Any(waiting =>
                        string.Equals(Hash(waiting), latest.Hash, StringComparison.OrdinalIgnoreCase)))
                {
                    summary.UnpublishedNames.Add(group.Key);
                }
            }

            if (unobserved)
            {
                summary.UnobservedNames.Add(group.Key);
            }

            if (log.Length == 0)
            {
                continue;
            }

            // 内容の移り変わりを、生成器の版と突き合わせる。
            summary.FirstAppearanceDelays.Add((versions[0], (log[0].At - versions[0].FinishedUtc).TotalSeconds));
            var firstShown = new DateTime?[versions.Length];
            var newestShown = -1;
            var wrong = TimeSpan.Zero;
            var wrongSeen = false;
            for (var i = 0; i < log.Length; i++)
            {
                var until = i + 1 < log.Length ? log[i + 1].At : utcNow;
                var version = log[i].Hash is { } hash ? Array.FindIndex(versions, entry => string.Equals(entry.Hash, hash, StringComparison.OrdinalIgnoreCase)) : -1;
                if (version < 0)
                {
                    // 生成器のどの版とも違う内容 (途中の版、別のファイル)、または完成名から消えていた。
                    wrongSeen = true;
                    wrong += until > log[i].At ? until - log[i].At : TimeSpan.Zero;
                    continue;
                }

                firstShown[version] ??= log[i].At;
                if (version < newestShown)
                {
                    // 新しい版を見せた後で、それより古い版に戻した。
                    summary.RepublishedOlder++;
                }

                newestShown = Math.Max(newestShown, version);
            }

            if (wrongSeen)
            {
                summary.WrongPublished.Add((group.Key, wrong.TotalSeconds));
            }

            // 「正しい内容が現れた時刻」は、いまも正しいものについてだけ使う。
            // 最初の版より後の版 (サーバー側で作り直したもの) は、「更新が手元に届くまでの時間」として、別に出す。
            if (correct && firstShown.FirstOrDefault(at => at is not null) is { } since)
            {
                summary.CorrectDelays.Add((versions[0], (since - versions[0].FinishedUtc).TotalSeconds));
            }

            for (var k = 1; k < versions.Length; k++)
            {
                if (firstShown[k] is { } arrived)
                {
                    summary.UpdateDelays.Add((versions[k], (arrived - versions[k].FinishedUtc).TotalSeconds));
                }
            }
        }

        if (Directory.Exists(localDirectory))
        {
            var product = new HashSet<string>(productFiles ?? [], StringComparer.OrdinalIgnoreCase);
            foreach (var name in Directory.EnumerateFiles(localDirectory).Select(file => Path.GetFileName(file)!).Order(StringComparer.Ordinal))
            {
                if (names.Contains(name) || product.Contains(name))
                {
                    continue;
                }

                (isTarget is null || isTarget(name) ? summary.ExtraNames : summary.OtherFiles).Add(name);
            }
        }

        return summary;
    }
}

/// <summary>完成フォルダ直下と、生成器の記録の照合の結果。</summary>
public sealed class PublishedSummary
{
    /// <summary>生成器の記録にある名前の数 (同じ名前の版は、まとめて 1 つ)。</summary>
    public int Generated { get; set; }

    /// <summary>いま、完成名に、最後の版と同じ内容があるものの件数。</summary>
    public int Correct { get; set; }

    /// <summary>完成名に無い名前。</summary>
    public List<string> MissingNames { get; } = [];

    /// <summary>完成名にあるが、内容が生成器の最後の版と違う名前 (途中の版・古い版が、解析ソフトから見えている)。</summary>
    public List<string> WrongNames { get; } = [];

    /// <summary>完成名は正しくないが、正しい版が pending にだけある名前 (未公開。<see cref="MissingNames"/> か <see cref="WrongNames"/> にも入っている)。</summary>
    public List<string> UnpublishedNames { get; } = [];

    /// <summary>完成フォルダ直下にあるが、生成器の記録に無い、対象のパターンに合うファイル (余分な画像)。</summary>
    public List<string> ExtraNames { get; } = [];

    /// <summary>完成フォルダ直下にあるが、生成器の記録にも、対象のパターンにも、製品が作るファイルにも当たらないファイル (合否には使わない)。</summary>
    public List<string> OtherFiles { get; } = [];

    /// <summary>見張りの途中で、完成名を読めなかったことがある名前 (その間の内容は、観測できていない)。</summary>
    public List<string> UnobservedNames { get; } = [];

    /// <summary>書き終えてから、最初に何かが完成名に現れるまでの秒数。</summary>
    public List<(GeneratedFile File, double Seconds)> FirstAppearanceDelays { get; } = [];

    /// <summary>書き終えてから、生成器の版と同じ内容が初めて完成名に現れるまでの秒数 (いまも正しいものだけ)。</summary>
    public List<(GeneratedFile File, double Seconds)> CorrectDelays { get; } = [];

    /// <summary>サーバー側で作り直した版 (2 つ目以降) について、書き終えてから、その内容が完成名に現れるまでの秒数。</summary>
    public List<(GeneratedFile File, double Seconds)> UpdateDelays { get; } = [];

    /// <summary>新しい版を完成名に見せた後で、それより古い版に戻した回数。</summary>
    public int RepublishedOlder { get; set; }

    /// <summary>
    /// 誤った内容 (生成器のどの版とも違う) が完成名に出ていた名前と、出ていた秒数 (いまも出ているものは、判定の時刻まで)。
    /// 作り直す前の版が、新しい版が届くまで見えていたことは、誤りには数えない。
    /// </summary>
    public List<(string Name, double Seconds)> WrongPublished { get; } = [];

    /// <summary>生成器の記録の全部が、完成名に、最後の版の内容で、過不足なくあるか。</summary>
    public bool AllPublishedCorrectly =>
        Generated > 0 && Correct == Generated && MissingNames.Count == 0 && WrongNames.Count == 0 && ExtraNames.Count == 0;
}

/// <summary>ベンチマークの総合の行 (合否) と、終了コードを決める。<c>live</c> と <c>watch-local</c> で同じものを使う。</summary>
public static class PublishedVerdict
{
    /// <summary>不合格の理由を並べる (無ければ空)。</summary>
    /// <param name="summary">完成名の照合の結果。</param>
    /// <param name="expect">期待する名前の数 (<c>--expect</c>)。</param>
    /// <param name="finishedInTime">時間内に、全部の名前が完成名に現れたか。</param>
    public static List<string> Problems(PublishedSummary summary, int expect, bool finishedInTime)
    {
        var problems = new List<string>();
        if (expect <= 0)
        {
            problems.Add("--expect で期待する件数を指定してください");
        }
        else if (summary.Generated != expect)
        {
            // 多くても少なくても不合格 (期待 6 件に対して 7 件出たものを、成功にしない)。
            problems.Add($"生成器の記録の名前が {summary.Generated} 件 (期待 {expect} 件)");
        }

        if (!finishedInTime)
        {
            problems.Add("時間内に、全部の名前が完成名に現れなかった");
        }

        if (!summary.AllPublishedCorrectly)
        {
            problems.Add($"完成名に無い {summary.MissingNames.Count} / 完成名の内容が違う {summary.WrongNames.Count} (うち未公開 {summary.UnpublishedNames.Count}) / 余分な画像 {summary.ExtraNames.Count}");
        }

        if (summary.RepublishedOlder > 0)
        {
            problems.Add($"新しい版を見せた後で、古い版に戻した {summary.RepublishedOlder} 回");
        }

        return problems;
    }

    /// <summary>
    /// 総合の行と終了コード。誤った版が完成名に一度でも見えていたら、最後は正しくなっていても、「合格」とだけは出さない。
    /// </summary>
    /// <param name="problems">不合格の理由 (無ければ空)。</param>
    /// <param name="summary">完成名の照合の結果。</param>
    /// <param name="strictPublish">
    /// 確定の解析に使う条件で判定するか。true なら、誤った版を一度でも公開していたら (または、観測できなかった区間があったら) 不合格 (終了コード 2) にする。
    /// </param>
    /// <returns>総合の行と、終了コード (0 = 合格、1 = 不合格、2 = 誤った版の一時公開・観測できなかった区間だけを理由にした不合格)。</returns>
    public static (string Text, int ExitCode) Decide(IReadOnlyList<string> problems, PublishedSummary summary, bool strictPublish)
    {
        var notes = new List<string>();
        if (summary.WrongPublished.Count > 0)
        {
            notes.Add($"誤った版を一時公開 {summary.WrongPublished.Count} 枚");
        }

        if (summary.UnobservedNames.Count > 0)
        {
            notes.Add($"観測できなかった区間あり {summary.UnobservedNames.Count} 枚");
        }

        if (problems.Count > 0)
        {
            return ("判定: 不合格 — " + string.Join("; ", [.. problems, .. notes]), 1);
        }

        if (notes.Count == 0)
        {
            return ("判定: 合格", 0);
        }

        var note = string.Join("、", notes);
        return strictPublish
            ? ($"判定: 不合格 — {note} (--strict-publish: 完成名に誤った版が一度でも見えたら不合格)", 2)
            : ($"判定: 合格 ({note})", 0);
    }
}

/// <summary>全部の名前が完成名に現れた後の見張り (<c>--settle</c>)。<c>live</c> と <c>watch-local</c> で同じものを使う。</summary>
public static class PublishedSettle
{
    /// <summary>
    /// 指定の時間だけ見張りを続ける。その間も、生成器の記録を読み直し続け、最後に読んだ記録を返す (判定は、それに対して行う)。
    /// </summary>
    /// <remarks>
    /// 生成器は、この間にも記録へ行を足す — サーバー側で同じ名前を作り直すと、同じ名前の行 (次の版) が増える。
    /// 全部の名前が現れた時点の記録のまま判定すると、作り直した後の正しい版を「誤った版」と数えてしまう。
    /// </remarks>
    /// <param name="read">生成器の記録を読み直す。</param>
    /// <param name="onManifest">読み直すたびに呼ぶ (見張りに、新しい記録を渡す)。</param>
    /// <param name="duration">見張りを続ける時間。</param>
    /// <param name="step">記録を読み直す間隔。</param>
    /// <param name="delay">待つ操作 (試験では差し替える)。</param>
    public static async Task<IReadOnlyList<GeneratedFile>> WatchAsync(
        Func<Task<IReadOnlyList<GeneratedFile>>> read,
        Action<IReadOnlyList<GeneratedFile>> onManifest,
        TimeSpan duration,
        TimeSpan step,
        Func<TimeSpan, Task>? delay = null)
    {
        delay ??= Task.Delay;
        var manifest = await read().ConfigureAwait(false);
        onManifest(manifest);
        for (var waited = TimeSpan.Zero; waited < duration; waited += step)
        {
            await delay(step).ConfigureAwait(false);
            manifest = await read().ConfigureAwait(false);
            onManifest(manifest);
        }

        return manifest;
    }
}
