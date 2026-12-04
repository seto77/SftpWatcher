using System.Runtime.InteropServices;

namespace SftpWatcher.Core;

/// <summary>
/// 変わっていないフォルダの中は、毎回は読まない (2026-12-03 作者の指示: 標準の形 — 実験のフォルダの中に Run のフォルダが何千個も並び、
/// それぞれに 2 件 — で、WinSCP より速くする)。
/// </summary>
/// <remarks>
/// <para>
/// 0.2.0 は、走査のたびに全部のサブフォルダの中を 1 つずつ読んでいた (1 個につき往復 4 回)。5,000 個なら、往復 5 ms の回線で 1 回の走査が
/// 110 秒かかる (WinSCP は 87 秒)。フォルダの数に比例するので、Run が増えるほど遅くなる。
/// </para>
/// <para>
/// サブフォルダの更新日時と大きさは、親のフォルダの一覧に載っている (親は毎回、全部読む)。POSIX のファイルシステムでは、フォルダの中に
/// 名前を作る・消す・改名すると、そのフォルダの更新日時が変わる。そこで、前に中を最後まで読んだときから更新日時も大きさも変わっていない
/// フォルダは、中を読まずに「前と同じ」とみなす。中の名前は「見えた」扱いにする (<see cref="FileStateTracker.KeepUnder"/>)。
/// </para>
/// <para>省くのは、次のすべてを満たすフォルダだけ (1 つでも欠ければ、これまでどおり読む):</para>
/// <list type="bullet">
/// <item>親の一覧で、種別がフォルダと分かり、更新日時が付いている (種別や日時を返さないサーバーでは、省かない)。</item>
/// <item>前に最後まで読んだとき、中が通常のファイルだけだった (サブフォルダ・種別不明の項目があれば省かない。リンクは、どれも取得済みのときだけ)。</item>
/// <item>その読み取りと、1 つ前の読み取りで、更新日時・大きさ・中の名前が同じだった (たまたま名前の欠けた一覧を覚えないため)。</item>
/// <item>その読み取りを始めたのが、いまの更新日時を初めて見てから <see cref="FolderSkipTuning.Settle"/> 以上後だった
/// (日時は 1 秒刻みなので、同じ 1 秒の中で後から作られた名前を見落とさないため。こちらの時計だけで測り、サーバーの時計とのずれに左右されない。
/// 90 秒と長めに取るのは、サーバーがデータを NFS などで見ていて、フォルダの中身を古いまま返す間 (既定で最長 60 秒) と、
/// 書き手の機器どうしの時計のずれを覆うため)。</item>
/// <item>中のファイルの追跡が、どれも落ち着いている (<see cref="FileStateTracker.BusyFolders"/>。取得待ち・取得中・要確認・取り直し・
/// 内容の読み直しの途中のものが無く、この実行で取得したものは取得から <see cref="FolderSkipTuning.Quiet"/> がたっている)。</item>
/// <item>同じ親の中で、更新日時の新しい方から <see cref="FolderSkipTuning.Newest"/> 個に入っていない (いま測っている Run は、毎回読む)。</item>
/// </list>
/// <para>
/// 弱くなる点 (作者に伝える): フォルダの更新日時は、中のファイルを同じ名前のまま書き換えても変わらない。落ち着いた後の古いフォルダで
/// 取得済みのファイルが書き換えられたとき、気付くのが「次の走査」から「順繰りの読み直しが回ってくるまで」
/// (<see cref="FolderSkipTuning.SweepPeriod"/>。時間の枠に収まらない遅い回線では、それより長い) に延びる。取りこぼしにはならない。
/// 「指定の日時以降だけ取得」で取得していない古いファイルが、同じ名前のまま更新されて対象になったときも、取得が同じだけ遅れる
/// (そういうファイルのあるフォルダを毎回読むと、古い Run の多い取得元では、ほとんど省けなくなるため。codex2 k1 A3)。
/// </para>
/// <para>
/// 自己点検: 省いているフォルダも順繰りに読み直す。更新日時が変わっていないのに、中の名前が覚えたときと違っていたら、そのフォルダは
/// 毎回読む。<see cref="FolderSkipTuning.LagLimit"/> たっても更新日時が変わらず、覚えたときに無かった名前があるままなら (同じ数のまま
/// 名前が入れ替わった場合も。codex2 k1 A4)、このサーバーではフォルダの更新日時を当てにできないとみなして、この監視の間は省くのをやめる
/// (これまでどおり全部読む)。名前が減っただけなら (サーバーが、属性を読めない項目を一覧から落とすことがある)、省くのはやめず、
/// そのフォルダだけを、名前が戻るか更新日時が変わるまで毎回読む (減った中身では覚え直さない: 落ちていた名前が戻ったとき、すぐ見つける
/// ため)。名前が覚えたときに戻れば、また省く。いまの更新日時のもとで前に一覧に出ていた名前 (覚える前に見えて、覚えるときには欠けていた
/// 名前) が戻っただけのときも、「無かった名前が増えた」とはみなさず、いまの中身で覚え直す。
/// </para>
/// <para>
/// 順繰りの読み直しは、読むと決めたフォルダを全部読んだ後、時間の枠 (走査の間隔の 1/4。<see cref="RotationBudgetLimit"/> まで) の中で、
/// 最後に読んだ (試した) のが古いものから行う。試したことは読む前に覚えるので、読むと固まるフォルダがあっても、毎回それを最初に
/// 選び直すことはない (次に試すのは <see cref="FolderSkipTuning.SweepPeriod"/> 後)。
/// </para>
/// <para>
/// 読むと決めたフォルダは、更新日時の新しいものから読む。ただし、中を読んでいる途中で続けて接続が切れたフォルダは、間を空けて、
/// ほかのフォルダを読んだ後で読む (<see cref="NoteFolderDrop"/>・<see cref="Route"/>。いちばん新しい Run のフォルダが応答しないとき、
/// 毎回そこで止まって、ほかの Run に届かなくならないように。codex2 k1 A2)。間を空けている間の走査では、そのフォルダを読まずに、
/// 走査を最後まで終える (読めないフォルダと同じ扱い。走査の後に行う確かめと片付けに、届かなくならないように。codex2 k2 A2)。
/// </para>
/// <para>
/// フォルダの数が上限 (<see cref="FolderLimit"/>。省いたフォルダも数える) を超える取得元: 判断は、親の一覧 1 回ごと。その親の下を足すと
/// 合計が上限を超えるなら、種別がフォルダと分かっている項目のうち、更新日時の古いものから中へ入らない (残りは、省く・新しい順のまま。
/// 0.3.6。0.3.5 までは、その親の下を省かずに名前順に全部読み、名前順の最後に入らなかった)。階層が 2 段以上のときは、
/// 先に読んだ親 (更新日時の新しい方 = いま測っている実験) の下から入る。上の段の更新日時の順が変わると、入らないフォルダも入れ替わる
/// (codex2 k1 B4。いま測っている実験が、上限の中に入りやすい)。
/// </para>
/// <para>
/// 記録はメモリの中だけ (再接続では残り、監視を始め直すと無くなる)。したがって、監視を始めた直後の走査は、全部のフォルダを読む。
/// </para>
/// </remarks>
internal sealed partial class RemoteMonitor
{
    /// <summary>省くかどうかの判断に使う時間と数 (試験で差し替える)。</summary>
    internal sealed record FolderSkipTuning
    {
        /// <summary>いまの更新日時を初めて見てから、これ以上後に始めた読み取りだけを「この更新日時のときの中身」として覚える。</summary>
        public TimeSpan Settle { get; init; } = TimeSpan.FromSeconds(90);

