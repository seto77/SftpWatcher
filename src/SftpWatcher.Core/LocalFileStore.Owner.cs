using System.Globalization;
using System.Text;
using System.Text.Json;

namespace SftpWatcher.Core;

/// <summary>取得元 (どのサーバーの、どのフォルダから取得するか)。秘密の情報は含まない。</summary>
/// <param name="User">ログインするユーザー名。</param>
/// <param name="Host">ホスト名。</param>
/// <param name="Port">ポート番号。</param>
/// <param name="RemotePath">リモートのフォルダの絶対パス。</param>
public sealed record DestinationSource(string User, string Host, int Port, string RemotePath)
{
    /// <summary>取得元の識別子 (「ユーザー@ホスト:ポート:リモートのパス」の形)。</summary>
    public string Identity => $"{User}@{Host}:{Port}:{RemotePath}";
}

/// <summary>このアプリの記録が無い保存先に、既にある対象の画像 (<see cref="LocalFileStore.FindUnownedImages"/> の結果)。</summary>
/// <param name="Count">見つけた画像の枚数。</param>
/// <param name="Examples">名前の例 (名前の順で最初と最後)。</param>
/// <param name="Problem">保存先の中を調べられなかった理由。調べられたら null (このとき <paramref name="Count"/> は本当の枚数)。</param>
/// <param name="UnreadableFolder">保存先そのものは読めたが、中のフォルダを読めなかったときの、その 1 つ (保存先の中のパス)。</param>
public sealed record UnownedImages(int Count, IReadOnlyList<string> Examples, string? Problem = null, string? UnreadableFolder = null)
{
    /// <summary>調べて、該当が無かった (記録がある・フォルダが無い・対象の画像が無い)。</summary>
    public static UnownedImages None { get; } = new(0, []);
}

/// <summary>
/// 保存先を、この取得元では使えない (別の取得元のもの、または由来を確かめられない)。開始を止める。
/// このとき、保存先の中身は何も動かしていない (途中で終わった置き換えの復旧も、一時ファイルの掃除もしていない)。
/// </summary>
public abstract class DestinationRejectedException(string directory, string message) : IOException(message)
{
    /// <summary>使えなかった保存先フォルダ (絶対パス)。</summary>
    public string DestinationDirectory { get; } = directory;
}

/// <summary>保存先は、別の取得元 (別の接続先・別のリモートのフォルダ) の画像の保存先として使われている。</summary>
public sealed class DestinationOwnedByOtherException(string directory, string otherSource)
    : DestinationRejectedException(directory, $"保存先 {directory} は、別の取得元 ({otherSource}) の画像の保存先です。取り違えを防ぐため、この保存先では始めません。")
{
    /// <summary>持ち主の取得元 (表示用。「ユーザー@ホスト:ポート:リモートのパス」の形)。</summary>
    public string OtherSource { get; } = otherSource;
}

/// <summary>
/// 保存先の由来を確かめられない: 持ち主の記録は無いが、ほかの取得元の履歴・途中で終わった置き換えの記録・差し替えを待つ版が
/// 残っている、または持ち主の記録を読めない。別の Run の作業物かもしれないので、触れずに開始を止める。
/// </summary>
public sealed class DestinationOriginUnknownException(string directory, string reason)
    : DestinationRejectedException(directory, $"保存先 {directory} は、由来を確かめられません ({reason})。別の取得の作業物が残っているかもしれないので、この保存先では始めません。")
{
    /// <summary>確かめられなかった理由 (表示用)。</summary>
    public string Reason { get; } = reason;
}

/// <summary>
/// 保存先は、続けようとした Run の保存先ではない: 保存先 ID (<c>owner.json</c>) が違う、持ち主の記録が無い、またはフォルダが無い。
/// 同じドライブ文字に挿した別の USB や、消した後に作り直した同じ名前のフォルダ。元の続きとして書かないよう、開始を止める。
/// </summary>
public sealed class DestinationNotSameException(string directory, string reason)
    : DestinationRejectedException(directory, $"保存先 {directory} は、この Run の保存先ではありません ({reason})。別の媒体に続きを書かないよう、この保存先では始めません。")
{
    /// <summary>同じと言えない理由 (表示用)。</summary>
    public string Reason { get; } = reason;
}

/// <summary>保存先を、別の SftpWatcher (または、このアプリの別の窓) が使っている最中。</summary>
public sealed class DestinationInUseException(string directory, Exception inner)
    : IOException($"保存先 {directory} は別の SftpWatcher が使用中です。", inner)
{
    /// <summary>使用中だった保存先フォルダ (絶対パス)。</summary>
    public string DestinationDirectory { get; } = directory;
}

