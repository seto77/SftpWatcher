using System.Runtime.CompilerServices;
using SftpWatcher.Core.Sftp;

namespace SftpWatcher.Core;

/// <summary>リモートディレクトリの状態 (画面表示用)。</summary>
public enum RemoteDirectoryState
{
    Unknown,
    Ok,

    /// <summary>ディレクトリがまだ無い (Run が始まる前に監視を開始した場合など)。現れるまで待つ。</summary>
    Missing,

    /// <summary>読む権限が無い。</summary>
    AccessDenied,

    /// <summary>サーバーが一覧取得を失敗として返した。</summary>
    Failed,
}

/// <summary>
/// リモートディレクトリを定期的に列挙し、対象ファイルの観測結果を <see cref="FileStateTracker"/> へ渡す。
/// 走査と並行して、安定待ちが少ないときは個別の属性取得で完成を確認する。
/// </summary>
internal sealed partial class RemoteMonitor
{
    private static readonly TimeSpan ConfirmTick = TimeSpan.FromMilliseconds(250);
    private const int ConfirmConcurrency = 8;

    private readonly WatchOptions _options;
    private readonly LocalFileStore? _store;
    private readonly FileStateTracker _tracker;
    private readonly FileNameFilter _filter;
    private readonly WatcherMetrics _metrics;
    private readonly IWatcherLog _log;
    private readonly TimeProvider _time;
    private readonly string _remoteDirectory;
    private long _scanId;
    private RemoteDirectoryState _lastReportedState;
    private int _attentionLogged;
    private int _changedLogged;
    private bool _firstScanLogged;

    // 一覧で種別の分からなかった名前を、1 回の走査で個別に確かめる (LSTAT) 件数の上限。
    // 根拠: 一覧そのものが 5 万件で READDIR 約 500 往復なので、その 2 倍程度に収める。同時に出すのはリンクの解決と同じ本数
    // (既定 16) なので、往復遅延 20 ms でも 1.3 秒ほどで済む。新着が 1 走査に 1,000 件を超えない限り、新着は次の走査で確かめられる。
    internal const int UnknownProbeLimit = 1024;

    // 上の枠のうち、急がないもの (取得済み・転送待ち、確かめても分からなかったもの) を順繰りに確かめ直す分。
    // 新着と確認待ちが枠を使い切っても最低 16 件は回し (種別が変わった・取得後に変わった、を見逃し続けない)、
    // 枠が空いていても 256 件 (取得済みのリンクの確かめ直しの予定枠と同じ) までにする — 何も増えていない間、サーバーに問い合わせ続けない。
    internal const int UnknownRotationMin = 16;
    internal const int UnknownRotationMax = 256;

    // 上限のために確かめ切れていないこと・種別が分からないままのものがあることを、解消するまで繰り返し知らせる間隔。
    private static readonly TimeSpan UnknownLogInterval = TimeSpan.FromMinutes(10);

    // 一度は個別に確かめた名前と、そのとき分かった種別 (いまも一覧で種別不明のものだけを残す)。
    // 確かめても追跡に入らなかった名前を新着と区別するのと、確かめなかった走査でも前に分かった種別で扱うのに使う。
    private readonly Dictionary<string, RemoteEntryKind> _probedUnknown = new(StringComparer.Ordinal);
    private string? _lastWaitingProbe;
    private string? _lastUnknownProbe;
    private bool _unknownLogged;
    private long _unknownLoggedAt;

    /// <summary>直近の走査で、種別または属性が分からず、追跡を始められなかった件数 (取得を保留しているもの)。</summary>
    public int UnknownEntries { get; private set; }

    /// <summary>直近の走査で、上限または時間の区切りのために個別に確かめられず、次の走査へ回した件数 (新着の候補と、完成の確認待ち)。</summary>
    internal int UnknownDeferred { get; private set; }

    /// <summary>
    /// 直近の走査で、中を読めていないサブフォルダの数。読む権限が無い・読むと続けて接続が切れるので間を空けている (変わっていないので
    /// 省いている間も、読めるまで数える)・数や階層の上限で入らない・フォルダか (リンクの先を) 確かめられない、のどれか。
    /// その中のファイルは、読めるようになるまで取得できない。ログの警告は初めの 1 回だけなので、画面に出し続けるために持つ
    /// (codex2 m1: 一部の Run のフォルダが読めなくても、小窓が緑の「監視中」のままだった。m2: 上の残りの場合も)。
    /// 確かめる順番を待っているだけのもの (<see cref="TreeWalk.Uncounted"/>) は数えない。
    /// </summary>
    public int UnreadableFolders { get; private set; }

    /// <summary><see cref="UnreadableFolders"/> のうち 1 つ (取得元からの相対パス。名前順で最後のもの = ふつうは新しい Run)。無ければ null。</summary>
    public string? UnreadableFolderExample { get; private set; }

    /// <summary>
    /// <see cref="UnreadableFolders"/> のうち、名前順で最後の <see cref="UnreadableReasonsShown"/> 個までの、名前と理由 (「100006: 読む権限がありません …」)。
    /// 画面の [詳細・ログ] に出す (理由のログの警告は 1 回だけで、取得の行に押されて欄から消えうる)。
    /// </summary>
    public IReadOnlyList<string> UnreadableFolderReasons { get; private set; } = [];

    /// <summary><see cref="UnreadableFolderReasons"/> に出す数。</summary>
    internal const int UnreadableReasonsShown = 5;

    private bool _skippedLinksLogged;
    private bool _unresolvedLinksLogged;
    private int _unresolvedStreak;

    public RemoteMonitor(WatchOptions options, FileStateTracker tracker, WatcherMetrics metrics, IWatcherLog log, TimeProvider time, LocalFileStore? store = null)
    {
        _options = options;
        _store = store;
        _tracker = tracker;
        _filter = FileNameFilter.For(options);
        _metrics = metrics;
        _log = log;
        _time = time;
        _remoteDirectory = options.RemoteDirectory.Length > 1 ? options.RemoteDirectory.TrimEnd('/') : options.RemoteDirectory;
        _reportedStability = options.StabilityInterval;
        _pipelineDepth = options.ListPipelineDepth;
        _fast = new FastDiscovery(options, tracker, log, time, _remoteDirectory, PathOf, ObserveDiscovered, Report, GetCurrentAttributesAsync, SetAdjustment);
    }

    // 一覧が遅いサーバーで、新しい画像を早く見つける仕組み (FastDiscovery.cs)。走査の番号は、その仕組みが見つけた画像を
    // 「いまの走査で見えた」と記録するのに使うので、増やすのと読むのを同じ鍵で守る。
    private readonly FastDiscovery _fast;
    private readonly object _scanIdGate = new();
    private volatile Task? _discovery;

    /// <summary>新しい画像を早く見つける仕組み (試験から閾値を差し替える)。</summary>
    internal FastDiscovery Fast => _fast;

    /// <summary>新しい画像を早く見つける仕組みの状態 (画面用)。</summary>
    public FastDiscoveryStatus FastDiscoveryStatus => _fast.Status;

    /// <summary>
    /// 早く見つける仕組みが見つけた画像を、一覧で見つけたのと同じ経路で追跡に足す。走査の途中なら、その走査で見えたことにする
    /// (走査の終わりに「見えなかった = 消えた」と取り違えないため)。
    /// </summary>
    private ObserveOutcome ObserveDiscovered(RemoteEntry entry, bool viaLink, string route)
    {
        ObserveOutcome outcome;
        lock (_scanIdGate)
        {
            outcome = _tracker.Observe(entry, _scanId, viaLink, route);
        }

        Report(entry.Name, outcome);
        return outcome;
    }

    /// <summary>
    /// 少しずつしか返さないサーバーで、先に出しておく READDIR が抱える項目数の目安
    /// (既定の深さ 16 × OpenSSH の 1 応答 100 件と同じ量。先に出しておく量を、通常のサーバー並みに近づける)。
    /// </summary>
    internal const int PipelineTargetEntries = 1600;

    /// <summary>
    /// 自動で上げる先行発行の深さの上限。深さを上げると、一覧の終わりで空振りになる READDIR (終端の応答) が最大でその数だけ
    /// 余分に出る。サーバーによっては、同時に受け付ける要求の数に限りがあるので、控えめにする。
    /// </summary>
    internal const int PipelineDepthLimit = 64;

    /// <summary>一覧を作るのが遅いサーバーで、取得済みリンクの確かめ直し (予定の枠と順繰りの枠) を割る数。</summary>
    internal const int SlowListingLinkRecheckDivisor = 4;

    /// <summary>
    /// 先行発行での一覧取得にまだ 1 度も成功していないのに、一覧の途中で接続がこの回数続けて切れたら、次は逐次 (深さ 1) で試す。
    /// </summary>
    internal const int ListingDropsBeforeSwitch = 2;

    private int _pipelineDepth;
    private bool _pipelineRaiseBanned;
    private int _listingDrops;
    private bool _pipelinedListingSucceeded;
    private bool _sequentialFallback;
    private bool _sequentialConfirmed;

    /// <summary>
    /// 次の一覧取得で使う深さ。ふつうは <see cref="PipelineDepth"/>。最初から設定値の深さで接続を切るサーバーへの備えとして、
    /// 逐次で試している間は 1。
    /// </summary>
    internal int ListingDepth => _sequentialFallback ? 1 : Math.Max(1, _pipelineDepth);

    /// <summary>一覧を最後まで読めた。</summary>
    private void ListingSucceeded(int depth)
    {
        _listingDrops = 0;
        if (depth > 1)
        {
            // 設定値の深さを指定した一覧取得が通った (先行発行が使えない接続では、実際には逐次で読んでいるが、
            // いずれにせよ、この指定で接続は切れない)。以後の切断は、深さのせいにしない。
            _pipelinedListingSucceeded = true;
        }
        else if (_sequentialFallback && !_sequentialConfirmed)
        {
            _sequentialConfirmed = true;
            _log.Warn("1 件ずつの要求 (逐次) では、一覧を最後まで取得できました。この監視の間は、逐次のまま続けます (一覧に時間がかかります)。");
        }
    }

    /// <summary>
    /// 一覧の途中で接続が切れた (応答の時間切れを含む)。新しい接続でも同じ深さを試し続けると、同時に複数の要求を受け付けられない
    /// サーバーでは、いつまでも最初の一覧を取得できない。そこで、先行発行で 1 度も成功していないうちに続けて切れたら、逐次で試す。
    /// 逐次でも続けて切れるなら、先行発行のせいではない (回線の不調など) とみて、設定値へ戻す。
    /// </summary>
    private void ListingDropped(int depth)
    {
        _listingDrops++;
        if (!_sequentialFallback)
        {
            if (depth > 1 && !_pipelinedListingSucceeded && _listingDrops >= ListingDropsBeforeSwitch)
            {
                _sequentialFallback = true;
                _listingDrops = 0;
                _log.Warn($"一覧取得の途中で、接続が {ListingDropsBeforeSwitch} 回続けて切れました (この監視では、要求を先に出しておく一覧取得に、まだ 1 度も成功していません)。"
                    + "同時に複数の要求を受け付けられないサーバーかもしれないので、次の接続では、一覧取得を 1 件ずつの要求 (逐次) で試します。");
                SetAdjustment("listing-sequential", "一覧取得を 1 件ずつの要求 (逐次) で行っています (要求を先に出しておく方法では、一覧の途中で接続が続けて切れたため)。一覧に時間がかかります");
            }
        }
        else if (!_sequentialConfirmed && _listingDrops >= ListingDropsBeforeSwitch)
        {
            _sequentialFallback = false;
            _listingDrops = 0;
            _log.Warn($"1 件ずつの要求 (逐次) でも、一覧取得の途中で接続が {ListingDropsBeforeSwitch} 回続けて切れました。要求を先に出しておくことが原因ではなさそうなので、設定値の方法へ戻します。");
            SetAdjustment("listing-sequential", null);
        }
    }
    private bool _slowListing;

    /// <summary>いま一覧取得に使っている先行発行の深さ (設定値、または自動で上げた値)。</summary>
    internal int PipelineDepth => _pipelineDepth;

    /// <summary>
    /// 判定に応じた、次の走査で使う先行発行の深さ。少しずつしか返さないサーバーのときだけ、設定値から上げる (設定値より下げることは無い)。
    /// 逐次に設定されている (1 以下)、先行発行が使えていない、上げた深さで一度失敗している、のいずれかなら設定値のまま。
    /// </summary>
    /// <remarks>
    /// 一度に上げるのは 1 段 (2 倍) まで。直前の走査がいまの深さで最後まで成功した後にだけ呼ばれるので、
    /// 「設定値 → 2 倍 → 4 倍」のように、成功を確かめながら上がる (上限 <see cref="PipelineDepthLimit"/>)。
    /// </remarks>
    /// <param name="profile">採用している判定。</param>
    /// <param name="configured">設定値 (<see cref="WatchOptions.ListPipelineDepth"/>)。</param>
    /// <param name="current">直前の走査で使った深さ。</param>
    /// <param name="banned">上げた深さで失敗したことがあり、この監視の間はもう上げない。</param>
    internal static int PipelineDepthFor(ServerProfile profile, int configured, int current, bool banned)
    {
        if (configured <= 1 || banned || !profile.SmallBatches || profile.Listing is not { Pipelined: true } listing)
        {
            return configured;
        }

        var wanted = (int)Math.Ceiling(PipelineTargetEntries / Math.Max(1.0, listing.AverageEntriesPerResponse));
        wanted = Math.Clamp(wanted, configured, Math.Max(configured, PipelineDepthLimit));
        return Math.Max(configured, Math.Min(wanted, Math.Max(configured, current) * 2));
    }

    /// <summary>
    /// 自動で上げた深さで一覧取得が失敗した。設定値へ戻し、この監視の間は二度と上げない (張り直した後も覚えておく)。
    /// 設定値での先行発行は、そのまま使い続ける。
    /// </summary>
    private void PipelineRaiseFailed()
    {
        if (_pipelineDepth <= _options.ListPipelineDepth)
        {
            return;
        }

        _log.Warn($"一覧取得で先に出しておく要求の数を {_pipelineDepth} に上げたところ、一覧取得が失敗しました。設定値の {_options.ListPipelineDepth} に戻し、この監視の間はもう上げません。");
        _pipelineDepth = _options.ListPipelineDepth;
        _pipelineRaiseBanned = true;
        SetAdjustment("pipeline", null);
    }

    /// <summary>採用している判定に合わせて、自動の調整を入れる・戻す。変えたときだけ、何を・なぜをログと状況に出す。</summary>
    private void ApplyProfileAdjustments()
    {
        var depth = PipelineDepthFor(_profile, _options.ListPipelineDepth, _pipelineDepth, _pipelineRaiseBanned);
        if (depth != _pipelineDepth)
        {
            if (depth > _options.ListPipelineDepth)
            {
                var average = _profile.Listing?.AverageEntriesPerResponse ?? 0;
                _log.Warn($"サーバーが 1 回の応答で少しずつしか返さない (平均 {average:0.#} 件) ので、一覧取得で先に出しておく要求の数を {_pipelineDepth} から {depth} に上げました "
                    + $"(上限 {PipelineDepthLimit}。成功を確かめながら 1 段ずつ上げます)。一覧の終わりで、空振りの要求が最大でこの数だけ余分に出ます。"
                    + "上げた深さで失敗したら、設定値へ戻します。");
                SetAdjustment("pipeline", $"一覧取得の先行発行を {depth} に上げています (サーバーが 1 応答に平均 {average:0.#} 件しか返さないため)");
            }
            else
            {
                _log.Info($"サーバーの判定が変わったので、一覧取得で先に出しておく要求の数を設定値の {depth} に戻しました。");
                SetAdjustment("pipeline", null);
            }

            _pipelineDepth = depth;
        }

        if (_profile.SlowListing != _slowListing)
        {
            _slowListing = _profile.SlowListing;
            _tracker.SetLinkRecheckDivisor(_slowListing ? SlowListingLinkRecheckDivisor : 1);
            if (_slowListing)
            {
                _log.Warn("一覧の取得に時間がかかっているので、負荷を控える調整をしました: 走査の後は走査時間の半分を必ず休み (30 秒の頭打ちを外す)、"
                    + $"取得済みリンクの確かめ直し (予定の枠と順繰りの枠) を 1/{SlowListingLinkRecheckDivisor} にします。"
                    + "新しい画像の完成の確認、転送の前後の照合、取得した後の内容の読み直しは減らしていません。");
                SetAdjustment("slow", $"走査の後の休みを長くし、取得済みリンクの確かめ直しを 1/{SlowListingLinkRecheckDivisor} に減らしています (一覧の取得に時間がかかっているため)");
            }
            else
            {
                _log.Info("サーバーの判定が変わったので、走査の後の休みと、取得済みリンクの確かめ直しの量を元へ戻しました。");
                SetAdjustment("slow", null);
            }
        }
    }

    private readonly Dictionary<string, string> _adjustments = new(StringComparer.Ordinal);
    private volatile string[] _adjustmentNotes = [];
    private TimeSpan _reportedStability;
    private bool _contentDropsLogged;

    public RemoteDirectoryState DirectoryState { get; private set; }

    /// <summary>直近の走査で、対象の名前に合うのにシンボリックリンクだったために取得しなかった件数。</summary>
    public int SkippedSymlinks { get; private set; }

    /// <summary>直近の走査で、対象の名前に合ったシンボリックリンクの件数 (取得の対象にしたもの)。</summary>
    public int Symlinks { get; private set; }

    /// <summary>
    /// 直近の走査で、リンクの先を読めなかった・通常のファイルではなかったために取得できなかったリンクの件数
    /// (リンク切れ、フォルダを指すリンク、たどれないリンクなど)。
    /// </summary>
    public int UnresolvedSymlinks { get; private set; }

    /// <summary>
    /// 1 項目の今の属性を取る。リンクとして追跡しているものは、リンクをたどった先の属性を返す。
    /// </summary>
    /// <remarks>
    /// 通常のファイルには、リンクをたどらない問い合わせ (これまでと同じ経路) を使う。
    /// リンクも対象にする設定が既定で有効でも、通常のファイルだけのフォルダでは動作が変わらないようにするため。
    /// </remarks>
    public async Task<RemoteEntry?> GetCurrentAttributesAsync(ISftpSession session, string name, CancellationToken cancellationToken)
    {
        // 答えの名前は、問い合わせた名前 (サブフォルダの中なら相対パス) にそろえる (サーバーの答えはファイル名だけ)。
        return await GetCoreAsync().ConfigureAwait(false) is { } entry ? entry with { Name = name } : null;

        async Task<RemoteEntry?> GetCoreAsync()
        {
            if (_options.FollowSymlinks && _tracker.IsLink(name))
            {
                return await session.GetTargetAttributesAsync(PathOf(name), cancellationToken).ConfigureAwait(false);
            }

            var self = await session.GetAttributesAsync(PathOf(name), cancellationToken).ConfigureAwait(false);
            if (self is { Kind: RemoteEntryKind.Symlink } && _options.FollowSymlinks)
            {
                // 通常のファイルとして見えていたものが、いまはリンクになっている。先の属性で答える。
                return await session.GetTargetAttributesAsync(PathOf(name), cancellationToken).ConfigureAwait(false);
            }

            return self;
        }
    }

    /// <summary>この接続で、走査が 1 回でも最後まで成功したか (再接続の待ち時間を元へ戻す判断に使う)。</summary>
    public bool HadSuccessfulScan { get; private set; }

    /// <summary>名前 (取得元からの相対パス、サブフォルダの中なら <c>123456/data_000001.img</c>) の、サーバーでのパス。</summary>
    public string PathOf(string name) => _remoteDirectory == "/" ? "/" + name : _remoteDirectory + "/" + name;

    // ---- サブフォルダ (2026-12-03): 取得元の下を、サブフォルダも含めて監視し、フォルダ構造ごと保存先へ写す ----

    /// <summary>1 回の走査で、サブフォルダを歩いた結果。</summary>
    private sealed class TreeWalk
    {
        /// <summary>中を読んだサブフォルダの数。</summary>
        public int Folders;

        /// <summary>中を最後まで読めたサブフォルダ (取得元からの相対パスと、サーバー側の更新日時。親が先)。保存先に同じフォルダを作るのに使う。</summary>
        public List<(string Folder, DateTime Modified)> Listed { get; } = [];

        /// <summary>
        /// 一覧で見えたサブフォルダ (の候補) の名前 (取得元からの相対パス)。中を読めなかったものも含む。
        /// 大文字小文字だけが違う組を見分けるのに使う (片方が一時的に読めないあいだに、もう片方だけを保存先に作らないため。codex2 p1 B1)。
        /// </summary>
        public List<string> Seen { get; } = [];

        /// <summary>中を読めなかったサブフォルダ (取得元からの相対パス)。その下の名前は、消えたとはみなさない。</summary>
        public List<string> Unreadable { get; } = [];

        /// <summary>
        /// 中身が変わっていないので、中を読まずに済ませたサブフォルダ (RemoteMonitor.FolderSkip.cs)。その下の名前は、前と同じに「見えた」扱いにする。
        /// 数の上限 (<see cref="RemoteFolders.MaxFolders"/>) には、読んだフォルダと同じに数える。
        /// </summary>
        public List<(string Folder, DateTime Modified)> Skipped { get; } = [];

        /// <summary>変わっていないフォルダを省く判断の材料 (省く仕組みを使わない走査では null)。</summary>
        public FolderPass? Skip { get; init; }

        /// <summary>
        /// いま中を読んでいるサブフォルダ (読んでいないときは null)。一覧の途中で接続が切れたとき、どのフォルダで切れたかを覚えるのに使う
        /// (<see cref="NoteFolderDrop"/>)。
        /// </summary>
        public string? Current;

        /// <summary><see cref="Current"/> を、順繰りの読み直しとして読んでいる。</summary>
        public bool CurrentRotation;

        /// <summary>この走査の番号。</summary>
        public long ScanId { get; init; }

        /// <summary>サブフォルダの中を同時に読む材料 (使わない走査では null。読み終えたら null に戻す。RemoteMonitor.ReadAhead.cs)。</summary>
        public ReadAhead? Ahead;

        /// <summary>ほかの一覧と同時に読んだサブフォルダの数。</summary>
        public int Together;

        /// <summary>
        /// いま流している項目を、サーバーで読み始めた時刻 (単調時計。同時に読んで先に受けた一覧のときだけ。それ以外は null で、
        /// 処理する時刻が見た時刻)。状態管理へ渡す (<see cref="FileStateTracker.Observe"/> の seenAt)。
        /// </summary>
        public long? SeenAt;

        /// <summary>
        /// いま流している、先に受けた一覧を読み始めたときの、追跡の変更の通し番号 (<see cref="TrackedFile.ChangeSeqNow"/>。<see cref="SeenAt"/> と同じときだけ)。
        /// 状態管理へ渡す (<see cref="FileStateTracker.Observe"/> の seenSeq。それより後に変わった追跡には、一覧の大きさ・日時を当てはめない)。
        /// </summary>
        public long? SeenSeq;