        /// <summary>この実行で取得したファイルのあるフォルダは、取得からこの時間がたつまで毎回読む。</summary>
        public TimeSpan Quiet { get; init; } = TimeSpan.FromMinutes(2);

        /// <summary>同じ親の中で、更新日時の新しい方からこの数のフォルダは、毎回読む。</summary>
        public int Newest { get; init; } = 8;

        /// <summary>省いているフォルダも、最後に読んでからこの時間がたったら読み直す (時間の枠の中で、古いものから)。</summary>
        public TimeSpan SweepPeriod { get; init; } = TimeSpan.FromMinutes(10);

        /// <summary>更新日時が変わらないのに中の名前が変わったフォルダで、この時間がたっても更新日時が変わらなければ、省くのをやめる。</summary>
        public TimeSpan LagLimit { get; init; } = TimeSpan.FromMinutes(2);

        /// <summary>
        /// まだ中身を覚えていないフォルダで、いまの更新日時のもとで前に見た名前が一覧から欠けているとき、欠けているのに気付いてから
        /// この時間がたつまでは、欠けた中身では覚えない (毎回読む)。
        /// </summary>
        public TimeSpan MissingHold { get; init; } = TimeSpan.FromMinutes(10);

        public static FolderSkipTuning Default { get; } = new();
    }

    private FolderSkipTuning? _folderSkipTuning;

    /// <summary>省くかどうかの判断に使う時間と数。</summary>
    internal FolderSkipTuning FolderSkip
    {
        get => _folderSkipTuning ?? _options.FolderSkip ?? FolderSkipTuning.Default;
        set => _folderSkipTuning = value;
    }

    /// <summary>サブフォルダ 1 個の記録。</summary>
    private sealed class FolderRecord
    {
        // 親の一覧で最後に見た更新日時と大きさ、それを初めて見た時刻 (単調時計)、最後に見た走査。
        public long SeenTicks;
        public long SeenSize;
        public long SeenSince;
        public long SeenScan;

        // 中を最後まで読んで「この更新日時・大きさのときの中身」と覚えたか、そのときの更新日時と大きさ、中の名前
        // (名前ごとの要約 <see cref="NameHashOf"/> を、小さい順に並べたもの。名前そのものは持たない)。
        public bool Certified;
        public long CertTicks;
        public long CertSize;
        public ulong[]? CertNames;

        // 最後に中を最後まで読んだ読み取りの、始めた時刻 (単調時計。0 なら、まだ読んでいない)、その走査、そのときの親の一覧の
        // 更新日時・大きさ、中の名前 (null なら、次の読み取りを「前の読み取りと同じ」とはみなさない)。
        public long ListedAt;
        public long ListedScan;
        public long LastTicks;
        public long LastSize;
        public ulong[]? LastNames;

        // いまの更新日時・大きさのもとで、これまでに一覧に出た名前の全部 (覚える前の読み取りの分も含む)。ここに無い名前が、
        // 更新日時の変わらないまま現れたら、「フォルダの更新日時を当てにできない」の証拠にする。
        public ulong[]? KnownNames;

        // 順繰りの読み直しで、最後に読もうとした時刻 (単調時計。読めたかどうかによらない)。
        public long AttemptedAt;

        // 更新日時が変わっていないのに、中の名前が覚えたときと違っていた (気付いた時刻。0 なら無し)。
        public long AwaitingSince;

        // 更新日時が変わっていないのに、覚えたときに無かった名前があった (気付いた時刻。0 なら無し)。
        public long GrownSince;

        // 名前が減ったままなので、このフォルダだけ毎回読む、と記録した (同じことを繰り返し書かない)。
        public bool ShrunkNoted;

        // まだ覚えていないフォルダで、いまの更新日時のもとで前に見た名前が、一覧から欠けていた (気付いた時刻。0 なら無し)。
        // 欠けた名前が新しく増えたら、その時刻から測り直す (MissingNames は、前の読み取りで欠けていた名前)。
        public long MissingSince;
        public ulong[]? MissingNames;

        public long LastTouched => Math.Max(ListedAt, AttemptedAt);

        public bool Unchanged => Certified && CertTicks == SeenTicks && CertSize == SeenSize;
    }

    /// <summary>これから中へ入るサブフォルダ (の候補)。</summary>
    /// <param name="Folder">取得元からの相対パス。</param>
    /// <param name="Probe">種別が分からないので、フォルダかどうかを確かめてから入る。</param>
    /// <param name="Modified">親の一覧に載っていた更新日時。</param>
    /// <param name="Size">親の一覧に載っていた大きさ。</param>
    /// <param name="Plain">親の一覧で、種別がフォルダと分かった。</param>
    /// <param name="Rotation">変わっていないが、順繰りの読み直しで読む。</param>
    /// <param name="Link">フォルダを指す (かもしれない) リンク。先の場所を確かめてから入る (RemoteMonitor.cs の LinkLeadsOutsideAsync)。</param>
    /// <param name="UnderLink">リンクの先のフォルダの下にある。その中のリンクには入らない。</param>
    /// <param name="Taken">
    /// 種別を確かめる順番を、後でまとめて決めた (前にフォルダと分からなかった項目の確かめ直しと、上限の近くで後に回した、まだ確かめていない項目)。
    /// 確かめる数は、列に入れたときに数えた (RemoteMonitor.cs の TakeProbes)。
    /// </param>
    private readonly record struct FolderItem(
        string Folder, bool Probe, DateTime Modified, long Size, bool Plain, bool Rotation = false, bool Link = false, bool UnderLink = false, bool Taken = false);

