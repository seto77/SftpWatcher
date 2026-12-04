using System.Runtime.CompilerServices;
using SftpWatcher.Core;
using SftpWatcher.Core.Sftp;

namespace SftpWatcher.Core.Tests;

/// <summary>試験用の、メモリ上のリモートディレクトリ。</summary>
public sealed class FakeRemote : ISftpSessionFactory
{
    private readonly object _gate = new();
    private readonly Dictionary<string, (byte[] Content, DateTime Modified, RemoteEntryKind Kind)> _files = new(StringComparer.Ordinal);

    /// <summary>監視対象のディレクトリが存在するか。</summary>
    public bool DirectoryExists { get; set; } = true;

    /// <summary>true の間、新しい接続と既存の接続の操作がすべて「接続断」で失敗する。</summary>
    public bool Offline { get; set; }

    /// <summary>接続時に投げる例外 (認証失敗などの模擬)。</summary>
    public Exception? ConnectFailure { get; set; }

    /// <summary>ダウンロードの途中 (このバイト数を書いた後) で 1 回だけ接続断を起こす。</summary>
    public int? DropOnceAfterBytes { get; set; }

    /// <summary>属性取得の応答を遅らせる時間 (応答が遅れて届く状況の試験用)。</summary>
    public Func<TimeSpan>? AttributeDelay { get; set; }

    /// <summary>属性取得 (その項目そのもの) を、この例外で失敗させる (パスを受け取り、失敗させないなら null を返す)。</summary>
    public Func<string, Exception?>? AttributeFailure { get; set; }

    /// <summary>ダウンロードの途中で呼ばれる (転送中にリモートを書き換える試験用)。</summary>
    public Action<string>? DuringDownload { get; set; }

    public int Connects { get; private set; }

    public int Listings { get; private set; }

    // 同じ名前の重複や種類の変更を一覧の応答に含める試験用。
    public Func<List<RemoteEntry>, IEnumerable<RemoteEntry>>? ListingEntries { get; set; }

    public int Downloads { get; private set; }

    /// <summary>一覧取得の計測として報告する値 (サーバーの判定の試験用)。null なら計測なし。</summary>
    public Func<int, ListingMeasurement?>? ListingMeasurement { get; set; }

    /// <summary>直近の一覧取得で指定された、先行発行の深さ。</summary>
    public int LastPipelineDepth { get; private set; }

    /// <summary>一覧取得ごとに指定された、先行発行の深さの履歴。</summary>
    public List<int> PipelineDepths { get; } = [];

    /// <summary>この数を超える深さの一覧取得を、サーバーのエラーで失敗させる (同時の要求を受け付けきれないサーバーの模擬)。</summary>
    public int? ListingFailsAboveDepth { get; set; }

    /// <summary>
    /// 一覧を返し始める前に待つ (応答が遅い・返らないフォルダの模擬)。受け取るのは、Root からの相対パス (Root が無ければ、求められたパス)。
    /// </summary>
    public Func<string, CancellationToken, Task>? ListingHook { get; set; }

    /// <summary>一覧の先行発行が働かない (逐次の一覧に落ちた) 接続の模擬。<see cref="ISftpSession.LastListingWasPipelined"/> が false になる。</summary>
    public bool PipelineRefused { get; set; }

    private int _listingsInFlight;
    private int _mostListingsAtOnce;

    /// <summary>いま走っている一覧の数。</summary>
    public int ListingsInFlight => Volatile.Read(ref _listingsInFlight);

    /// <summary>同時に走っていた一覧の数の最大 (<see cref="ResetListingsAtOnce"/> から後)。</summary>
    public int MostListingsAtOnce => Volatile.Read(ref _mostListingsAtOnce);

    public void ResetListingsAtOnce() => Volatile.Write(ref _mostListingsAtOnce, 0);

    private ListingRun BeginListing()
    {
        var running = Interlocked.Increment(ref _listingsInFlight);
        int most;
        while (running > (most = Volatile.Read(ref _mostListingsAtOnce)) && Interlocked.CompareExchange(ref _mostListingsAtOnce, running, most) != most)
        {
        }

        return new ListingRun(this);
    }

    private sealed class ListingRun(FakeRemote remote) : IDisposable
    {
        public void Dispose() => Interlocked.Decrement(ref remote._listingsInFlight);
    }

    /// <summary>範囲の読み出し (取得した後の内容の読み直し) を行った名前。</summary>
    public List<string> RangeReadNames { get; } = [];

    /// <summary>true の間、範囲の読み出しがサーバーのエラーで失敗する。</summary>
    public bool RangeReadFails { get; set; }