        /// <summary>
        /// 読む順の列 (pending・late) にある項目のうち、種別やリンクの先をまだ確かめていないもの (<see cref="IsUnsure"/>) の数。
        /// 数の上限の枠には数えない (たいていはファイルか、入らないリンク。数えると、そのぶん Run のフォルダを外す。codex2 f3 A)。
        /// </summary>
        public int QueuedUnsure;

        /// <summary>列に入れる (<see cref="QueuedUnsure"/> を数える)。</summary>
        public void Queue(Queue<FolderItem> queue, in FolderItem item)
        {
            queue.Enqueue(item);
            if (IsUnsure(item))
            {
                QueuedUnsure++;
            }
        }

        /// <summary>列から取り出した (<see cref="QueuedUnsure"/> を数え直す)。</summary>
        public void Took(in FolderItem item)
        {
            if (IsUnsure(item))
            {
                QueuedUnsure--;
            }
        }

        /// <summary>数の上限 (<see cref="RemoteFolders.MaxFolders"/>) のために入らなかったサブフォルダ。その下の名前も、消えたとはみなさない。</summary>
        public List<string> NotEntered { get; } = [];

        /// <summary>種別の分からない項目のうち、フォルダかどうかを確かめられなかったもの。その下の名前も、消えたとはみなさない。</summary>
        public List<string> Unsure { get; } = [];

        /// <summary>
        /// <see cref="Unsure"/> のうち、確かめられなかったのではないもの: 1 回の走査で確かめる数の上限のための順番待ち (次の走査で確かめる)、
        /// 前にフォルダと分からなかった項目の確かめ直しの待ち (m7)、リンクの先の下で、サーバーが LSTAT でも種別を答えない項目 (ファイルのことが多い)。
        /// 画面の「読めないフォルダ」(<see cref="UnreadableFolders"/>) に数えない (codex2 m2)。前に確かめられなかったもの・前にフォルダと確かめたものは、
        /// ここに入れない (確かめ直せるまで数え続ける。m3)。取得の履歴か追跡中の名前に、その下のファイルがあるもの (前にフォルダだった) も入れない (m4・m7)。
        /// </summary>
        public List<string> Uncounted { get; } = [];

        /// <summary>取得の履歴と追跡中の名前の入っていたフォルダ (要るときに 1 回の走査で 1 度だけ作る。<see cref="HadFilesUnder"/>)。</summary>
        public HashSet<string>? HistoryFolders;

        /// <summary>
        /// 前に確かめてフォルダと分からなかった項目 (ファイルと分かった・リンクの先の下で種別の答えが無かった・確かめられなかった) のうち、
        /// 確かめ直す時期の来たものと、前の走査から順番を待っている、まだ確かめていない項目 (<see cref="_probeWaits"/>)。読むと決めたフォルダを
        /// 読んだ後で、時期の古いものから確かめる (<see cref="TakeProbes"/>。codex2 m7・m8・m9 B)。
        /// </summary>
        public List<FolderItem> Reprobes { get; } = [];

        /// <summary>
        /// まだ確かめていない項目のうち、確かめた数が <see cref="MaxFolderProbes"/> から <see cref="ReprobeShare"/> を引いた数に達した後に来たもの。
        /// 読むと決めたフォルダを読んだ後で、確かめ直しと分け合って、残りの数で確かめる (<see cref="TakeProbes"/>。codex2 m8 B)。
        /// </summary>
        public List<FolderItem> LateProbes { get; } = [];

        /// <summary>種別の分からない項目を、フォルダかどうか確かめた数 (1 回の走査の上限 <see cref="MaxFolderProbes"/>)。</summary>
        public int Probes;

        /// <summary>
        /// 中へ入るフォルダの数の上限 (<see cref="FolderLimit"/>) に達した。この後は中へ入らず、種別の分からない項目を確かめるだけ
        /// (確かめる数の上限まで)。フォルダと分かったものは覚え、次の走査では名前の順に入る (codex2 m9 B)。
        /// </summary>
        public bool Full;

        /// <summary>
        /// 入ると決まっていないリンク (先がフォルダか分からない・先の場所をまだ確かめていない・前に「入らない」と決めた)。
        /// 読むと決めたフォルダを読んだ後で、最後に確かめたのが古いものから確かめる (<see cref="TakeLinkChecks"/>)。
        /// </summary>
        public List<FolderItem> LinkChecks { get; } = [];

        /// <summary>入ると決まっていないリンクを、確かめた数 (1 回の走査の上限 <see cref="MaxFolderProbes"/>。種別の分からない項目とは別に数える)。</summary>
        public int LinkProbes;

        /// <summary>取得元のフォルダの正規のパス (この走査でサーバーに問い合わせた答え。リンクの先が取得元の外かを確かめるのに使う)。</summary>
        public string? RootReal;

        /// <summary>取得元のフォルダの正規のパスを、この走査で問い合わせたか (答えが無くても、同じ走査では問い合わせ直さない)。</summary>
        public bool RootRealAsked;

        /// <summary>階層の上限 (<see cref="RemoteFolders.MaxDepth"/>) のために入らなかったサブフォルダ (見つけた順)。</summary>
        public List<string> TooDeep { get; } = [];

        /// <summary>項目のいちばん多かった一覧の計測 (サーバーの速さの判定に使う)。</summary>
        public ListingMeasurement? Largest;
        public int LargestCount = -1;

        public void Note(ListingMeasurement? measurement, int count)
        {
            if (count > LargestCount)
            {
                LargestCount = count;
                Largest = measurement;
            }
        }
    }

    // 中を読めなかったサブフォルダと、その理由 (知らせた後、読めるようになったら知らせる。理由は [詳細・ログ] にも出す)。
    private readonly Dictionary<string, string> _unreadableFolders = new(StringComparer.Ordinal);

    // 読む権限が無くて読めなかったときの理由 (ログと [詳細・ログ] の文)。
    private const string AccessDeniedReason = "読む権限がありません";

    // 上限のために入らなかったことを、ログで知らせたか (数の上限と階層の上限。別々に 1 回ずつ)。
    private bool _folderLimitLogged;
    private bool _depthLimitLogged;

    // 一覧で種別の分からなかった、対象の名前に合わない項目のうち、フォルダとして読めなかったもの (次にフォルダか試す時刻)。
    // 種別を省くサーバーでも、サブフォルダの中へ入るため。ファイルを毎回フォルダとして開こうとしないよう、間隔を空ける。
    // 時刻を過ぎたものの確かめ直しは、まだ確かめていない項目の後に回す (TakeProbes。codex2 m7 B)。
    private readonly Dictionary<string, long> _notFolders = new(StringComparer.Ordinal);
    internal static readonly TimeSpan NotFolderRetry = TimeSpan.FromMinutes(10);

    // リンクの先の下で、LSTAT でも種別の分からなかった項目 (前にフォルダと分かったものを除く。ファイルのことが多い) と、その LSTAT の時刻。
    // 中へは入らない。候補からは外さず (その下の取得待ちを、消えたとはみなさない。codex2 m7 A)、確かめ直しは UnknownKindRetry の後、
    // まだ確かめていない項目の後に回す (TakeProbes。毎回一覧の順に確かめると、後ろの Run に順番が回らない。codex2 m6・m7 B)。
    private readonly Dictionary<string, long> _unknownKinds = new(StringComparer.Ordinal);
    internal static readonly TimeSpan UnknownKindRetry = TimeSpan.FromMinutes(1);

    // フォルダかを確かめられなかった (LSTAT が権限などで失敗した) 項目と、確かめ直す時刻。確かめ直すまでの間も、
    // その下の取得待ちは消えたとはみなさない (codex2 s3 A2)。ファイルと分かったもの (_notFolders) とは分けて覚える。
    // 時刻を過ぎたものの確かめ直しも、まだ確かめていない項目の後に、確かめ直す時刻の古いものから回す (失敗した試みも、ここで順番に効く。
    // 前の時期のまま並べると、毎回確かめられない項目が先に来て、後ろの項目に順番が回らない。TakeProbes。codex2 m8 B)。
    private readonly Dictionary<string, long> _unsureFolders = new(StringComparer.Ordinal);
    private static readonly TimeSpan UnsureRetry = TimeSpan.FromMinutes(1);
    private bool _unsureFolderLogged;

    // まだ確かめていない項目のうち、確かめる数の上限のために順番を待ったものと、初めて待った時刻。次の走査からは、確かめ直しと同じに、
    // 時刻の古いものから回す (TakeProbes)。一覧の順のままにすると、一覧で前に来る新しい項目が毎回上限の近くまで現れるとき、後ろの (古い)
    // Run に、いつまでも順番が回らない (待っている間は数えないので、緑のまま取得しない。codex2 m9 B)。確かめたら (答えにかかわらず) 消す。
    // 親の中を読めて、見えなくなったら消す (EndFolderSkip。親を読めなかった回には消さない。codex2 m10 B)。
    private readonly Dictionary<string, long> _probeWaits = new(StringComparer.Ordinal);

    // 中へ入るフォルダの数の上限 (FolderLimit) に当たった走査で、後に回していたために入れなかった項目 (続けて接続が切れたので、ほかのフォルダの
    // 後で読むフォルダ・後に回して確かめ、LSTAT でも種別の答えが無かった、開いて確かめる項目)。次の走査では、後に回さずに、ほかのフォルダと
    // 同じ読む順で読む・確かめる。後に回したままだと、上限に当たる走査では、読む順で前の Run でも、毎回後ろのフォルダが先に上限を使い切り、
    // いつまでも読まれない (codex2 m10 B)。読む順番が来たら消す。
    private readonly HashSet<string> _limitDeferred = new(StringComparer.Ordinal);

    // 一覧で種別の分からなかった項目のうち、フォルダと分かったもの (LSTAT の答え、またはフォルダとして読めた)。
    // 次からはフォルダとして中へ入り、読めないときは「読めないフォルダ」として扱う (中の取得待ちを、消えたとはみなさない)。
    // 名前が対象の決まりに合う項目 (たとえば「*」のときの Run のフォルダ) も、LSTAT でフォルダと分かれば、ここに入る (codex2 s1 A2・A3)。
    private readonly HashSet<string> _knownFolders = new(StringComparer.Ordinal);

    /// <summary>1 回の走査で、種別の分からない項目をフォルダか確かめる (LSTAT) 数の上限。残りは次の走査で確かめる。</summary>
    internal const int MaxFolderProbes = 256;

    /// <summary>
    /// 確かめる数 (<see cref="MaxFolderProbes"/>) のうち、確かめ直す時期の来た項目と、前の走査から順番を待っている項目があれば、それに残す数
    /// (16 分の 1)。新しい項目が毎回上限より多く現れても、それらに順番が回る (リンクの先の下で一度だけ種別を答えなかった Run や、一覧で後ろの
    /// 古い Run を、取得しないままにしない。codex2 m8・m9 B)。無ければ、この走査で初めて見た項目に使う。
    /// </summary>
    internal const int ReprobeShare = MaxFolderProbes / 16;

    /// <summary>1 回の走査で中を見るサブフォルダの数の上限 (<see cref="RemoteFolders.MaxFolders"/>。試験で小さくする)。</summary>
    internal int FolderLimit { get; set; } = RemoteFolders.MaxFolders;

    /// <summary>
    /// この項目の中へ入るか。null: 入らない。入るなら、これから中へ入るサブフォルダ (の候補)。
    /// <see cref="FolderItem.Probe"/> が true のものは、種別が分からないので、フォルダか確かめてから入る。
    /// リンクは、ふつうはたどらない (フォルダを指すリンクの中へは入らない。輪になったリンクで走査が終わらなくならないように)。
    /// <see cref="WatchOptions.FollowFolderSymlinks"/> のときだけ、リンクも候補にし、先が取得元の外のフォルダと確かめられたものの中へ入る
    /// (<see cref="LinkLeadsOutsideAsync"/>)。
    /// </summary>
    /// <param name="underLink">親が、リンクの先のフォルダ (またはその下) か。その中のリンクには入らない。</param>
    private FolderItem? FolderCandidate(in RemoteEntry entry, string relative, bool underLink, TreeWalk walk)
    {
        if (!RemoteFolders.IsFolderName(entry.Name))
        {
            return null;
        }

        if (string.Equals(entry.Name, LocalFileStore.StateDirectoryName, StringComparison.OrdinalIgnoreCase))
        {
            // このアプリの作業用フォルダと同じ名前 (別の PC の保存先をサーバーへ写したもの、など)。中は取得しない (保存先に、その名前のフォルダは作れない)。
            if (_stateNamedFolders.Add(relative))
            {
                _log.Warn($"取得元の中に、このアプリの作業用フォルダと同じ名前のフォルダ {PathOf(relative)} があります。その中は取得しません。");
            }

            return null;
        }

        if (entry.Kind == RemoteEntryKind.Directory)
        {
            if (_linkChecks.Count > 0 && _linkChecks.Remove(relative))
            {
                // リンクだった名前が、ふつうのフォルダになった。前のリンクについての判断は、引き継がない。後でまたリンクに置き換わったとき、
                // 古い「取得元と重なる」の判断のまま待つと、その間、いまあるフォルダの中の取得待ちを「消えた」とみなしてしまう (codex2 k3 A5)。
                ForgetLinkedFolder(relative);
                _lstatLinks.Remove(relative);
            }

            // リンクの先の下のフォルダは、変わっていないフォルダを省く対象にしない (Plain = false。RemoteMonitor.FolderSkip.cs)。
            return new FolderItem(relative, Probe: false, entry.LastWriteTimeUtc, entry.Size, Plain: !underLink, UnderLink: underLink);
        }

        if (_options.FollowFolderSymlinks && entry.Kind is RemoteEntryKind.Symlink or RemoteEntryKind.Unknown
            && LinkCandidate(entry, relative, underLink) is { } linked)
        {
            return new FolderItem(relative, Probe: !linked, entry.LastWriteTimeUtc, entry.Size, Plain: false, Link: true);
        }

        if (entry.Kind != RemoteEntryKind.Unknown)
        {
            return null;
        }

        if (_knownFolders.Contains(relative))
        {
            // リンクの先の下では、前にフォルダと確かめた名前でも、入る前に確かめ直す (Probe)。フォルダがリンクに置き換わっていたら、
            // 開くと、リンクの先の中のリンクへ入ってしまう (codex2 k2 A4)。
            return new FolderItem(relative, Probe: underLink, entry.LastWriteTimeUtc, entry.Size, Plain: false, UnderLink: underLink);
        }

        // 名前が対象の決まりに合うものは、ファイルとして LSTAT で確かめる (走査の後の ProbeUnknownAsync)。フォルダと分かれば、次の走査から中へ入る。
        // LSTAT でも種別が分からなかったものは、フォルダとして開いてみる (「*」のとき、種別を返さないサーバーで、Run のフォルダへ入れなくならないように)。
        var lstatUnknown = _probedUnknown.TryGetValue(relative, out var probedKind) && probedKind == RemoteEntryKind.Unknown;
        if ((_filter.IsMatch(entry.Name) && !lstatUnknown) || (_notFolders.TryGetValue(relative, out var retryAt) && _time.GetTimestamp() < retryAt))
        {
            return null;
        }

        if (!underLink && _lstatLinks.Count > 0 && _options.FollowFolderSymlinks && _lstatLinks.TryGetValue(relative, out var linkTime))
        {
            if (linkTime == entry.LastWriteTimeUtc)
            {
                // 前の走査で、LSTAT でリンクと分かった名前。LSTAT し直さずに、リンクとして確かめる順番に入れる (先がフォルダかは、そこで確かめる。
                // リンクでなくなっていたら、そこで分かる: ふつうのフォルダなら記録を捨ててフォルダとして読み、ファイルなら、しばらく候補にしない)。
                return new FolderItem(relative, Probe: true, entry.LastWriteTimeUtc, entry.Size, Plain: false, Link: true);
            }

            // 一覧に載っている更新日時が変わった。別のもの (ふつうのフォルダなど) に置き換わったかもしれないので、LSTAT で確かめ直す。
            _lstatLinks.Remove(relative);
        }

        if (_unsureFolders.TryGetValue(relative, out var unsureUntil) && _time.GetTimestamp() < unsureUntil)
        {
            // 少し前に、フォルダか確かめられなかった。確かめ直すまで入らないが、その下の取得待ちは消えたとはみなさない。
            walk.Unsure.Add(relative);
            return null;
        }

        return new FolderItem(relative, Probe: true, entry.LastWriteTimeUtc, entry.Size, Plain: false, UnderLink: underLink);
    }

    // ---- フォルダを指すリンクの中へ入る (2026-12-03 作者の決定: オプションとして付け、既定はオフ。WatchOptions.FollowFolderSymlinks) ----
    //
    // 入るのは、走査のたびに、次の 2 つをサーバーに確かめられたリンクだけ: (1) 先がフォルダ (STAT)、(2) 先の正規のパスが、取得元の
    // 正規のパスの外 (REALPATH。取得元の中でも、取得元そのものでも、その上の階層でもない)。確かめられないときは入らない。
    // リンクの先のフォルダの中で見つけたリンクには入らない (輪になったリンクで、走査が終わらなくならないように。階層と数の上限もそのまま効く)。
    // リンクと、その先の下のフォルダは、変わっていないフォルダを省く対象にしない (毎回読む)。
    //
    // 先がフォルダと分かる経路は 2 つ。名前が対象の決まりに合うリンクは、ファイルのリンクとして先を調べたときに分かる (ResolveLinksAsync →
    // NoteFolderLink)。次の走査から候補になる。それ以外のリンクは、サブフォルダを歩く中で調べる (1 回の走査の上限 MaxFolderProbes)。

    // 先がフォルダと分かったリンク (取得元からの相対パス)。_folderLinksGate で守る。
    private readonly HashSet<string> _linkedFolders = new(StringComparer.Ordinal);

    // リンクごとの、確かめた記録。走査の中だけで触る。
    private readonly Dictionary<string, LinkCheck> _linkChecks = new(StringComparer.Ordinal);

    // 一覧に種別の無いサーバーで、LSTAT でリンクと分かった名前 (FollowFolderSymlinks のとき)。次の走査からは、LSTAT し直さずに、
    // リンクとして確かめる順番に入れる (先を確かめられないリンクが、確かめる数の上限を毎回使い切り、後ろのフォルダに順番が回らなく
    // ならないように。codex2 k3 A3)。値は、そのとき親の一覧に載っていた更新日時 (変わっていたら、別のものに置き換わったとみて、LSTAT し直す)。
    // 走査の中だけで触る。
    private readonly Dictionary<string, DateTime> _lstatLinks = new(StringComparer.Ordinal);
    private bool _nestedLinkLogged;

    /// <summary>リンク 1 個の、確かめた記録。</summary>
    private sealed class LinkCheck
    {
        // 直近の判断と、そのときの先 (同じ知らせを繰り返さないため。まだ判断していなければ null)。
        public LinkVerdict? Verdict;
        public string? Target;

        // 最後に確かめた時刻 (単調時計。0 なら、まだ)。確かめる数の上限は、最後に確かめたのが古いものから使う。
        public long TriedAt;

        // 「入らない」と決めた・確かめられなかったリンクを、次に確かめる時刻 (それまでは、問い合わせない)。
        public long RetryAt;

        // 続けて確かめられなかった回数 (確かめ直すまでの時間を、延ばしていく)。
        public int Failures;
    }

    private enum LinkVerdict
    {
        Entered,
        Overlapping,
        Unverified,
    }

    private bool IsLinkedFolder(string name)
    {
        lock (_folderLinksGate)
        {
            return _linkedFolders.Count > 0 && _linkedFolders.Contains(name);
        }
    }

    /// <summary>リンクの先がフォルダと確かめた。ファイルのリンクとしては、しばらく確かめ直さない (<see cref="IsFolderLink"/>)。</summary>
    private void NoteLinkedFolder(string name)
    {
        lock (_folderLinksGate)
        {
            _linkedFolders.Add(name);
            _folderLinks[name] = _time.GetTimestamp() + (long)(FolderLinkRetry.TotalSeconds * _time.TimestampFrequency);
        }
    }

    /// <summary>リンクの先は、もうフォルダではない (無い・ファイルになった)。次の走査からは、ふつうのリンクとして扱う。</summary>
    private void ForgetLinkedFolder(string name)
    {
        lock (_folderLinksGate)
        {
            _linkedFolders.Remove(name);
            _folderLinks.Remove(name);
        }

        // 判断は捨てる (また フォルダを指すようになったら、知らせ直す)。最後に確かめた時刻は残す (確かめる順番に使う)。
        if (_linkChecks.TryGetValue(name, out var check))
        {
            check.Verdict = null;
            check.Target = null;
            check.RetryAt = 0;
            check.Failures = 0;
        }
    }

    /// <summary>このリンクを、いま確かめた (確かめる順番に使う)。</summary>
    private LinkCheck NoteLinkTried(string folder)
    {
        if (!_linkChecks.TryGetValue(folder, out var check))
        {
            check = new LinkCheck();
            _linkChecks.Add(folder, check);
        }

        check.TriedAt = _time.GetTimestamp();
        return check;
    }

    /// <summary>このリンクは、前の走査で「中へ入る」と確かめたか (そのリンクは、読むと決めたフォルダと同じ順で、毎回確かめて読む)。</summary>
    private bool IsEnteredLink(string folder) =>
        _linkChecks.Count > 0 && _linkChecks.TryGetValue(folder, out var check) && check.Verdict == LinkVerdict.Entered;

    /// <summary>
    /// 入ると決まっていないリンク (<see cref="TreeWalk.LinkChecks"/>) のうち、この走査で確かめるものを、読む順の列に入れる。
    /// 少し前に「入らない」と決めた・確かめられなかったリンクは、次に確かめる時刻まで問い合わせない。残りを、最後に確かめたのが
    /// 古いものから (まだ確かめていないものが先。同じなら、リンクの日時の新しいものから)、1 回の走査の上限 (<see cref="MaxFolderProbes"/>) まで。
    /// </summary>
    /// <remarks>
    /// 一覧に出た順に上限を使うと、毎回確かめられないリンクが前に並んでいるとき、後ろのリンクに順番が回らない (codex2 k2 A6)。
    /// 確かめられなかったリンクと、順番の回らなかったリンクの下の取得待ちは、消えたとはみなさない (<see cref="TreeWalk.Unsure"/>)。
    /// </remarks>
    private void TakeLinkChecks(TreeWalk walk, Queue<FolderItem> pending)
    {
        var now = _time.GetTimestamp();
        var due = new List<(FolderItem Item, long TriedAt)>(walk.LinkChecks.Count);
        foreach (var item in walk.LinkChecks)
        {
            _linkChecks.TryGetValue(item.Folder, out var check);
            if (check is not null && now < check.RetryAt)
            {
                if (check.Verdict != LinkVerdict.Overlapping)
                {
                    walk.Unsure.Add(item.Folder);
                }

                continue;
            }

            var hold = DropHoldOf(item.Folder);
            if (hold == DropHold.Held || (hold == DropHold.Late && ExtraReadsHeld))
            {
                // 先を確かめている途中で、続けて接続が切れたリンク。間を空ける (毎回確かめると、走査がいつまでも最後まで終わらない。
                // codex2 k3 A2)。その下の取得待ちは、消えたとはみなさない。
                walk.Unsure.Add(item.Folder);
                continue;
            }

            // 続けて切れたリンクを確かめ直すのは、ほかのリンクの後。
            due.Add((item, hold == DropHold.Late ? long.MaxValue : check?.TriedAt ?? 0));
        }

        walk.LinkChecks.Clear();
        due.Sort(static (a, b) =>
        {
            var byTried = a.TriedAt.CompareTo(b.TriedAt);
            if (byTried != 0)
            {
                return byTried;
            }

            var byTime = b.Item.Modified.CompareTo(a.Item.Modified);
            return byTime != 0 ? byTime : string.CompareOrdinal(a.Item.Folder, b.Item.Folder);
        });
        foreach (var (item, _) in due)
        {
            if (walk.LinkProbes < MaxFolderProbes)
            {
                walk.LinkProbes++;
                walk.Queue(pending, item);
            }
            else
            {
                // 順番待ち (残りは次の走査で)。読めないフォルダには数えない。ただし、前に確かめられなかったリンクは、確かめ直せるまで数え続ける
                // (順番が回らない間に、警告が消えないように。codex2 m3 B)。
                walk.Unsure.Add(item.Folder);
                if (!_linkChecks.TryGetValue(item.Folder, out var check) || check.Verdict != LinkVerdict.Unverified)
                {
                    walk.Uncounted.Add(item.Folder);
                }
            }
        }
    }