    /// <summary>1 回の走査の中での、省く判断の材料と数。</summary>
    private sealed class FolderPass(long scanId, HashSet<string>? busy, HashSet<string>? hot, TimeSpan rotationBudget)
    {
        private static readonly HashSet<string> None = [];

        public long ScanId => scanId;

        /// <summary>中の追跡が落ち着いていないフォルダ (走査の始めに調べた。調べていなければ空)。</summary>
        public HashSet<string> Busy => busy ?? None;

        /// <summary>落ち着いていないフォルダのうち、待っているだけではないもの (<see cref="FileStateTracker.BusyFolders"/> の hot)。</summary>
        public HashSet<string> Hot => hot ?? None;

        /// <summary>走査の始めに、落ち着いていないフォルダを調べたか (記録の無い走査では調べない)。</summary>
        public bool BusyKnown => busy is not null;

        /// <summary>順繰りの読み直しに使ってよい時間 (1 回の走査で)。</summary>
        public TimeSpan RotationBudget => rotationBudget;

        /// <summary>変わっていないが、読み直す時期の来たフォルダ (最後に読んだのが古いものから)。</summary>
        public PriorityQueue<FolderItem, long> Due { get; } = new();

        public TimeSpan RotationSpent;
        public int Rotated;

        /// <summary>この走査で、記録を付けた (省けるかを調べた) フォルダの数。</summary>
        public int Observed;

        /// <summary>この走査で省いたフォルダのうち、最後に中を読んでからいちばん長くたっているものの、その時間 (調整の材料として記録に出す)。</summary>
        public TimeSpan OldestIdle;
    }

    // サブフォルダの記録 (取得元からの相対パス)。走査の流れの中だけで触る。
    private readonly Dictionary<string, FolderRecord> _folderRecords = new(StringComparer.Ordinal);

    // このサーバーでは、フォルダの更新日時を当てにできないと分かった (この監視の間は省かない)。
    private bool _folderSkipOff;
    private bool _folderSkipLogged;

    // 中を読んでいる (リンクなら、先を確かめている) 途中で接続が切れたサブフォルダと、続けて切れた回数、次に読んでみる時刻 (単調時計)、
    // 切れた走査の番号。読めたら消す。走査の流れの中だけで触る。
    private readonly Dictionary<string, (int Count, long RetryAt, long Scan)> _folderDrops = new(StringComparer.Ordinal);

    // 最後まで終わった、直近の走査の番号 (続けて接続が切れたフォルダを、読み直してよいかの判断に使う)。
    private long _lastFinishedScan;

    // 「読まなくても走査を終えられる」読み取り (間を空けていたフォルダの読み直しと、変わっていないフォルダの順繰りの読み直し) の途中で
    // 接続が切れた、直近の走査の番号。その後に、最後まで終わった走査が 1 回あるまで、こうした読み取りは休む (ExtraReadsHeld)。
    private long _extraDropScan;

    /// <summary>
    /// 間を空けていたフォルダの読み直しと、順繰りの読み直しを、この走査では休むか。こうした読み取りで接続が切れた後は、
    /// それらを休んだ走査が 1 回、最後まで終わるまで休む。
    /// </summary>
    /// <remarks>
    /// 休まないと、中を読むと応答が返らないフォルダがいくつもあるとき (置き場の一部が固まった、など)、走査のたびに次の 1 つを読んでは
    /// 切れ、走査が一度も最後まで終わらない (codex2 k4 A1)。休めば、切れる走査と、最後まで終わる走査が、交互になる。
    /// </remarks>
    private bool ExtraReadsHeld => _lastFinishedScan < _extraDropScan;

    /// <summary>続けて接続が切れたフォルダの、この走査での扱い。</summary>
    private enum DropHold
    {
        /// <summary>ふつうに読む。</summary>
        None,

        /// <summary>間を空けている。この走査では読まない。</summary>
        Held,

        /// <summary>読んでみる。ただし、ほかのフォルダを読んだ後で。</summary>
        Late,
    }

    /// <summary>
    /// 続けて接続が切れたフォルダ (リンク) を、この走査でどう扱うか。読み直すのは、時間が来ていて、かつ、切れた後に、そこを読まずに
    /// 最後まで終わった走査が 1 回はあるとき。
    /// </summary>
    /// <remarks>
    /// 時間だけで決めると、そのフォルダに届くまでに 10 分 (間を空ける時間の上限) より長くかかる取得元では、届いたときには必ず時間が来ていて、
    /// 毎回読んでは切れ、走査が一度も最後まで終わらない (codex2 k3 A2)。
    /// </remarks>
    private DropHold DropHoldOf(string folder)
    {
        if (_folderDrops.Count == 0 || !_folderDrops.TryGetValue(folder, out var drop) || drop.Count < FolderDropsBeforeLast)
        {
            return DropHold.None;
        }

        return _time.GetTimestamp() < drop.RetryAt || _lastFinishedScan < drop.Scan ? DropHold.Held : DropHold.Late;
    }

    /// <summary>
    /// 中を読んでいる途中で、この回数続けて接続が切れたフォルダは、間を空けて、ほかのフォルダを読んだ後で読む。
    /// 間を空けている間の走査では読まない (読めないフォルダとして扱い、走査は最後まで終える)。
    /// </summary>
    internal const int FolderDropsBeforeLast = 2;

    /// <summary>続けて接続が切れたフォルダを、次に読んでみるまでの時間 (切れるたびに 2 倍にする。<see cref="FolderDropRetryLimit"/> まで)。</summary>
    internal static readonly TimeSpan FolderDropRetry = TimeSpan.FromSeconds(30);

    /// <summary>続けて接続が切れたフォルダを、次に読んでみるまでの時間の上限。</summary>
    internal static readonly TimeSpan FolderDropRetryLimit = TimeSpan.FromMinutes(10);