    /// <summary>範囲の読み出しの途中で呼ばれる (応答が遅い・例外で失敗する、の模擬)。</summary>
    public Func<string, CancellationToken, Task>? RangeReadHook { get; set; }

    public List<string> DownloadedNames { get; } = [];

    /// <summary>
    /// 監視するフォルダのサーバーでのパス。設定すると、名前の '/' をサブフォルダとして扱う (名前は、このフォルダからの相対パス)。
    /// null なら、これまでどおり、どのパスの一覧にも全部の名前を返す (サブフォルダの無い試験)。
    /// </summary>
    public string? Root { get; set; }

    /// <summary>空のサブフォルダ (Root を設定したとき)。</summary>
    private readonly HashSet<string> _folders = new(StringComparer.Ordinal);

    /// <summary>一覧を求められると「権限が無い」で失敗するサブフォルダ (取得元からの相対パス)。</summary>
    private readonly HashSet<string> _unreadableFolders = new(StringComparer.Ordinal);

    public void SetFolderUnreadable(string folder, bool unreadable)
    {
        lock (_gate)
        {
            if (unreadable) { _unreadableFolders.Add(folder); }
            else { _unreadableFolders.Remove(folder); }
        }
    }

    /// <summary>LSTAT (リンクをたどらない問い合わせ) が「権限が無い」で失敗する名前 (取得元からの相対パス)。</summary>
    private readonly HashSet<string> _unreadableAttributes = new(StringComparer.Ordinal);

    public void SetAttributesUnreadable(string name, bool unreadable)
    {
        lock (_gate)
        {
            if (unreadable) { _unreadableAttributes.Add(name); }
            else { _unreadableAttributes.Remove(name); }
        }
    }

    /// <summary>一覧でのサブフォルダの種別 (種別を省くサーバーの模擬には Unknown)。</summary>
    public RemoteEntryKind FolderKind { get; set; } = RemoteEntryKind.Directory;

    private readonly List<string> _listedPaths = [];

    /// <summary>一覧を求められたパスの順 (Root を設定したとき)。</summary>
    public IReadOnlyList<string> ListedPaths
    {
        get
        {
            lock (_gate)
            {
                return [.. _listedPaths];
            }
        }
    }

    public void PutFolder(string folder)
    {
        lock (_gate)
        {
            if (_folders.Add(folder))
            {
                TouchFolder(folder);
                TouchParent(folder);
            }
        }
    }

    /// <summary>
    /// フォルダの更新日時の模擬に使う時計。設定すると、本物のファイルシステム (POSIX) と同じく、フォルダの中に名前を作る・消すたびに、
    /// そのフォルダの更新日時を、この時計の値 (秒に切り捨て。SFTP v3 の日時は 1 秒刻み) にする。同じ名前の書き換えでは変えない。
    /// null なら、これまでどおり、一覧のたびにいまの時刻を返す (日時を指定したフォルダ <see cref="SetFolderModified"/> を除く)。
    /// </summary>
    public Func<DateTime>? FolderClock { get; set; }

    /// <summary>サブフォルダの一覧を求められた回数 (Root からの相対パスごと)。</summary>
    public int ListingsOf(string folder)
    {
        var path = Root is { } root ? (root == "/" ? "/" + folder : root + "/" + folder) : folder;
        lock (_gate)
        {
            return _listedPaths.Count(p => p == path);
        }
    }

    /// <summary>一覧を求められたパスの記録を消す (ある時点から後の一覧だけを数える試験用)。</summary>
    public void ClearListedPaths()
    {
        lock (_gate)
        {
            _listedPaths.Clear();
        }
    }

    /// <summary>名前を足すが、フォルダの更新日時は変えない (rsync -a のように、フォルダの日時を元へ戻す写し方の模擬)。</summary>
    public void PutPreservingFolderTime(string name, int size, DateTime? modified = null)
    {
        lock (_gate)
        {
            _files[name] = (ContentFor(name, size), modified ?? DateTime.UtcNow, RemoteEntryKind.File);
        }
    }

    /// <summary>フォルダ (Root からの相対パス) の更新日時を、時計の値にする (鍵の中で呼ぶ)。</summary>
    private void TouchFolder(string folder)
    {
        if (FolderClock is { } clock && folder.Length > 0)
        {
            var now = clock();
            _folderTimes[folder] = new DateTime(now.Ticks - (now.Ticks % TimeSpan.TicksPerSecond), DateTimeKind.Utc);
        }
    }