    /// <summary>
    /// リンク (または、種別の分からない項目) を、フォルダを指すリンクの候補にするか (<see cref="WatchOptions.FollowFolderSymlinks"/> のとき)。
    /// null: しない。true: 先がフォルダと分かっているリンク。false: リンクだが、先がフォルダかは、これから確かめる。
    /// </summary>
    private bool? LinkCandidate(in RemoteEntry entry, string relative, bool underLink)
    {
        if (IsLinkedFolder(relative))
        {
            if (!underLink)
            {
                return true;
            }

            // リンクの先のフォルダの中で見つけたリンク。入らない。
            if (!_nestedLinkLogged)
            {
                _nestedLinkLogged = true;
                _log.Info($"シンボリックリンクの先のフォルダの中にも、フォルダを指すシンボリックリンクがあります (例: {PathOf(relative)})。その中へは入りません (取得しません)。");
            }

            return null;
        }

        if (underLink)
        {
            return null;
        }

        if (entry.Kind != RemoteEntryKind.Symlink
            && !(_probedUnknown.TryGetValue(relative, out var probed) && probed == RemoteEntryKind.Symlink))
        {
            // 種別の分からない項目は、これまでどおりに扱う (リンクと分かったものだけを、ここで候補にする)。
            return null;
        }

        if (_options.FollowSymlinks && _filter.IsMatch(entry.Name) && _tracker.FirstScanCompleted && _tracker.ResolvesLinkTarget(relative))
        {
            // 名前が対象の決まりに合うリンク。ファイルのリンクとして先を調べる (走査の中の ResolveLinksAsync)。
            // 先がフォルダと分かれば、次の走査から候補になる。ここでは調べない (リンクが何千個もあるとき、同じ問い合わせを二重にしない)。
            // 最初の走査だけは、ここでも調べる: 次の走査から入ると、リンクの中に監視の前からあったファイルを、監視中の新着として
            // 数えてしまう (新着を保存した時刻、内容の読み直しの対象)。
            // 転送に失敗して待っている・要確認になっているリンクも、ここで調べる: ファイルの側は、その状態のリンクの先を調べ直さないので、
            // フォルダを指すように付け替えられても、気付けない (codex2 k3 A6)。
            return null;
        }

        // 少し前に、先がフォルダではないと確かめたリンクは、しばらく確かめ直さない。
        return _notFolders.TryGetValue(relative, out var retryAt) && _time.GetTimestamp() < retryAt ? null : false;
    }