    /// <summary>順繰りの読み直しに使う時間 (1 回の走査で) の上限。</summary>
    internal static readonly TimeSpan RotationBudgetLimit = TimeSpan.FromSeconds(10);

    /// <summary>直近の走査で、中を読まずに済ませたサブフォルダの数。</summary>
    public int SkippedFolders { get; private set; }

    /// <summary>省く仕組みを使うか。設定の「一覧取得を高速化する」を外しているときは使わない (これまでどおり全部読む)。</summary>
    private bool FolderSkipActive => _options.SkipUnchangedFolders && _options.ListPipelineDepth > 1 && !_folderSkipOff;

    /// <summary>走査の始めに、省く判断の材料を用意する (省く仕組みを使わないなら null)。</summary>
    private FolderPass? BeginFolderSkip(long scanId)
    {
        if (!FolderSkipActive)
        {
            return null;
        }

        // 順繰りの読み直しに使う時間は、走査の間隔の 1/4 (10 秒まで)。読み直しは、読むと決めたフォルダを全部読んだ後に行うので、
        // 新しい画像の発見は遅れない。走査が間隔に収まるよう、間隔の 1/4 までにする。間隔に比例させるのは、間隔を長くした設定でも
        // 一巡が延びすぎないようにするため (1 秒で頭打ちにすると、間隔 60 秒・5,000 個・往復 5 ms で、一巡に 1 時間以上かかる)。
        var budget = Min(_options.ScanInterval / 4, RotationBudgetLimit);

        // 記録の無い走査 (監視を始めた直後・サブフォルダの無い取得元) では、どのフォルダも読むので、落ち着いていないフォルダを調べなくてよい
        // (調べるには、追跡している名前を全部なめる)。サブフォルダを同時に読むときは、要るときに調べる (RemoteMonitor.ReadAhead.cs)。
        if (_folderRecords.Count == 0)
        {
            return new FolderPass(scanId, null, null, budget);
        }

        var hot = new HashSet<string>(StringComparer.Ordinal);
        return new FolderPass(scanId, _tracker.BusyFolders(FolderSkip.Quiet, hot), hot, budget);
    }

    /// <summary>
    /// 親の一覧で見つけたサブフォルダを、読むもの・省くもの・時間があれば読み直すものに分ける。読むものは、更新日時の新しいものから並べる
    /// (監視を始めた直後の、全部を読む走査でも、いま測っている Run から先に読むため)。中を読んでいる途中で続けて接続が切れたフォルダは、
    /// 間を空けて、<paramref name="late"/> へ回す (ほかのフォルダを読んだ後で読む。<see cref="Route"/>)。
    /// </summary>
    private void PlanFolders(List<FolderItem> batch, TreeWalk walk, FolderPass pass, Queue<FolderItem> pending, Queue<FolderItem> late)
    {
        var tuning = FolderSkip;
        var now = _time.GetTimestamp();
        var must = new List<FolderItem>();
        List<(FolderItem Item, FolderRecord Record)>? idle = null;
        foreach (var item in batch)
        {
            if (!item.Plain || item.Modified <= DateTime.UnixEpoch)
            {
                // 種別や更新日時を返さないサーバー。省かない。リンクと、リンクの先の下のフォルダも、省かない
                // (親の一覧の日時はリンクそのもののもの。リンクの先が付け替えられると、同じ名前で別のフォルダになる)。
                must.Add(item);
                continue;
            }

            pass.Observed++;
            var record = ObserveFolder(item, now, pass.ScanId);
            if (!record.Unchanged || record.AwaitingSince != 0 || pass.Busy.Contains(item.Folder))
            {
                must.Add(item);
            }
            else
            {
                (idle ??= []).Add((item, record));
            }
        }

        if (idle is not null)
        {
            // 同じ親の中で、更新日時の新しい方から Newest 個は、変わっていなくても読む。
            HashSet<string>? newest = null;
            if (tuning.Newest > 0)
            {
                newest = new(StringComparer.Ordinal);
                foreach (var item in batch.Where(i => i.Plain).OrderByDescending(i => i.Modified).ThenByDescending(i => i.Folder, StringComparer.Ordinal).Take(tuning.Newest))
                {
                    newest.Add(item.Folder);
                }
            }

            foreach (var (item, record) in idle)
            {
                if (newest?.Contains(item.Folder) == true)
                {
                    must.Add(item);
                }
                else if (_time.GetElapsedTime(record.LastTouched, now) >= tuning.SweepPeriod && !ExtraReadsHeld)
                {
                    pass.Due.Enqueue(item with { Rotation = true }, record.LastTouched);
                }
                else
                {
                    SkipFolder(walk, pass, item, now);
                }
            }
        }

        must.Sort(static (a, b) =>
        {
            var byTime = b.Modified.CompareTo(a.Modified);
            return byTime != 0 ? byTime : string.CompareOrdinal(a.Folder, b.Folder);
        });
        foreach (var item in must)
        {
            Route(item, walk, pending, late);
        }

        OrderLate(late);
    }

    /// <summary>
    /// 間を空けていたフォルダの読み直しを、最後に切れたのが古いものから並べる。並びを固定すると (更新日時の順など)、まだ固まっている先頭の
    /// フォルダで毎回切れ、その後ろの、もう読めるフォルダに、いつまでも届かない (読み直しで切れた次の走査は、読み直しを休むため。codex2 k5 B)。
    /// </summary>
    private void OrderLate(Queue<FolderItem> late)
    {
        if (late.Count < 2)
        {
            return;
        }

        var items = late.ToArray();
        late.Clear();
        foreach (var item in items.OrderBy(item => _folderDrops.TryGetValue(item.Folder, out var drop) ? drop.Scan : 0).ThenBy(item => item.Folder, StringComparer.Ordinal))
        {
            late.Enqueue(item);
        }
    }

    /// <summary>このフォルダの中は、この走査では読まない (変わっていない)。</summary>
    private void SkipFolder(TreeWalk walk, FolderPass pass, in FolderItem item, long now)
    {
        walk.Skipped.Add((item.Folder, item.Modified));
        if (_folderRecords.TryGetValue(item.Folder, out var record) && record.ListedAt != 0)
        {
            var idle = _time.GetElapsedTime(record.ListedAt, now);
            if (idle > pass.OldestIdle)
            {
                pass.OldestIdle = idle;
            }
        }
    }