    /// <summary>名前 (Root からの相対パス) の親のフォルダの更新日時を、時計の値にする (鍵の中で呼ぶ)。</summary>
    private void TouchParent(string name)
    {
        var slash = name.LastIndexOf('/');
        if (slash <= 0)
        {
            // 取得元のすぐ下の名前。取得元そのものの更新日時が変わる (STAT で見える。一覧には出ない)。
            if (FolderClock is { } clock)
            {
                var now = clock();
                _folderTimes[string.Empty] = new DateTime(now.Ticks - (now.Ticks % TimeSpan.TicksPerSecond), DateTimeKind.Utc);
            }

            return;
        }

        // 親のフォルダも今できたなら (日時の記録がまだ無い)、その親の日時も変わる。
        var parent = name[..slash];
        var created = !_folderTimes.ContainsKey(parent);
        TouchFolder(parent);
        if (created)
        {
            TouchParent(parent);
        }
    }

    /// <summary>一覧で見せるサブフォルダの更新日時 (Root からの相対パス)。無ければ、いまの時刻。</summary>
    private readonly Dictionary<string, DateTime> _folderTimes = new(StringComparer.Ordinal);

    /// <summary>
    /// 最後の一覧で見せたサブフォルダの更新日時。フォルダの STAT は、模擬した日時が無ければ、これを返す
    /// (本物と同じく、中が変わっていなければ、一覧と STAT で同じ日時。変化の兆しの試験で、変わっていないのに変わったと見せないため)。
    /// </summary>
    private readonly Dictionary<string, DateTime> _shownFolderTimes = new(StringComparer.Ordinal);

    /// <summary>フォルダの STAT で返す更新日時 (Root からの相対パス。Root そのものは空)。</summary>
    private DateTime FolderTimeOf(string key) =>
        _folderTimes.TryGetValue(key, out var time) ? time
        : _shownFolderTimes.TryGetValue(key, out var shown) ? shown
        : new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    public void SetFolderModified(string folder, DateTime modified)
    {
        lock (_gate)
        {
            _folderTimes[folder] = modified;
        }
    }

    /// <summary>true なら、フォルダの LSTAT にも種別を返さない (一覧でも LSTAT でも種別の分からないサーバーの模擬)。</summary>
    public bool FolderAttributesUnknown { get; set; }

    /// <summary>フォルダを指すシンボリックリンクの名前 (一覧と LSTAT ではリンクに、STAT では先のフォルダに見える)。</summary>
    private readonly HashSet<string> _folderLinks = new(StringComparer.Ordinal);