    /// <summary>
    /// リンクの中へ、入ってよいかを確かめる。入るのは、リンクの先がフォルダで、その正規のパスが取得元の外と、サーバーに確かめられたときだけ。
    /// 走査のたびに確かめ直す (リンクは付け替えられることがある)。入らないと決めたものは false。
    /// 確かめられなかったものは <see cref="TreeWalk.Unsure"/> に入れる (その下の取得待ちは、消えたとはみなさない)。
    /// </summary>
    private async Task<bool> LinkLeadsOutsideAsync(ISftpSession session, FolderItem item, TreeWalk walk, CancellationToken cancellationToken)
    {
        var folder = item.Folder;
        NoteLinkTried(folder);
        string? root;
        string? real;
        try
        {
            var target = await session.GetTargetAttributesAsync(PathOf(folder), cancellationToken).ConfigureAwait(false);
            if (target is { Kind: RemoteEntryKind.Unknown })
            {
                // サーバーが、先の種別を答えなかった。フォルダでなくなった、とは決めない (リンクの記録を残し、その下の取得待ちも残す。codex2 k2 A4)。
                walk.Unsure.Add(folder);
                NoteLinkVerdict(folder, LinkVerdict.Unverified, null, "リンクの先の種別を、サーバーが答えませんでした");
                return false;
            }

            if (target is not { Kind: RemoteEntryKind.Directory })
            {
                // 先が無い (リンク切れ)、またはフォルダではない。しばらくは確かめ直さない。先が無いリンクは、短い間隔で確かめ直す
                // (リンクを付け替えた直後で、先のフォルダがまだ作られていないだけ、ということがある)。
                var entered = IsEnteredLink(folder);
                ForgetLinkedFolder(folder);
                var retry = target is null ? BrokenLinkRetry : NotFolderRetry;
                _notFolders[folder] = _time.GetTimestamp() + (long)(retry.TotalSeconds * _time.TimestampFrequency);
                var what = target is { } other ? "フォルダではなくなりました (" + other.Kind + ")" : "無くなりました";
                if (entered && ++_lostLinkNotices <= LinkNoticeLimit)
                {
                    // 中を取得していたリンク。黙って止めない。
                    _log.Warn($"シンボリックリンク {PathOf(folder)} の先が、{what}。先のフォルダが戻るまで、その中は取得できません。");
                }
                else
                {
                    _log.Debug($"リンク {PathOf(folder)} の先が、{what}。");
                }

                return false;
            }

            NoteLinkedFolder(folder);
            if (!walk.RootRealAsked)
            {
                walk.RootRealAsked = true;
                walk.RootReal = await session.GetRealPathAsync(_remoteDirectory, cancellationToken).ConfigureAwait(false);
            }

            root = walk.RootReal;
            real = root is null ? null : await session.GetRealPathAsync(PathOf(folder), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is RemoteAccessDeniedException or RemoteOperationException)
        {
            walk.Unsure.Add(folder);
            NoteLinkVerdict(folder, LinkVerdict.Unverified, null, ex is RemoteAccessDeniedException ? "読む権限がありません" : DiagnosticText.OneLine(ex.Message));
            return false;
        }

        switch (root is null || real is null ? RemoteFolders.LinkTarget.Unknown : RemoteFolders.ClassifyLinkTarget(root, folder, real))
        {
            case RemoteFolders.LinkTarget.Outside:
                NoteLinkVerdict(folder, LinkVerdict.Entered, real, null);
                return true;

            case RemoteFolders.LinkTarget.Overlapping:
                // 取得元の中 (または取得元を含む場所) を指している。入ると、同じファイルを別の名前でもう 1 回取得することになる。
                NoteLinkVerdict(folder, LinkVerdict.Overlapping, real, null);
                return false;

            default:
                walk.Unsure.Add(folder);
                if (await IsPlainFolderAsync(session, folder, cancellationToken).ConfigureAwait(false))
                {
                    // リンクだった名前が、ふつうのフォルダに置き換わっている (種別を省くサーバーでは、一覧からは分からない)。
                    // リンクの記録を捨てる。次の走査から、ふつうのフォルダとして読む。
                    ForgetLinkedFolder(folder);
                    _linkChecks.Remove(folder);
                    _lstatLinks.Remove(folder);
                    _probedUnknown.Remove(folder);
                    _knownFolders.Add(folder);
                    _log.Debug($"リンクだった {PathOf(folder)} は、いまは、ふつうのフォルダです。次の走査から、フォルダとして読みます。");
                    return false;
                }

                NoteLinkVerdict(folder, LinkVerdict.Unverified, null, null);
                return false;
        }
    }

    /// <summary>この項目は、いま、リンクではない、ふつうのフォルダか (LSTAT。確かめられなければ false)。</summary>
    private async Task<bool> IsPlainFolderAsync(ISftpSession session, string folder, CancellationToken cancellationToken)
    {
        try
        {
            return await session.GetAttributesAsync(PathOf(folder), cancellationToken).ConfigureAwait(false) is { Kind: RemoteEntryKind.Directory };
        }
        catch (Exception ex) when (ex is RemoteNotFoundException or RemoteAccessDeniedException or RemoteOperationException)
        {
            return false;
        }
    }

    /// <summary>リンクについての判断を知らせる (判断か、リンクの先が変わったときだけ)。</summary>
    private void NoteLinkVerdict(string folder, LinkVerdict verdict, string? target, string? why)
    {
        var check = NoteLinkTried(folder);
        switch (verdict)
        {
            case LinkVerdict.Entered:
                // 入るリンクは、走査のたびに確かめる。
                check.Failures = 0;
                check.RetryAt = 0;
                break;

            case LinkVerdict.Overlapping:
                // 入らないと決めた。しばらくは問い合わせない (取得元の中を指すリンクが何千個もあるとき、毎回は確かめない)。
                check.Failures = 0;
                check.RetryAt = check.TriedAt + (long)(FolderLinkRetry.TotalSeconds * _time.TimestampFrequency);
                break;

            default:
                // 確かめられなかった。1 分、2 分、4 分、… と空けて確かめ直す (10 分まで)。
                check.Failures++;
                var wait = UnsureRetry * Math.Pow(2, Math.Min(check.Failures - 1, 16));
                if (wait > FolderLinkRetry)
                {
                    wait = FolderLinkRetry;
                }

                check.RetryAt = check.TriedAt + (long)(wait.TotalSeconds * _time.TimestampFrequency);
                break;
        }

        if (check.Verdict == verdict && check.Target == target)
        {
            return;
        }

        var moved = verdict == LinkVerdict.Entered && check.Verdict == LinkVerdict.Entered ? check.Target : null;
        check.Verdict = verdict;
        check.Target = target;
        var (level, message, many) = verdict switch
        {
            LinkVerdict.Entered when moved is not null => (LogLevel.Info,
                $"シンボリックリンク {PathOf(folder)} の先が、{moved} から {target} に変わりました。新しい先の中を取得します (保存先には、前の先から取得したファイルも残ります)。",
                "中も取得するシンボリックリンクが多いため、以降は個別に記録しません。"),
            LinkVerdict.Entered => (LogLevel.Info,
                $"シンボリックリンク {PathOf(folder)} の先のフォルダ ({target}) の中も取得します。",
                "中も取得するシンボリックリンクが多いため、以降は個別に記録しません。"),
            LinkVerdict.Overlapping => (LogLevel.Info,
                $"シンボリックリンク {PathOf(folder)} の先 ({target}) は、取得元のフォルダと重なっています。同じファイルを二重に取得しないよう、中へは入りません。",
                "取得元のフォルダと重なるシンボリックリンクが多いため、以降は個別に記録しません。"),
            _ => (LogLevel.Warning,
                $"シンボリックリンク {PathOf(folder)} の先がどこにあるかを、サーバーに確かめられませんでした{(why is null ? string.Empty : $" ({why})")}。中へは入りません (取得しません)。中のファイルが要るときは、リンクの先のフォルダを取得元に指定してください。",
                "先を確かめられないシンボリックリンクが多いため、以降は個別に記録しません。"),
        };

        // リンクが何千個もあるとき、同じ知らせで記録を埋めない (初めの数個だけを知らせ、残りは詳しい記録に回す)。
        var count = ++_linkNotices[(int)verdict];
        if (count <= LinkNoticeLimit)
        {
            _log.Write(level, message);
            return;
        }

        if (count == LinkNoticeLimit + 1)
        {
            _log.Write(level, many);
        }

        _log.Debug(message);
    }

    /// <summary>リンクについての知らせを、判断の種類ごとに、個別に記録する数。</summary>
    internal const int LinkNoticeLimit = 10;
    private readonly int[] _linkNotices = new int[3];
    private int _lostLinkNotices;

    /// <summary>先の無いリンクを、次に確かめるまでの時間。</summary>
    private static readonly TimeSpan BrokenLinkRetry = TimeSpan.FromMinutes(1);

    /// <summary>
    /// 種別の分からない項目が、フォルダかを LSTAT で確かめる (リンクをたどらない)。
    /// null: 消えていた・確かめられなかった (確かめられなかったものは <see cref="TreeWalk.Unsure"/> に入れる)。
    /// </summary>
    private async Task<RemoteEntryKind?> ProbeFolderKindAsync(ISftpSession session, string folder, TreeWalk walk, CancellationToken cancellationToken)
    {
        try
        {
            var answer = await session.GetAttributesAsync(PathOf(folder), cancellationToken).ConfigureAwait(false);
            _unsureFolders.Remove(folder);
            return answer?.Kind;
        }
        catch (RemoteNotFoundException)
        {
            return null;
        }
        catch (Exception ex) when (ex is RemoteAccessDeniedException or RemoteOperationException)
        {
            // フォルダかもしれない。その下の名前は消えたとはみなさない。確かめ直すのは少し後にする
            // (同じ項目が毎回確かめる数の上限を使い切り、後ろの新しい Run のフォルダへ届かなくならないように。codex2 s2 A4)。
            walk.Unsure.Add(folder);
            _unsureFolders[folder] = _time.GetTimestamp() + (long)(UnsureRetry.TotalSeconds * _time.TimestampFrequency);
            if (!_unsureFolderLogged)
            {
                // 画面の「読めないフォルダ」に数える。理由をログで見られるよう、初めの 1 回は警告にする (2 回目からは詳しい記録だけ)。
                _unsureFolderLogged = true;
                _log.Warn($"種別の分からない項目 {PathOf(folder)} を、フォルダか確かめられませんでした ({DiagnosticText.OneLine(ex.Message).TrimEnd('。', '.')})。"
                    + "フォルダなら、その中のファイルは、確かめられるまで取得できません (少し間を空けて確かめ直します)。");
            }
            else
            {
                _log.Debug($"種別の分からない項目 {PathOf(folder)} を、フォルダか確かめられませんでした: {DiagnosticText.OneLine(ex.Message)}");
            }

            return null;
        }
    }

    /// <summary>
    /// 取得元の一覧に続けて、サブフォルダの一覧を順に返す (幅優先、名前順)。サブフォルダの中の項目の名前は、取得元からの相対パスにする。
    /// 取得元そのものを読めないときの例外は、これまでどおり呼び出し側へ流す。サブフォルダを読めないときは、そのフォルダだけ飛ばして続ける
    /// (<see cref="TreeWalk.Unreadable"/>)。接続が切れたときは、そのまま流す。
    /// </summary>
    private async IAsyncEnumerable<RemoteEntry> ListTreeAsync(ISftpSession session, int depth, TreeWalk walk, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var pending = new Queue<FolderItem>();

        // 中を読んでいる途中で、続けて接続が切れたフォルダ。ほかの読むと決めたフォルダを読んだ後で読む (RemoteMonitor.FolderSkip.cs)。
        var late = new Queue<FolderItem>();
        var found = new List<FolderItem>();

        // 変わっていないフォルダを省く判断の材料にする、中の名前 (名前ごとの要約。フォルダごとに使い回す)。
        var names = new List<ulong>();
        var batch = new List<FolderItem>();
        var batchNames = new Dictionary<string, (int At, int Rank)>(StringComparer.Ordinal);
        var rootCount = 0;
        string? newestFolder = null;
        var newestTime = DateTime.MinValue;
        await foreach (var entry in session.ListDirectoryAsync(_remoteDirectory, depth, cancellationToken).ConfigureAwait(false))
        {
            rootCount++;
            if (entry.Name == ".")
            {
                // 取得元そのもの。更新日時を、走査と走査の間に変化の兆しを見るための、比べる元にする (RemoteMonitor.EarlyScan.cs)。
                NoteRootSign(entry);
            }

            if (entry.Kind == RemoteEntryKind.Directory && RemoteFolders.IsFolderName(entry.Name) && (newestFolder is null || entry.LastWriteTimeUtc > newestTime))
            {
                // いちばん新しいサブフォルダ (いま書いている Run)。走査と走査の間に、その更新日時を確かめる (RemoteMonitor.EarlyScan.cs)。
                newestFolder = entry.Name;
                newestTime = entry.LastWriteTimeUtc;
            }

            if (entry.Name.Contains('/') || entry.Name is "." or "..")
            {
                // 1 つの名前に区切りが入っている (普通のサーバーでは起きない)。サブフォルダの中の名前 (相対パス) と取り違えないよう、扱わない。
                // "." と ".." も扱わない (種別を返さないサーバーで、「*」に合う種別不明の項目として残り続けないように)。
                continue;
            }

            if (FolderCandidate(entry, entry.Name, underLink: false, walk) is { } candidate)
            {
                found.Add(candidate);
                walk.Seen.Add(entry.Name);
            }

            yield return entry;
        }

        walk.Note(session.LastListing, rootCount);
        NoteNewestSign(newestFolder, newestTime);
        Enqueue();

        // サブフォルダの中を、同時にいくつも読む (RemoteMonitor.ReadAhead.cs)。途中で例外で抜けたときの後始末は、走査の側 (ScanCoreAsync) が行う。
        walk.Ahead = BeginReadAhead(session, depth, walk.Skip, cancellationToken);
        while (true)
        {
            walk.Current = null;
            var together = false;
            if (pending.TryDequeue(out var item))
            {
                walk.Took(item);
                together = walk.Ahead is { } window && CanReadAhead(item, window, walk.ScanId);
            }
            else if (late.TryDequeue(out item))
            {
                walk.Took(item);
            }
            else
            {
                if (walk.LinkChecks.Count > 0 && !walk.Full)
                {
                    // 読むと決めたフォルダを読み終えた。入ると決まっていないリンクを、最後に確かめたのが古いものから確かめる
                    // (中へ入るフォルダの数の上限に達した後は、確かめない。走査の後で、上限で入らなかったものと同じに扱う)。
                    TakeLinkChecks(walk, pending);
                    continue;
                }

                if (walk.Reprobes.Count > 0 || walk.LateProbes.Count > 0)
                {
                    // 読むと決めたフォルダを読み終えた。後に回した種別の分からない項目を、残りの数で確かめる (確かめ直しにも分ける)。
                    TakeProbes(walk, pending);
                    continue;
                }

                // 読むと決めたフォルダを読み終えた。残りの時間で、変わっていないフォルダを、最後に読んだのが古いものから読み直す
                // (RemoteMonitor.FolderSkip.cs)。
                if (walk.Skip is not { } rotation || !rotation.Due.TryDequeue(out item, out _))
                {
                    break;
                }

                if (rotation.Rotated > 0 && rotation.RotationSpent >= rotation.RotationBudget)
                {
                    // 時間の枠を使い切った。残りは次の走査で (この走査では、変わっていないものとして扱う)。
                    var at = _time.GetTimestamp();
                    SkipFolder(walk, rotation, item, at);
                    while (rotation.Due.TryDequeue(out var rest, out _))
                    {
                        SkipFolder(walk, rotation, rest, at);
                    }

                    break;
                }

                NoteRotationAttempt(item.Folder);
            }

            // ここから先で接続が切れたら、このフォルダで切れたと覚える (続けて切れるフォルダは、次から後回しにする)。
            walk.Current = item.Folder;
            walk.CurrentRotation = item.Rotation;

            // 前の走査で、後に回していたために、数の上限で入れなかった項目か (読む順番が来たので、記録は消す)。
            var limitFirst = _limitDeferred.Count > 0 && _limitDeferred.Remove(item.Folder);
            if (item.Probe && !item.Link)
            {
                // 種別の分からない項目。開いてみる前に、LSTAT でフォルダかを確かめる (開くとリンクの先へ入ってしまうため)。
                // 確かめる数には上限を置く (残りは次の走査で)。念のため、その下の取得待ちは消えたとはみなさない (codex2 s2 A4)。
                // リンクの先の下の、前にフォルダと確かめた項目の確かめ直しは、上限に数えない (毎回確かめるので、上限に当たると、いつまでも入れない)。
                // 中へ入るフォルダの数の上限は、種別を確かめた後で見る (下。ファイルと分かる項目を、上限で入らなかったフォルダに数えない。codex2 m8 B)。
                var recheck = item.UnderLink && _knownFolders.Contains(item.Folder);
                if (!recheck && !item.Taken)
                {
                    // 前の走査で、後に回して確かめたために、開いて確かめる前に数の上限に当たった項目は、後に回さずに、ここで (読む順で) 確かめる
                    // (確かめる数は、これまでどおり 256 個のうち。後に回すと、上限に当たる走査では、名前順で前でも毎回開けない。codex2 m10 B)。
                    var inOrder = limitFirst && walk.Probes < MaxFolderProbes;
                    if (limitFirst && !inOrder)
                    {
                        // 確かめる数を使い切っていた。次の走査で、また読む順で確かめる。
                        _limitDeferred.Add(item.Folder);
                    }

                    if (!inOrder && ReprobeDue(item.Folder) is { } due)
                    {
                        // 前に確かめて、フォルダと分からなかった項目 (ファイルと分かった・リンクの先の下で種別の答えが無かった・確かめられなかった)。
                        // 確かめ直しは、読むと決めたフォルダを読んだ後で、確かめ直す時期の古いものから行う (TakeProbes)。一覧の順に確かめ直すと、
                        // こうした項目が前に多く並ぶとき、確かめる数の上限を毎回それで使い切り、後ろの新しい Run に順番が回らない (codex2 m6・m7 B)。
                        if (due)
                        {
                            walk.Reprobes.Add(item);
                        }
                        else
                        {
                            WaitForProbe(item.Folder, walk);
                        }

                        continue;
                    }

                    if (!inOrder && walk.Probes >= MaxFolderProbes - ReprobeShare)
                    {
                        // まだ確かめていない項目が多い。ここから先は、読むと決めたフォルダを読んだ後で、確かめ直しと分け合って確かめる
                        // (確かめ直す時期の来た項目があれば、ReprobeShare 個はそれに残す。TakeProbes。codex2 m8 B)。
                        walk.LateProbes.Add(item);
                        continue;
                    }

                    walk.Probes++;
                }

                var kind = await ProbeFolderKindAsync(session, item.Folder, walk, cancellationToken).ConfigureAwait(false);

                // 確かめ直す時期の記録は、いま確かめた答えで決め直す (リンクの先の下で、また種別の答えが無ければ、下で記録し直す)。
                // 順番を待った記録は、確かめたので消す。
                _unknownKinds.Remove(item.Folder);
                _probeWaits.Remove(item.Folder);
                if (kind is not { } known)
                {
                    continue;
                }

                if (known == RemoteEntryKind.Directory)
                {
                    _knownFolders.Add(item.Folder);
                    item = item with { Probe = false };
                }
                else if (known == RemoteEntryKind.Symlink && _options.FollowFolderSymlinks && !item.UnderLink)
                {
                    // 一覧に種別の無かったリンク。先が取得元の外のフォルダかは、ほかのリンクと同じ順番で確かめる (TakeLinkChecks)。
                    // リンクと分かったことは覚える (次の走査で、LSTAT し直さない)。
                    _lstatLinks[item.Folder] = item.Modified;
                    walk.LinkChecks.Add(item with { Link = true });
                    continue;
                }
                else if (known != RemoteEntryKind.Unknown)
                {
                    // ファイル、またはリンク (フォルダを指すリンクの中へは、ふつうは入らない)。しばらくは確かめ直さない。
                    // LSTAT は接続が切れずに答えた (中は読まない)。続けて切れた記録があれば、消す (残すと、離れた 2 回の切断で、
                    // 間を空けたまま「読めないフォルダ」に数え続ける)。
                    _knownFolders.Remove(item.Folder);
                    NotFolder(item.Folder, known.ToString());
                    FolderDropCleared(item.Folder);
                    continue;
                }
                else if (item.UnderLink)
                {
                    // LSTAT でも種別が分からない。リンクの先の下では、フォルダとして開いて確かめない (リンクなら、その先へ入ってしまう)。
                    // サーバーが答えないだけで、ファイルのことが多い。読めないフォルダには数えない (数えると、黄色が消えなくなる)。
                    // ただし、前にフォルダと確かめた項目と、取得の履歴にその下のファイルがある項目は数える (中へ入れないまま、緑に戻らないように。
                    // 再開すると前の確かめは消えるので、履歴で補う。codex2 m3・m4 B)。
                    walk.Unsure.Add(item.Folder);
                    if (!_knownFolders.Contains(item.Folder) && !HadFilesUnder(item.Folder, walk))
                    {
                        // ファイルのことが多い。LSTAT は接続が切れずに答え、中は読まないので、続けて切れた記録は消す (残すと、離れた 2 回の切断で
                        // 「読めないフォルダ」に数え続ける)。前にフォルダと分かった項目は、消さない: 中を読めるまで間を空けたままにして、
                        // その下の転送も選ばない (読まないまま外すと、その下の転送でまた切れて、ほかの Run の転送まで打ち切る。codex2 m5 B)。
                        FolderDropCleared(item.Folder);
                        walk.Uncounted.Add(item.Folder);

                        // 確かめ直しは、まだ確かめていない項目の後に回す (TakeProbes)。毎回一覧の順に確かめると、こうした項目が
                        // MaxFolderProbes 個より多いとき、確かめる数の上限を毎回同じ項目で使い切り、後ろの Run のフォルダに順番が回らない
                        // (Run は順番待ちのまま数えられず、緑のまま取得しない。codex2 m6 B)。候補からは外さない (確かめ直すまでの間も、
                        // その下の取得待ちを消えたとはみなさない。m7 A)。一時的に答えなかっただけのこともあるので、確かめ直す時期は短くする (m7 B)。
                        _unknownKinds[item.Folder] = _time.GetTimestamp();
                        _log.Debug($"リンクの先の下の項目 {PathOf(item.Folder)} は、LSTAT でも種別が分かりません。中へは入らず、少し後に確かめ直します。");
                    }

                    continue;
                }

                // LSTAT でも種別が分からない。これまでどおり、フォルダとして開けるかで確かめる。
            }

            if (walk.Full || walk.Folders + walk.Skipped.Count + walk.Unreadable.Count >= FolderLimit)
            {
                // 中へ入るフォルダの数の上限。種別の分からない項目は、確かめてから、ここへ来る (ファイルと分かったものは、上で除いた。
                // 確かめる前にここで止めると、フォルダを全部読めた走査でも、確かめ直しの項目を入らなかったフォルダに数え、黄色が消えなかった。codex2 m8 B)。
                walk.NotEntered.Add(item.Folder);
                if (item.Probe && !item.Link)
                {
                    // LSTAT でも種別が分からない (フォルダとして開いて確かめる項目)。次の走査では、後に回さずに一覧の順で確かめる
                    // (後に回すと、上限のある走査では毎回ここに来て、名前順で前のフォルダでも、開いて確かめられない)。
                    _notFolders.Remove(item.Folder);
                    if (item.Taken)
                    {
                        // 後に回して確かめたので、開いて確かめる前に、読む順で後ろのフォルダが上限を使った。次の走査では、まだ確かめていない
                        // 項目が前に多く並んでも、後に回さずに読む順で確かめる (codex2 m10 B)。
                        _limitDeferred.Add(item.Folder);
                    }
                }

                if (!walk.Full)
                {
                    // 上限に達した。列に残ったフォルダには入らない。種別をまだ確かめていない項目は、列に残して、確かめる数の上限まで確かめる
                    // (フォルダと分かれば覚え、次の走査では名前の順に入る。確かめずに外すと、後に回した項目 (確かめ直し・順番待ち) は、上限のある
                    // 走査で毎回確かめられず、名前順で前のフォルダでも、いつまでも読まれない。codex2 m9 B)。リンクの先の下の、前にフォルダと
                    // 確かめた項目は、確かめ直さない (中へは入らないので)。
                    walk.Full = true;
                    var rest = pending.ToArray();
                    pending.Clear();
                    walk.QueuedUnsure = 0;
                    foreach (var next in rest)
                    {
                        if (next.Probe && !next.Link && !(next.UnderLink && _knownFolders.Contains(next.Folder)))
                        {
                            walk.Queue(pending, next);
                        }
                        else
                        {
                            walk.NotEntered.Add(next.Folder);
                        }
                    }

                    foreach (var next in late)
                    {
                        // 続けて接続が切れたので、ほかのフォルダの後に回していたフォルダ。次の走査では、後に回さずに読む順で読む
                        // (後に回すと、上限に当たる走査では、名前順で前でも、いつまでも読まれない。codex2 m10 B)。
                        walk.NotEntered.Add(next.Folder);
                        _limitDeferred.Add(next.Folder);
                    }

                    late.Clear();
                    walk.QueuedUnsure = pending.Count;
                    while (walk.Skip is { } left && left.Due.TryDequeue(out var skipped, out _))
                    {
                        walk.NotEntered.Add(skipped.Folder);
                    }
                }

                continue;
            }

            if (item.Link)
            {
                // フォルダを指す (かもしれない) リンク。先がフォルダで、取得元の外にあると確かめられたときだけ入る。
                if (!await LinkLeadsOutsideAsync(session, item, walk, cancellationToken).ConfigureAwait(false))
                {
                    // 接続は切れずに、確かめ終えた (入らない)。続けて切れた記録があれば、消す。
                    FolderDropCleared(item.Folder);
                    continue;
                }

                item = item with { Probe = false };
            }

            var listed = 0;
            var ok = true;

            // 変わっていないフォルダを省く判断の材料: 中が通常のファイルだけか、中の名前、リンクの名前。
            var leaf = true;
            names.Clear();
            List<string>? linkNames = null;
            long began;
            IAsyncEnumerator<RemoteEntry> enumerator;
            FolderRead? read = null;
            if (walk.Ahead is { } ahead && (together || ahead.Started.ContainsKey(item.Folder)))
            {
                // ほかの一覧と同時に読む。このフォルダと、列の先頭から続く、同時に読んでよいフォルダの一覧を始め、このフォルダの分を受け取る
                // (受けた項目を順に流し、例外も同じ場所で投げる。RemoteMonitor.ReadAhead.cs)。受けておく量を超えた・サーバーの一般のエラーで
                // 終わったときは、単独で読み直す (下)。
                FillReadAhead(session, depth, ahead, item, pending, walk);
                read = await TakeReadAsync(ahead, item.Folder, walk, walk.ScanId).ConfigureAwait(false);
            }

            if (read is not null)
            {
                // 項目を見た時刻は、読み始めた時刻 (処理する時刻ではない)。状態管理は、同じ大きさ・日時を見たときの判定に、この時刻を使う。
                began = read.Began;
                walk.SeenAt = read.Began;
                walk.SeenSeq = read.BeganSeq;
                enumerator = new Replay(read, cancellationToken);
            }
            else
            {
                if (walk.Ahead is { } waiting)
                {
                    // 単独で読む。同時に読んでいる一覧が残っていれば (単独で読み直すときだけ)、終わるのを待ってから読む。
                    await DrainReadAheadAsync(waiting).ConfigureAwait(false);
                }

                began = _time.GetTimestamp();
                enumerator = session.ListDirectoryAsync(PathOf(item.Folder), depth, cancellationToken).GetAsyncEnumerator(cancellationToken);
            }

            try
            {
                while (true)
                {
                    RemoteEntry entry;
                    try
                    {
                        if (!await enumerator.MoveNextAsync().ConfigureAwait(false))
                        {
                            break;
                        }

                        entry = enumerator.Current;
                    }
                    catch (Exception ex) when (ex is RemoteNotFoundException or RemoteAccessDeniedException or RemoteOperationException)
                    {
                        ok = false;
                        FolderFailed(walk, item.Folder, item.Probe && listed == 0, ex);
                        break;
                    }

                    listed++;
                    if (listed == 1 && !item.Link)
                    {
                        // 中の一覧を受け始めた (フォルダと分かった)。ここで覚える: 読み終える前に切れても、次の走査で一覧に種別が無ければ、
                        // フォルダとして入り (名前の条件が「*」でも、ファイルの候補にしない)、開けなければ読めないフォルダとして数え、中の取得待ちを
                        // 残す (読み終えた後で覚えると、途中で切れた Run の、追跡中の画像を「消えた」とみなしえた。点検の指摘。m7 A と同じ守り)。
                        _knownFolders.Add(item.Folder);
                    }

                    if (!RemoteFolders.IsFolderName(entry.Name))
                    {
                        // "." と ".."、パスの一部にできない名前 (区切りを含むなど) は、サブフォルダの中では扱わない。
                        if (entry.Name is not ("." or ".."))
                        {
                            leaf = false;
                        }

                        continue;
                    }

                    var relative = item.Folder + "/" + entry.Name;
                    if (FolderCandidate(entry, relative, item.Link || item.UnderLink, walk) is { } candidate)
                    {
                        found.Add(candidate);
                        walk.Seen.Add(relative);
                    }

                    if (walk.Skip is not null)
                    {
                        names.Add(NameHashOf(entry.Name));
                    }

                    if (entry.Kind == RemoteEntryKind.Symlink)
                    {
                        // 名前が対象でないリンク (取得しないファイルの名前に合うものを含む) は、フォルダを指すリンクの中へ入らない設定なら、
                        // 取得も、中へ入ることも、数えることもしない。変わっていないフォルダを省くかの判断に入れない (入れると、そういうリンクが
                        // 1 本あるだけで、そのフォルダを毎回読む。codex2 k12)。
                        if (_options.FollowFolderSymlinks || _filter.IsMatch(entry.Name))
                        {
                            (linkNames ??= []).Add(relative);
                        }
                    }
                    else if (entry.Kind != RemoteEntryKind.File)
                    {
                        leaf = false;
                    }

                    yield return entry with { Name = relative };
                }
            }
            finally
            {
                walk.SeenAt = null;
                walk.SeenSeq = null;
                await enumerator.DisposeAsync().ConfigureAwait(false);
            }

            // 接続は切れずに、読み終えた (読めた・読めなかった・無くなっていた)。
            walk.Current = null;
            var wasDropping = FolderDropCleared(item.Folder);
            if (item.Rotation && walk.Skip is { } timed)
            {
                timed.Rotated++;
                timed.RotationSpent += _time.GetElapsedTime(began);
            }

            if (ok)
            {
                walk.Folders++;
                walk.Listed.Add((item.Folder, item.Modified));
                // 同時に読んだ一覧の計測は、その一覧のものと確かめられたものだけ (RemoteMonitor.ReadAhead.cs)。
                walk.Note(read is null ? session.LastListing : read.Measurement, listed);
                if (read is null && _bigFolders.Count > 0 && listed <= ReadAheadEntryLimit)
                {
                    // 1 つずつ読んで、同時に読むときの受けておく量に収まった。次からは、また同時に読んでよい。
                    _bigFolders.Remove(item.Folder);
                }
                _notFolders.Remove(item.Folder);
                _unknownKinds.Remove(item.Folder);
                _unsureFolders.Remove(item.Folder);
                _probeWaits.Remove(item.Folder);

                // 読めたフォルダは覚える。次の一覧で種別が省かれても、フォルダとして入り、読めなければ中の取得待ちを残す (codex2 s2 A4)。
                // リンクは覚えない (先の場所を、走査のたびに確かめてから入る。_linkedFolders)。
                if (!item.Link)
                {
                    _knownFolders.Add(item.Folder);
                }

                if (_unreadableFolders.Remove(item.Folder) || wasDropping)
                {
                    _log.Info($"サブフォルダ {PathOf(item.Folder)} を読めるようになりました。");
                }

                if (walk.Skip is { } pass)
                {
                    // リンクのあるフォルダは、どのリンクも取得済みのときだけ、省く対象にする (リンクの先の変化は、リンクの確かめ直しが拾う)。
                    var settled = leaf && (linkNames is null || (_options.FollowSymlinks && _tracker.AreCompletedLinks(linkNames)));
                    FolderListed(item, pass, began, settled, names);
                }

                Enqueue();
            }
            else
            {
                found.Clear();
                ForgetFolder(item.Folder);
            }
        }

        walk.Current = null;

        // 始めたまま処理しなかった一覧 (数の上限で打ち切った) が終わるのを待つ (要求を残したまま、接続を次の処理へ渡さない)。
        await EndReadAheadAsync(walk.Ahead, cancel: false).ConfigureAwait(false);
        walk.Ahead = null;

        // 待っている間に走査が取り消されたら、ここで止める (待った一覧の取り消しは、結果に入れたまま捨てるので。codex2 k10 B)。
        cancellationToken.ThrowIfCancellationRequested();
        if (walk.LinkChecks.Count > 0)
        {
            // 確かめる前に、走査を切り上げた (数の上限・順繰りの読み直しの時間切れ)。その下の取得待ちは、消えたとはみなさない。
            // (確かめるリンクは、順繰りの読み直しより先に確かめるので、残るのは数の上限で切り上げたとき。上限で入らなかったフォルダと
            // 同じに、読めないフォルダに数え、理由も同じに言う。) 確かめ直す時刻の前のリンクは、上限が無いときと同じに扱う
            // (取得元と重なるリンクは、上限が無くても入らないので数えない。確かめられなかったリンクは、その理由で数える)。
            var now = _time.GetTimestamp();
            foreach (var item in walk.LinkChecks)
            {
                if (_linkChecks.TryGetValue(item.Folder, out var check) && now < check.RetryAt)
                {
                    if (check.Verdict != LinkVerdict.Overlapping)
                    {
                        walk.Unsure.Add(item.Folder);
                    }

                    continue;
                }

                walk.NotEntered.Add(item.Folder);
            }

            walk.LinkChecks.Clear();
        }

        if (walk.Reprobes.Count > 0 || walk.LateProbes.Count > 0)
        {
            // 起きないはず (後に回した項目は、順繰りの読み直しより先に、上限に達した後も確かめる)。念のため、順番待ちと同じに扱う。
            var now = _time.GetTimestamp();
            foreach (var item in walk.LateProbes)
            {
                WaitForProbe(item.Folder, walk);
                _probeWaits.TryAdd(item.Folder, now);
            }

            foreach (var item in walk.Reprobes)
            {
                WaitForProbe(item.Folder, walk);
            }

            walk.LateProbes.Clear();
            walk.Reprobes.Clear();
        }

        if (pending.Count > 0 || late.Count > 0 || walk.Skip is { Due.Count: > 0 })
        {
            // 起きないはず。読むと決めたフォルダが、読まれも省かれもせずに残った。その下の取得待ちを「消えた」と取り違えないよう、
            // この一覧は、全件の一覧としては使わない (走査は失敗になり、次の走査でやり直す)。
            throw new RemoteOperationException("サブフォルダの一覧の途中で、読むと決めたフォルダが残りました (内部の不整合)。この一覧は、全件の一覧としては使いません。");
        }

        void Enqueue()
        {
            if (found.Count == 0)
            {
                return;
            }

            batch.Clear();
            batchNames.Clear();
            foreach (var item in found.OrderBy(f => f.Folder, StringComparer.Ordinal))
            {
                if (batchNames.TryGetValue(item.Folder, out var seen))
                {
                    // 同じ名前を一覧で 2 回返す機器がある (一覧の途中でフォルダが変わったとき、など)。2 つの行をまとめて、1 回だけ読む
                    // (2 回読むと、数の上限に 2 つと数え、入らなかったフォルダとして黄色に出しえた。codex2 f3 A)。片方を選ぶと、どちらを選んでも
                    // 取りこぼす並びがあった (codex2 f4〜f6)。まとめ方: 種別は確かな方 (Rank)。日時は新しい方 (古い方を使うと、上限を超えるとき、
                    // いちばん古いとみなして外す)。行の属性が食い違えば、変わっていないフォルダとして省かない (どちらの行の変化も見逃さない)。
                    // リンクとフォルダの両方で返したときは、フォルダとして読む (0.3.5 と同じ。リンクとして確かめると、実はフォルダのとき、
                    // 取得元と重なるとみなして中を読まない)。
                    if (seen.At >= 0)
                    {
                        var kept = batch[seen.At];
                        var rank = Rank(item);
                        var chosen = rank > seen.Rank ? item : kept;
                        var differs = rank != seen.Rank || item.Modified != kept.Modified || item.Size != kept.Size;
                        batch[seen.At] = chosen with
                        {
                            Modified = item.Modified > kept.Modified ? item.Modified : kept.Modified,
                            Plain = chosen.Plain && !differs,
                        };
                        batchNames[item.Folder] = (seen.At, Math.Max(rank, seen.Rank));
                    }

                    continue;
                }

                if (RemoteFolders.DepthOf(item.Folder) >= RemoteFolders.MaxDepth)
                {
                    batchNames[item.Folder] = (-1, 0);
                    walk.TooDeep.Add(item.Folder);
                    continue;
                }

                batchNames[item.Folder] = (batch.Count, Rank(item));
                batch.Add(item);
            }

            found.Clear();

            // この親の下を足すと数の上限を超えるときは、種別がフォルダと分かっている項目のうち、更新日時の古いものから中へ入らない
            // (2026-12-05 作者の決定「超えたら、古いものから見張りを外す」。0.3.5 までは、この親の下を省かずに名前順に読み、名前順の最後に
            // 入らなかった: 番号の名前の Run では、いちばん新しいものを外し、上限を超えている間は毎回、全部を読んでいた)。
            // 判断は親の一覧ごと: 階層が 2 段以上のときは、先に読んだ親 (更新日時の新しい方) の下から入る。
            ExcludeOldest();

            // 変わっていないフォルダは省き、読むものは更新日時の新しいものから読む (RemoteMonitor.FolderSkip.cs)。
            if (walk.Skip is { } pass && !_folderSkipOff)
            {
                PlanFolders(batch, walk, pass, pending, late);
            }
            else
            {
                foreach (var item in batch)
                {
                    Route(item, walk, pending, late);
                }
            }
        }

        void ExcludeOldest()
        {
            // 列に入れた分 (読む・後回し・順繰りの読み直し) も、上限に数える。ただし、種別やリンクの先をまだ確かめていない項目は数えない
            // (たいていはファイルか、入らないリンク。数えると、別の親の下でも、そのぶん Run のフォルダを外す。codex2 f3 A)。
            var queued = pending.Count + late.Count - walk.QueuedUnsure + (walk.Skip?.Due.Count ?? 0);
            var room = FolderLimit - (walk.Folders + walk.Skipped.Count + walk.Unreadable.Count + queued);
            if (batch.Count <= room)
            {
                return;
            }

            // 外すのは、フォルダと分かっている項目だけ。種別を確かめる項目とリンクは、確かめる前には外さない (外すと、ファイルだった項目を
            // 入らなかったフォルダに数え、黄色が消えない。codex2 m8 B)。それらの枠は空けておかない (たいていはファイルか、入らないリンク。
            // 空けておくと、そのぶん Run のフォルダを外す)。フォルダと分かって枠が足りなければ、これまでどおり、上限に当たったところで入らない。
            // 同じ日時なら、名前の大きい方を新しいとみなす (番号の名前の Run。省く判断の「新しい方から 8 個」と同じ並び)。
            var keep = Math.Max(0, room);
            if (batch.Count(static item => !IsUnsure(item)) <= keep)
            {
                return;
            }

            var excluded = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in batch.Where(static item => !IsUnsure(item))
                         .OrderByDescending(static item => item.Modified).ThenByDescending(static item => item.Folder, StringComparer.Ordinal).Skip(keep))
            {
                excluded.Add(item.Folder);
                walk.NotEntered.Add(item.Folder);
            }

            batch.RemoveAll(item => excluded.Contains(item.Folder));
        }
    }

    /// <summary>種別やリンクの先を、まだ確かめていない項目か (数の上限の枠に数えず、上限を超えても、確かめる前には外さない)。</summary>
    private static bool IsUnsure(in FolderItem item) => item.Probe || item.Link;

    /// <summary>
    /// 一覧に同じ名前が 2 回出たときに採る種別の順位: 3 = 一覧でフォルダと返した、2 = 前にフォルダと分かった (種別の無い項目)、1 = リンク、
    /// 0 = 種別を確かめる項目。
    /// </summary>
    private static int Rank(in FolderItem item) => item.Link ? 1 : item.Probe ? 0 : item.Plain || item.UnderLink ? 3 : 2;

    /// <summary>サブフォルダを読めなかった。</summary>
    /// <param name="notFolder">
    /// 種別の分からない項目を、フォルダか試して開けなかった (ファイルだったとみなす)。ただし、その下に取得の履歴か追跡中の名前があれば、
    /// 前にフォルダだったと分かるので、読めないフォルダとして扱う (中の取得待ちを残し、数える。監視を始め直すと、前に読めた記録は消えるので、
    /// 履歴で補う。ファイルとみなすと、読む権限を外された Run を、緑のまま 10 分ずつ読まなかった。点検の指摘)。
    /// </param>
    private void FolderFailed(TreeWalk walk, string folder, bool notFolder, Exception ex)
    {
        if (notFolder && (ex is RemoteNotFoundException || !HadFilesUnder(folder, walk)))
        {
            NotFolder(folder, "フォルダとして開けない: " + DiagnosticText.OneLine(ex.Message));
            return;
        }

        if (ex is RemoteNotFoundException)
        {
            // 一覧に出た後で消えた。中の名前は、消えたものとして扱ってよい。
            _knownFolders.Remove(folder);
            _log.Debug($"サブフォルダ {PathOf(folder)} は、一覧の後で無くなっていました。");
            return;
        }

        walk.Unreadable.Add(folder);
        var why = ex is RemoteAccessDeniedException ? AccessDeniedReason : DiagnosticText.OneLine(ex.Message);
        if (_unreadableFolders.TryAdd(folder, why))
        {
            _log.Warn($"サブフォルダ {PathOf(folder)} を読めませんでした ({why})。そのフォルダの中は、読めるようになるまで取得できません。ほかのフォルダの監視は続けます。");
        }
        else
        {
            // 理由だけ新しくする ([詳細・ログ] に出す理由。ログは、読めるようになるまで 1 回だけ)。
            _unreadableFolders[folder] = why;
        }
    }