    /// <summary>
    /// 中を読まずに済ませたフォルダと、その中を最後に読んだ走査 (<see cref="FileStateTracker.KeepUnder(Dictionary{string, long}, long)"/> に渡す)。
    /// </summary>
    private Dictionary<string, long> LastReadOf(List<(string Folder, DateTime Modified)> skipped)
    {
        var lastRead = new Dictionary<string, long>(skipped.Count, StringComparer.Ordinal);
        foreach (var (folder, _) in skipped)
        {
            // 省くのは、中を読んで覚えたフォルダだけ。記録が無いのは、同じ走査の途中で省くのをやめたとき (StopFolderSkip が記録を
            // 捨てる)。そのときは、下の名前を全部「見えた」扱いにする (消えたとはみなさない側に倒す)。
            lastRead[folder] = _folderRecords.TryGetValue(folder, out var record) ? record.ListedScan : long.MinValue;
        }

        return lastRead;
    }

    /// <summary>
    /// 読むと決めたフォルダを、読む順の列に入れる。中を読んでいる途中で続けて接続が切れたフォルダは、間を空けて読む:
    /// 間を空けている間は、この走査では読まない (読めないフォルダとして扱う。その下の取得待ちは、消えたとはみなさない)。
    /// 時間が来たら、ほかのフォルダを読んだ後で読んでみる。
    /// </summary>
    /// <remarks>
    /// 後回しにするだけでは足りない (codex2 k2 A2): 読むたびに切れるフォルダが 1 つあると、走査がいつまでも最後まで終わらず、
    /// 走査の後に行うこと (リンクの先の確かめ、種別の分からない項目の確かめ、変わっていないフォルダの順繰りの読み直し、
    /// 消えたファイルの片付け) に、一度も届かない。
    /// </remarks>
    private void Route(in FolderItem item, TreeWalk walk, Queue<FolderItem> pending, Queue<FolderItem> late)
    {
        if (item.Link && !IsEnteredLink(item.Folder))
        {
            // 入ると決まっていないリンク。読むと決めたフォルダを読んだ後で、順番に確かめる (RemoteMonitor.cs の TakeLinkChecks。
            // 確かめている途中で続けて接続が切れたリンクは、そこで間を空ける)。
            walk.LinkChecks.Add(item);
            return;
        }

        switch (DropHoldOf(item.Folder))
        {
            case DropHold.None:
                walk.Queue(pending, item);
                break;

            case DropHold.Held:
                walk.Unreadable.Add(item.Folder);
                break;

            default:
                if (ExtraReadsHeld)
                {
                    // 直前に、こうした読み直しで接続が切れた。この走査は、読み直しを休んで、最後まで終える。
                    walk.Unreadable.Add(item.Folder);
                }
                else if (_limitDeferred.Contains(item.Folder))
                {
                    // 前の走査で、ほかのフォルダの後に回していたために、中へ入るフォルダの数の上限で入れなかった。この走査では、後に回さずに
                    // 読む順で読む (後に回すと、上限に当たる走査では、名前順で前でも、いつまでも読まれない。また切れたら、また間を空ける。codex2 m10 B)。
                    walk.Queue(pending, item);
                }
                else
                {
                    walk.Queue(late, item);
                }

                break;
        }
    }

    /// <summary>
    /// サブフォルダの中を読んでいる途中で、接続が切れた (応答の時間切れを含む)。続けて切れたら、次からは、間を空けて、
    /// ほかのフォルダを読んだ後で読む (<see cref="Route"/>)。
    /// </summary>
    /// <param name="folder">切れたときに読んでいたフォルダ (取得元の直下を読んでいたなら null)。</param>
    /// <param name="scanId">切れた走査の番号。</param>
    /// <param name="rotation">順繰りの読み直しとして読んでいた。</param>
    private void NoteFolderDrop(string? folder, long scanId, bool rotation = false)
    {
        if (folder is null)
        {
            return;
        }

        var count = (_folderDrops.TryGetValue(folder, out var before) ? before.Count : 0) + 1;
        if (rotation || before.Count >= FolderDropsBeforeLast)
        {
            // 読まなくても走査を終えられる読み取りで切れた。次の走査は、こうした読み取りを休む (ExtraReadsHeld)。
            _extraDropScan = scanId;
        }
        var retryAt = 0L;
        if (count >= FolderDropsBeforeLast)
        {
            // 30 秒、1 分、2 分、… と空け、10 分で頭打ちにする。
            var wait = FolderDropRetry * Math.Pow(2, Math.Min(count - FolderDropsBeforeLast, 16));
            if (wait > FolderDropRetryLimit)
            {
                wait = FolderDropRetryLimit;
            }

            retryAt = _time.GetTimestamp() + (long)(wait.TotalSeconds * _time.TimestampFrequency);
        }

        _folderDrops[folder] = (count, retryAt, scanId);
        PublishHeldFolders();
        if (count == FolderDropsBeforeLast)
        {
            _log.Warn($"サブフォルダ {PathOf(folder)} の中を読んでいる途中で、続けて接続が切れました。このフォルダは、間を空けて読み直します。そのフォルダの中は、読めるようになるまで取得できません。ほかのフォルダの監視は続けます。");
        }
    }

    /// <summary>
    /// サブフォルダの中を読み終えた (読めた・読めなかった・無くなっていた)。接続は切れなかった。
    /// 続けて接続が切れて、間を空けて読んでいたフォルダだったなら true。
    /// </summary>
    private bool FolderDropCleared(string folder)
    {
        if (_folderDrops.Count == 0 || !_folderDrops.Remove(folder, out var drop) || drop.Count < FolderDropsBeforeLast)
        {
            return false;
        }

        PublishHeldFolders();
        return true;
    }

    /// <summary>
    /// 間を空けているフォルダ (続けて接続が切れたもの) を、状態管理へ知らせる。その下の名前には、個別の問い合わせ (完成の確認、
    /// 取得済みのリンクの確かめ直し) をしない: 一覧を休んでも、個別の問い合わせが同じ場所へ出続けると、応答が返らずに接続が切れ、
    /// 走査も巻き添えで止まる (codex2 k4 A2)。読めるようになったら、外す。
    /// </summary>
    private void PublishHeldFolders()
    {
        string[] held = [];
        if (_folderDrops.Count > 0)
        {
            held = [.. _folderDrops.Where(static drop => drop.Value.Count >= FolderDropsBeforeLast).Select(static drop => drop.Key)];
        }

        _tracker.SetHeldFolders(held);
    }