    /// <summary>フォルダを指すシンボリックリンクを置く (例: latest -> 123456)。</summary>
    public void PutFolderLink(string name)
    {
        lock (_gate)
        {
            _files[name] = ([], new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc), RemoteEntryKind.Symlink);
            _folderLinks.Add(name);
        }
    }

    /// <summary>フォルダを指すシンボリックリンクの先 (サーバーでの絶対パス)。先を決めていないリンクは、ここに無い。</summary>
    private readonly Dictionary<string, string> _linkTargets = new(StringComparer.Ordinal);

    /// <summary>
    /// フォルダを指すシンボリックリンクを、先の場所つきで置く (例: latest -> /elsewhere/run7)。先は、サーバーでの絶対パス。
    /// Root の外のフォルダの中身は、絶対パスの名前で置く (例: <c>Put("/elsewhere/run7/a.img", 100)</c>)。
    /// リンクのパスの一覧・属性・ダウンロードは、本物のサーバーと同じく、先のフォルダのものになる。
    /// </summary>
    public void PutFolderLink(string name, string target)
    {
        lock (_gate)
        {
            var created = !_files.ContainsKey(name);
            _files[name] = ([], new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc), RemoteEntryKind.Symlink);
            _folderLinks.Add(name);
            _linkTargets[name] = target.Length > 1 ? target.TrimEnd('/') : target;
            if (created)
            {
                TouchParent(name);
            }
        }
    }

    /// <summary>
    /// パスの正規の形の問い合わせ (REALPATH) の答えを差し替える (渡されたパスから、答えを作る)。null を返せば「答えなし」、例外を投げれば失敗。
    /// 設定しなければ、本物の OpenSSH と同じく、リンクをたどった先の絶対パスを答える。
    /// </summary>
    public Func<string, string?>? RealPathAnswer { get; set; }

    /// <summary>パスの正規の形を問い合わせたパスの順。</summary>
    public List<string> RealPathLookups { get; } = [];

    /// <summary>サーバーでのパスから、名前 (Root からの相対パス。Root の外なら絶対パスのまま。Root が無ければ最後の部分) を求める。</summary>
    private string KeyOf(string path)
    {
        if (Root is not { } root)
        {
            return path[(path.LastIndexOf('/') + 1)..];
        }

        var prefix = root == "/" ? "/" : root + "/";
        return path == root ? string.Empty : path.StartsWith(prefix, StringComparison.Ordinal) ? path[prefix.Length..] : path;
    }

    /// <summary>名前 (Root からの相対パス、または絶対パス) の、サーバーでのパス。</summary>
    private string PathOfKey(string key) =>
        key.Length == 0 ? Root ?? "/" : key[0] == '/' ? key : Root is null or "/" ? "/" + key : Root + "/" + key;

    /// <summary>
    /// サーバーでのパスを、フォルダを指すリンクをたどって、名前にする (鍵の中で呼ぶ)。
    /// <paramref name="followLast"/> が false なら、最後の部分がリンクでも、たどらない (LSTAT)。
    /// </summary>
    private string Locate(string path, bool followLast)
    {
        for (var hop = 0; hop < 8; hop++)
        {
            var key = KeyOf(path);
            string? link = null;
            foreach (var name in _linkTargets.Keys)
            {
                var hit = key == name ? followLast : key.Length > name.Length && key[name.Length] == '/' && key.StartsWith(name, StringComparison.Ordinal);
                if (hit && (link is null || name.Length < link.Length))
                {
                    link = name;
                }
            }

            if (link is null)
            {
                return key;
            }

            path = _linkTargets[link] + key[link.Length..];
        }

        throw new RemoteOperationException("Too many levels of symbolic links");
    }

    public void Put(string name, byte[] content, DateTime? modified = null, RemoteEntryKind kind = RemoteEntryKind.File)
    {
        lock (_gate)
        {
            // 新しい名前を作ると、親のフォルダの更新日時が変わる。同じ名前の書き換えでは変わらない (FolderClock を設定したとき)。
            var created = !_files.ContainsKey(name);
            _files[name] = (content, modified ?? DateTime.UtcNow, kind);
            if (created)
            {
                TouchParent(name);
            }
        }
    }

    public void Put(string name, int size, DateTime? modified = null) => Put(name, ContentFor(name, size), modified);

    /// <summary>Root からの相対パスのフォルダの中身 (鍵の中で呼ぶ)。無ければ RemoteNotFoundException、ファイルなら RemoteOperationException。</summary>
    private List<RemoteEntry> ListFolder(string path)
    {
        _listedPaths.Add(path);
        if (_unreadableFolders.Contains(KeyOf(path)))
        {
            throw new RemoteAccessDeniedException("permission denied");
        }

        // フォルダを指すリンクのパスは、先のフォルダを読む。
        var folder = _linkTargets.Count == 0 ? KeyOf(path) : Locate(path, followLast: true);
        if (_unreadableFolders.Contains(folder))
        {
            throw new RemoteAccessDeniedException("permission denied");
        }

        if (_files.ContainsKey(folder))
        {
            throw new RemoteOperationException("not a directory");
        }

        var prefix = folder.Length == 0 ? string.Empty : folder + "/";
        var exists = folder.Length == 0 || _folders.Contains(folder);
        var result = new List<RemoteEntry>();
        var subfolders = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var known in _folders)
        {
            // Root の外に置いたもの (絶対パスの名前) は、Root の一覧には出さない。
            if (known.StartsWith(prefix, StringComparison.Ordinal) && known.Length > prefix.Length && (prefix.Length > 0 || known[0] != '/'))
            {
                exists = true;
                subfolders.Add(known[prefix.Length..].Split('/')[0]);
            }
        }

        foreach (var (key, f) in _files)
        {
            if (!key.StartsWith(prefix, StringComparison.Ordinal) || (prefix.Length == 0 && key.Length > 0 && key[0] == '/'))
            {
                continue;
            }

            exists = true;
            var rest = key[prefix.Length..];
            var slash = rest.IndexOf('/');
            if (slash >= 0)
            {
                subfolders.Add(rest[..slash]);
            }
            else
            {
                result.Add(f.Kind == RemoteEntryKind.Symlink
                    ? new RemoteEntry(rest, 21, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc), RemoteEntryKind.Symlink)
                    : new RemoteEntry(rest, f.Content.LongLength, f.Modified, f.Kind));
            }
        }

        if (!exists)
        {
            throw new RemoteNotFoundException("no such directory");
        }

        // フォルダの日時: 指定・模擬した値があればそれ。無ければ、いまの時刻 (FolderClock を設定していれば、決まった古い日時)。
        var unset = FolderClock is null ? DateTime.UtcNow : new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        foreach (var name in subfolders)
        {
            var time = _folderTimes.TryGetValue(prefix + name, out var known) ? known : unset;
            _shownFolderTimes[prefix + name] = time;
            result.Add(new RemoteEntry(name, 4096, time, FolderKind));
        }
        return result;
    }

    /// <summary>名前がフォルダか (Root を設定したとき)。</summary>
    private bool IsFolder(string key) =>
        key.Length > 0 && (_folders.Contains(key) || _files.Keys.Any(k => k.StartsWith(key + "/", StringComparison.Ordinal)) || _folders.Any(k => k.StartsWith(key + "/", StringComparison.Ordinal)));

    /// <summary>リンクをたどった先 (<see cref="Locate"/> の答え) が、フォルダか。Root そのものと、Root の上の階層もフォルダ。</summary>
    private bool IsFolderTarget(string key) =>
        key.Length == 0 || IsFolder(key)
        || (Root is { } root && key[0] == '/' && (key == "/" || root.StartsWith(key + "/", StringComparison.Ordinal)));

    /// <summary>通常ファイルを指すシンボリックリンクを置く (一覧と LSTAT ではリンクに、STAT とダウンロードでは先のファイルに見える)。</summary>
    public void PutLink(string name, byte[] targetContent, DateTime? targetModified = null)
    {
        lock (_gate)
        {
            var created = !_files.ContainsKey(name);
            _files[name] = (targetContent, targetModified ?? DateTime.UtcNow, RemoteEntryKind.Symlink);
            if (created)
            {
                TouchParent(name);
            }
        }
    }

    public int TargetLookups { get; private set; }

    /// <summary>リンクでない、普通のフォルダ (取得元を含む) の STAT の回数 (変化の兆しを見るためのもの。<see cref="TargetLookups"/> には数えない)。</summary>
    public int FolderSignLookups { get; private set; }

    /// <summary>その STAT をしたフォルダの名前 (取得元は空)。</summary>
    public List<string> FolderSignNames { get; } = [];

    /// <summary>false なら、一覧に「.」と「..」を出さない (出さないサーバーの模擬)。</summary>
    public bool ListsDots { get; set; } = true;

    /// <summary>一覧の「.」に見せる更新日時を差し替える (本当の値から、見せる値を作る。STAT と食い違うサーバーの模擬)。</summary>
    public Func<DateTime, DateTime>? DotTime { get; set; }

    /// <summary>リンクの先を問い合わせた名前 (どのリンクを確かめ直したかの試験用)。</summary>
    public List<string> TargetLookupNames { get; } = [];

    /// <summary>この名前のリンクの先の問い合わせを、サーバーのエラーで失敗させる (輪になったリンクなどの模擬)。</summary>
    private readonly HashSet<string> _unreadableTargets = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Queue<(TaskCompletionSource Started, TaskCompletionSource Release)>> _held = new();

    /// <summary>リンクの先の問い合わせ (STAT) の答えを差し替える (名前と、本来の答えから、答えを作る)。</summary>
    public Func<string, RemoteEntry?, RemoteEntry?>? TargetAnswer { get; set; }

    public void SetTargetUnreadable(string name, bool unreadable)
    {
        lock (_gate)
        {
            if (unreadable) { _unreadableTargets.Add(name); }
            else { _unreadableTargets.Remove(name); }
        }
    }

    public (Task Started, Action Release) HoldNextTarget(string name)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            if (!_held.TryGetValue(name, out var queue)) { _held[name] = queue = new(); }
            queue.Enqueue((started, release));
        }
        return (started.Task, () => release.TrySetResult());
    }

    /// <summary>リンクそのものを問い合わせた (リンクをたどらない) 回数。</summary>
    public int SelfLookups { get; private set; }

    /// <summary>たどらない問い合わせ (LSTAT) をした名前の順。</summary>
    public List<string> SelfLookupNames { get; } = [];

    /// <summary>名前だけの一覧 (サーバーでのコマンド) の応答。null なら「この接続では使えない」。</summary>
    public Func<string, NameListingCommand, CancellationToken, Task<NameListingResult>>? NameListing { get; set; }

    /// <summary>名前だけの一覧を求められた回数。</summary>
    public int NameListings { get; private set; }

    /// <summary>いまある名前 (名前だけの一覧の模擬に使う)。</summary>
    public IReadOnlyList<string> Names()
    {
        lock (_gate)
        {
            return [.. _files.Keys];
        }
    }

    public void Remove(string name)
    {
        lock (_gate)
        {
            _folderLinks.Remove(name);
            _linkTargets.Remove(name);
            if (_files.Remove(name))
            {
                TouchParent(name);
            }
        }
    }

    /// <summary>名前から決まる中身 (ダウンロード結果の照合用)。</summary>
    public static byte[] ContentFor(string name, int size)
    {
        var data = new byte[size];
        new Random(name.GetHashCode(StringComparison.Ordinal)).NextBytes(data);
        return data;
    }

    /// <summary>接続を作るたびに渡された設定 (ホスト鍵の固定の試験用)。</summary>
    public List<ConnectionSettings> SettingsSeen { get; } = [];

    public ISftpSession Create(ConnectionSettings settings)
    {
        lock (_gate)
        {
            SettingsSeen.Add(settings);
        }

        return new Session(this);
    }

    private sealed class Session(FakeRemote remote) : ISftpSession
    {
        private bool _connected;

        public bool IsConnected => _connected && !remote.Offline;

        public HostKeyInfo? HostKey { get; private set; }

        // 深さ 2 以上で求められた一覧は、先行発行が働いたとみなす (サブフォルダを同時に読むかの判断に使われる)。
        public bool LastListingWasPipelined => remote.ListingMeasurement is not null || _pipelined;

        private volatile bool _pipelined;

        public ListingMeasurement? LastListing { get; private set; }

        public string? InitialDirectory => "/data";

        public Task ConnectAsync(CancellationToken cancellationToken)
        {
            lock (remote._gate)
            {
                remote.Connects++;
            }

            if (remote.ConnectFailure is { } failure)
            {
                throw failure;
            }

            if (remote.Offline)
            {
                throw new SftpConnectionLostException("offline");
            }

            _connected = true;
            HostKey = new HostKeyInfo("fake", 22, "ssh-ed25519", 256, "fakefingerprint", "00");
            return Task.CompletedTask;
        }

        private void EnsureOnline()
        {
            if (!IsConnected)
            {
                throw new SftpConnectionLostException("offline");
            }
        }

        public async IAsyncEnumerable<RemoteEntry> ListDirectoryAsync(string path, int pipelineDepth, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            EnsureOnline();
            if (!remote.DirectoryExists)
            {
                throw new RemoteNotFoundException("no such directory");
            }

            // 同時に走っている一覧の数を数える (サブフォルダを同時に読んでいるかを、試験で確かめる)。
            using var running = remote.BeginListing();
            _pipelined = pipelineDepth > 1 && !remote.PipelineRefused;
            if (remote.ListingHook is { } hook)
            {
                await hook(remote.Root is null ? path : remote.KeyOf(path), cancellationToken);
                EnsureOnline();
            }

            List<RemoteEntry> snapshot;
            LastListing = null;
            DateTime dot;
            lock (remote._gate)
            {
                remote.Listings++;
                remote.LastPipelineDepth = pipelineDepth;
                remote.PipelineDepths.Add(pipelineDepth);
                if (remote.ListingFailsAboveDepth is { } limit && pipelineDepth > limit)
                {
                    throw new RemoteOperationException("too many outstanding requests");
                }

                if (remote.Root is not null)
                {
                    snapshot = remote.ListFolder(path);
                    dot = remote.FolderTimeOf(remote.KeyOf(path));
                }
                else if (remote._files.TryGetValue(remote.KeyOf(path), out var self))
                {
                    // Root の無い試験で、一覧に出た項目の中を開こうとした (サブフォルダの中へ入る走査)。本物のサーバーと同じく、
                    // フォルダとして置いた項目は空のフォルダ、それ以外はフォルダとして開けない。
                    if (self.Kind != RemoteEntryKind.Directory)
                    {
                        throw new RemoteOperationException("not a directory");
                    }

                    snapshot = [];
                    dot = DateTime.UtcNow;
                }
                else
                {
                    dot = DateTime.UtcNow;
                    // リンクは、リンクそのものの大きさ・日時で見える (先のファイルのものではない)。
                    snapshot = [.. remote._files.Select(f => f.Value.Kind == RemoteEntryKind.Symlink
                        ? new RemoteEntry(f.Key, 21, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc), RemoteEntryKind.Symlink)
                        : new RemoteEntry(f.Key, f.Value.Content.LongLength, f.Value.Modified, f.Value.Kind))];
                }
            }

            var count = 0;
            if (remote.ListsDots)
            {
                yield return new RemoteEntry(".", 0, remote.DotTime?.Invoke(dot) ?? dot, RemoteEntryKind.Directory);
                yield return new RemoteEntry("..", 0, DateTime.UtcNow, RemoteEntryKind.Directory);
                count = 2;
            }

            foreach (var entry in remote.ListingEntries?.Invoke(snapshot) ?? snapshot)
            {
                cancellationToken.ThrowIfCancellationRequested();
                EnsureOnline();
                count++;
                yield return entry;
            }

            await Task.Yield();
            LastListing = remote.ListingMeasurement?.Invoke(count);
        }

        public async Task<RemoteEntry?> GetAttributesAsync(string path, CancellationToken cancellationToken)
        {
            EnsureOnline();
            var name = remote.KeyOf(path);
            if (remote.AttributeFailure?.Invoke(path) is { } failure)
            {
                throw failure;
            }

            // 本物のサーバーと同じく、答えの名前はファイル名だけ。
            var leaf = path[(path.LastIndexOf('/') + 1)..];

            // 応答の内容は「問い合わせた時点」のもの。それが遅れて届く。
            RemoteEntry? result;
            lock (remote._gate)
            {
                remote.SelfLookups++;
                remote.SelfLookupNames.Add(name);
                if (remote._unreadableAttributes.Contains(name))
                {
                    throw new RemoteAccessDeniedException("permission denied");
                }

                // フォルダを指すリンクの下のパスは、先のフォルダの中を見る (最後の部分のリンクは、たどらない)。
                var located = remote._linkTargets.Count == 0 ? name : remote.Locate(path, followLast: false);
                result = !remote._files.TryGetValue(located, out var f)
                        ? remote.Root is not null && remote.IsFolder(located) ? new RemoteEntry(leaf, 4096, DateTime.UtcNow, remote.FolderAttributesUnknown ? RemoteEntryKind.Unknown : RemoteEntryKind.Directory) : null
                    : f.Kind == RemoteEntryKind.Symlink ? new RemoteEntry(leaf, 21, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc), RemoteEntryKind.Symlink)
                    : new RemoteEntry(leaf, f.Content.LongLength, f.Modified, f.Kind);
            }

            if (remote.AttributeDelay is { } delay)
            {
                await Task.Delay(delay(), cancellationToken);
                EnsureOnline();
            }

            return result;
        }

        public async Task<RemoteEntry?> GetTargetAttributesAsync(string path, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureOnline();
            var name = remote.KeyOf(path);
            var leaf = path[(path.LastIndexOf('/') + 1)..];
            Task wait = Task.CompletedTask;
            RemoteEntry? result;
            bool unreadable;
            lock (remote._gate)
            {
                // リンクでない、普通のフォルダ (取得元を含む) への STAT は、変化の兆しを見るためのもの。リンクの先の問い合わせとは別に数える。
                if (remote.Root is not null && !remote._folderLinks.Contains(name) && !remote._linkTargets.ContainsKey(name) && !remote._files.ContainsKey(name)
                    && (remote._linkTargets.Count == 0 || remote.Locate(path, followLast: true) == name) && remote.IsFolderTarget(name))
                {
                    remote.FolderSignLookups++;
                    remote.FolderSignNames.Add(name);
                }
                else
                {
                    remote.TargetLookups++;
                    remote.TargetLookupNames.Add(name);
                }

                unreadable = remote._unreadableTargets.Contains(name);
                // 先を決めていないフォルダのリンクは、これまでどおり、フォルダに見える。先を決めたリンクと、その下のパスは、先をたどる。
                var located = remote._linkTargets.Count == 0 ? name : remote.Locate(path, followLast: true);
                result = remote._folderLinks.Contains(name) && !remote._linkTargets.ContainsKey(name) ? new RemoteEntry(leaf, 4096, DateTime.UtcNow, RemoteEntryKind.Directory)
                    : remote._files.TryGetValue(located, out var f)
                    ? new RemoteEntry(leaf, f.Content.LongLength, f.Modified, f.Kind == RemoteEntryKind.Symlink ? RemoteEntryKind.File : f.Kind)
                    : remote.Root is not null && remote.IsFolderTarget(located) ? new RemoteEntry(leaf, 4096, remote.FolderTimeOf(located), RemoteEntryKind.Directory)
                    : null;
                if (remote.TargetAnswer is { } answer)
                {
                    result = answer(name, result);
                }
                if (remote._held.TryGetValue(name, out var queue) && queue.TryDequeue(out var held))
                {
                    held.Started.TrySetResult();
                    wait = held.Release.Task;
                    if (queue.Count == 0) { remote._held.Remove(name); }
                }
            }

            await wait.WaitAsync(cancellationToken);
            EnsureOnline();
            if (unreadable) { throw new RemoteOperationException("Too many levels of symbolic links"); }
            return result;
        }

        public Task<string?> GetRealPathAsync(string path, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureOnline();
            lock (remote._gate)
            {
                remote.RealPathLookups.Add(path);
                if (remote.RealPathAnswer is { } answer)
                {
                    return Task.FromResult(answer(path));
                }

                if (remote.Root is null)
                {
                    return Task.FromResult<string?>(null);
                }

                // OpenSSH と同じく、リンクをたどった先の絶対パスを答える。無いパスには、答えない。
                var located = remote.Locate(path, followLast: true);
                var exists = remote._files.ContainsKey(located) || remote.IsFolderTarget(located);
                return Task.FromResult(exists ? remote.PathOfKey(located) : null);
            }
        }

        public async Task DownloadAsync(string path, Stream output, CancellationToken cancellationToken)
        {
            EnsureOnline();
            var name = remote.KeyOf(path);
            byte[] content;
            lock (remote._gate)
            {
                remote.Downloads++;
                if (!remote._files.TryGetValue(remote._linkTargets.Count == 0 ? name : remote.Locate(path, followLast: true), out var f))
                {
                    throw new RemoteNotFoundException("no such file");
                }

                content = f.Content;
            }

            var half = content.Length / 2;
            await output.WriteAsync(content.AsMemory(0, half), cancellationToken);

            if (remote.DropOnceAfterBytes is { } drop && half >= drop)
            {
                remote.DropOnceAfterBytes = null;
                _connected = false;
                throw new SftpConnectionLostException("dropped");
            }

            remote.DuringDownload?.Invoke(name);
            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            EnsureOnline();

            await output.WriteAsync(content.AsMemory(half), cancellationToken);
            lock (remote._gate)
            {
                remote.DownloadedNames.Add(name);
            }
        }

        public async Task<byte[][]?> ReadRangesAsync(string path, IReadOnlyList<(long Offset, int Length)> ranges, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureOnline();
            var name = remote.KeyOf(path);
            lock (remote._gate)
            {
                remote.RangeReadNames.Add(name);
            }

            await Task.Yield();
            if (remote.RangeReadHook is { } hook)
            {
                await hook(name, cancellationToken);
            }

            lock (remote._gate)
            {
                if (remote.RangeReadFails)
                {
                    throw new RemoteOperationException("read failed");
                }

                if (!remote._files.TryGetValue(remote._linkTargets.Count == 0 ? name : remote.Locate(path, followLast: true), out var f))
                {
                    return null;
                }

                var results = new byte[ranges.Count][];
                for (var i = 0; i < ranges.Count; i++)
                {
                    var start = (int)Math.Min(ranges[i].Offset, f.Content.LongLength);
                    var count = Math.Min(ranges[i].Length, f.Content.Length - start);
                    results[i] = f.Content.AsSpan(start, count).ToArray();
                }

                return results;
            }
        }

        public Task<NameListingResult> ListNamesAsync(string directory, NameListingCommand command, NameListingLimits limits, CancellationToken cancellationToken)
        {
            EnsureOnline();
            Func<string, NameListingCommand, CancellationToken, Task<NameListingResult>>? hook;
            lock (remote._gate)
            {
                remote.NameListings++;
                hook = remote.NameListing;
            }

            return hook is null ? Task.FromResult(NameListingResult.NotSupported("fake")) : hook(directory, command, cancellationToken);
        }

        public ValueTask DisposeAsync()
        {
            _connected = false;
            return ValueTask.CompletedTask;
        }
    }
}