    /// <summary>種別の分からない項目が、フォルダではなかった (ファイルとみなす)。しばらくは確かめ直さない。</summary>
    /// <remarks>
    /// 確かめ直すまでの間は、10 分と、監視の間隔の 20 回分の長い方。1 回の走査で確かめるのは <see cref="MaxFolderProbes"/> 個までなので、
    /// 間隔が 10 分より長いと、確かめる順で前の項目の確かめ直しが毎回先に来て、後ろの項目 (取得しないファイルの名前に合うフォルダなど) の
    /// 番が来なかった (codex2 k12)。既定の間隔 (5 秒) では、10 分のまま。
    /// </remarks>
    private void NotFolder(string folder, string why)
    {
        var retry = _options.ScanInterval * 20 > NotFolderRetry ? _options.ScanInterval * 20 : NotFolderRetry;
        _notFolders[folder] = _time.GetTimestamp() + (long)(retry.TotalSeconds * _time.TimestampFrequency);
        _log.Debug($"種別の分からない項目 {PathOf(folder)} は、フォルダではありません ({why})。");
    }

    /// <summary>
    /// 後に回して確かめる項目か (前に確かめてフォルダと分からなかった・前の走査から順番を待っている)。null: そうではない (まだ確かめていない
    /// 新しい項目・前にフォルダと分かった)。true: 確かめる時期が来た。false: まだ (この走査では確かめない)。
    /// </summary>
    /// <remarks>
    /// ファイルと分かった項目 (<see cref="_notFolders"/>) と、確かめられなかった項目 (<see cref="_unsureFolders"/>) は、確かめ直す時刻を
    /// 過ぎたものだけが、ここまで来る (それまでは候補にしない。FolderCandidate)。リンクの先の下で種別の答えが無かった項目
    /// (<see cref="_unknownKinds"/>) は、候補から外さないので、ここで時期を見る。順番を待っている項目 (<see cref="_probeWaits"/>) は、いつでも来ている。
    /// </remarks>
    private bool? ReprobeDue(string folder) =>
        _unknownKinds.TryGetValue(folder, out var probedAt) ? _time.GetElapsedTime(probedAt) >= UnknownKindRetry
        : _notFolders.ContainsKey(folder) || _unsureFolders.ContainsKey(folder) || _probeWaits.ContainsKey(folder) ? true
        : null;

    /// <summary>
    /// 確かめる時期 (古いものから確かめる。<see cref="TakeProbes"/>)。順番を待っている項目は、初めて待った時刻。確かめられなかった試み
    /// (<see cref="_unsureFolders"/>) の後は、その確かめ直しの時刻より前にしない: 前の時期のまま並べると、毎回確かめられない項目が毎回先に来て、
    /// 時期の後の項目に順番が回らない (codex2 m8 B)。
    /// </summary>
    private long ReprobeDueAt(string folder)
    {
        var dueAt = _unknownKinds.TryGetValue(folder, out var probedAt) ? probedAt + (long)(UnknownKindRetry.TotalSeconds * _time.TimestampFrequency)
            : _notFolders.TryGetValue(folder, out var retryAt) ? retryAt
            : _probeWaits.TryGetValue(folder, out var waitedAt) ? waitedAt
            : 0;
        return _unsureFolders.TryGetValue(folder, out var unsureUntil) && unsureUntil > dueAt ? unsureUntil : dueAt;
    }

    /// <summary>
    /// 種別の分からない項目を、この走査では確かめない (確かめる数の上限の順番待ち・確かめ直す時期の前)。その下の取得待ちは、消えたとはみなさない。
    /// 読めないフォルダには数えない。ただし、前に確かめられなかった項目は、確かめ直せるまで数え続ける (codex2 m3 B)。前にフォルダと分かった項目
    /// (確かめた記録か、その下に取得の履歴・追跡中の名前がある) も数える: 中を読めていないので、緑にしない (再開した直後の確かめ直しの間と、
    /// 確かめる数の上限をほかの項目が使い切って順番を待つ間。codex2 m5 B・m7 A)。
    /// </summary>
    private void WaitForProbe(string folder, TreeWalk walk)
    {
        walk.Unsure.Add(folder);
        if (!_unsureFolders.ContainsKey(folder) && !_knownFolders.Contains(folder) && !HadFilesUnder(folder, walk))
        {
            walk.Uncounted.Add(folder);
        }
    }

    /// <summary>
    /// 後に回した種別の分からない項目 (<see cref="TreeWalk.LateProbes"/> と <see cref="TreeWalk.Reprobes"/>) を、確かめる数の残り
    /// (<see cref="MaxFolderProbes"/> まで) で、読む順の列に入れる。確かめ直す時期の来た項目・前の走査から順番を待っている項目があれば、
    /// <see cref="ReprobeShare"/> 個まではそれに残し、この走査で初めて見た項目に残りを使う。余れば、確かめ直しに回す (新しい項目が毎回上限より
    /// 多く現れても、確かめ直しと順番待ちに順番が回る。codex2 m8・m9 B)。初めて見た項目は一覧の順に、確かめ直しと順番待ちは時期の古いものから
    /// (同じなら、更新日時の新しいものから)。時期の古いものから回すので、どの項目にも、いつか順番が回る (codex2 m7 B)。残りは次の走査で
    /// (順番待ち。初めて見た項目は、待ち始めた時刻を覚える)。
    /// </summary>
    private void TakeProbes(TreeWalk walk, Queue<FolderItem> pending)
    {
        var left = Math.Max(0, MaxFolderProbes - walk.Probes);
        var share = Math.Min(Math.Min(walk.Reprobes.Count, ReprobeShare), left);
        var first = Math.Min(walk.LateProbes.Count, left - share);
        var again = Math.Min(walk.Reprobes.Count, left - first);
        var now = _time.GetTimestamp();
        for (var i = 0; i < walk.LateProbes.Count; i++)
        {
            var item = walk.LateProbes[i];
            Take(item, i < first);
            if (i >= first)
            {
                _probeWaits.TryAdd(item.Folder, now);
            }
        }

        walk.LateProbes.Clear();
        var due = new List<(FolderItem Item, long DueAt)>(walk.Reprobes.Count);
        foreach (var item in walk.Reprobes)
        {
            due.Add((item, ReprobeDueAt(item.Folder)));
        }

        walk.Reprobes.Clear();
        due.Sort(static (a, b) =>
        {
            var byDue = a.DueAt.CompareTo(b.DueAt);
            if (byDue != 0)
            {
                return byDue;
            }

            var byTime = b.Item.Modified.CompareTo(a.Item.Modified);
            return byTime != 0 ? byTime : string.CompareOrdinal(a.Item.Folder, b.Item.Folder);
        });
        for (var i = 0; i < due.Count; i++)
        {
            Take(due[i].Item, i < again);
        }

        void Take(in FolderItem item, bool inThisScan)
        {
            if (inThisScan)
            {
                walk.Probes++;
                walk.Queue(pending, item with { Taken = true });
            }
            else
            {
                WaitForProbe(item.Folder, walk);
            }
        }
    }

    // 取得元の中の、このアプリの作業用フォルダと同じ名前のフォルダ (知らせは 1 回だけ)。
    private readonly HashSet<string> _stateNamedFolders = new(StringComparer.Ordinal);

    // 先がフォルダ (など、ファイルでないもの) と分かったリンクと、次に確かめる時刻。リンクの先は並行して問い合わせるので、鍵で守る。
    // 「*」(すべてのファイル) では、こうしたリンク (例 latest -> 123456) の名前も対象の決まりに合う。読めないリンクと数えて
    // 知らせ続けたり、毎回問い合わせたりしないため。
    private readonly Dictionary<string, long> _folderLinks = new(StringComparer.Ordinal);
    private readonly object _folderLinksGate = new();
    private static readonly TimeSpan FolderLinkRetry = TimeSpan.FromMinutes(10);
    private bool _folderLinksLogged;

    private bool IsFolderLink(string name)
    {
        lock (_folderLinksGate)
        {
            // 先がフォルダと分かっているリンク (FollowFolderSymlinks のとき) は、サブフォルダを歩く側が確かめ直す。
            // ファイルのリンクとしては、調べ直さない。
            return (_folderLinks.TryGetValue(name, out var retryAt) && _time.GetTimestamp() < retryAt) || _linkedFolders.Contains(name);
        }
    }

    private void NoteFolderLink(string name, RemoteEntryKind kind)
    {
        bool first;
        var follow = _options.FollowFolderSymlinks && kind == RemoteEntryKind.Directory;
        lock (_folderLinksGate)
        {
            _folderLinks[name] = _time.GetTimestamp() + (long)(FolderLinkRetry.TotalSeconds * _time.TimestampFrequency);
            if (follow)
            {
                _linkedFolders.Add(name);
            }

            first = !follow && !_folderLinksLogged;
            _folderLinksLogged |= !follow;
        }

        if (follow)
        {
            // 中へ入るかは、次の走査で、先の場所を確かめてから決める (LinkLeadsOutsideAsync。入る・入らないは、そこで知らせる)。
            _log.Debug($"リンク {PathOf(name)} の先はフォルダです。次の走査で、先の場所を確かめます。");
            return;
        }

        _log.Debug($"リンク {PathOf(name)} の先は{(kind == RemoteEntryKind.Directory ? "フォルダ" : "ファイルでないもの")}です。中へは入らず、取得もしません。");
        if (first)
        {
            _log.Info($"フォルダを指すシンボリックリンクがあります (例: {PathOf(name)})。リンクの中へは入りません (取得しません)。");
        }
    }

    // ---- 空のフォルダも写す (2026-12-03 作者の指示: 空のフォルダも、どんなファイルも、全部写す) ----

    // 直近に最後まで読めた一覧の、中を読めたサブフォルダ (走査の後で、保存先に同じフォルダを作る)。
    private List<(string Folder, DateTime Modified)>? _listedFolders;

    // 同じ一覧で見えたサブフォルダ (の候補) の名前。中を読めなかったものも含む (大文字小文字だけが違う組を見分けるのに使う)。
    private List<string>? _seenFolders;

    // 保存先に作った (既にあった) フォルダ。この監視の間は確かめ直さない (利用者が手元のフォルダを消しても、作り直して争わない。
    // 次に監視を始めたとき、またはその中のファイルを置くときに作り直す)。
    private readonly HashSet<string> _mirroredFolders = new(StringComparer.Ordinal);

    // 作らなかったフォルダと、次に試す時刻。知らせは 1 つのフォルダにつき 1 回だけ。
    private readonly Dictionary<string, long> _folderNotMirrored = new(StringComparer.Ordinal);
    private readonly HashSet<string> _folderNotMirroredLogged = new(StringComparer.Ordinal);
    private static readonly TimeSpan FolderMirrorRetry = TimeSpan.FromMinutes(10);
    private const int FolderMirrorLogLimit = 5;

    /// <summary>
    /// 直近の一覧で中を読めたサブフォルダを、保存先にも作る (中が空でも。フォルダ構造を写す)。ファイルの親を作るときと同じ守りを通す
    /// (<see cref="LocalFileStore.EnsureFolder"/>)。作らないもの:
    /// 「指定した日時以降」を指定しているときの、更新日時がそれより前のフォルダ (古い Run の空のフォルダを並べないため。中のファイルを
    /// 取得するときは、親として作る)、大文字小文字だけが違う綴りが並ぶフォルダとその下 (先に作った綴りが、もう一方の画像を締め出さないように)、
    /// 中を読めなかった・上限で入らなかったフォルダ (一覧に入らない)。時間は補助の確認と同じ枠まで (残りは次の走査で)。
    /// 作れなくても、ファイルの取得は止めない。
    /// </summary>
    private void MirrorFolders()
    {
        var listed = _listedFolders;
        var seen = _seenFolders;
        _listedFolders = null;
        _seenFolders = null;
        if (_store is null || listed is not { Count: > 0 })
        {
            return;
        }

        var since = _tracker.ModifiedSinceUtc;
        var start = _time.GetTimestamp();
        var budget = AuxiliaryBudget(_options.ScanInterval);
        HashSet<string>? ambiguous = null;
        foreach (var group in listed.Select(f => f.Folder).Concat(seen ?? []).GroupBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            if (group.Distinct(StringComparer.Ordinal).Skip(1).Any())
            {
                (ambiguous ??= new(StringComparer.OrdinalIgnoreCase)).Add(group.Key);
            }
        }

        using var activity = Watch?.Begin(ActivityStage.LocalWrite, "保存先", "サーバー側のフォルダを作る");
        var refused = new List<string>();
        foreach (var (folder, modified) in listed)
        {
            if (_mirroredFolders.Contains(folder)
                || (since is { } s && modified.Ticks < s.Ticks)
                || (ambiguous is not null && UnderAmbiguous(folder, ambiguous)))
            {
                continue;
            }

            var now = _time.GetTimestamp();
            if (_folderNotMirrored.TryGetValue(folder, out var retryAt) && now < retryAt)
            {
                continue;
            }

            if (_time.GetElapsedTime(start, now) > budget)
            {
                // 残りは次の走査で。
                break;
            }

            // 保存先に届かない・閉じた (LocalDestinationUnavailableException) ときは、ここでは受けずに走査の外へ渡す。
            // 転送で気付いたときと同じく、公開を閉じて保存先の待機へ入り、戻ったら同じ保存先かを確かめてから続ける
            // (次の走査までのあいだに、同じドライブ文字へ別の媒体が入っても、そこへ書かないため。codex2 p1 A1)。
            string? problem;
            try
            {
                problem = _store.EnsureFolder(folder);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                problem = DiagnosticText.OneLine(ex.Message);
            }

            if (problem is null)
            {
                _mirroredFolders.Add(folder);
                _folderNotMirrored.Remove(folder);
                continue;
            }

            _folderNotMirrored[folder] = now + (long)(FolderMirrorRetry.TotalSeconds * _time.TimestampFrequency);
            if (_folderNotMirroredLogged.Add(folder))
            {
                refused.Add($"{PathOf(folder)} ({problem})");
            }
        }

        if (refused.Count > 0)
        {
            var shown = string.Join(" / ", refused.Take(FolderMirrorLogLimit));
            var more = refused.Count > FolderMirrorLogLimit ? $" ほか {refused.Count - FolderMirrorLogLimit:N0} 個" : string.Empty;
            _log.Warn($"サーバー側のフォルダを、保存先に作れませんでした: {shown}{more}。ファイルの取得は続けます。");
        }

        static bool UnderAmbiguous(string folder, HashSet<string> ambiguous)
        {
            for (var i = folder.IndexOf('/'); i >= 0; i = folder.IndexOf('/', i + 1))
            {
                if (ambiguous.Contains(folder[..i]))
                {
                    return true;
                }
            }

            return ambiguous.Contains(folder);
        }
    }

    /// <summary>走査の後で、サブフォルダについて知らせる (上限で入らなかったもの)。</summary>
    private void ReportFolderLimits(TreeWalk walk)
    {
        // 数の上限と階層の上限は、別々に 1 回ずつ知らせる (片方を知らせた後で、もう片方が起きても、理由がログに残るように)。
        if (walk.NotEntered.Count > 0 && !_folderLimitLogged)
        {
            _folderLimitLogged = true;
            _log.Warn($"サブフォルダが多すぎるため ({FolderLimit:N0} 個まで)、{walk.NotEntered.Count:N0} 個のフォルダの中を見ていません (更新日時の古いものから外しています。例: {PathOf(walk.NotEntered[0])})。取得元が広すぎないか、確かめてください (通常は、実験のフォルダを指定します)。");
        }

        if (walk.TooDeep.Count > 0 && !_depthLimitLogged)
        {
            _depthLimitLogged = true;
            _log.Warn($"フォルダの階層が深すぎるため ({RemoteFolders.MaxDepth} 階層まで)、{PathOf(walk.TooDeep[0])} より下を見ていません。");
        }
    }

    /// <summary>
    /// 走査を最後まで終えた後で、中を読めていないサブフォルダ (画面の「読めないフォルダ」。<see cref="UnreadableFolders"/>) を集める。
    /// </summary>
    /// <remarks>
    /// 読めなかったもの・続けて接続が切れて間を空けたもの (<see cref="TreeWalk.Unreadable"/>)、数と階層の上限で入らなかったもの、
    /// フォルダか (リンクの先を) 確かめられなかったもの (<see cref="TreeWalk.Unsure"/> から、順番待ちなどの <see cref="TreeWalk.Uncounted"/> を除く) に、
    /// 続けて接続が切れたまま、まだ読めていないフォルダ (<see cref="_folderDrops"/>) を足す。最後のものは、中身が変わっていないので
    /// この走査では省いた (Skipped) フォルダでも数える: 順繰りの読み直しで続けて切れたフォルダは、試した時刻が新しいので次の読み直しまで
    /// 省かれ、数えないと、読めないまま緑に戻る (codex2 m2 A)。1 回切れただけのものは数えない (偶然の切断で黄色にしない)。
    /// 見えなくなったフォルダの記録は、<see cref="EndFolderSkip"/> が先に捨てている。
    /// </remarks>
    private HashSet<string> UnreadableOf(TreeWalk walk)
    {
        var unreadable = new HashSet<string>(walk.Unreadable, StringComparer.Ordinal);
        unreadable.UnionWith(walk.NotEntered);
        unreadable.UnionWith(walk.TooDeep);
        if (walk.Unsure.Count > 0)
        {
            if (walk.Uncounted.Count == 0)
            {
                unreadable.UnionWith(walk.Unsure);
            }
            else
            {
                var uncounted = new HashSet<string>(walk.Uncounted, StringComparer.Ordinal);
                unreadable.UnionWith(walk.Unsure.Where(folder => !uncounted.Contains(folder)));
            }
        }

        foreach (var (folder, drop) in _folderDrops)
        {
            if (drop.Count >= FolderDropsBeforeLast)
            {
                unreadable.Add(folder);
            }
        }

        return unreadable;
    }

    /// <summary>
    /// 中を読めていないサブフォルダの理由 ([詳細・ログ] に出す。することがあれば括弧で添える)。<see cref="UnreadableOf"/> の数え方と同じ順に見る。
    /// </summary>
    private string UnreadableReason(string folder, TreeWalk walk)
    {
        if (_folderDrops.TryGetValue(folder, out var drop) && drop.Count >= FolderDropsBeforeLast)
        {
            return "中を読んでいる途中で、続けて接続が切れました (間を空けて読み直します)";
        }

        if (_unreadableFolders.TryGetValue(folder, out var why))
        {
            return why == AccessDeniedReason ? "読む権限がありません (施設に確かめてください)" : $"読めませんでした ({why})";
        }

        if (walk.NotEntered.Contains(folder))
        {
            return $"サブフォルダが多すぎるので ({FolderLimit:N0} 個まで)、中を見ていません (取得元のフォルダを見直してください)";
        }

        if (walk.TooDeep.Contains(folder))
        {
            return $"階層が深すぎるので ({RemoteFolders.MaxDepth} 階層まで)、中を見ていません (取得元のフォルダを見直してください)";
        }

        return _linkChecks.ContainsKey(folder)
            ? "フォルダへのリンクの先を、確かめられません (間を空けて確かめ直します)"
            : "フォルダかどうかを、確かめられません (間を空けて確かめ直します)";
    }

    /// <summary>
    /// 取得の履歴か追跡中の名前に、この名前の下のファイルがあるか (前にフォルダだったと分かる)。前にフォルダと確かめた記録 (<see cref="_knownFolders"/>) は
    /// 監視を始め直すと消えるので、履歴で補う (codex2 m4 B)。中の一覧の途中で接続が切れると、中の名前は追跡を始めているが、フォルダと確かめた記録は
    /// まだ無いので、追跡中の名前でも補う (codex2 m7 A)。フォルダの一覧は、要るときに 1 回の走査で 1 度だけ作る。
    /// </summary>
    private bool HadFilesUnder(string folder, TreeWalk walk)
    {
        if (walk.HistoryFolders is null)
        {
            var folders = _store?.CompletedFolders() ?? new HashSet<string>(StringComparer.Ordinal);
            folders.UnionWith(_tracker.TrackedFolders());
            walk.HistoryFolders = folders;
        }

        return walk.HistoryFolders.Contains(folder);
    }

    /// <summary>新しい接続を試みる前に呼ぶ。前の接続での成功を、次の接続の成功と取り違えないため。</summary>
    public void BeginConnectionAttempt() => HadSuccessfulScan = false;

    private volatile Task? _scan;
    private volatile Task? _confirm;

    /// <summary>
    /// 走査と、完成の個別確認のうち、まだ終わっていないもの。止めた後で、どちらの終わりを待っているのかを状態に出すために使う
    /// (下の WhenAll には期限が無い。応答の無い接続で取り消しが効かないと、ここで待ち続ける)。
    /// </summary>
    internal IReadOnlyList<string> UnfinishedParts
    {
        get
        {
            var parts = new List<string>(2);
            if (_scan is { IsCompleted: false })
            {
                parts.Add("走査");
            }

            if (_confirm is { IsCompleted: false })
            {
                parts.Add("完成の個別確認");
            }

            if (_discovery is { IsCompleted: false })
            {
                parts.Add("新しい画像の名前の問い合わせ");
            }

            return parts;
        }
    }

    public async Task RunAsync(ISftpSession session, CancellationToken cancellationToken)
    {
        // 前の接続で答えを待っていた、変化の兆しの問い合わせは忘れる (新しい接続で、また問い合わせる。RemoteMonitor.EarlyScan.cs)。
        _signInFlight = null;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var scan = ScanLoopAsync(session, linked.Token);
        var confirm = ConfirmLoopAsync(session, linked.Token);
        var discovery = _fast.RunAsync(session, linked.Token);
        _scan = scan;
        _confirm = confirm;
        _discovery = discovery;

        // どれかが終わったら (接続断・キャンセル)、ほかも止めてから、先に終わったものの結果を返す。
        var first = await Task.WhenAny(scan, confirm, discovery).ConfigureAwait(false);
        linked.Cancel();
        try
        {
            await Task.WhenAll(scan, confirm, discovery).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // 後から止めた方の例外 (キャンセル) は捨てる。
        }

        await first.ConfigureAwait(false);
    }

    /// <summary>
    /// 保存先に届くか (届かなければ false)。指定があれば、走査のたびに確かめ、届かないときは
    /// <see cref="LocalDestinationUnavailableException"/> で走査をやめる。保存先が見えないまま走査を続けると、
    /// 「手元のファイルが無くなった」と取り違えるため。
    /// </summary>
    internal Func<bool>? DestinationReachable { get; init; }

    /// <summary>
    /// 見張りの記録。保存先だけの処理 (届くかの確認、訂正の一覧の書き直し) に印を付ける — 保存先 (NAS・共有) が固まったとき、
    /// 何も知らせが出ないまま走査が止まらないように。
    /// </summary>
    internal ActivityWatch? Watch { get; init; }

    private void EnsureDestinationReachable()
    {
        if (DestinationReachable is not { } reachable)
        {
            return;
        }

        bool ok;
        using (Watch?.Begin(ActivityStage.LocalCheck, "保存先", "保存先に届くかの確認"))
        {
            ok = reachable();
        }

        if (!ok)
        {
            throw new LocalDestinationUnavailableException("保存先に届きません (ドライブが外れているか、共有が切れています)。");
        }
    }