    /// <summary>親の一覧に載っていた更新日時と大きさを、記録に付ける。</summary>
    private FolderRecord ObserveFolder(in FolderItem item, long now, long scanId)
    {
        var ticks = item.Modified.Ticks;
        if (!_folderRecords.TryGetValue(item.Folder, out var record))
        {
            record = new FolderRecord { SeenTicks = ticks, SeenSize = item.Size, SeenSince = now };
            _folderRecords.Add(item.Folder, record);
        }
        else if (record.SeenTicks != ticks || record.SeenSize != item.Size)
        {
            record.SeenTicks = ticks;
            record.SeenSize = item.Size;
            record.SeenSince = now;

            // 変わったのを見た。前に覚えた中身と、前の読み取りは、ここで捨てる。中を読む前に接続が切れ、次に見たとき更新日時が元に
            // 戻っていても、前の覚えで省かない (codex2 k1 B2)。
            record.Certified = false;
            record.CertNames = null;
            record.LastNames = null;
            record.KnownNames = null;
            record.AwaitingSince = 0;
            record.GrownSince = 0;
            record.ShrunkNoted = false;
            record.MissingSince = 0;
            record.MissingNames = null;
        }

        record.SeenScan = scanId;
        return record;
    }

    /// <summary>サブフォルダの中を、最後まで読めた。</summary>
    /// <param name="item">読んだフォルダ。</param>
    /// <param name="pass">この走査の材料。</param>
    /// <param name="startedAt">読み取りを始める直前の時刻 (単調時計)。</param>
    /// <param name="leaf">中が、通常のファイル (と、取得済みのリンク) だけだった。</param>
    /// <param name="names">中の名前 (名前ごとの要約 <see cref="NameHashOf"/>。この中で並べ替える。呼び出し側が使い回す入れ物)。</param>
    private void FolderListed(in FolderItem item, FolderPass pass, long startedAt, bool leaf, List<ulong> names)
    {
        if (!_folderRecords.TryGetValue(item.Folder, out var record) || record.SeenScan != pass.ScanId)
        {
            // 省く対象にならないフォルダ (種別や日時が無い)。
            return;
        }

        var tuning = FolderSkip;
        var now = _time.GetTimestamp();
        names.Sort();
        ReadOnlySpan<ulong> current = CollectionsMarshal.AsSpan(names);

        // 前の読み取りと、更新日時・大きさも、中の名前も同じか。1 回の一覧だけでは覚えない: サーバーが、属性を読めなかった項目を
        // 一覧から黙って落とすことがある (OpenSSH)。たまたま欠けた一覧を「この更新日時のときの中身」と覚えないため。
        var agrees = record.LastNames is { } last
            && record.LastTicks == record.SeenTicks && record.LastSize == record.SeenSize
            && current.SequenceEqual(last);
        record.ListedAt = startedAt;
        record.ListedScan = pass.ScanId;
        record.LastTicks = record.SeenTicks;
        record.LastSize = record.SeenSize;
        if (record.LastNames is not { } before || !current.SequenceEqual(before))
        {
            // 覚えたときと同じ中身なら、同じ配列を使い回す (フォルダ 1 個につき、ふつうは配列 1 つ)。
            record.LastNames = record.CertNames is { } same && current.SequenceEqual(same) ? same : current.ToArray();
        }

        if (!record.Unchanged || record.CertNames is not { } certified)
        {
            // 初めて読んだ、または更新日時か大きさが変わっていた。覚え直す。
            record.Certified = false;
            record.AwaitingSince = 0;
            record.GrownSince = 0;
            record.ShrunkNoted = false;

            // いまの更新日時のもとで見た名前を、足していく (更新日時が変わったときは、ObserveFolder が捨てている)。
            if (record.KnownNames is not { } known)
            {
                record.KnownNames = record.LastNames;
            }
            else if (HasNameOutside(current, known))
            {
                record.KnownNames = UnionOf(known, current);
            }

            if (record.KnownNames is not { } seen || !HasNameOutside(seen, current))
            {
                record.MissingSince = 0;
                record.MissingNames = null;
            }
            else
            {
                // いまの更新日時のもとで前に見た名前が、欠けている。フォルダの更新日時は変わっていないので、本当に消えたのではなく、
                // サーバーが一覧から一時的に落としただけかもしれない (属性を読めなかった項目を、黙って落とすサーバーがある)。
                // すぐには、欠けた中身で覚えない: 覚えると、その名前が戻っても、順繰りの読み直しまで気付けない (取得待ちのファイルが、
                // 2 回続けて一覧から欠けた後で戻る場合。codex2 k2 A1)。名前が戻るか、更新日時が変わるまで、このフォルダは毎回読む。
                // ただし、MissingHold たっても欠けたままなら、本当に消えたものとして、いまの中身で覚える (更新日時の刻みが粗いサーバーでは、
                // 同じ刻みの中で名前が消えても、更新日時が変わらない。そういうフォルダを、いつまでも毎回読み続けないため)。
                // 待つ時間は、名前ごとに測る: 欠けた名前が新しく増えたら、その時刻から測り直す (前から欠けている名前の待ち時間を使って、
                // いま欠けたばかりの名前の無い中身を覚えない。codex2 k3 A1)。
                var missing = NamesOutside(seen, current);
                if (record.MissingSince == 0 || record.MissingNames is not { } missingBefore || HasNameOutside(missing, missingBefore))
                {
                    record.MissingSince = now;
                }

                record.MissingNames = missing;

                // 満了は、この読み取りを始めた時刻で判定する (待ちの起点は、気付いて処理した時刻)。サブフォルダを同時に読むと、先に受けた
                // 一覧を後で処理するので、処理した時刻で測ると、待った時間を長く数えてしまう (codex2 k8 B。RemoteMonitor.ReadAhead.cs)。
                if (_time.GetElapsedTime(record.MissingSince, startedAt) < tuning.MissingHold)
                {
                    return;
                }
            }
        }
        else if (!current.SequenceEqual(certified))
        {
            // 更新日時も大きさも変わっていないのに、中の名前が、覚えたときと違う。次のどれか:
            // - 親の一覧を読んだ後で変わっただけ → 次の走査で、更新日時が変わる。
            // - サーバーが更新日時を遅れて知らせる → 少し後で、更新日時が変わる。
            // - サーバーが一覧から一時的に名前を落とした → 後の一覧で、覚えたときの名前に戻る。
            // - サーバーが、フォルダの更新日時を変えない → いつまでも変わらない。このサーバーでは、省く仕組みを使えない。
            // 見分けが付くまで、このフォルダは毎回読む (AwaitingSince が 0 でない間は、省かない)。
            if (record.AwaitingSince == 0)
            {
                record.AwaitingSince = now;
            }

            if (HasNameOutside(current, record.KnownNames ?? certified))
            {
                // いまの更新日時のもとで、一度も見ていない名前がある (同じ数のまま、名前が入れ替わった場合も)。その名前に初めて気付いてから
                // LagLimit たっても、フォルダの更新日時が変わらないままなら、このサーバーでは当てにできない。
                // (時間は、無かった名前に気付いたときから測る。名前が減ったまま毎回読んでいるフォルダに、ふつうにファイルが増えたとき、
                // 親の一覧の後・子の一覧の前に増えただけで、やめてしまわないため。)
                if (record.GrownSince == 0)
                {
                    record.GrownSince = now;
                }
                else if (_time.GetElapsedTime(record.GrownSince, startedAt) >= tuning.LagLimit)
                {
                    // 満了は、この読み取りを始めた時刻で判定する (上の MissingHold と同じ)。
                    StopFolderSkip(item.Folder);
                }

                return;
            }

            record.GrownSince = 0;
            if (!HasNameOutside(certified, current))
            {
                // 覚えた名前は全部あり、加えて、いまの更新日時のもとで前に見た名前が戻っている (覚える前に一覧に出ていて、長く欠けたままだったので、
                // 欠けた中身で覚えた名前。サーバーが、属性を読めない項目を一覧から落とすことがある)。証拠にはしない。いまの中身で覚え直す
                // (下の条件を満たしたとき。それまでは、覚えていないフォルダとして毎回読む)。
                // 欠けていた間の記録も、ここで捨てる: 残すと、戻った名前が次にまた欠けたとき、前に欠けていたときの待ち時間 (MissingHold) を
                // 使ってしまい、待たずに、欠けた中身で覚える (codex2 k4 B)。
                record.Certified = false;
                record.AwaitingSince = 0;
                record.ShrunkNoted = false;
                record.MissingSince = 0;
                record.MissingNames = null;
                return;
            }

            // 覚えた名前が減っている。サーバーが、読めない項目を一覧から落としている、などで、更新日時を当てにできない証拠にはならない。
            // 省くのはやめないが、減った中身では覚え直さない。名前が戻るか、更新日時が変わるまで、このフォルダだけ毎回読む
            // (落ちていた名前が戻ったとき、すぐ見つけるため)。
            if (!record.ShrunkNoted && _time.GetElapsedTime(record.AwaitingSince, now) >= tuning.LagLimit)
            {
                record.ShrunkNoted = true;
                _log.Debug($"サブフォルダ {PathOf(item.Folder)}: 更新日時が変わらないまま、中の名前が {certified.Length} 件から {current.Length} 件に減っています。名前が戻るか、更新日時が変わるまで、このフォルダは毎回読みます。");
            }

            return;
        }
        else
        {
            // 覚えたときと同じ (名前が戻った)。
            record.AwaitingSince = 0;
            record.GrownSince = 0;
            record.ShrunkNoted = false;
        }

        if (!leaf)
        {
            record.Certified = false;
        }
        else if (!record.Certified && agrees && _time.GetElapsedTime(record.SeenSince, startedAt) >= tuning.Settle)
        {
            record.Certified = true;
            record.CertTicks = record.SeenTicks;
            record.CertSize = record.SeenSize;
            record.CertNames = record.LastNames;
            record.MissingSince = 0;
            record.MissingNames = null;
        }
    }