/// <summary><see cref="LocalFileStore.VerifySameDestination()"/> の結果。</summary>
/// <param name="Same">保存先が、開始時に確かめたものと同じで、書き込めるなら true。</param>
/// <param name="Problem">同じと言えない理由 (同じなら null)。</param>
/// <remarks>
/// 同じでないときの内訳: <see cref="Unreachable"/> (届かない)、<see cref="NotWritable"/> (同じ保存先だが書けない)、
/// どちらでもなければ、別の保存先 (保存先 ID か持ち主が違う、持ち主の記録が無い・読めない、開始時の目印が無い)。
/// </remarks>
public readonly record struct DestinationCheck(bool Same, string? Problem)
{
    /// <summary>保存先のフォルダか作業用フォルダに届かない (ドライブが外れている、共有が切れている)。</summary>
    public bool Unreachable { get; init; }

    /// <summary>同じ保存先 (保存先 ID と持ち主が一致) だが、作業用フォルダに書けない。</summary>
    public bool NotWritable { get; init; }

    internal static DestinationCheck NotReachable { get; } = new(false, "保存先のフォルダか作業用フォルダに届きません") { Unreachable = true };
}

public sealed partial class LocalFileStore
{
    /// <summary>保存先の持ち主の記録のファイル名 (<c>.sftpwatcher</c> の中)。</summary>
    public const string OwnerFileName = "owner.json";

    private const int OwnerFormat = 1;

    /// <summary>持ち主の記録に残す、別の書き方 (別名) と、前の鍵の件数の上限。超えたら、古いものから落とす。</summary>
    private const int MaxOwnerAliases = 32;

    /// <summary>
    /// 取得元の内訳 (持ち主の記録に、項目に分けて残す)。渡さなければ、取得元の識別子の文字列だけを残し、
    /// 持ち主かどうかは、識別子の文字列の一致だけで決める。
    /// </summary>
    /// <remarks>
    /// 渡してあれば、同じ取得元かどうかを、次の決まりで決める: ユーザーとリモートのパスが同じで、かつ、
    /// (ホストとポートが同じ) または (サーバーのホスト鍵の指紋が同じ)。SSH のトンネル越し (転送ポートが日によって違う) や、
    /// サーバーの別名・FQDN・IP アドレスの書き換えで、同じサーバーの同じフォルダが「別の取得元」になるのを防ぐ。
    /// </remarks>
    public DestinationSource? Source { get; init; }

    /// <summary>
    /// 接続の設定に登録済みの、サーバーのホスト鍵の指紋 (接続の前から分かる期待値。<c>SHA256:…</c>)。
    /// 取得元の見分けに使うのは SHA256 のものだけ (MD5 の表記のものは使わない)。未登録なら空 — そのときは、ホストとポートの一致だけで決める。
    /// </summary>
    public IReadOnlyList<string> HostKeyFingerprints { get; init; } = [];

    /// <summary>
    /// 持ち主の確認で、知らせておくことがあれば、その文 (別の書き方の接続先を、ホスト鍵の一致で同じ取得元と判定した、
    /// 登録されているホスト鍵が前と違う)。無ければ null。<see cref="Initialize"/> の後で読む。
    /// </summary>
    public string? OwnerNote { get; private set; }

    /// <summary>
    /// 接続先の書き方 (ホスト・ポート) が持ち主の記録と違い、ホスト鍵の一致で同じ取得元と判定したときの、前と今の書き方 (「ホスト:ポート」)。
    /// そうでなければ null。<see cref="Initialize"/> の後で読む。
    /// </summary>
    /// <remarks>
    /// 同じイメージから複製したサーバーはホスト鍵が同じになりうる。その場合、別のサーバーの同名の画像が「取得後にサーバー側で変わった」に
    /// 見え、自動の取り直しで、手元の画像を別のサーバーの画像に置き換えてしまう。そこで、この実行では自動の取り直しをしない
    /// (<see cref="FileStateTracker"/> が見る)。
    /// </remarks>
    public (string Before, string Now)? AliasWriting { get; private set; }

    /// <summary>持ち主の記録のパス。</summary>
    public string OwnerPath => Path.Combine(StateDirectory, OwnerFileName);

    /// <summary>
    /// この保存先の ID (保存先を初めて使ったときに決める、ランダムな値)。同じドライブ文字・同じ名前のフォルダでも、別の媒体なら違う。
    /// <see cref="Initialize"/> が済むまでは null。
    /// </summary>
    public string? DestinationId { get; private set; }

    /// <summary>
    /// この保存先に期待する保存先 ID (Run の再開・監視中の媒体の復帰で、前に確かめた <c>owner.json</c> の ID)。null なら照合しない。
    /// 違えば <see cref="Initialize"/> は <see cref="DestinationNotSameException"/> で止まる。照合は、フォルダや作業用フォルダを作る前、
    /// 途中で終わった置き換えの復旧・一時ファイルの掃除の前に行うので、別の媒体の中身は何も変えない。
    /// </summary>
    public string? ExpectedDestinationId { get; init; }