    private async Task ScanLoopAsync(ISftpSession session, CancellationToken cancellationToken)
    {
        // いつもの間隔の起点 (変化の兆しで早めずに始めた、最後の走査の終わり)。兆しで早めた走査の後も、次の走査を、この起点からの
        // いつもの間隔より遅らせない — 早めた走査の直後に同じ秒のうちにできた名前は、フォルダの更新日時では気付けないため (codex2 k7 A1)。
        var regularEnd = 0L;
        var early = false;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureDestinationReachable();

            var startedAt = _time.GetTimestamp();
            var completed = await ScanCoreAsync(session, cancellationToken).ConfigureAwait(false);
            var finishedAt = _time.GetTimestamp();
            var duration = _time.GetElapsedTime(startedAt, finishedAt);
            if (!early)
            {
                regularEnd = finishedAt;
            }

            early = false;

            // 次の走査までの待ちは、走査そのものの時間から決める。取得した後の内容の読み直しは、その待ちの中で行う
            // (読み直しに時間がかかっても、休みを延ばして新しい画像の発見を遅らせない)。
            var (normalWait, earlyWait) = ComputeWaits(duration, _options.ScanInterval, _tracker.CurrentStabilityInterval, _slowListing);
            normalWait = _fast.StretchWait(normalWait, duration);
            BeginAuxiliaryCounts();
            if (completed)
            {
                await RunAuxiliaryChecksAsync(session, cancellationToken).ConfigureAwait(false);
            }

            // 訂正の一覧の書き直しは、保存先だけの処理。一覧に失敗していても (リモートのフォルダが片付けられた後など) 行う。
            EnsureDestinationReachable();
            RetryLocalRecords();
            MirrorFolders();
            LogScanSummary(normalWait, Min(normalWait, earlyWait));

            // 変化の兆し (取得元・いちばん新しいサブフォルダの更新日時) を見たら、待ちを切り上げて走査する (RemoteMonitor.EarlyScan.cs)。
            // 早めるときも、走査の終わりから、直前の走査時間の半分と 0.5 秒の大きい方は空ける。早めた走査の後も、いつもの間隔の起点からの
            // 待ちが済んだら (上の空きは守って) 走査する。
            var signs = ChangeSignUsable(completed, duration);
            var floor = Max(ChangeSignMinimumWait, duration / 2);
            var nextSign = floor;
            var waited = _time.GetElapsedTime(finishedAt);
            while (true)
            {
                var target = _tracker.HasBulkConfirmationsPending() ? earlyWait : normalWait;
                var left = Min(target - waited, Max(target - _time.GetElapsedTime(regularEnd), floor - waited));
                if (left <= TimeSpan.Zero)
                {
                    break;
                }

                if (signs && waited >= nextSign)
                {
                    if (await FindChangeSignAsync(session, left, cancellationToken).ConfigureAwait(false) is { } where)
                    {
                        _log.Debug($"{where}の更新日時が変わったので、間隔を待たずに走査します (前の走査の終わりから {DiagnosticText.Ms(waited)})。");
                        early = true;
                        break;
                    }

                    waited = _time.GetElapsedTime(finishedAt);
                    nextSign = waited + ChangeSignPoll;
                    signs = !_changeSignOff;
                    continue;
                }

                var step = Min(left, ConfirmTick);
                if (signs)
                {
                    step = Min(step, Max(nextSign - waited, TimeSpan.FromMilliseconds(1)));
                }

                await Task.Delay(step, _time, cancellationToken).ConfigureAwait(false);
                waited = _time.GetElapsedTime(finishedAt);
            }
        }
    }

    /// <summary>
    /// 走査が終わってから次の走査を始めるまでの待ち時間 (ふつうのとき / 安定待ちが大量にあって早めるとき)。
    /// </summary>
    /// <remarks>
    /// 走査が長引いても重ねて始めず、直前の走査時間の半分は必ず空ける (サーバーへの負荷が全体の 2/3 を超えない)。
    /// この休みは、ふつうは 30 秒で頭打ちにする。一覧を作るのが遅いサーバーと判定したときは頭打ちにしない —
    /// 走査に数分かかるサーバーで 30 秒しか休まないと、ほぼ休みなく一覧を作らせ続けることになる。
    /// 早めるときも、設定した間隔の半分と上の休みよりは詰めない。したがって、走査時間が設定の間隔を超えているときは、
    /// 早めるときの待ちもふつうの待ち (= 上の休み) と同じになり、早まらない (特別な分岐は要らない)。
    /// </remarks>
    internal static (TimeSpan Normal, TimeSpan Early) ComputeWaits(TimeSpan duration, TimeSpan scanInterval, TimeSpan stability, bool slowListing)
    {
        var half = duration.Ticks / 2;
        var breather = TimeSpan.FromTicks(slowListing ? half : Math.Min(half, TimeSpan.FromSeconds(30).Ticks));
        var normal = Max(scanInterval - duration, breather);

        // 初回の走査などで安定待ちが大量にあるときは、次の走査を早めてまとめて確認する。
        // 早めるといっても、設定した間隔の半分よりは詰めない (走査の頻度が、設定から大きく外れないように)。
        var early = Max(Max(stability, breather), scanInterval / 2);
        return (normal, Min(normal, early));
    }

    /// <summary>
    /// 走査を 1 回行い、最後まで成功したら、続けて取得した後の内容の読み直しを行う (試験と、単発の呼び出し用)。
    /// </summary>
    internal async Task ScanOnceAsync(ISftpSession session, CancellationToken cancellationToken)
    {
        if (await ScanCoreAsync(session, cancellationToken).ConfigureAwait(false))
        {
            await RunAuxiliaryChecksAsync(session, cancellationToken).ConfigureAwait(false);
        }

        RetryLocalRecords();
        MirrorFolders();
    }

    /// <summary>
    /// 1 回の走査の後で、補助の確認 (取得した後の内容の読み直し、取り直しのための内容の見本) に使ってよい時間:
    /// 走査の間隔の半分か、10 秒の、小さい方。
    /// </summary>
    /// <remarks>
    /// 補助の確認は、一覧を読み終えた後、次の一覧の前に、同じ流れの中で行う。サーバーの応答が遅いと、ここで何十秒も待ってしまい、
    /// その間は新しい画像に気付けない。そこで、この時間を過ぎたら新しい読み取りを始めず、残りは次の走査の後へ回す
    /// (始めていた読み取りは、1 件ごとの期限まで待つ。途中で打ち切ると、遅いサーバーでは 1 件も終わらなくなるため)。
    /// どの回でも、それぞれ少なくとも 1 件は読むので、後回しが続いても止まりはしない。
    /// </remarks>
    internal static TimeSpan AuxiliaryBudget(TimeSpan scanInterval) =>
        Min(TimeSpan.FromTicks(Math.Max(1, scanInterval.Ticks / 2)), TimeSpan.FromSeconds(10));

    private bool _auxiliaryDeferLogged;

    /// <summary>走査の後の、補助の確認をまとめて行う (時間の予算の中で)。</summary>
    private async Task RunAuxiliaryChecksAsync(ISftpSession session, CancellationToken cancellationToken)
    {
        var begunAt = _time.GetTimestamp();
        var budget = AuxiliaryBudget(_options.ScanInterval);

        // 内容の読み直しに使うのは、予算の半分まで。残りは、取り直しのための見本に取っておく
        // (読み直しが早く済めば、その分も見本に使える)。
        var deferred = await RecheckContentsAsync(session, begunAt, budget / 2, cancellationToken).ConfigureAwait(false);
        StartAutoRefetches();
        deferred += await ProbeRefetchesAsync(session, begunAt, budget, cancellationToken).ConfigureAwait(false);
        Volatile.Write(ref _auxiliaryDeferred, deferred);
        _auxDeferredCount = deferred;
        _auxRan = _auxSame + _auxDifferent + _auxUnavailable + _auxProbes + deferred > 0;
        Interlocked.Exchange(ref _auxTicks, _time.GetElapsedTime(begunAt).Ticks);
        if (deferred > 0 && !_auxiliaryDeferLogged)
        {
            _auxiliaryDeferLogged = true;
            _log.Warn($"サーバーの応答が遅く、走査のたびに行う補助の確認 (取得した後の内容の読み直しなど) が {budget.TotalSeconds:0.#} 秒の枠に収まりません。"
                + "新しい画像の発見を遅らせないよう、残りは次の機会に回します (確かめ切れていない件数は、状況に出ます)。");
        }
    }

    /// <summary>補助の確認の 1 件を、いま始めてよいか (その回の 1 件目は、時間に関わらず始める)。</summary>
    private bool MayStartAuxiliary(ref int started, long begunAt, TimeSpan allowance) =>
        Interlocked.Increment(ref started) == 1 || _time.GetElapsedTime(begunAt) < allowance;

    private int _auxiliaryDeferred;

    /// <summary>
    /// 直近の走査の後の補助の確認 (取得した後の内容の読み直し、取り直しのための内容の見本) で、時間の予算を使い切ったために
    /// 次の機会へ回した件数 (回していなければ 0)。
    /// </summary>
    public int AuxiliaryChecksDeferred => Volatile.Read(ref _auxiliaryDeferred);

    private bool _correctionsUnwrittenLogged;

    /// <summary>
    /// 走査のたびの、保存先だけの後始末: 照合して採用した既存ファイルの知らせと、訂正の一覧に書けなかった差し替えの書き直し。
    /// サーバーには問い合わせない。入れ替えから手を引いた版 (pending) には触れない (自動では試し直さない)。
    /// </summary>
    private void RetryLocalRecords()
    {
        // 照合して採用した既存ファイルの知らせのうち、まだ出していない分 (まとめて 1 行)。
        if (_tracker.TakeAdoptionSummary() is { } adopted)
        {
            _log.Info(adopted.ToString());
        }

        if (_store is null)
        {
            return;
        }

        // 訂正の一覧の書き出しは、保存先が固まると戻らない。見張りに出す。
        using var activity = Watch?.Begin(ActivityStage.CorrectionRetry, "保存先", "訂正の一覧の書き直し");

        // 訂正の一覧に書けなかった差し替えを、書き直す (解析ソフトが一覧を開いていた、など)。
        _store.RetryUnwrittenCorrections();
        var unwritten = _store.UnwrittenCorrectionCount;
        if (unwritten > 0 && !_correctionsUnwrittenLogged)
        {
            _correctionsUnwrittenLogged = true;
            _log.Error($"要対応: 完成名を差し替えた {unwritten:N0} 件を、訂正の一覧 ({_store.CorrectionsPath}) に書けていません (ほかのプログラムが開いているか、保存先に書けません)。"
                + "解析の側には、差し替えたことが伝わっていません。書けるようになるまで、走査のたびに書き直します。");
        }
        else if (unwritten == 0 && _correctionsUnwrittenLogged)
        {
            _correctionsUnwrittenLogged = false;
            _log.Info("訂正の一覧に、書けていなかった差し替えを書きました。");
        }
    }

    /// <summary>
    /// 自動の取り直しで安定待ちにあるものについて、サーバー側の内容の見本 (先頭・中央・末尾) を読む。
    /// 待ちの始めと終わりの 2 回が同じであって初めて、書き終わったとみなす (大きさと日時が動かなくても、中身を書いている最中のことがある)。
    /// </summary>
    /// <remarks>
    /// 内容の読み直しと同じく、1 件ごとに期限を付け、時間切れと接続断以外の失敗は「読めなかった」として扱う
    /// (新しい画像の発見と転送を巻き添えにしない)。
    /// </remarks>
    /// <returns>時間の予算を使い切ったために、次の機会へ回した件数。</returns>
    private async Task<int> ProbeRefetchesAsync(ISftpSession session, long begunAt, TimeSpan allowance, CancellationToken cancellationToken)
    {
        // 自動の取り直しを止めていても、利用者が指示した取り直しのために読む (同じ確認を通す)。
        var tickets = _tracker.TakeRefetchProbes();
        if (tickets.Count == 0)
        {
            return 0;
        }

        var started = 0;
        var deferred = 0;
        await Parallel.ForEachAsync(
            tickets,
            new ParallelOptions { MaxDegreeOfParallelism = ContentRecheckConcurrency, CancellationToken = cancellationToken },
            async (ticket, token) =>
            {
                if (!MayStartAuxiliary(ref started, begunAt, allowance))
                {
                    // 時間の予算を使い切った。この見本は読まず、次の走査の後に回す (読めなかった、とは数えない)。
                    Interlocked.Increment(ref deferred);
                    return;
                }

                ContentSample[]? samples = null;
                using var limit = new CancellationTokenSource(ContentRecheckTimeout, _time);
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, limit.Token);
                try
                {
                    samples = await ReadSamplesAsync(session, ticket.File.Name, ticket.Size, linked.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    // この 1 件が期限を過ぎた。
                }
                catch (Exception ex) when (ex is not OperationCanceledException and not SftpConnectionLostException and not OutOfMemoryException)
                {
                    // 読めなかった。
                }

                Interlocked.Increment(ref _auxProbes);
                Report(ticket.File.Name, _tracker.ApplyRefetchProbe(ticket, samples));
            }).ConfigureAwait(false);
        return deferred;
    }

    /// <summary>サーバー側のファイルの、先頭・中央・末尾の見本を読む。読めなければ (短い・無い) null。</summary>
    private async Task<ContentSample[]?> ReadSamplesAsync(ISftpSession session, string name, long size, CancellationToken cancellationToken)
    {
        var ranges = ContentSampler.RangesFor(size);
        var data = await session.ReadRangesAsync(PathOf(name), ranges, cancellationToken).ConfigureAwait(false);
        if (data is null || data.Length != ranges.Length)
        {
            return null;
        }

        var samples = new ContentSample[ranges.Length];
        for (var i = 0; i < ranges.Length; i++)
        {
            if (data[i].Length != ranges[i].Length)
            {
                return null;
            }

            samples[i] = new ContentSample(ranges[i].Offset, ranges[i].Length, ContentSampler.HashOf(data[i]));
        }

        return samples;
    }

    private int _autoRefetchLogged;
    private int _revertLogged;

    /// <summary>
    /// 取得した後でサーバー側が変わったと分かったファイルのうち、自動の取り直しの時刻が来たものを、取り直しの経路へ入れる。
    /// 変化の検出 (一覧の見比べ、リンクの確かめ直し、内容の読み直し) が済んだ後で呼ぶ。
    /// </summary>
    private void StartAutoRefetches()
    {
        // 自動の取り直しを止めていても呼ぶ: 利用者が指示した取り直しを保留した知らせも、ここで受け取る
        // (止めているときは、始める予定が無いので、何も始まらない)。
        var batch = _tracker.StartDueAutoRefetches();
        foreach (var name in batch.Started)
        {
            const int Limit = 20;
            if (++_autoRefetchLogged <= Limit)
            {
                _log.Warn($"{name} を自動で取り直します (サーバー側が、取得した後で変わっていたため。書き終わったことを確かめてから転送し、古い方は消さずに退避します)。");
            }
            else if (_autoRefetchLogged == Limit + 1)
            {
                _log.Warn("自動で取り直すファイルが多いため、以降は取り直しの開始を個別に記録しません (結果は 1 件ずつ記録します)。");
            }
        }

        foreach (var name in batch.GivenUp)
        {
            _metrics.ErrorOccurred();
            _log.Error($"{name} は、自動で {FileStateTracker.AutoRefetchLimit} 回取り直した後も、サーバー側で変わり続けています。自動の取り直しをやめました (画面の「要確認」の一覧から、手動で取り直せます)。");
        }

        foreach (var name in batch.Reverted)
        {
            const int Limit = 20;
            if (++_revertLogged <= Limit)
            {
                _log.Info($"{name}: サーバー側が、取得したときの大きさと更新日時に戻ったので、取り直しを取りやめました (手元の版は、そのままです)。");
            }
            else if (_revertLogged == Limit + 1)
            {
                _log.Info("取り直しを取りやめたファイルが多いため、以降は個別に記録しません。");
            }
        }

        const int HeldLogLimit = 20;
        var heldLogged = 0;
        foreach (var (name, note) in batch.Held)
        {
            // 自動では置き換えなかった。理由を残し、利用者の確認に回す (一度に多いときは、先頭の分だけを 1 件ずつ記録する)。
            _metrics.ErrorOccurred();
            if (++heldLogged <= HeldLogLimit)
            {
                _log.Error($"要確認: {name} — {note}");
            }
        }

        if (heldLogged > HeldLogLimit)
        {
            _log.Error($"要確認: ほか {heldLogged - HeldLogLimit:N0} 件も、自動では置き換えていません (理由は、画面の「要確認」の一覧にあります)。");
        }

        if (batch.SuspendedCount > 0)
        {
            _metrics.ErrorOccurred();
            _log.Error($"自動の取り直しを止めました (この監視の間): {batch.SuspendReason}。全件を取り直すと、退避した古い版で保存先が大きく膨らむためです。"
                + $"まだ取り直していない {batch.SuspendedCount:N0} 件を含め、変わったファイルは画面の「要確認」の一覧に残っています。確認し、必要なら手動で取り直してください。");
        }
    }

    /// <summary>走査の本体 (一覧、リンク、種別不明の確認、走査の成功の記録まで)。</summary>
    /// <returns>最後まで成功したら true。</returns>
    private async Task<bool> ScanCoreAsync(ISftpSession session, CancellationToken cancellationToken)
    {
        long scanId;
        lock (_scanIdGate)
        {
            scanId = ++_scanId;
        }

        var startedAt = _time.GetTimestamp();
        var collected = _fast.WantsListingEntries ? new List<RemoteEntry>() : null;
        var listingTime = TimeSpan.Zero;

        // 走査のあいだ、自分の転送が動いていたか (一覧の時間が、回線の取り合いで延びていないかの材料)。
        var transferring = _tracker.GetCounts().Downloading > 0;
        var entries = 0;
        var matched = 0;
        var skippedLinks = 0;
        List<string>? skippedLinkNames = null;
        var linkCount = 0;
        var unresolvedLinks = 0;
        Dictionary<string, LinkResolutionTicket>? links = null;
        HashSet<string>? listedLinks = null;
        HashSet<string>? deferredLinks = null;
        SortedSet<string>? unknown = null;
        var listed = false;
        var listingDepth = 1;
        var unknownUntracked = 0;
        var unknownDeferred = 0;

        // 前の走査で控えた更新日時を捨てる (この走査の一覧で控え直す。走査と走査の間に、変化の兆しを見るため。RemoteMonitor.EarlyScan.cs)。
        BeginChangeSigns();

        // 「追跡を外したフォルダ」の印の、いまの通し番号 (この後で付いた印は、この走査の終わりには消さない)。BeginFolderSkip より前に控える。
        var dirtySeq = _tracker.DirtyFolderSeq;

        // 前の走査の間に追跡を外した名前の記録を捨てる (先に受けた一覧の守り。この走査の一覧は、どれもこの後に読み始める)。
        _tracker.BeginListing();
        var walk = new TreeWalk { Skip = BeginFolderSkip(scanId), ScanId = scanId };
        _metrics.ScanStarted();

        try
        {
            listingDepth = _fast.ListingDepth(ListingDepth, _profile.SlowListing);
            await foreach (var entry in ListTreeAsync(session, listingDepth, walk, cancellationToken).ConfigureAwait(false))
            {
                entries++;
                if (collected is not null && !entry.Name.Contains('/'))
                {
                    // 早く見つける仕組み (名前だけの一覧との照合) は、取得元の直下だけを相手にする。
                    collected.Add(entry);
                }

                if (entry.Kind == RemoteEntryKind.Symlink && _filter.IsMatch(entry.Name))
                {
                    if (IsFolderLink(entry.Name))
                    {
                        // 先がフォルダのリンク (少し前に確かめた)。ファイルとしては取得しない (読めないリンクにも、取らないリンクにも数えない)。
                        // 中へ入るかは、サブフォルダを歩く側が決める (FollowFolderSymlinks)。
                        continue;
                    }

                    if (_tracker.SeenAfterChange(entry.Name, scanId, walk.SeenSeq))
                    {
                        // 同時に読んで先に受けた一覧で、読み始めた後に追跡が変わった (転送を終えた、など)。リンクの項目は当てはめず、
                        // 名前が見えたことだけを使う (通常のファイルの Observe と同じ守り。codex2 f3 B)。リンクの数にも、同じ名前を確かめた印にも
                        // 入れない (同じ名前の項目が後に来たら、そちらで確かめる。ファイルのリンクを取らない設定でも、見えた印は付ける。codex2 f4 B)。
                        continue;
                    }

                    if (!_options.FollowSymlinks)
                    {
                        // 既定ではリンクは取らない。黙って無視せず、件数を数えて後で知らせる。
                        skippedLinks++;
                        if (_options.FollowFolderSymlinks)
                        {
                            // フォルダを指すリンクは、この走査の中で、サブフォルダを歩く側が先を調べる。フォルダと分かったら、数から外す
                            // (一覧を読み終えた後)。
                            (skippedLinkNames ??= []).Add(entry.Name);
                        }

                        continue;
                    }

                    // 同じ名前を二度問い合わせない。通常ファイルの完全な一覧属性があればそちらを採る。
                    if (_tracker.SawRegularFile(entry.Name, scanId) || !(listedLinks ??= new(StringComparer.Ordinal)).Add(entry.Name))
                    {
                        continue;
                    }

                    // 一覧で分かるのはリンクそのものの属性だけ。リンクの先の大きさと更新日時は、あとでまとめて問い合わせる。
                    // 転送待ち以降のものは、ここでは「見えた」とだけ記録する (取得済みのものは、一覧の後で選んで確かめ直す)。
                    matched++;
                    linkCount++;
                    _metrics.ScanProgressed(matched);
                    if (_tracker.DeferUnresolvedLink(entry.Name, scanId))
                    {
                        (deferredLinks ??= new(StringComparer.Ordinal)).Add(entry.Name);
                    }
                    else if (_tracker.DeferOldLink(entry.Name, scanId))
                    {
                        // リンクの先が、指定の日時より前と分かっている。間隔を空けて確かめ直す (毎回は問い合わせない)。
                    }
                    else if (_tracker.NoteLinkSeen(entry.Name, scanId, out var ticket, walk.SeenSeq))
                    {
                        (links ??= new(StringComparer.Ordinal)).Add(entry.Name, ticket);
                    }

                    continue;
                }

                // ディレクトリ、"." と ".."、対象外の名前は取らない。
                if (entry.Kind != RemoteEntryKind.File || !_filter.IsMatch(entry.Name))
                {
                    if (entry.Kind == RemoteEntryKind.Unknown && _filter.IsMatch(entry.Name) && !_knownFolders.Contains(entry.Name)
                        && listedLinks?.Contains(entry.Name) != true)
                    {
                        (unknown ??= new(StringComparer.Ordinal)).Add(entry.Name);
                        _tracker.MarkSeen(entry.Name, scanId);
                    }

                    continue;
                }

                if (listedLinks?.Remove(entry.Name) == true)
                {
                    links?.Remove(entry.Name);
                    deferredLinks?.Remove(entry.Name);
                    linkCount--;
                }
                else
                {
                    matched++;
                }

                _metrics.ScanProgressed(matched);
                // 同時に読んで先に受けた一覧の項目なら、サーバーで読み始めた時刻と、そのときの追跡の変更の通し番号を添える (RemoteMonitor.ReadAhead.cs)。
                Report(entry.Name, _tracker.Observe(entry, scanId, seenAt: walk.SeenAt, seenSeq: walk.SeenSeq));
            }

            listed = true;
            if (skippedLinkNames is not null)
            {
                // 先がフォルダと分かったリンクは、「取得していないリンク」に数えない (中へ入るかは、サブフォルダを歩く側が決める)。
                skippedLinks -= skippedLinkNames.Count(IsFolderLink);
            }

            // サブフォルダがあれば、一覧の時間は全部のフォルダを読んだ時間 (新しい画像に気付くまでの時間は、それで決まる)。
            listingTime = walk.Folders + walk.Skipped.Count > 0 ? _time.GetElapsedTime(startedAt) : session.LastListing?.Total ?? _time.GetElapsedTime(startedAt);
            ListingSucceeded(listingDepth);

            // 中を読めなかった・上限で入らなかった・フォルダか確かめられなかった項目の下の名前は、消えたとはみなさない。
            _tracker.KeepUnder([.. walk.Unreadable, .. walk.NotEntered, .. walk.Unsure], scanId);

            // 中身が変わっていないので中を読まなかったフォルダ (RemoteMonitor.FolderSkip.cs)。その下の名前は、前と同じに「見えた」扱いにし、
            // 対象の数にも入れる (走査のたびに、件数が増減して見えないように)。前に読んだとき一覧に無かった名前 (サーバーから消えた
            // 取得済みのもの) は、入れない。
            if (walk.Skipped.Count > 0)
            {
                var (keptNames, keptLinks) = _tracker.KeepUnder(LastReadOf(walk.Skipped), scanId);
                matched += keptNames;
                linkCount += keptLinks;
                _metrics.ScanProgressed(matched);
            }

            // 追跡を外した名前のあるフォルダ (毎回読ませている) のうち、この走査で中を読み直せたもの・もう無いものは、その扱いをやめる。
            if (_tracker.HasDirtyFolders)
            {
                _tracker.SettleDirtyFolders(
                    walk.Listed.Select(f => f.Folder),
                    [.. walk.Unreadable, .. walk.NotEntered, .. walk.Unsure, .. walk.Skipped.Select(f => f.Folder)],
                    dirtySeq);
            }

            EndFolderSkip(walk);

            // 一覧を最後まで読めた。中を読めた (前に読んで、変わっていない) サブフォルダを、保存先にも作る (空のフォルダも写す。走査の後の MirrorFolders)。
            _listedFolders = walk.Skipped.Count > 0 ? [.. walk.Listed, .. walk.Skipped] : walk.Listed;
            _seenFolders = walk.Seen;

            ReportFolderLimits(walk);
            if (unknown is { Count: > 0 })
            {
                // 一覧で種別を省く機器には LSTAT で確かめる (新着を先に、上限つきで)。
                var (probed, untracked, deferred) = await ProbeUnknownAsync(session, unknown, cancellationToken).ConfigureAwait(false);
                unknownDeferred = deferred;
                foreach (var (name, found) in probed)
                {
                    if (found is not { } entry || entry.Kind == RemoteEntryKind.Unknown)
                    {
                        continue;
                    }

                    unknown.Remove(name);
                    if (entry.Kind == RemoteEntryKind.Directory)
                    {
                        // 名前が対象の決まりに合うフォルダ (「*」のときの Run のフォルダなど)。次の走査から中へ入る。
                        _knownFolders.Add(name);
                    }
                    else if (entry.Kind == RemoteEntryKind.File)
                    {
                        matched++;
                        Report(name, _tracker.Observe(entry, scanId));
                    }
                    else if (entry.Kind == RemoteEntryKind.Symlink && _options.FollowSymlinks)
                    {
                        // 一覧のループの中のリンクと同じ扱い (同じ名前を二度問い合わせない、読めないものは間隔を空ける)。
                        if (!IsFolderLink(name) && (listedLinks ??= new(StringComparer.Ordinal)).Add(name))
                        {
                            matched++;
                            linkCount++;
                            if (_tracker.DeferUnresolvedLink(name, scanId))
                            {
                                (deferredLinks ??= new(StringComparer.Ordinal)).Add(name);
                            }
                            else if (_tracker.DeferOldLink(name, scanId))
                            {
                                // リンクの先が、指定の日時より前と分かっている。間隔を空けて確かめ直す。
                            }
                            else if (_tracker.NoteLinkSeen(name, scanId, out var ticket))
                            {
                                (links ??= new(StringComparer.Ordinal)).Add(name, ticket);
                            }
                        }
                    }
                    else if (entry.Kind == RemoteEntryKind.Symlink && !IsFolderLink(name))
                    {
                        skippedLinks++;
                    }
                }

                // 取得を保留しているのは、確かめた後も種別が分からず、追跡を始められていないものだけ
                // (追跡済みの名前は、一覧で種別が省かれていても取得の対象になっている)。
                unknownUntracked = untracked.Count(unknown.Contains);
                matched += unknown.Count;
                _metrics.ScanProgressed(matched);
            }

            unresolvedLinks = deferredLinks?.Count ?? 0;
            var early = links is not null && links.Count >= LinkConcurrency * 4
                ? _tracker.TakeLinkRechecks(scanId)
                : null;
            if (links is not null && early is { Count: > 0 })
            {
                // 長い初期走査でも、既に取得済みのリンクの確認には独立した少数の枠を残す。
                var recheckSlots = Math.Max(1, LinkConcurrency / 4);
                var rechecks = RecheckCompletedLinksAsync(session, early, recheckSlots, cancellationToken);
                var resolutions = ResolveLinksAsync(session, links.Values, LinkConcurrency - recheckSlots, cancellationToken);
                await Task.WhenAll(rechecks, resolutions).ConfigureAwait(false);
                unresolvedLinks += await resolutions.ConfigureAwait(false);
            }
            else
            {
                if (links is not null)
                {
                    unresolvedLinks += await ResolveLinksAsync(session, links.Values, LinkConcurrency, cancellationToken).ConfigureAwait(false);
                }

                // 確かめ直すかどうかは「この走査でリンクを数えたか」ではなく「追跡中のリンクがあるか」で決まる
                // (無ければ TakeLinkRechecks は何も選ばず、通常のファイルだけのフォルダでは何も問い合わせない)。
                // 一覧が種別を省く機器では、取得済みのリンクも種別不明として出るので、この走査で数えたリンクが 0 件でも確かめ直す。
                await RecheckCompletedLinksAsync(session, _tracker.TakeLinkRechecks(scanId), LinkConcurrency, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (RemoteNotFoundException ex)
        {
            // 取得元そのものが無い。同じ名前で作り直されたとき、前のフォルダの覚えを引き継がない。
            ResetFolderSkip();
            ScanFailed(RemoteDirectoryState.Missing, $"リモートディレクトリ {_remoteDirectory} がまだありません。現れるまで待ちます。", ex, scanId, _time.GetElapsedTime(startedAt));
            return false;
        }
        catch (RemoteAccessDeniedException ex)
        {
            ScanFailed(RemoteDirectoryState.AccessDenied, $"リモートディレクトリ {_remoteDirectory} を読む権限がありません。", ex, scanId, _time.GetElapsedTime(startedAt));
            return false;
        }
        catch (RemoteOperationException ex)
        {
            // 途中までの観測は活かすが、見えなかったファイルを「消えた」とはみなさない (CompleteScan を呼ばない)。
            if (!listed)
            {
                PipelineRaiseFailed();
            }

            _log.Debug($"走査 #{scanId}: 一覧の途中までに {DiagnosticText.Count(entries)} 項目を受け取っていた (一覧を読み終えた {DiagnosticText.YesNo(listed)}、深さ {listingDepth})");
            ScanFailed(RemoteDirectoryState.Failed, $"一覧取得に失敗しました: {ex.Message}", ex, scanId, _time.GetElapsedTime(startedAt));
            return false;
        }
        catch (SftpConnectionLostException ex) when (!listed)
        {
            // 一覧の途中で接続が切れた。上げた深さのせいかどうかは分からないが、疑わしいので設定値へ戻しておく。
            _log.Debug($"走査 #{scanId}: 一覧の途中で接続が使えなくなった ({DiagnosticText.Count(entries)} 項目を受け取った後、{DiagnosticText.Ms(_time.GetElapsedTime(startedAt))}、深さ {listingDepth}): {DiagnosticText.OneLine(ex.Message)}");
            PipelineRaiseFailed();
            ListingDropped(listingDepth);

            // サブフォルダの中を読んでいる途中だったなら、どのフォルダで切れたかを覚える (続けて切れるフォルダは、次から後回しにする)。
            // 同時に読んでいた一覧で切れたときは、どのフォルダのせいか決めない (Current は null。休みの間の、1 つずつの走査で数える)。
            NoteFolderDrop(walk.Current, scanId, walk.CurrentRotation);
            throw;
        }
        finally
        {
            // 同時に読んでいた一覧が残ったまま抜ける (例外・取り消し) なら、取り消して、終わるのを待つ (RemoteMonitor.ReadAhead.cs)。
            await EndReadAheadAsync(walk.Ahead, cancel: true).ConfigureAwait(false);
            walk.Ahead = null;
        }

        if (_store?.TakeHistoryProblem() is { } historyProblem)
        {
            _metrics.ErrorOccurred();
            _log.Error($"取得履歴を書き込めません ({historyProblem})。保存先の空き容量と書き込み権限を確認してください。");
        }

        SkippedSymlinks = skippedLinks;
        if (skippedLinks > 0 && !_skippedLinksLogged)
        {
            _skippedLinksLogged = true;
            _log.Warn($"対象の名前に合うシンボリックリンクが {skippedLinks:N0} 件ありますが、取得していません。リンクの先のファイルを取得するには、[設定] の「取得元と保存先」で「シンボリックリンクも取得する」を有効にしてください。");
        }

        Symlinks = linkCount;
        UnresolvedSymlinks = unresolvedLinks;

        // 作られたばかりで先がまだ無いリンクは、すぐに読めるようになる。何回か続けて読めないときだけ知らせる。
        _unresolvedStreak = unresolvedLinks > 0 ? _unresolvedStreak + 1 : 0;
        if (_unresolvedStreak == 3 && !_unresolvedLinksLogged)
        {
            _unresolvedLinksLogged = true;
            _log.Warn($"対象の名前に合うシンボリックリンクのうち {unresolvedLinks:N0} 件は、リンクの先を読めないか、先が通常のファイルではないため、取得していません (リンク切れなど)。");
        }

        UnknownEntries = unknownUntracked;
        UnknownDeferred = unknownDeferred;
        var unreadable = UnreadableOf(walk);
        UnreadableFolders = unreadable.Count;
        UnreadableFolderExample = unreadable.Count == 0 ? null : unreadable.Max(StringComparer.Ordinal);
        UnreadableFolderReasons = unreadable.Count == 0 ? []
            : [.. unreadable.OrderByDescending(static folder => folder, StringComparer.Ordinal).Take(UnreadableReasonsShown).Select(folder => $"{folder}: {UnreadableReason(folder, walk)}")];
        ReportUnknown(unknownUntracked, unknownDeferred);
        var gone = _tracker.CompleteScan(scanId, unknown);
        _lastFinishedScan = scanId;
        var duration = _time.GetElapsedTime(startedAt);
        // サブフォルダがあれば、サーバーの速さは、項目のいちばん多かった一覧で判定する (最後に読んだ小さなフォルダの計測で判定しない)。
        var measured = walk.Folders + walk.Skipped.Count > 0 ? walk.Largest : session.LastListing;
        _lastScan = new ScanNote(scanId, entries, matched, linkCount, unresolvedLinks, skippedLinks, unknownUntracked, unknownDeferred, gone,
            listingDepth, listingTime, duration, measured, transferring, walk.Folders, walk.Skipped.Count, walk.Skip?.Rotated ?? 0,
            walk.Skip?.OldestIdle ?? TimeSpan.Zero, walk.Together);
        _metrics.ScanSucceeded(duration, entries, matched);
        _metrics.PipelinedListing = session.LastListingWasPipelined;
        HadSuccessfulScan = true;
        UpdateServerProfile(measured, linkCount, duration, transferring || _tracker.GetCounts().Downloading > 0);

        // 「新しい画像の発見が遅れる」の判定に使う一覧の時間には、順繰りの読み直しの時間を入れない (読み直しは、読むと決めたフォルダを
        // 全部読んだ後に行う。入れると、省いて速くなった後も「一覧に時間がかかっている」の注意が消えない)。
        var discoveryTime = Max(TimeSpan.Zero, listingTime - (walk.Skip?.RotationSpent ?? TimeSpan.Zero));
        _fast.ListingCompleted(collected, discoveryTime, walk.Folders + walk.Skipped.Count + walk.Unreadable.Count + walk.NotEntered.Count + walk.Unsure.Count > 0 || _knownFolders.Count > 0);

        if (DirectoryState != RemoteDirectoryState.Ok)
        {
            if (DirectoryState is RemoteDirectoryState.Missing or RemoteDirectoryState.AccessDenied or RemoteDirectoryState.Failed)
            {
                _log.Info($"リモートディレクトリ {_remoteDirectory} を読めるようになりました。");
            }

            DirectoryState = RemoteDirectoryState.Ok;
            _lastReportedState = RemoteDirectoryState.Ok;
        }

        if (!_firstScanLogged)
        {
            _firstScanLogged = true;
            var counts = _tracker.GetCounts();
            var mode = session.LastListingWasPipelined ? $"先行発行 (上限 {_options.ListPipelineDepth})" : "逐次";
            var linkNote = linkCount > 0 ? $"、うちシンボリックリンク {linkCount:N0} 件" : string.Empty;
            var folderNote = walk.Folders > 0 ? $"、サブフォルダ {walk.Folders:N0} 個を含む" : string.Empty;
            _log.Info($"最初の走査が終わりました: 対象 {matched:N0} 件 (全 {entries:N0} 項目{linkNote}{folderNote})、{duration.TotalSeconds:F2} 秒、一覧取得は{mode}。取得済み {counts.Completed:N0} 件、未取得 {counts.Pending:N0} 件。");
            if (_tracker.ModifiedSinceUtc is { } since)
            {
                _log.Info($"更新日時が指定の日時 ({ModifiedSince.Text(since)}) より前のファイル {counts.OlderThanSince:N0} 件は、取得していません (設定の「指定した日時以降のファイルだけ取得する」)。");
            }
            if (linkCount > 0)
            {
                _log.Info("シンボリックリンクは、リンクの先のファイルを取得します。リンクの先の大きさと更新日時は 1 件ずつ問い合わせるので、最初の走査には件数に応じた時間がかかります。");
            }
            if (counts.AdoptedWithoutHistory > 0)
            {
                _log.Warn($"履歴に無い既存ファイル {counts.AdoptedWithoutHistory:N0} 件を、名前・サイズ・更新日時の一致を根拠に取得済みとして扱いました (中身は未検証)。");
            }

            if (counts.NeedsAttention > 0)
            {
                _log.Warn($"要確認のファイルが {counts.NeedsAttention:N0} 件あります。画面の「要確認」で理由を確認してください。");
            }
        }

        if (gone > 0)
        {
            _log.Info($"リモートから消えた未取得ファイル {gone:N0} 件の追跡をやめました。");
        }

        return true;
    }

    /// <summary>種別不明の名前を個別に確かめる時間の区切り。走査 1 回が、設定した間隔を大きく超えて長引かないようにする。</summary>
    private TimeSpan UnknownProbeTimeBox =>
        Max(TimeSpan.FromSeconds(2), Min(_options.ScanInterval, TimeSpan.FromSeconds(30)));

    /// <summary>
    /// 一覧で種別の分からなかった名前を、LSTAT で個別に確かめる。全件を毎回は確かめられないので、順番を付けて上限まで問い合わせる:
    /// <list type="number">
    /// <item>追跡していない、まだ一度も確かめていない名前 (新着の候補) — 最優先。名前順。</item>
    /// <item>完成の確認を待っている名前 (安定待ち) — 次。前回の続きから順繰り。</item>
    /// <item>それ以外 (取得済み・転送待ち、確かめても種別が分からなかった・対象でなかった名前、リンクと分かっている名前) — 残りの枠で、前回の続きから順繰り。</item>
    /// </list>
    /// </summary>
    /// <remarks>
    /// 前に確かめて種別が分かっている名前は、確かめなかった走査でもその種別で扱う (結果に含めて返す):
    /// リンクは、種別の分かる一覧に出たリンクと同じ経路へ流す (先の属性は STAT で取るので、LSTAT を毎回は要らない)。
    /// フォルダなどは対象から外す。種別が後で変わっていても、順繰りの確かめ直しで気付く。
    /// 取得済みの名前まで同じ順番で回すと、新着が初めて確かめられるまで「種別不明の総数 ÷ 枠」回の走査がかかり、
    /// 件数が増えるほど遅れる。新着を先にすれば、新着が枠を超えない限り、次の走査で確かめられる。
    /// 上限は件数 (<see cref="UnknownProbeLimit"/>) と時間 (<see cref="UnknownProbeTimeBox"/>) の両方で掛ける。
    /// 時間の区切りを過ぎたら新しい問い合わせを出さず、残りは次の走査へ回す。
    /// </remarks>
    /// <returns>
    /// Probed: 確かめた名前と結果 (読めなかった・無かったものは null)。前に分かった種別で扱う名前も、種別だけを入れて含める。
    /// Untracked: 追跡していなかった名前。
    /// Deferred: 上限か時間の区切りのために確かめられなかった、新着の候補と確認待ちの件数。
    /// </returns>
    private async Task<(List<(string Name, RemoteEntry? Entry)> Probed, HashSet<string> Untracked, int Deferred)> ProbeUnknownAsync(
        ISftpSession session, SortedSet<string> unknown, CancellationToken cancellationToken)
    {
        // もう一覧に種別不明として出ていない名前 (消えた・種別が分かるようになった) は忘れる。次に現れたら新着として扱う。
        foreach (var gone in _probedUnknown.Keys.Where(name => !unknown.Contains(name)).ToArray())
        {
            _probedUnknown.Remove(gone);
        }

        var untracked = new HashSet<string>(StringComparer.Ordinal);
        var fresh = new List<string>();
        var waiting = new List<string>();
        var rest = new List<string>();
        foreach (var name in unknown)
        {
            var priority = _tracker.UnknownProbePriority(name);
            if (priority == 0)
            {
                untracked.Add(name);
            }

            // サブフォルダの中の名前 (取得元からの相対パス) は、'/' で区切った 1 つずつがパスの一部にできる名前なら問い合わせる。
            if (!name.Split('/').All(RemoteFolders.IsFolderName))
            {
                // パスとして問い合わせられない名前。確かめずに保留のままにする。
                continue;
            }

            var probedBefore = _probedUnknown.TryGetValue(name, out var knownKind);
            if (probedBefore && knownKind == RemoteEntryKind.Symlink && _options.FollowSymlinks)
            {
                // リンクと分かっている。先の属性は STAT で取るので、LSTAT は種別の確かめ直し (順繰り) だけでよい。
                rest.Add(name);
            }
            else if (priority == 1)
            {
                waiting.Add(name);
            }
            else if (priority == 0 && (!probedBefore || knownKind == RemoteEntryKind.File))
            {
                // まだ確かめていない名前。通常ファイルと分かっていたのに追跡から外れた名前 (一度消えた) も、すぐ確かめ直す。
                fresh.Add(name);
            }
            else
            {
                rest.Add(name);
            }
        }

        var rotation = Math.Clamp(UnknownProbeLimit - fresh.Count - waiting.Count, UnknownRotationMin, UnknownRotationMax);
        var urgent = UnknownProbeLimit - rotation;
        var batch = new List<string>(Math.Min(UnknownProbeLimit, unknown.Count));
        batch.AddRange(fresh.Take(urgent));
        var freshTaken = batch.Count;
        batch.AddRange(Rotate(waiting, _lastWaitingProbe).Take(urgent - freshTaken));
        var urgentTaken = batch.Count;
        batch.AddRange(Rotate(rest, _lastUnknownProbe).Take(rotation));

        var results = new RemoteEntry?[batch.Count];
        var done = new bool[batch.Count];
        var begunAt = _time.GetTimestamp();
        var timeBox = UnknownProbeTimeBox;
        await Parallel.ForEachAsync(
            Enumerable.Range(0, batch.Count),
            new ParallelOptions { MaxDegreeOfParallelism = LinkConcurrency, CancellationToken = cancellationToken },
            async (index, token) =>
            {
                if (_time.GetElapsedTime(begunAt) >= timeBox)
                {
                    // 時間の区切りを過ぎた。新しい問い合わせは出さない (残りは次の走査で)。
                    return;
                }

                try
                {
                    // 名前は、問い合わせた名前 (サブフォルダの中なら相対パス) にそろえる (サーバーの答えはファイル名だけ)。
                    results[index] = await session.GetAttributesAsync(PathOf(batch[index]), token).ConfigureAwait(false) is { } answer
                        ? answer with { Name = batch[index] }
                        : null;
                }
                catch (Exception ex) when (ex is RemoteOperationException or RemoteAccessDeniedException or RemoteNotFoundException)
                {
                    // 1 件を読めなくても走査全体は失敗にしない。種別不明のまま残り、順繰りの枠でまた確かめる。
                }

                done[index] = true;
            }).ConfigureAwait(false);

        var probed = new List<(string Name, RemoteEntry? Entry)>(batch.Count);
        var answered = new HashSet<string>(StringComparer.Ordinal);
        var urgentDone = 0;
        for (var i = 0; i < batch.Count; i++)
        {
            if (!done[i])
            {
                continue;
            }

            var name = batch[i];
            probed.Add((name, results[i]));
            if (results[i] is { Kind: not RemoteEntryKind.Unknown } found)
            {
                _probedUnknown[name] = found.Kind;
                answered.Add(name);
            }
            else
            {
                // 読めなかった・分からなかった。前に分かった種別があれば、それは捨てない (一時的な失敗で忘れない)。
                _probedUnknown.TryAdd(name, RemoteEntryKind.Unknown);
            }

            if (i < urgentTaken)
            {
                urgentDone++;
                if (i >= freshTaken)
                {
                    _lastWaitingProbe = name;
                }
            }
            else
            {
                _lastUnknownProbe = name;
            }
        }

        // この走査で答えを得られなかった名前のうち、前に種別が分かっているものは、その種別で扱う。
        foreach (var name in rest)
        {
            if (answered.Contains(name) || !_probedUnknown.TryGetValue(name, out var kind))
            {
                continue;
            }

            if (kind == RemoteEntryKind.Symlink
                || (kind is RemoteEntryKind.Directory or RemoteEntryKind.Other && untracked.Contains(name)))
            {
                probed.Add((name, new RemoteEntry(name, -1, DateTime.MinValue, kind)));
            }
        }

        return (probed, untracked, fresh.Count + waiting.Count - urgentDone);
    }

    /// <summary>名前順の並びを、前回最後に確かめた名前の次から始まるように回す (先頭の同じ名前だけを毎回調べないため)。</summary>
    private static IEnumerable<string> Rotate(List<string> names, string? last) =>
        last is null
            ? names
            : names.Where(n => string.CompareOrdinal(n, last) > 0).Concat(names.Where(n => string.CompareOrdinal(n, last) <= 0));

    /// <summary>種別不明のために保留しているもの・確かめ切れていないものを知らせる。解消するまで、間隔を空けて繰り返す。</summary>
    private void ReportUnknown(int untracked, int deferred)
    {
        if (untracked == 0 && deferred == 0)
        {
            // 解消した。次に現れたときは、間隔を待たずにすぐ知らせる。
            _unknownLogged = false;
            return;
        }

        var now = _time.GetTimestamp();
        if (_unknownLogged && _time.GetElapsedTime(_unknownLoggedAt, now) < UnknownLogInterval)
        {
            return;
        }

        _unknownLogged = true;
        _unknownLoggedAt = now;
        var message = untracked > 0
            ? $"対象のうち種別または属性が不明なものが {untracked:N0} 件あります。個別に確認できるまで取得を保留します。"
            : "一覧に種別または属性が含まれない対象を、個別に確認しています。";
        if (deferred > 0)
        {
            message += $" {deferred:N0} 件は、1 回の走査で個別に確認する上限 ({UnknownProbeLimit:N0} 件・{UnknownProbeTimeBox.TotalSeconds:F0} 秒) を超えたため、次の走査以降に順に確認します (その分、取得が遅れます)。";
        }

        _log.Warn(message);
    }

    /// <summary>
    /// まだ取得していないリンクについて、リンクの先の属性をまとめて問い合わせ、観測として反映する。
    /// 1 件ずつの問い合わせになるので、同時に何本か並べて往復遅延の影響を抑える。
    /// </summary>
    /// <returns>先を読めなかった・通常のファイルではなかったリンクの件数。</returns>
    private async Task<int> ResolveLinksAsync(ISftpSession session, IReadOnlyCollection<LinkResolutionTicket> links, int concurrency, CancellationToken cancellationToken)
    {
        var unresolved = 0;
        await Parallel.ForEachAsync(
            links,
            new ParallelOptions { MaxDegreeOfParallelism = concurrency, CancellationToken = cancellationToken },
            async (ticket, token) =>
            {
                RemoteEntry? target;
                try
                {
                    target = await session.GetTargetAttributesAsync(PathOf(ticket.Name), token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is RemoteAccessDeniedException or RemoteOperationException)
                {
                    target = null;
                }

                if (target is { Kind: RemoteEntryKind.Directory or RemoteEntryKind.Other }
                    && (ticket.File is null || (_options.FollowFolderSymlinks && target.Value.Kind == RemoteEntryKind.Directory)))
                {
                    // 先がフォルダ (など、ファイルでないもの) のリンク。「*」では、こうしたリンクの名前も対象の決まりに合う。
                    // 中へは入らない (これまでどおり)。読めないリンクには数えず、しばらくは確かめ直さない。
                    // フォルダのリンクの中も取得する設定のときは、ファイルを指していたリンク (完成の確認を待っている) がフォルダを指すように
                    // なったときも、フォルダのリンクとして扱う (次の走査から、中へ入るかを確かめる。codex2 k2 A5)。
                    NoteFolderLink(ticket.Name, target.Value.Kind);
                    return;
                }

                var outcome = _tracker.ApplyLinkResolution(ticket, target, out var failed);
                Report(ticket.Name, outcome);
                if (failed)
                {
                    Interlocked.Increment(ref unresolved);
                }
            }).ConfigureAwait(false);
        return unresolved;
    }

    private int LinkConcurrency => Math.Max(ConfirmConcurrency, _options.ListPipelineDepth);

    /// <summary>
    /// 取得済みのリンクのうち、状態管理が選んだもの (直近のもの・予定の来たもの・順繰りの分) について、
    /// リンクの先を問い合わせ直し、取得したときから変わっていないかを確かめる。
    /// </summary>
    private async Task RecheckCompletedLinksAsync(ISftpSession session, IReadOnlyList<LinkRecheckTicket> tickets, int concurrency, CancellationToken cancellationToken)
    {
        if (tickets.Count == 0)
        {
            return;
        }

        await Parallel.ForEachAsync(
            tickets,
            new ParallelOptions { MaxDegreeOfParallelism = concurrency, CancellationToken = cancellationToken },
            async (ticket, token) =>
            {
                RemoteEntry? target;
                try
                {
                    target = await session.GetTargetAttributesAsync(PathOf(ticket.File.Name), token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is RemoteAccessDeniedException or RemoteOperationException)
                {
                    // 一件の失敗を記録し、次回はほかのリンクに枠を渡す。
                    target = null;
                }

                if (_options.FollowFolderSymlinks && target is { Kind: RemoteEntryKind.Directory })
                {
                    // 取得済みのリンクが、いまはフォルダを指している。フォルダのリンクとして扱う (次の走査から、中へ入るかを確かめる)。
                    // 取得済みのファイルは、そのまま残す (サーバーから消えたファイルと同じ扱い)。
                    NoteFolderLink(ticket.File.Name, RemoteEntryKind.Directory);
                }

                Report(ticket.File.Name, _tracker.ApplyLinkRecheck(ticket, target is { Kind: RemoteEntryKind.File } ? target : null));
            }).ConfigureAwait(false);
    }

    private void ScanFailed(RemoteDirectoryState state, string message, Exception? cause = null, long scanId = 0, TimeSpan duration = default)
    {
        _log.Debug($"走査 #{scanId} が失敗: {message} ({(cause is null ? "例外なし" : DiagnosticText.Kind(cause))}、{DiagnosticText.Ms(duration)}、同じ状態の続き {DiagnosticText.YesNo(_lastReportedState == state)})");
        _metrics.ScanFailed();
        DirectoryState = state;
        if (_lastReportedState != state)
        {
            // 同じ状態が続く間は、走査のたびに同じ警告を繰り返さない。
            _lastReportedState = state;
            _log.Warn(message);
        }
    }

    private void Report(string name, ObserveOutcome outcome)
    {
        const int Limit = 20;
        CountOutcome(outcome);
        switch (outcome)
        {
            case ObserveOutcome.NeedsAttention:
                _metrics.ErrorOccurred();
                if (++_attentionLogged <= Limit)
                {
                    _log.Warn($"要確認: {name} — 画面の「要確認」で理由を確認してください。");
                }
                else if (_attentionLogged == Limit + 1)
                {
                    _log.Warn("要確認のファイルが多いため、以降は個別に記録しません。");
                }

                break;

            case ObserveOutcome.ChangedAfterCompletion:
                if (++_changedLogged <= Limit)
                {
                    _log.Warn(_options.AutoRefetchChanged
                        ? $"取得済みの {name} が、リモートで後から変わっています。"
                        : $"取得済みの {name} が、リモートで後から変わっています (再取得はしません)。");
                }
                else if (_changedLogged == Limit + 1)
                {
                    _log.Warn("取得後に変わったファイルが多いため、以降は個別に記録しません。");
                }

                break;

            case ObserveOutcome.ContentChangedAfterCompletion:
                if (++_changedLogged <= Limit)
                {
                    _log.Warn(_options.AutoRefetchChanged
                        ? $"取得済みの {name} の内容が、リモートで後から変わっています (大きさと更新日時は同じまま。書き込みの途中を取得した恐れがあります)。"
                        : $"取得済みの {name} の内容が、リモートで後から変わっています (大きさと更新日時は同じまま。書き込みの途中を取得した恐れがあります。再取得はしません)。");
                }
                else if (_changedLogged == Limit + 1)
                {
                    _log.Warn("取得後に変わったファイルが多いため、以降は個別に記録しません。");
                }

                break;
        }
    }

    private const int ContentRecheckConcurrency = 4;

    /// <summary>内容の読み直し 1 件にかけてよい時間。過ぎたら「比べられなかった」として打ち切る。</summary>
    internal static readonly TimeSpan ContentRecheckTimeout = TimeSpan.FromSeconds(10);

    private long _contentRecheckTicks;
    private int _contentAbandonedLogged;
    private long _contentRecheckMaxTicks;

    /// <summary>直近の内容の読み直しにかかった時間 (走査時間には含めない)。まだ行っていなければ null。</summary>
    public TimeSpan? LastContentRecheckDuration =>
        Interlocked.Read(ref _contentRecheckTicks) is var ticks and > 0 ? TimeSpan.FromTicks(ticks) : null;

    /// <summary>この監視の中で、内容の読み直しにかかった時間の最大 (1 回の走査ぶん)。</summary>
    public TimeSpan MaxContentRecheckDuration => TimeSpan.FromTicks(Interlocked.Read(ref _contentRecheckMaxTicks));

    /// <summary>
    /// この実行で取得したファイルのうち、状態管理が選んだもの (予定の来たもの、上限つき) について、リモートの先頭・中央・末尾
    /// (各 4 KiB) を読み、転送したときに取っておいた見本のハッシュと比べる。違っていれば「取得した後で内容が変わった」として知らせる。
    /// </summary>
    /// <remarks>
    /// 最終サイズを先に確保してから中身を書く方式では、大きさも更新日時も変わらないまま中身だけが後から埋まることがある。
    /// 比べる相手は転送したときの内容で、手元の完成ファイルは読まない (解析ソフトや利用者が手元を書き換えても、誤って知らせない)。
    /// 画像の形式は見ない。比べられなかったとき (リモートを読めない・無い) は、変わったとは扱わない。
    /// 1 件あたりの要求は 6 往復 (OPEN、FSTAT、READ × 3、CLOSE)。同時 4 本なので、1 走査の上限 32 件で 48 往復ぶんの時間になる。
    /// <para>
    /// 走査の成功を記録した後に行う。読み直しは「取得済みのものの念のための確認」であり、これがうまくいかなくても、
    /// 新しい画像の発見と転送を止めてはならない。そこで、1 件ごとに期限 (<see cref="ContentRecheckTimeout"/>) を付け、
    /// 時間切れと、本当の接続断以外の失敗は、すべて「比べられなかった」として扱う — 走査の成否にも、接続にも、進行中の転送にも
    /// 影響させない。かかった時間は、走査時間とは別に計測する。
    /// </para>
    /// </remarks>
    /// <returns>時間の予算を使い切ったために、次の機会へ回した件数。</returns>
    private async Task<int> RecheckContentsAsync(ISftpSession session, long begunAt, TimeSpan allowance, CancellationToken cancellationToken)
    {
        var deferred = 0;
        var tickets = _tracker.TakeContentRechecks();
        if (tickets.Count > 0)
        {
            var started = 0;
            await Parallel.ForEachAsync(
                tickets,
                new ParallelOptions { MaxDegreeOfParallelism = ContentRecheckConcurrency, CancellationToken = cancellationToken },
                async (ticket, token) =>
                {
                    if (!MayStartAuxiliary(ref started, begunAt, allowance))
                    {
                        // 時間の予算を使い切った。この 1 件は読まず、次の走査の後に回す (比べられなかった、とは数えない)。
                        Interlocked.Increment(ref deferred);
                        return;
                    }

                    ContentComparison result;
                    using var limit = new CancellationTokenSource(ContentRecheckTimeout, _time);
                    using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, limit.Token);
                    try
                    {
                        result = await CompareSamplesAsync(session, ticket, linked.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested)
                    {
                        // この 1 件が期限を過ぎた (停止や走査全体の中断ではない)。
                        result = ContentComparison.Unavailable;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException and not SftpConnectionLostException and not OutOfMemoryException)
                    {
                        // 想定していない失敗も、読み直しの 1 件が比べられなかっただけとして扱う。
                        result = ContentComparison.Unavailable;
                    }

                    switch (result)
                    {
                        case ContentComparison.Same:
                            Interlocked.Increment(ref _auxSame);
                            break;
                        case ContentComparison.Different:
                            Interlocked.Increment(ref _auxDifferent);
                            _log.Debug($"内容の読み直しで違いを見つけた: {ticket.File.Name} (先頭・中央・末尾の見本のどれかのハッシュが、転送したときと違う)");
                            break;
                        default:
                            Interlocked.Increment(ref _auxUnavailable);
                            break;
                    }

                    Report(ticket.File.Name, _tracker.ApplyContentRecheck(ticket, result, out var abandoned));
                    if (abandoned)
                    {
                        Interlocked.Increment(ref _auxAbandoned);
                        // あきらめたことを記録する (黙ってやめない)。件数が多いときは、個別には繰り返さない。
                        var count = Interlocked.Increment(ref _contentAbandonedLogged);
                        if (count <= 20)
                        {
                            _log.Warn($"{ticket.File.Name} は、リモートの内容を {FileStateTracker.ContentRecheckAttempts} 回続けて読めなかったため、取得した後の内容の読み直しをあきらめました (変わったとは扱っていません)。");
                        }
                        else if (count == 21)
                        {
                            _log.Warn("内容の読み直しをあきらめたファイルが多いため、以降は個別に記録しません。");
                        }
                    }
                }).ConfigureAwait(false);

            var spent = Math.Max(1, _time.GetElapsedTime(begunAt).Ticks);
            Interlocked.Exchange(ref _contentRecheckTicks, spent);
            if (spent > Interlocked.Read(ref _contentRecheckMaxTicks))
            {
                Interlocked.Exchange(ref _contentRecheckMaxTicks, spent);
            }
        }

        var stability = _tracker.CurrentStabilityInterval;
        if (stability > _reportedStability)
        {
            // 延ばしたことと理由を、延ばすたびに 1 回ずつ知らせる。
            var changed = _tracker.GetCounts().ContentChangesDetected;
            _log.Warn($"取得した後で内容が変わったファイルが {changed:N0} 件ありました。このサーバーは、大きさが確定して見えても書き込みが続いていることがあるので、"
                + $"以後の安定待ちを {_reportedStability.TotalSeconds:0.#} 秒から {stability.TotalSeconds:0.#} 秒へ自動で延ばしました (新しい画像の取得は、その分だけ遅れます)。");
            _reportedStability = stability;
            _stabilityNote = $"取得後に変化した画像があったため、取得前の待ち時間を {stability.TotalSeconds:0.#} 秒に延ばしています";
        }

        if (!_contentDropsLogged && _tracker.ContentRechecksDropped > 0)
        {
            _contentDropsLogged = true;
            _log.Warn("取得が速く、取得した後の内容の読み直しが追いつきません。リモートの更新日時が新しいものを優先し、古いものの読み直しは省いています。");
        }

        return deferred;
    }

    private async Task<ContentComparison> CompareSamplesAsync(ISftpSession session, ContentRecheckTicket ticket, CancellationToken cancellationToken)
    {
        var ranges = new (long Offset, int Length)[ticket.Samples.Count];
        for (var i = 0; i < ranges.Length; i++)
        {
            ranges[i] = (ticket.Samples[i].Offset, ticket.Samples[i].Length);
        }

        byte[][]? remote;
        try
        {
            remote = await session.ReadRangesAsync(PathOf(ticket.File.Name), ranges, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is RemoteAccessDeniedException or RemoteOperationException or RemoteNotFoundException)
        {
            // 読めなかった。変わったとも変わっていないとも言えない。
            return ContentComparison.Unavailable;
        }

        if (remote is null || remote.Length != ranges.Length)
        {
            return ContentComparison.Unavailable;
        }

        for (var i = 0; i < ranges.Length; i++)
        {
            if (remote[i].Length != ranges[i].Length)
            {
                // 短くなった (途中までしか読めない)。大きさの変化は、一覧やリンクの確かめ直しの側で拾う。
                return ContentComparison.Unavailable;
            }
        }

        for (var i = 0; i < ranges.Length; i++)
        {
            if (!string.Equals(ContentSampler.HashOf(remote[i]), ticket.Samples[i].Hash, StringComparison.Ordinal))
            {
                return ContentComparison.Different;
            }
        }

        return ContentComparison.Same;
    }

    private TimeSpan? _roundTrip;
    private ServerProfile _profile = ServerProfile.Classify(null, null);
    private ServerProfileKind? _loggedKind;
    private volatile string? _profileText;

    // 性質ごとの「2 回続いたら採用」: いま採用している値と、それと違う観測が続いた回数。
    private bool _slowConfirmed;
    private int _slowStreak;
    private bool _smallConfirmed;
    private int _smallStreak;

    /// <summary>判定を変えるのに必要な、同じ観測が続く回数。</summary>
    internal const int ProfileConfirmations = 2;

    /// <summary>サーバーの判定 (直近の走査までの計測による)。1 行の文。まだ計測が無ければ null。</summary>
    public string? ServerProfileText => _profileText;

    /// <summary>いま採用しているサーバーの判定。</summary>
    internal ServerProfile Profile => _profile;

    /// <summary>
    /// 走査が最後まで終わるたびに、一覧取得の計測からサーバーを判定し直す。
    /// 最初の走査の後と、判定が変わったときにログへ出す。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 「時間がかかっている」「少しずつしか返さない」は、同じ観測が <see cref="ProfileConfirmations"/> 回続いて初めて採用し、
    /// 取り下げるときも同じだけ続くのを待つ。最初の走査はサーバー側のキャッシュが冷えていて遅いことが多く、1 回だけで調整に入ると
    /// 外れやすい。境目の近くで判定と調整が行き来するのも防ぐ。
    /// </para>
    /// <para>
    /// 「時間がかかっている」は、自分の転送で回線が埋まっているだけのときにも出うる。そこで、走査のあいだ転送が動いていて、
    /// しかもその走査の往復時間がふだん (走査をまたいだ最小値) より大きく延びていたときは、その 1 回を「かかっている」の根拠に数えない。
    /// それでも回線の混雑と見分けきれないので、文言は断定しない。
    /// </para>
    /// <para>往復時間の基準は、走査をまたいだ最小値 (たまたま遅れた 1 回に引きずられない)。</para>
    /// </remarks>
    private void UpdateServerProfile(ListingMeasurement? listing, int links, TimeSpan scanDuration, bool transferring)
    {
        if (listing is null)
        {
            // 計測を持たない接続、または今回の一覧の計測が無い。判定はそのままにする。
            return;
        }

        if (listing.OpenRoundTrip is { } open && (_roundTrip is not { } best || open < best))
        {
            _roundTrip = open;
        }

        var raw = ServerProfile.Classify(listing, _roundTrip);
        Confirm(ref _smallConfirmed, ref _smallStreak, raw.SmallBatches);
        if (!(raw.SlowListing && transferring && IsCongested(listing.OpenRoundTrip, _roundTrip)))
        {
            Confirm(ref _slowConfirmed, ref _slowStreak, raw.SlowListing);
        }

        _profile = raw.WithConfirmed(_slowConfirmed, _smallConfirmed);

        // 時間がかかっているときは、新しい画像が見つかるまでの時間の見積もりを添える:
        // 次の走査が始まるまで (走査時間の 1.5 倍か設定の間隔の長い方) と、その走査が一覧を読み終えるまで。
        TimeSpan? discovery = _profile.SlowListing
            ? Max(_options.ScanInterval, scanDuration + (scanDuration / 2)) + scanDuration
            : null;
        var text = _profile.Describe(links, discovery);

        // まだ採用していない観測があれば、そのことも添える (数字と判定が食い違って見えないように)。
        var pending = raw.SlowListing && !_slowConfirmed ? "一覧の取得に時間がかかりました"
            : raw.SmallBatches && !_smallConfirmed ? "サーバーが少しずつしか返しませんでした"
            : null;
        if (pending is not null)
        {
            text += $" [今回の走査では{pending}。続けて同じなら、判定を変えます]";
        }

        _profileText = text;
        ApplyProfileAdjustments();
        if (_loggedKind != _profile.Kind)
        {
            _loggedKind = _profile.Kind;
            if (_profile.Kind is ServerProfileKind.Normal or ServerProfileKind.Undetermined)
            {
                _log.Info(text);
            }
            else
            {
                _log.Warn(text);
            }
        }
    }

    /// <summary>採用している値と違う観測が、決まった回数続いたら採用する。同じ観測が来たら、数え直す。</summary>
    private static void Confirm(ref bool confirmed, ref int streak, bool observed)
    {
        if (observed == confirmed)
        {
            streak = 0;
        }
        else if (++streak >= ProfileConfirmations)
        {
            confirmed = observed;
            streak = 0;
        }
    }

    /// <summary>この走査の往復時間が、ふだんより大きく延びていたか (回線が埋まっている目安。3 倍以上、かつ 20 ms 以上の延び)。</summary>
    internal static bool IsCongested(TimeSpan? now, TimeSpan? usual) =>
        now is { } current && usual is { } best && current >= best * 3 && current - best >= TimeSpan.FromMilliseconds(20);

    /// <summary>判定や検出に応じて自動で行った調整を、画面に出す文として覚える (同じ項目は上書き、null で取り消し)。</summary>
    private void SetAdjustment(string key, string? text)
    {
        lock (_adjustments)
        {
            if (text is null)
            {
                _adjustments.Remove(key);
            }
            else
            {
                _adjustments[key] = text;
            }

            _adjustmentNotes = [.. _adjustments.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => pair.Value)];
        }
    }

    /// <summary>自動で行っている調整 (何を、なぜ)。無ければ空。安定待ちの延長は <see cref="StabilityNote"/> に分けて出す。</summary>
    public IReadOnlyList<string> Adjustments => _adjustmentNotes;

    private volatile string? _stabilityNote;

    /// <summary>
    /// 安定待ちを自動で延ばしているあいだ、そのことと理由。延ばしていなければ null。
    /// 新しい画像の取得が遅れる調整なので、ほかの知らせがあっても常に見せるために、ほかの調整とは分けて持つ。
    /// </summary>
    public string? StabilityNote => _stabilityNote;

    /// <summary>安定待ちが少ないとき、次の走査を待たずに個別の属性取得で完成を確認する。</summary>
    private async Task ConfirmLoopAsync(ISftpSession session, CancellationToken cancellationToken)
    {
        while (true)
        {
            await Task.Delay(ConfirmTick, _time, cancellationToken).ConfigureAwait(false);

            var due = _tracker.TakeDueConfirmations();
            if (due.Count == 0)
            {
                continue;
            }

            await Parallel.ForEachAsync(
                due,
                new ParallelOptions { MaxDegreeOfParallelism = ConfirmConcurrency, CancellationToken = cancellationToken },
                async (ticket, token) =>
                {
                    RemoteEntry? observed;
                    try
                    {
                        observed = await GetCurrentAttributesAsync(session, ticket.File.Name, token).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is RemoteAccessDeniedException or RemoteOperationException)
                    {
                        // 個別の確認に失敗しても、次の走査でまた観測できる。
                        return;
                    }

                    if (observed is { Kind: RemoteEntryKind.Unknown })
                    {
                        // 属性が分からない応答は、「消えた」とも「変わった」とも言えない。何も反映しない。
                        return;
                    }

                    // 問い合わせている間に走査や転送が先へ進んでいたら、この結果は古いので状態管理の側で捨てられる。
                    var entry = observed is { Kind: RemoteEntryKind.File } ? observed : null;
                    Report(ticket.File.Name, _tracker.ApplyConfirmation(ticket, entry));
                }).ConfigureAwait(false);
        }
    }

    private static TimeSpan Max(TimeSpan a, TimeSpan b) => a > b ? a : b;

    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;
}