    /// <summary>2 つの名前の集まりを合わせたもの (どちらも、小さい順に並んでいる。同じものは 1 つにする)。</summary>
    internal static ulong[] UnionOf(ReadOnlySpan<ulong> a, ReadOnlySpan<ulong> b)
    {
        var merged = new List<ulong>(a.Length + b.Length);
        int i = 0, j = 0;
        while (i < a.Length || j < b.Length)
        {
            var next = j >= b.Length || (i < a.Length && a[i] <= b[j]) ? a[i++] : b[j++];
            if (merged.Count == 0 || merged[^1] != next)
            {
                merged.Add(next);
            }
        }

        return [.. merged];
    }

    /// <summary><paramref name="names"/> の中に、<paramref name="known"/> に無いものがあるか (どちらも、小さい順に並んでいる)。</summary>
    internal static bool HasNameOutside(ReadOnlySpan<ulong> names, ReadOnlySpan<ulong> known)
    {
        var k = 0;
        foreach (var name in names)
        {
            while (k < known.Length && known[k] < name)
            {
                k++;
            }

            if (k >= known.Length || known[k] != name)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary><paramref name="names"/> のうち、<paramref name="known"/> に無いもの (どちらも、小さい順に並んでいる。結果も小さい順)。</summary>
    internal static ulong[] NamesOutside(ReadOnlySpan<ulong> names, ReadOnlySpan<ulong> known)
    {
        var outside = new List<ulong>();
        var k = 0;
        foreach (var name in names)
        {
            while (k < known.Length && known[k] < name)
            {
                k++;
            }

            if (k >= known.Length || known[k] != name)
            {
                outside.Add(name);
            }
        }

        return [.. outside];
    }

    /// <summary>順繰りの読み直しで、このフォルダをこれから読む。読む前に、試したことを覚える (読むと固まるフォルダを、毎回選び直さないため)。</summary>
    private void NoteRotationAttempt(string folder)
    {
        if (_folderRecords.TryGetValue(folder, out var record))
        {
            record.AttemptedAt = _time.GetTimestamp();
        }
    }

    /// <summary>サブフォルダを読めなかった・無くなっていた。記録を捨てる (次に読めたとき、覚え直す)。</summary>
    private void ForgetFolder(string folder) => _folderRecords.Remove(folder);

    /// <summary>このサーバーでは、フォルダの更新日時を当てにできない。この監視の間は、省くのをやめる (これまでどおり全部読む)。</summary>
    private void StopFolderSkip(string example)
    {
        _folderSkipOff = true;
        _folderRecords.Clear();
        _log.Warn($"サーバー側のフォルダ {PathOf(example)} は、中のファイルが増減しても、フォルダの更新日時が変わりませんでした。"
            + "変わっていないフォルダの中を読むのを省く仕組みを、この監視の間は使いません (走査のたびに、全部のフォルダの中を読みます。走査に時間がかかるようになります)。");
        SetAdjustment("folder-skip", "サーバーのフォルダの更新日時を当てにできないので、走査のたびに全部のフォルダの中を読んでいます (走査に時間がかかります)。");
    }

    /// <summary>
    /// 一覧を最後まで読めた後の片付け: この走査で見えなかったフォルダの記録を捨て、省いた数を覚える。
    /// </summary>
    private void EndFolderSkip(TreeWalk walk)
    {
        SkippedFolders = walk.Skipped.Count;
        if (_folderDrops.Count > 0)
        {
            // 続けて接続が切れたフォルダのうち、もう無いもの。親を読めなかった (読めない・上限で入らない・確かめられない) ために
            // 見えなかったものは残す: 間を空けているのを外すと、その下へ個別の問い合わせ (取り直しの見本読みなど) が出て、
            // また接続が切れる (codex2 m3 B)。親を読めて、見えなくなったと分かったものだけ捨てる。
            var seen = new HashSet<string>(walk.Seen, StringComparer.Ordinal);
            string[]? unread = null;
            foreach (var folder in _folderDrops.Keys.Where(folder => !seen.Contains(folder)).ToList())
            {
                unread ??= [.. walk.Unreadable, .. walk.NotEntered, .. walk.Unsure, .. walk.TooDeep];
                if (!FileStateTracker.IsUnderAny(folder, unread))
                {
                    _folderDrops.Remove(folder);
                }
            }

            PublishHeldFolders();
        }

        if (_bigFolders.Count > 0)
        {
            // 同時に読むと受けておく量を超えたフォルダのうち、もう無いもの (codex2 k10 C)。親の中を、この走査で読めたものだけで決める
            // (親を読めなかった・省いた・数の上限で入らなかった回には、子が見えなくても外さない。codex2 k11 B)。
            var seen = new HashSet<string>(walk.Seen, StringComparer.Ordinal);
            var listed = new HashSet<string>(walk.Listed.Select(static f => f.Folder), StringComparer.Ordinal);
            _bigFolders.RemoveWhere(folder =>
            {
                var cut = folder.LastIndexOf('/');
                return !seen.Contains(folder) && (cut < 0 || listed.Contains(folder[..cut]));
            });
        }

        if (_lstatLinks.Count > 0)
        {
            // LSTAT でリンクと分かった名前のうち、もう候補に出てこないもの (無くなった・フォルダではないと分かった)。
            var seen = new HashSet<string>(walk.Seen, StringComparer.Ordinal);
            foreach (var name in _lstatLinks.Keys.Where(name => !seen.Contains(name)).ToList())
            {
                _lstatLinks.Remove(name);
            }
        }

        if (_probeWaits.Count > 0 || _limitDeferred.Count > 0)
        {
            // 確かめる順番を待っている項目と、数の上限で入れなかった項目のうち、親の中をこの走査で読めたのに見えなかったもの (無くなった・
            // フォルダではないと分かった)。また見えたら、初めて見た項目として扱う。親を読めなかった・省いた・数の上限で入らなかった回には
            // 捨てない (捨てると、親を一回おきに読めないだけで、読める回には毎回初めて見た項目に戻り、後ろの古い Run に順番が回らない。codex2 m10 B)。
            var seen = new HashSet<string>(walk.Seen, StringComparer.Ordinal);
            var listed = new HashSet<string>(walk.Listed.Select(static f => f.Folder), StringComparer.Ordinal);
            bool Gone(string name)
            {
                var cut = name.LastIndexOf('/');
                return !seen.Contains(name) && (cut < 0 || listed.Contains(name[..cut]));
            }

            foreach (var name in _probeWaits.Keys.Where(Gone).ToList())
            {
                _probeWaits.Remove(name);
            }

            _limitDeferred.RemoveWhere(Gone);
        }

        if (walk.Skip is not { } pass)
        {
            if (_folderRecords.Count > 0)
            {
                _folderRecords.Clear();
            }

            return;
        }

        // 消えた・名前の変わった・入らなかったフォルダの記録は捨てる。次に見えたら、覚え直す。
        // (記録の数と、この走査で調べた数を比べて近道はしない: 同じ走査で記録を捨てたフォルダがあると、数が合ってしまう。)
        List<string>? stale = null;
        foreach (var (folder, record) in _folderRecords)
        {
            if (record.SeenScan != pass.ScanId)
            {
                (stale ??= []).Add(folder);
            }
        }

        if (stale is not null)
        {
            foreach (var folder in stale)
            {
                _folderRecords.Remove(folder);
            }
        }

        if (walk.Skipped.Count > 0 && !_folderSkipLogged)
        {
            _folderSkipLogged = true;
            _log.Info($"中身の変わっていないフォルダ {walk.Skipped.Count:N0} 個の中は、読まずに済ませました (フォルダの更新日時で見分けます)。"
                + $"これらも、順番に読み直して確かめます ({FolderSkip.SweepPeriod.TotalMinutes:0.#} 分ほどで一巡するのが目安です。フォルダが多く、回線が遅いと、もっとかかります)。");
        }
    }

    /// <summary>取得元のフォルダそのものが無かった。同じ名前で作り直された木に、前の記録を引き継がない (codex2 k1 B2)。</summary>
    private void ResetFolderSkip()
    {
        _folderRecords.Clear();
        _folderDrops.Clear();
        _bigFolders.Clear();
        _extraDropScan = 0;
        PublishHeldFolders();
    }

    /// <summary>1 つの名前の要約 (FNV-1a をもう一度かき混ぜた 64 ビットの値。フォルダの中の名前を、これの集まりとして覚える)。</summary>
    internal static ulong NameHashOf(string name)
    {
        var hash = 14695981039346656037UL;
        foreach (var c in name)
        {
            hash = (hash ^ c) * 1099511628211UL;
        }

        // 上位の桁にも散らばるよう、もう一度かき混ぜる。
        hash ^= hash >> 32;
        return hash * 0x9E3779B97F4A7C15UL;
    }
}