    /// <summary>持ち主の記録の読み書きの排他 (接続のたびの指紋の記録と、保存先の確かめ直しが、同時に走ることがある)。</summary>
    private readonly object _ownerGate = new();

    /// <summary>持ち主の記録にある、いまのホスト鍵の指紋 (メモリ上の写し。接続のたびにファイルを読み直さないため)。</summary>
    private HashSet<string> _ownerKeys = new(StringComparer.Ordinal);

    /// <summary>持ち主の記録の中身。</summary>
    private sealed class OwnerRecord(string id, string identity)
    {
        public string Id { get; } = id;

        /// <summary>保存先を使い始めたときの、取得元の識別子。取得の履歴のファイル名は、これから決まる。</summary>
        public string Identity { get; } = identity;

        public DestinationSource? Source { get; set; }

        public string? CreatedUtc { get; set; }

        /// <summary>サーバーのホスト鍵の指紋 (いまの鍵。鍵の種類ごとに複数あることがある)。</summary>
        public List<string> HostKeys { get; set; } = [];

        /// <summary>前の鍵の指紋 (鍵が替わったときに、ここへ移す。経緯の記録で、見分けには使わない)。</summary>
        public List<string> PreviousHostKeys { get; } = [];

        /// <summary>ホスト鍵の一致で同じ取得元と判定した、別の書き方 (経緯の記録で、見分けには使わない)。</summary>
        public List<(string Host, int Port, string SinceUtc)> Aliases { get; } = [];
    }

