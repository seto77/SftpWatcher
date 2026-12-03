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
            _folders.Add(folder);
        }
    }

    /// <summary>サーバーでのパスから、名前 (Root からの相対パス。Root が無ければ最後の部分) を求める。</summary>
    private string KeyOf(string path)
    {
        if (Root is not { } root)
        {
            return path[(path.LastIndexOf('/') + 1)..];
        }

        var prefix = root == "/" ? "/" : root + "/";
        return path == root ? string.Empty : path.StartsWith(prefix, StringComparison.Ordinal) ? path[prefix.Length..] : "\0outside";
    }

    public void Put(string name, byte[] content, DateTime? modified = null, RemoteEntryKind kind = RemoteEntryKind.File)
    {
        lock (_gate)
        {
            _files[name] = (content, modified ?? DateTime.UtcNow, kind);
        }
    }

    public void Put(string name, int size, DateTime? modified = null) => Put(name, ContentFor(name, size), modified);

    /// <summary>Root からの相対パスのフォルダの中身 (鍵の中で呼ぶ)。無ければ RemoteNotFoundException、ファイルなら RemoteOperationException。</summary>
    private List<RemoteEntry> ListFolder(string path)
    {
        var folder = KeyOf(path);
        _listedPaths.Add(path);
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
            if (known.StartsWith(prefix, StringComparison.Ordinal) && known.Length > prefix.Length)
            {
                exists = true;
                subfolders.Add(known[prefix.Length..].Split('/')[0]);
            }
        }

        foreach (var (key, f) in _files)
        {
            if (!key.StartsWith(prefix, StringComparison.Ordinal))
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

        result.AddRange(subfolders.Select(name => new RemoteEntry(name, 4096, DateTime.UtcNow, FolderKind)));
        return result;
    }

    /// <summary>名前がフォルダか (Root を設定したとき)。</summary>
    private bool IsFolder(string key) =>
        key.Length > 0 && (_folders.Contains(key) || _files.Keys.Any(k => k.StartsWith(key + "/", StringComparison.Ordinal)) || _folders.Any(k => k.StartsWith(key + "/", StringComparison.Ordinal)));

    /// <summary>通常ファイルを指すシンボリックリンクを置く (一覧と LSTAT ではリンクに、STAT とダウンロードでは先のファイルに見える)。</summary>
    public void PutLink(string name, byte[] targetContent, DateTime? targetModified = null)
    {
        lock (_gate)
        {
            _files[name] = (targetContent, targetModified ?? DateTime.UtcNow, RemoteEntryKind.Symlink);
        }
    }

    public int TargetLookups { get; private set; }

    /// <summary>リンクの先を問い合わせた名前 (どのリンクを確かめ直したかの試験用)。</summary>
    public List<string> TargetLookupNames { get; } = [];

    /// <summary>この名前のリンクの先の問い合わせを、サーバーのエラーで失敗させる (輪になったリンクなどの模擬)。</summary>
    private readonly HashSet<string> _unreadableTargets = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Queue<(TaskCompletionSource Started, TaskCompletionSource Release)>> _held = new();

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
            _files.Remove(name);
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

        public bool LastListingWasPipelined => remote.ListingMeasurement is not null;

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

            List<RemoteEntry> snapshot;
            LastListing = null;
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
                }
                else
                {
                    // リンクは、リンクそのものの大きさ・日時で見える (先のファイルのものではない)。
                    snapshot = [.. remote._files.Select(f => f.Value.Kind == RemoteEntryKind.Symlink
                        ? new RemoteEntry(f.Key, 21, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc), RemoteEntryKind.Symlink)
                        : new RemoteEntry(f.Key, f.Value.Content.LongLength, f.Value.Modified, f.Value.Kind))];
                }
            }

            yield return new RemoteEntry(".", 0, DateTime.UtcNow, RemoteEntryKind.Directory);
            yield return new RemoteEntry("..", 0, DateTime.UtcNow, RemoteEntryKind.Directory);
            var count = 2;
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

                result = !remote._files.TryGetValue(name, out var f)
                        ? remote.Root is not null && remote.IsFolder(name) ? new RemoteEntry(leaf, 4096, DateTime.UtcNow, RemoteEntryKind.Directory) : null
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
                remote.TargetLookups++;
                remote.TargetLookupNames.Add(name);
                unreadable = remote._unreadableTargets.Contains(name);
                result = remote._files.TryGetValue(name, out var f)
                    ? new RemoteEntry(leaf, f.Content.LongLength, f.Modified, f.Kind == RemoteEntryKind.Symlink ? RemoteEntryKind.File : f.Kind)
                    : null;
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

        public async Task DownloadAsync(string path, Stream output, CancellationToken cancellationToken)
        {
            EnsureOnline();
            var name = remote.KeyOf(path);
            byte[] content;
            lock (remote._gate)
            {
                remote.Downloads++;
                if (!remote._files.TryGetValue(name, out var f))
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

                if (!remote._files.TryGetValue(name, out var f))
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