/// <summary>試験ごとの一時フォルダ。</summary>
public sealed class TempDirectory : IDisposable
{
    public TempDirectory()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "sftpwatcher-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public string File(string name) => System.IO.Path.Combine(Path, name);

    public void Dispose()
    {
        try
        {
            Directory.Delete(Path, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

/// <summary>
/// 試験用にログを貯める。画面とお知らせのログと同じく、<see cref="Entries"/> には Info 以上だけを入れる
/// (詳しいログにだけ書く行は <see cref="DetailEntries"/> に分ける。試験が「画面に出る文」を確かめるときに、紛れ込ませない)。
/// </summary>
public sealed class ListLog : IWatcherLog
{
    private readonly List<LogEntry> _entries = [];
    private readonly List<LogEntry> _detail = [];

    public void Write(LogLevel level, string message)
    {
        lock (_entries)
        {
            (level >= LogLevel.Info ? _entries : _detail).Add(new LogEntry(DateTime.Now, level, message));
        }
    }

    public void WriteDetail(LogLevel level, string message, string source)
    {
        lock (_entries)
        {
            _detail.Add(new LogEntry(DateTime.Now, level, message));
        }
    }

    /// <summary>詳しいログにだけ書いた行 (Debug と、WriteDetail で書いた行)。</summary>
    public IReadOnlyList<LogEntry> DetailEntries
    {
        get
        {
            lock (_entries)
            {
                return [.. _detail];
            }
        }
    }

    public IReadOnlyList<LogEntry> Entries
    {
        get
        {
            lock (_entries)
            {
                return [.. _entries];
            }
        }
    }

    public bool Contains(string text) => Entries.Any(e => e.Message.Contains(text, StringComparison.Ordinal));
}