    /// <summary>
    /// 保存先の持ち主を確かめる (排他を取った直後、何も動かす前に呼ぶ)。持ち主の記録が無く、新しく使い始めてよい保存先なら、今回の取得元を持ち主として記録する。
    /// </summary>
    /// <exception cref="DestinationOwnedByOtherException">別の取得元が持ち主。</exception>
    /// <exception cref="DestinationOriginUnknownException">由来を確かめられない。</exception>
    /// <exception cref="DestinationNotSameException">期待する保存先 ID (<see cref="ExpectedDestinationId"/>) と違う。</exception>
    private void EstablishOwner()
    {
        var keys = RegisteredHostKeys();
        if (File.Exists(OwnerPath))
        {
            var (owner, problem) = ReadOwner();
            if (owner is null)
            {
                throw new DestinationOriginUnknownException(Directory, problem!);
            }

            var (same, sameWriting, sameEndpoint) = JudgeSource(owner, keys);
            if (!same)
            {
                // 何も書かずに止める (持ち主の記録にも、書き足さない)。
                throw new DestinationOwnedByOtherException(Directory, owner.Identity);
            }

            // 排他を取った後で、もう一度照合する (作る前の照合から、ここまでの間に媒体が差し替わったときのため)。
            if (ExpectedDestinationId is { } expected && !string.Equals(owner.Id, expected, StringComparison.Ordinal))
            {
                throw new DestinationNotSameException(Directory, DifferentIdReason);
            }

            var notes = new List<string>();
            var changed = false;
            if (!sameWriting)
            {
                // 書き方は違うが、同じ取得元。この保存先の持ち主の履歴を、そのまま使う
                // (履歴のファイルを、いまのホスト名の文字列からではなく、持ち主の記録から決める)。
                var writing = _sourceIdentity;
                _sourceIdentity = owner.Identity;
                HistoryPath = HistoryPathFor(owner.Identity);
                if (!sameEndpoint)
                {
                    AliasWriting = ($"{owner.Source!.Host}:{owner.Source.Port}", $"{Source!.Host}:{Source.Port}");
                    notes.Add($"この保存先は、取得元 {owner.Identity} として使い始めたものです。今回の接続先 ({writing}) は書き方が違いますが、"
                        + "サーバーのホスト鍵が同じ (同じサーバーの同じフォルダ) なので、同じ取得元として続けます。"
                        + "ただし、同じイメージから複製した別のサーバーでもホスト鍵は同じになりうるので、この実行では、取得済みの画像がサーバー側で"
                        + "変わっていても、自動では取り直しません (要確認に残します。新しい名前の画像は、通常どおり取得します)。");
                    changed |= AddAlias(owner, Source!);
                }
            }
            else if (owner.Source is null && Source is not null)
            {
                // 内訳の無い記録 (識別子の文字列だけ) に、内訳を書き足す。
                owner.Source = Source;
                changed = true;
            }

            changed |= MergeHostKeys(owner, keys, notes);
            if (changed)
            {
                try
                {
                    WriteOwner(owner, replace: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // 書き足せなくても、取得は始められる (次に始めたときに、もう一度書き足す)。
                }
            }

            DestinationId = owner.Id;
            _ownerKeys = new HashSet<string>(owner.HostKeys, StringComparer.Ordinal);
            OwnerNote = notes.Count > 0 ? string.Join(" ", notes) : null;
            OwnerJudgement = $"持ち主の記録あり ({owner.Identity}): "
                + (sameWriting ? "同じ書き方" : sameEndpoint ? "書き方は違うが、同じユーザー・パス・ホスト・ポート" : "ホスト鍵の指紋が同じなので同じ取得元")
                + $"、記録のホスト鍵 {owner.HostKeys.Count} 件、記録を書き足した {(changed ? "はい" : "いいえ")}";
            return;
        }

        // 持ち主の記録が無い。続ける Run の保存先なら、記録があるはず (別の媒体か、作り直したフォルダ)。何も作らずに止める。
        if (ExpectedDestinationId is not null)
        {
            throw new DestinationNotSameException(Directory, NoOwnerReason);
        }

        // 作業用フォルダに残っているものから、新しく使い始めてよいかを決める。
        string[] histories;
        bool journals;
        bool waiting;
        try
        {
            histories = [.. System.IO.Directory.EnumerateFiles(StateDirectory, "history-*.tsv").Select(path => Path.GetFileName(path)!)];
            journals = System.IO.Directory.EnumerateFiles(StateDirectory, "replace-*.journal").Any();
            waiting = System.IO.Directory.Exists(PendingDirectory) && System.IO.Directory.EnumerateFiles(PendingDirectory).Any();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new DestinationOriginUnknownException(Directory, "作業用フォルダの中を読めません: " + ex.Message);
        }

        var own = Path.GetFileName(HistoryPath);
        if (histories.Any(name => !string.Equals(name, own, StringComparison.OrdinalIgnoreCase)))
        {
            // ほかの取得元の履歴がある (持ち主の記録を作る前の版で、複数の取得元が同じ保存先を使った)。
            // 履歴のファイル名は、取得元の文字列 (ホスト・ポートを含む) から決まる。書き方だけが違う同じサーバーかどうかは、
            // ここでは確かめられない (履歴に、サーバーのホスト鍵は残っていない)。
            throw new DestinationOriginUnknownException(Directory, "持ち主の記録が無く、ほかの取得元の取得の履歴が残っています");
        }

        if (histories.Length == 0 && (journals || waiting))
        {
            // 自分の履歴も無いのに、途中で終わった置き換えの記録や、差し替えを待つ版がある。誰のものか分からない。
            throw new DestinationOriginUnknownException(Directory, "持ち主の記録も取得の履歴も無いのに、途中の置き換えの記録か、差し替えを待つ版が残っています");
        }

        // ここまで来るのは: 作業用フォルダが無かった・空だった (新しい保存先、または WinSCP などが置いた画像だけがある保存先)、
        // または、今回と同じ取得元の履歴だけがある (持ち主の記録を作る前の版からの移行)。今回の取得元を持ち主として記録する。
        var created = new OwnerRecord(Guid.NewGuid().ToString("N"), _sourceIdentity) { Source = Source, HostKeys = keys };
        WriteOwner(created, replace: false);
        DestinationId = created.Id;
        _ownerKeys = new HashSet<string>(keys, StringComparer.Ordinal);
        OwnerJudgement = $"持ち主の記録が無かったので、今回の取得元 ({_sourceIdentity}) を持ち主として記録した (同じ取得元の履歴 {histories.Length} 件、登録済みのホスト鍵 {keys.Count} 件)";
    }

    /// <summary>持ち主の判定の結果 (詳しいログ用の 1 文)。</summary>
    internal string? OwnerJudgement { get; private set; }

    /// <summary>接続の設定に登録済みのホスト鍵の指紋 (見分けに使う形にそろえたもの)。</summary>
    private List<string> RegisteredHostKeys() =>
        [.. HostKeyFingerprints.Select(NormalizeHostKey).OfType<string>().Distinct(StringComparer.Ordinal)];

    /// <summary>
    /// 持ち主の記録の取得元が、今回と同じか: 書き方 (識別子の文字列) が同じ、または、ユーザーとリモートのパスが同じで、
    /// (ホストとポートが同じ) か (ホスト鍵の指紋が同じ)。
    /// </summary>
    private (bool Same, bool SameWriting, bool SameEndpoint) JudgeSource(OwnerRecord owner, IReadOnlyList<string> keys)
    {
        var sameWriting = string.Equals(owner.Identity, _sourceIdentity, StringComparison.Ordinal);
        var sameEndpoint = sameWriting;
        var same = sameWriting;
        if (!sameWriting && Source is { } now && owner.Source is { } first
            && string.Equals(now.User, first.User, StringComparison.Ordinal)
            && string.Equals(now.RemotePath, first.RemotePath, StringComparison.Ordinal))
        {
            sameEndpoint = string.Equals(now.Host, first.Host, StringComparison.OrdinalIgnoreCase) && now.Port == first.Port;
            same = sameEndpoint || keys.Any(owner.HostKeys.Contains);
        }

        return (same, sameWriting, sameEndpoint);
    }

    private const string DifferentIdReason = "保存先 ID が違います";
    private const string NoOwnerReason = "保存先 ID の記録がありません";

    /// <summary>
    /// 期待する保存先 ID (<see cref="ExpectedDestinationId"/>) があれば、保存先を読むだけで照合する。<see cref="Initialize"/> の最初に呼ぶ
    /// (フォルダ・作業用フォルダ・排他のファイルを作る前。別の媒体に、何も書かないため)。
    /// </summary>
    /// <exception cref="DestinationNotSameException">フォルダが無い、保存先 ID の記録が無い・読めない、ID が違う。</exception>
    private void CheckExpectedDestination()
    {
        if (ExpectedDestinationId is not { } expected)
        {
            return;
        }

        string reason;
        try
        {
            if (!System.IO.Directory.Exists(Directory))
            {
                reason = "保存先のフォルダがありません";
            }
            else if (!File.Exists(OwnerPath))
            {
                reason = NoOwnerReason;
            }
            else
            {
                var (owner, problem) = ReadOwner();
                if (owner is not null && string.Equals(owner.Id, expected, StringComparison.Ordinal))
                {
                    return;
                }

                if (owner is not null && !JudgeSource(owner, RegisteredHostKeys()).Same)
                {
                    // 別の取得元の保存先。そのことを伝える (持ち主の確認と同じ扱い。何も書かずに止める)。
                    throw new DestinationOwnedByOtherException(Directory, owner.Identity);
                }

                reason = owner is null ? problem! : DifferentIdReason;
            }
        }
        catch (Exception ex) when (ex is (IOException or UnauthorizedAccessException) and not DestinationRejectedException)
        {
            reason = "保存先を確かめられません: " + ex.Message;
        }

        Log?.DetailWarn($"保存先 ID の照合: 期待する ID {expected}、{Directory} — {reason}。この保存先には何も書かずに止めます。");
        throw new DestinationNotSameException(Directory, reason);
    }

    /// <summary>
    /// 持ち主の記録 (<c>owner.json</c>) も取得の履歴も無い保存先に、対象の名前の画像が既にあるかを調べる (読むだけ)。
    /// 初めて使う保存先に、WinSCP などで取った画像や、別の実験の画像が入っているときに、始める前に確かめるため。
    /// </summary>
    /// <param name="directory">保存先フォルダ。</param>
    /// <param name="pattern">対象のファイル名 (<c>;</c> 区切りのワイルドカード)。</param>
    /// <returns>
    /// 見つけた画像の枚数と、名前の例 (名前の順で最初と最後)。持ち主の記録か履歴がある・フォルダが無い・パスとして読めないときは 0 枚。
    /// 共有フォルダにつながらない・権限が無いなどで中を調べられないときは、0 枚とせず <see cref="UnownedImages.Problem"/> に理由を入れる
    /// (調べられないまま始めると、障害が直った時点で、確かめずに持ち主を登録してしまうため。codex2_261126b r7-out.md B)。
    /// </returns>
    /// <summary>
    /// Windows やエクスプローラー (と macOS) が自動で作るファイルか (desktop.ini・Thumbs.db・ehthumbs.db・.DS_Store、
    /// または隠し属性とシステム属性の両方を持つもの)。保存先に「もうファイルがあるか」を尋ねるときに数えない。
    /// </summary>
    internal static bool IsShellFile(FileInfo file)
    {
        if (file.Name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)
            || file.Name.Equals("Thumbs.db", StringComparison.OrdinalIgnoreCase)
            || file.Name.Equals("ehthumbs.db", StringComparison.OrdinalIgnoreCase)
            || file.Name.Equals(".DS_Store", StringComparison.Ordinal))
        {
            return true;
        }

        try
        {
            const FileAttributes hiddenSystem = FileAttributes.Hidden | FileAttributes.System;
            return (file.Attributes & hiddenSystem) == hiddenSystem;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static UnownedImages FindUnownedImages(string directory, string pattern)
    {
        string root;
        try
        {
            root = Path.GetFullPath(directory);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            // パスとして読めない。開始の側の確かめで知らせる。
            return UnownedImages.None;
        }

        try
        {
            if (!System.IO.Directory.Exists(root) && !ExistsAsDirectory(root))
            {
                return UnownedImages.None;
            }

            var state = Path.Combine(root, StateDirectoryName);
            if (File.Exists(Path.Combine(state, OwnerFileName))
                || (System.IO.Directory.Exists(state) && System.IO.Directory.EnumerateFiles(state, "history-*.tsv").Any()))
            {
                return UnownedImages.None;
            }

            var filter = new FileNameFilter(pattern);
            // サブフォルダの中の画像も数える (取得元のフォルダ構造ごと写すので)。名前は保存先からの相対パス。
            // Windows のエクスプローラーなどが作るファイル (desktop.ini・Thumbs.db など) は数えない (すべてのファイルを取得するときも)。
            var names = EnumerateLocalFiles(root, out var skipped).Where(file => !IsShellFile(file.File)).Select(file => file.Name).Where(filter.IsMatch).Order(StringComparer.Ordinal).ToList();
            if (names.Count == 0 && skipped.Count > 0)
            {
                // 読めない下のフォルダがあり、画像が無いとは言い切れない。0 枚とせず、調べられないとして知らせる (codex2 s1 B3)。
                var folder = Path.Combine(root, skipped[0].Replace('/', Path.DirectorySeparatorChar));
                return new UnownedImages(0, [], $"保存先の中のフォルダ {skipped.Count:N0} 個を読めません (例: {folder})。", folder);
            }

            IReadOnlyList<string> examples = names.Count switch
            {
                0 => [],
                1 => [names[0]],
                _ => [names[0], names[^1]],
            };
            return new UnownedImages(names.Count, examples);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new UnownedImages(0, [], ex.Message);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            // 名前の条件やパスとして読めない。開始の側の確かめで知らせる。
            return UnownedImages.None;
        }

        // Directory.Exists は、届かない・権限が無い間も false を返す。本当に無いのか (true を返さずに false)、
        // 調べられないのか (例外) を、属性を読んで分ける。ファイルが同じ名前であるときも「無い」とする (開始の側で知らせる)。
        static bool ExistsAsDirectory(string path)
        {
            try
            {
                return (File.GetAttributes(path) & FileAttributes.Directory) != 0;
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return false;
            }
        }
    }

    /// <summary>
    /// 接続で確かめたサーバーのホスト鍵の指紋 (<c>SHA256:…</c>) を、持ち主の記録に残す。接続のたびに呼んでよい (記録済みなら、何もしない)。
    /// </summary>
    /// <remarks>
    /// 初めての接続では、鍵が未登録のまま保存先を使い始める (持ち主の記録に、指紋が無い)。ここで残しておけば、次に、
    /// 別の書き方 (トンネルの転送ポート、別名) で同じサーバーへつないだときに、同じ取得元と分かる。
    /// 記録と違う鍵で接続できた (利用者が、替わった鍵を承認した) ときは、見分けに使う指紋を、その鍵に替える (前の鍵は、経緯として残す)。
    /// 書けなくても、例外は出さない (次の接続で、もう一度試す)。
    /// </remarks>
    public void RecordHostKey(string? fingerprint)
    {
        if (NormalizeHostKey(fingerprint) is not { } key)
        {
            return;
        }

        lock (_ownerGate)
        {
            if (_lock is null || DestinationId is not { } id || _ownerKeys.Contains(key))
            {
                return;
            }

            try
            {
                if (!File.Exists(OwnerPath))
                {
                    return;
                }

                var (owner, _) = ReadOwner();
                if (owner is null
                    || !string.Equals(owner.Id, id, StringComparison.Ordinal)
                    || !string.Equals(owner.Identity, _sourceIdentity, StringComparison.Ordinal))
                {
                    // 開始時に確かめた保存先ではない (別の媒体が、同じ場所に現れた)。書かない。
                    return;
                }

                if (MergeHostKeys(owner, [key], null))
                {
                    WriteOwner(owner, replace: true);
                }

                _ownerKeys = new HashSet<string>(owner.HostKeys, StringComparer.Ordinal);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 書けなかった。次の接続で、もう一度試す (取得には影響しない)。
            }
        }
    }

    /// <summary>
    /// ホスト鍵の指紋を、見分けに使う形にそろえる (<c>SHA256:</c> + 末尾の <c>=</c> を除いた Base64)。
    /// 空のもの、MD5 の表記 (<c>MD5:…</c>、<c>aa:bb:…</c>) のものは null (見分けには使わない)。
    /// </summary>
    internal static string? NormalizeHostKey(string? raw)
    {
        var entry = raw?.Trim();
        if (string.IsNullOrEmpty(entry) || entry.StartsWith("MD5:", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var parts = entry.Split(':');
        if (parts.Length == 16 && parts.All(part => part.Length == 2 && part.All(Uri.IsHexDigit)))
        {
            return null;
        }

        var body = Sftp.HostKeyVerifier.NormalizeSha256(entry);
        return body.Length == 0 ? null : "SHA256:" + body;
    }

    /// <summary>持ち主の記録の指紋に、今回の指紋を合わせる。記録を書き換える必要があれば true。</summary>
    private static bool MergeHostKeys(OwnerRecord owner, IReadOnlyList<string> keys, List<string>? notes)
    {
        if (keys.Count == 0)
        {
            return false;
        }

        if (owner.HostKeys.Count > 0 && !keys.Any(owner.HostKeys.Contains))
        {
            // ホストとポートは同じで、鍵が替わっている。鍵の問題は、接続の側が扱う (登録と違う鍵は、必ず拒む)。
            // 持ち主の判定は、同じ取得元のまま。別の書き方からの見分けには、いまの鍵だけを使う — 前の鍵のサーバーが別に
            // 残っていても、この保存先に混ぜないため。
            notes?.Add($"登録されているサーバーのホスト鍵 ({string.Join(", ", keys)}) が、この保存先に記録してある鍵 ({string.Join(", ", owner.HostKeys)}) と違います。"
                + "ホストとポートが同じなので、同じ取得元として続けます (鍵の確認は、接続のときに行います)。");
            foreach (var old in owner.HostKeys)
            {
                if (!owner.PreviousHostKeys.Contains(old, StringComparer.Ordinal))
                {
                    owner.PreviousHostKeys.Add(old);
                }
            }

            if (owner.PreviousHostKeys.Count > MaxOwnerAliases)
            {
                owner.PreviousHostKeys.RemoveRange(0, owner.PreviousHostKeys.Count - MaxOwnerAliases);
            }

            owner.HostKeys = [.. keys];
            return true;
        }

        var added = false;
        foreach (var key in keys)
        {
            if (!owner.HostKeys.Contains(key, StringComparer.Ordinal))
            {
                owner.HostKeys.Add(key);
                added = true;
            }
        }

        return added;
    }

    /// <summary>持ち主の記録に、今回の書き方 (別名) を足す (後から見て分かるように)。足したら true。</summary>
    private static bool AddAlias(OwnerRecord owner, DestinationSource now)
    {
        if (owner.Aliases.Any(alias => string.Equals(alias.Host, now.Host, StringComparison.OrdinalIgnoreCase) && alias.Port == now.Port))
        {
            return false;
        }

        owner.Aliases.Add((now.Host, now.Port, DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture)));
        if (owner.Aliases.Count > MaxOwnerAliases)
        {
            owner.Aliases.RemoveRange(0, owner.Aliases.Count - MaxOwnerAliases);
        }

        return true;
    }

    private (OwnerRecord? Owner, string? Problem) ReadOwner()
    {
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllBytes(OwnerPath));
            var root = document.RootElement;
            var format = root.GetProperty("format").GetInt32();
            if (format > OwnerFormat)
            {
                return (null, $"持ち主の記録が、新しい版のアプリの形式 ({format}) です");
            }

            var id = root.GetProperty("destinationId").GetString();
            var identity = root.GetProperty("identity").GetString();
            if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(identity))
            {
                return (null, "持ち主の記録の中身が足りません");
            }

            var owner = new OwnerRecord(id, identity)
            {
                CreatedUtc = root.TryGetProperty("createdUtc", out var created) && created.ValueKind == JsonValueKind.String ? created.GetString() : null,
            };
            if (root.TryGetProperty("source", out var source) && source.ValueKind == JsonValueKind.Object)
            {
                owner.Source = new DestinationSource(
                    source.GetProperty("user").GetString() ?? string.Empty,
                    source.GetProperty("host").GetString() ?? string.Empty,
                    source.GetProperty("port").GetInt32(),
                    source.GetProperty("remotePath").GetString() ?? string.Empty);
            }

            owner.HostKeys.AddRange(ReadStrings(root, "hostKeys").Select(NormalizeHostKey).OfType<string>().Distinct(StringComparer.Ordinal));
            owner.PreviousHostKeys.AddRange(ReadStrings(root, "previousHostKeys"));
            if (root.TryGetProperty("aliases", out var aliases) && aliases.ValueKind == JsonValueKind.Array)
            {
                foreach (var alias in aliases.EnumerateArray())
                {
                    owner.Aliases.Add((
                        alias.GetProperty("host").GetString() ?? string.Empty,
                        alias.GetProperty("port").GetInt32(),
                        alias.TryGetProperty("sinceUtc", out var since) && since.ValueKind == JsonValueKind.String ? since.GetString() ?? string.Empty : string.Empty));
                }
            }

            return (owner, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            return (null, "持ち主の記録を読めません: " + ex.Message);
        }
    }

    private static IEnumerable<string> ReadStrings(JsonElement root, string property) =>
        root.TryGetProperty(property, out var list) && list.ValueKind == JsonValueKind.Array
            ? [.. list.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String).Select(item => item.GetString()!)]
            : [];

    /// <summary>
    /// 持ち主の記録を書く (ディスクまで書き出してから、1 回の改名で置く。途中の状態のファイルを残さない)。
    /// </summary>
    /// <param name="owner">書く中身。</param>
    /// <param name="replace">既にある記録を、書き足した内容で置き換えるなら true。新しく作るなら false (既にあれば失敗する)。</param>
    private void WriteOwner(OwnerRecord owner, bool replace)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteNumber("format", OwnerFormat);
            writer.WriteString("destinationId", owner.Id);
            writer.WriteString("identity", owner.Identity);
            if (owner.Source is { } source)
            {
                writer.WriteStartObject("source");
                writer.WriteString("user", source.User);
                writer.WriteString("host", source.Host);
                writer.WriteNumber("port", source.Port);
                writer.WriteString("remotePath", source.RemotePath);
                writer.WriteEndObject();
            }

            WriteStrings(writer, "hostKeys", owner.HostKeys);
            WriteStrings(writer, "previousHostKeys", owner.PreviousHostKeys);
            if (owner.Aliases.Count > 0)
            {
                writer.WriteStartArray("aliases");
                foreach (var (host, port, since) in owner.Aliases)
                {
                    writer.WriteStartObject();
                    writer.WriteString("host", host);
                    writer.WriteNumber("port", port);
                    writer.WriteString("sinceUtc", since);
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
            }

            writer.WriteString("createdUtc", owner.CreatedUtc ?? DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            writer.WriteEndObject();
        }

        var staging = OwnerPath + ".new";
        using (var stream = new FileStream(staging, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            stream.Write(buffer.GetBuffer(), 0, (int)buffer.Length);
            stream.Write(Encoding.UTF8.GetBytes("\n"));
            stream.Flush(flushToDisk: true);
        }

        File.Move(staging, OwnerPath, overwrite: replace);
    }

    private static void WriteStrings(Utf8JsonWriter writer, string property, List<string> values)
    {
        if (values.Count == 0)
        {
            return;
        }

        writer.WriteStartArray(property);
        foreach (var value in values)
        {
            writer.WriteStringValue(value);
        }

        writer.WriteEndArray();
    }

    /// <summary>
    /// 保存先が、開始時に確かめたものと同じ媒体・同じ持ち主のままで、書き込めるかを確かめる
    /// (保存先のドライブが外れて戻った後など、取得を再開する前に呼ぶ)。
    /// </summary>
    /// <remarks>
    /// 同じドライブ文字に同じ名前のフォルダが現れても、前と同じ媒体とは限らない。持ち主の記録を読み直し、保存先の ID と取得元が、
    /// 開始時に覚えたものと一致することを確かめる。さらに、作業用フォルダへ小さいファイルを実際に書き、ディスクまで書き出して閉じてみる。
    /// 保存先の中身は変えない (確かめるために書いたファイルは消す)。例外は出さず、結果で返す。
    /// </remarks>
    public DestinationCheck VerifySameDestination() => VerifySameDestination(DestinationId);

    /// <summary>
    /// <see cref="VerifySameDestination()"/> と同じ確かめを、呼び出し側が覚えている保存先 ID (監視を始めたときに読んだもの) で行う。
    /// </summary>
    /// <param name="expectedId">期待する保存先 ID。null (開始時に読めなかった) なら、同じとはみなさない。</param>
    /// <remarks>作成日時は使わない (NAS では、つなぎ直しで変わることがある)。</remarks>
    public DestinationCheck VerifySameDestination(string? expectedId)
    {
        if (expectedId is not { } expected)
        {
            return new DestinationCheck(false, "監視を始めたときの保存先 ID が分からないので、同じ保存先と確かめられません");
        }

        try
        {
            if (!System.IO.Directory.Exists(Directory) || !System.IO.Directory.Exists(StateDirectory))
            {
                return DestinationCheck.NotReachable;
            }

            OwnerRecord? owner;
            string? problem;
            lock (_ownerGate)
            {
                if (!File.Exists(OwnerPath))
                {
                    return new DestinationCheck(false, "保存先に、持ち主の記録がありません (別の媒体か、作業用フォルダが消されています)");
                }

                (owner, problem) = ReadOwner();
            }

            if (owner is null)
            {
                return new DestinationCheck(false, problem);
            }

            if (!string.Equals(owner.Id, expected, StringComparison.Ordinal))
            {
                return new DestinationCheck(false, "保存先の ID が、開始時と違います (同じ名前の、別の媒体・別のフォルダです)");
            }

            // 開始時に、別の書き方を同じ取得元と判定したときは、持ち主の識別子 (使い始めたときの書き方) を覚えている。
            if (!string.Equals(owner.Identity, _sourceIdentity, StringComparison.Ordinal))
            {
                return new DestinationCheck(false, $"保存先の持ち主が、開始時と違います ({owner.Identity})");
            }

            // 排他を取れるだけでは、書ける証明にならない。作業用フォルダに小さいファイルを実際に書き、ディスクまで書き出して閉じる。
            var probe = Path.Combine(StateDirectory, $"probe-{Guid.NewGuid():N}.tmp");
            try
            {
                using (var stream = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.DeleteOnClose))
                {
                    stream.Write(Encoding.ASCII.GetBytes(expected));
                    stream.Flush(flushToDisk: true);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return new DestinationCheck(false, "保存先に書き込めません: " + ex.Message) { NotWritable = true };
            }

            return new DestinationCheck(true, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 持ち主の記録を読めない、など。同じと確かめられないので、同じとはみなさない。
            return new DestinationCheck(false, "保存先を確かめられません: " + ex.Message);
        }
    }
}
