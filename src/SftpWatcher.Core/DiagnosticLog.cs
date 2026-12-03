using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace SftpWatcher.Core;

/// <summary>
/// 詳しいログの行に添える「どの実行 (監視の開始ごと)・どの接続の中の出来事か」。
/// <see cref="AsyncLocal{T}"/> に置くので、監視の開始のときに設定すれば、そこから始まる裏の処理 (走査・転送・SSH.NET の受信のスレッド) に引き継がれる。
/// </summary>
public static class DiagnosticContext
{
    private static readonly AsyncLocal<int> CurrentRun = new();
    private static readonly AsyncLocal<int> CurrentConnection = new();
    private static int s_lastRun;
    private static int s_lastConnection;

    /// <summary>いまの実行の番号 (無ければ 0)。</summary>
    public static int Run => CurrentRun.Value;

    /// <summary>いまの接続の番号 (無ければ 0)。接続を張り直すたびに増える。</summary>
    public static int Connection => CurrentConnection.Value;

    /// <summary>新しい実行の番号を取る (このプロセスの中で 1, 2, 3, ...)。</summary>
    public static int NewRun() => Interlocked.Increment(ref s_lastRun);

    /// <summary>この後の処理 (ここから始める裏の処理を含む) を、その実行の中のものとして記録する。Dispose で元に戻す。</summary>
    public static Scope EnterRun(int run)
    {
        var scope = new Scope(CurrentRun.Value, CurrentConnection.Value);
        CurrentRun.Value = run;
        CurrentConnection.Value = 0;
        return scope;
    }

    /// <summary>
    /// 新しい接続の番号を取り、この後の処理を、その接続の中のものとして記録する。
    /// async のメソッドの中で呼べば、そのメソッドから戻ったときに元に戻る (呼び出し側には漏れない)。
    /// </summary>
    public static int BeginConnection()
    {
        var id = Interlocked.Increment(ref s_lastConnection);
        CurrentConnection.Value = id;
        return id;
    }

    public readonly struct Scope : IDisposable
    {
        private readonly int _run;
        private readonly int _connection;

        internal Scope(int run, int connection)
        {
            _run = run;
            _connection = connection;
        }

        public void Dispose()
        {
            CurrentRun.Value = _run;
            CurrentConnection.Value = _connection;
        }
    }
}

/// <summary>
/// 詳しいログとログの写し (zip) に、決して書いてはいけない文字列 (パスワード、サーバーの質問への答え、鍵のパスフレーズ)。
/// 書かないのが第一の守りで、ここは万一の取りこぼしを伏せる網。登録した文字列は、書く直前に「[秘密]」に置き換える。
/// </summary>
public static class DiagnosticSecrets
{
    /// <summary>
    /// これより短い文字列は登録しない (ふつうの文やパスの一部まで伏せてしまうため。6 桁のワンタイムコードは伏せる)。
    /// 短いパスワードは、この網には掛からない (書かないことが第一の守り)。
    /// </summary>
    public const int MinimumLength = 6;

    /// <summary>覚えておく数 (ワンタイムコードは使い捨てなので、古いものから忘れる)。</summary>
    private const int Capacity = 64;

    public const string Mask = "[秘密]";

    private static readonly object Gate = new();
    private static string[] s_values = [];

    public static void Register(string? secret)
    {
        if (string.IsNullOrEmpty(secret))
        {
            return;
        }

        var trimmed = secret.Trim();
        string[] candidates = trimmed.Length == secret.Length ? [secret] : [secret, trimmed];
        lock (Gate)
        {
            foreach (var value in candidates)
            {
                if (value.Length < MinimumLength || Array.IndexOf(s_values, value) >= 0)
                {
                    continue;
                }

                var next = s_values.Length >= Capacity ? s_values[1..] : s_values;
                Volatile.Write(ref s_values, [.. next, value]);
            }
        }
    }

    /// <summary>登録した文字列を伏せる。</summary>
    public static string Scrub(string text)
    {
        var values = Volatile.Read(ref s_values);
        if (values.Length == 0 || text.Length == 0)
        {
            return text;
        }

        foreach (var value in values)
        {
            if (text.Contains(value, StringComparison.Ordinal))
            {
                text = text.Replace(value, Mask, StringComparison.Ordinal);
            }
        }

        return text;
    }

    /// <summary>試験用: 登録を消す。</summary>
    internal static void ClearForTest()
    {
        lock (Gate)
        {
            Volatile.Write(ref s_values, []);
        }
    }
}

/// <summary>
/// 詳しいログ (常に記録する。画面とお知らせのログには出さない <see cref="LogLevel.Debug"/> も含む)。
/// <c>detail-&lt;開始の日時&gt;-&lt;pid&gt;.log</c> に書き、一定の大きさで次のファイルへ移る。合計が上限を超えたら古いファイルから消す。
/// </summary>
/// <remarks>
/// <para>
/// 監視の処理を止めないことを最優先にする。書く側は行を上限のある待ち行列に入れて戻るだけで、ディスクへは専用のスレッドが書く
/// (書く側が待つのは、待ち行列のロックを取る一瞬だけ。ディスクの読み書きの間は、ロックを持たない)。
/// 待ち行列があふれたら Debug の行から捨て、捨てた行数を後で 1 行で記録する。Warning 以上は、ログのディスクに長く書けない
/// ときを除いて捨てない。Warning 以上はすぐにディスクまで書き出し、それ以外は 1 秒ごとに書き出す。
/// </para>
/// <para>
/// 1 行の形 (タブ区切り): 時刻 (ローカル、ミリ秒まで、UTC からのずれ付き) / 起動からの秒 (単調時計) / スレッド / 水準 / 発生元 /
/// 実行 (r番号) / 接続 (c番号) / 本文。本文の中のタブは <c>\t</c>、改行は <c>\n</c> の 2 文字で書く (1 行が 1 件)。
/// <c>#</c> で始まる行は、ファイルの説明。
/// </para>
/// </remarks>
public sealed class DiagnosticLog : IWatcherLog, IDisposable
{
    public const string FilePrefix = "detail-";
    public const string FilePattern = "detail-*.log";
    public const long DefaultFileBytes = 20L * 1024 * 1024;
    public const long DefaultTotalBytes = 500L * 1024 * 1024;
    public const int DefaultMaxFiles = 1000;

    /// <summary>待ち行列がこの長さを超えたら、Debug の行を捨てる。</summary>
    internal const int DebugQueueLimit = 32_768;

    /// <summary>待ち行列がこの長さを超えたら、Info の行も捨てる。</summary>
    internal const int InfoQueueLimit = 65_536;

    /// <summary>
    /// Warning 以上も、待ち行列がこの長さを超えたら捨てる (ログのディスクに長いあいだ書けず、溜まり続けたとき。メモリを使い切らないため)。
    /// </summary>
    internal const int HardQueueLimit = 262_144;

    /// <summary>書けなかった後、次にファイルを開き直してみるまでの間隔 (試験で短くする)。</summary>
    internal TimeSpan ReopenInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>このプロセスの詳しいログ (アプリが起動のときに設定する。無ければ null)。予期しない例外と SSH.NET の記録の行き先。</summary>
    public static DiagnosticLog? Shared { get; set; }

    private static readonly long StartTimestamp = Stopwatch.GetTimestamp();
    private static readonly TimeSpan StartOffset = ProcessAge();

    private readonly object _gate = new();
    private readonly Queue<Entry> _queue = new();
    private readonly List<Entry> _carry = [];
    private readonly List<(string Key, string[] Lines)> _preambles = [];
    private readonly Thread _thread;
    private readonly long _fileBytes;
    private readonly long _totalBytes;
    private readonly int _maxFiles;
    private readonly string _firstName;
    private readonly int _pid = Environment.ProcessId;
    private long _enqueued;
    private long _written;
    private long _droppedDebug;
    private long _droppedInfo;
    private long _droppedSevere;
    private bool _urgent;
    private bool _stopping;
    private bool _disposed;

    // ここから下は、書き込みのスレッドだけが触る。
    private FileStream? _stream;
    private StreamWriter? _writer;
    private long _size;
    private int _part;
    private long _nextOpenAt;
    private string? _lastProblem;
    private long _lostLines;

    private DiagnosticLog(string directory, long fileBytes, long totalBytes, int maxFiles)
    {
        Directory = Path.GetFullPath(directory);
        _fileBytes = fileBytes;
        _totalBytes = totalBytes;
        _maxFiles = maxFiles;
        _firstName = NameFor(DateTime.Now);
        _thread = new Thread(Run) { IsBackground = true, Name = "SftpWatcher 詳しいログ", Priority = ThreadPriority.BelowNormal };
    }

    /// <summary>詳しいログを始める (ファイルを開くのは書き込みのスレッド。ここではディスクに触れない)。</summary>
    public static DiagnosticLog Open(string directory, long fileBytes = DefaultFileBytes, long totalBytes = DefaultTotalBytes, int maxFiles = DefaultMaxFiles)
    {
        var log = new DiagnosticLog(directory, fileBytes, totalBytes, maxFiles);
        log._thread.Start();
        return log;
    }

    /// <summary>ログの置き場所。</summary>
    public string Directory { get; }

    /// <summary>いま書いているファイル (まだ開いていなければ、開く予定のもの)。</summary>
    public string CurrentPath => Volatile.Read(ref _currentPath) ?? Path.Combine(Directory, _firstName);

    private string? _currentPath;

    /// <summary>最後にファイルへ書けなかった理由 (書けていれば null)。</summary>
    public string? Problem => Volatile.Read(ref _lastProblem);

    /// <summary>
    /// 試験用: false にすると、登録した秘密を伏せずに書く (伏せる網に頼らず、そもそも秘密を書いていないことを確かめるため)。
    /// </summary>
    internal bool ScrubSecrets { get; set; } = true;

    /// <summary>試験用: 書き込みのスレッドが、行の束を書く直前に呼ぶ (書き込みが詰まった状況を作る)。</summary>
    internal Action? BeforeBatch { get; set; }

    public void Write(LogLevel level, string message) => Write(level, message, string.Empty);

    /// <summary>詳しいログにだけ書く行 (<see cref="IWatcherLog.WriteDetail"/>)。ここでは、水準をそのまま残す。</summary>
    public void WriteDetail(LogLevel level, string message, string source) => Write(level, message, source);

    public void Write(LogLevel level, string message, string source)
    {
        var entry = new Entry(DateTimeOffset.Now, Stopwatch.GetTimestamp(), Environment.CurrentManagedThreadId, level, source, DiagnosticContext.Run, DiagnosticContext.Connection, message);
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            var count = _queue.Count;
            if (count >= DebugQueueLimit && level <= LogLevel.Debug)
            {
                _droppedDebug++;
                return;
            }

            if (count >= InfoQueueLimit && level == LogLevel.Info)
            {
                _droppedInfo++;
                return;
            }

            if (count >= HardQueueLimit)
            {
                _droppedSevere++;
                return;
            }

            _queue.Enqueue(entry);
            _enqueued++;
            if (level >= LogLevel.Warning)
            {
                _urgent = true;
                Monitor.PulseAll(_gate);
            }
            else if (count + 1 == DebugQueueLimit / 2)
            {
                // 溜まってきたら、1 秒を待たずに書き始める (あふれて捨てる行を減らす)。
                Monitor.PulseAll(_gate);
            }
        }
    }

    /// <summary>複数の行を、同じ発生元でまとめて書く (起動や監視の開始の見出し)。</summary>
    /// <param name="preambleKey">null でなければ、次のファイルへ移るたびに、その先頭にもう一度書く (古いファイルが消えても、見出しが残るように)。</param>
    public void WriteBlock(string source, IReadOnlyList<string> lines, string? preambleKey = null)
    {
        foreach (var line in lines)
        {
            Write(LogLevel.Info, line, source);
        }

        if (preambleKey is not null)
        {
            lock (_gate)
            {
                _preambles.RemoveAll(p => p.Key == preambleKey);
                _preambles.Add((preambleKey, [.. lines]));
            }
        }
    }

    /// <summary>既に書いた見出しに、行を足す (後から分かった値: exe の SHA-256、保存先の空きなど)。</summary>
    public void AppendToPreamble(string preambleKey, string source, string line)
    {
        Write(LogLevel.Info, line, source);
        lock (_gate)
        {
            var index = _preambles.FindIndex(p => p.Key == preambleKey);
            if (index >= 0)
            {
                _preambles[index] = (preambleKey, [.. _preambles[index].Lines, line]);
            }
        }
    }

    /// <summary>ここまでに受け取った行を、ディスクまで書き出す。時間内に終われば true。</summary>
    public bool Flush(TimeSpan timeout)
    {
        var deadline = Stopwatch.GetTimestamp() + (long)(timeout.TotalSeconds * Stopwatch.Frequency);
        lock (_gate)
        {
            var target = _enqueued;
            _urgent = true;
            Monitor.PulseAll(_gate);
            while (_written < target && _thread.IsAlive)
            {
                var left = deadline - Stopwatch.GetTimestamp();
                if (left <= 0)
                {
                    return false;
                }

                Monitor.Wait(_gate, TimeSpan.FromSeconds((double)left / Stopwatch.Frequency));
            }

            return _written >= target;
        }
    }

    /// <summary>このログの置き場所にある、詳しいログのファイル (新しい順)。</summary>
    public static IReadOnlyList<FileInfo> ListFiles(string directory)
    {
        try
        {
            return [.. new DirectoryInfo(directory).EnumerateFiles(FilePattern)
                .OrderByDescending(f => f.LastWriteTimeUtc).ThenByDescending(f => f.Name, StringComparer.Ordinal)];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return [];
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _stopping = true;
            Monitor.PulseAll(_gate);
        }

        // 書き残しを書き終えるのを、少しだけ待つ (ディスクが固まっていても、終了を引き止めない)。
        _thread.Join(TimeSpan.FromSeconds(3));
        if (ReferenceEquals(Shared, this))
        {
            Shared = null;
        }
    }

    // ---------------------------------------------------------------- 書き込みのスレッド

    private void Run()
    {
        var batch = new List<Entry>(1024);
        while (true)
        {
            bool stopping;
            bool urgent;
            long upTo;
            (long Debug, long Info, long Severe) dropped;
            lock (_gate)
            {
                if (!_urgent && !_stopping)
                {
                    Monitor.Wait(_gate, TimeSpan.FromSeconds(1));
                }

                while (_queue.TryDequeue(out var entry))
                {
                    batch.Add(entry);
                }

                dropped = (_droppedDebug, _droppedInfo, _droppedSevere);
                _droppedDebug = _droppedInfo = _droppedSevere = 0;
                urgent = _urgent;
                _urgent = false;
                stopping = _stopping;
                upTo = _enqueued;
            }

            try
            {
                BeforeBatch?.Invoke();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
            }

            if (dropped.Debug + dropped.Info + dropped.Severe > 0)
            {
                batch.Add(Note(LogLevel.Warning,
                    $"詳しいログの書き込みが追いつかず、行を捨てました: 詳細 {dropped.Debug:N0} 行、情報 {dropped.Info:N0} 行、警告以上 {dropped.Severe:N0} 行。"));
            }

            var ok = WriteBatch(batch, urgent || stopping || batch.Exists(e => e.Level >= LogLevel.Warning));
            lock (_gate)
            {
                if (ok)
                {
                    _written = upTo;
                }

                Monitor.PulseAll(_gate);
            }

            if (stopping)
            {
                // 終わりの合図の後は、残りを書いたら終える (書けなければ、そのまま終える。終了を引き止めない)。
                lock (_gate)
                {
                    if (_queue.Count == 0)
                    {
                        break;
                    }
                }
            }
        }

        CloseFile();
    }

    private static Entry Note(LogLevel level, string message) =>
        new(DateTimeOffset.Now, Stopwatch.GetTimestamp(), Environment.CurrentManagedThreadId, level, "詳しいログ", 0, 0, message);

    /// <summary>行の束を書く。書けなかった分は、次の機会に回す (溜まりすぎたら、細かい行から捨てる)。全部書けたら true。</summary>
    private bool WriteBatch(List<Entry> batch, bool toDisk)
    {
        if (_carry.Count > 0)
        {
            batch.InsertRange(0, _carry);
            _carry.Clear();
        }

        if (batch.Count == 0)
        {
            if (toDisk)
            {
                TryFlush(toDisk: true);
            }

            return true;
        }

        var index = 0;
        try
        {
            EnsureOpen();
            if (_lastProblem is { } problem)
            {
                WriteLine(Note(LogLevel.Warning, $"詳しいログのファイルに、また書けるようになりました (書けなかった理由: {problem}。その間に失った行: {_lostLines:N0})。"));
                Volatile.Write(ref _lastProblem, null);
                _lostLines = 0;
            }

            for (; index < batch.Count; index++)
            {
                WriteLine(batch[index]);
            }

            _writer!.Flush();
            if (toDisk)
            {
                _stream!.Flush(flushToDisk: true);
            }

            batch.Clear();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or NotSupportedException or ArgumentException)
        {
            // ログのディスクに書けない。監視は続ける。書けなかった行は取っておき、しばらくしてから開き直す。
            Volatile.Write(ref _lastProblem, ex.Message);
            CloseFile();
            _nextOpenAt = Stopwatch.GetTimestamp() + (long)(ReopenInterval.TotalSeconds * Stopwatch.Frequency);
            for (var i = index; i < batch.Count; i++)
            {
                _carry.Add(batch[i]);
            }

            batch.Clear();
            TrimCarry();
            return false;
        }
    }

    private void TrimCarry()
    {
        if (_carry.Count > InfoQueueLimit)
        {
            var before = _carry.Count;
            _carry.RemoveAll(e => e.Level < LogLevel.Warning);
            _lostLines += before - _carry.Count;
        }

        if (_carry.Count > HardQueueLimit)
        {
            var over = _carry.Count - HardQueueLimit;
            _carry.RemoveRange(0, over);
            _lostLines += over;
        }
    }

    private void TryFlush(bool toDisk)
    {
        try
        {
            _writer?.Flush();
            if (toDisk)
            {
                _stream?.Flush(flushToDisk: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
            Volatile.Write(ref _lastProblem, ex.Message);
            CloseFile();
        }
    }

    private void WriteLine(Entry entry)
    {
        var line = Format(entry, ScrubSecrets);
        _writer!.Write(line);
        _size += Encoding.UTF8.GetByteCount(line);
        if (_size >= _fileBytes)
        {
            Rotate();
        }
    }

    private void EnsureOpen()
    {
        if (_writer is not null)
        {
            return;
        }

        if (Stopwatch.GetTimestamp() < _nextOpenAt)
        {
            throw new IOException(_lastProblem ?? "詳しいログのファイルを開き直すのを待っています。");
        }

        OpenNext(_part == 0 ? _firstName : NameFor(DateTime.Now));
    }

    private void OpenNext(string name)
    {
        System.IO.Directory.CreateDirectory(Directory);
        var path = Path.Combine(Directory, name);
        if (_part > 0 && File.Exists(path))
        {
            path = Path.Combine(Directory, string.Create(CultureInfo.InvariantCulture, $"{Path.GetFileNameWithoutExtension(name)}-{_part + 1:000}.log"));
        }

        var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete, 64 * 1024);
        _stream = stream;
        _writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), 64 * 1024);
        _size = stream.Length;
        _part++;
        Volatile.Write(ref _currentPath, path);

        var header = string.Create(CultureInfo.InvariantCulture, $"# SftpWatcher 詳しいログ (形式 1)。プロセス {_pid}、このプロセスの第 {_part} のファイル。\r\n")
            + "# 列 (タブ区切り): 時刻 (ローカル、UTC からのずれ付き)\t起動からの秒\tスレッド\t水準\t発生元\t実行\t接続\t本文\r\n"
            + "# 本文の中のタブは \\t、改行は \\n の 2 文字で書いてある。実行 (r) は監視の開始ごと、接続 (c) は接続を張るごとの番号 (無ければ -)。\r\n";
        _writer.Write(header);
        _size += Encoding.UTF8.GetByteCount(header);

        if (_part > 1)
        {
            // 前のファイルが消えても、どの版の・どの設定の記録かが分かるように、見出しを書き直す。
            (string Key, string[] Lines)[] preambles;
            lock (_gate)
            {
                preambles = [.. _preambles];
            }

            foreach (var (_, lines) in preambles)
            {
                foreach (var line in lines)
                {
                    var entry = Note(LogLevel.Info, "[再掲] " + line);
                    var text = Format(entry, ScrubSecrets);
                    _writer.Write(text);
                    _size += Encoding.UTF8.GetByteCount(text);
                }
            }
        }

        ApplyRetention(path);
    }

    private void Rotate()
    {
        _writer!.Flush();
        CloseFile();
        OpenNext(NameFor(DateTime.Now));
    }

    /// <summary>合計の大きさ・数の上限を超えた古いファイルを消す (いま書いているファイルは消さない)。</summary>
    private void ApplyRetention(string current)
    {
        long total = 0;
        var count = 0;
        foreach (var file in ListFiles(Directory))
        {
            count++;
            total += file.Length;
            if (string.Equals(file.FullName, current, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (total > _totalBytes || count > _maxFiles)
            {
                try
                {
                    file.Delete();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // ほかのプロセスが書いている、など。次の機会に消す。
                }
            }
        }
    }

    private void CloseFile()
    {
        try
        {
            _writer?.Dispose();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
            try
            {
                _stream?.Dispose();
            }
            catch (Exception inner) when (inner is IOException or UnauthorizedAccessException or ObjectDisposedException)
            {
            }
        }

        _writer = null;
        _stream = null;
    }

    private string NameFor(DateTime local) =>
        string.Create(CultureInfo.InvariantCulture, $"{FilePrefix}{local:yyyyMMdd-HHmmss}-{_pid}.log");

    private static TimeSpan ProcessAge()
    {
        try
        {
            using var process = Process.GetCurrentProcess();
            var age = DateTime.Now - process.StartTime;
            return age < TimeSpan.Zero ? TimeSpan.Zero : age;
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or System.ComponentModel.Win32Exception)
        {
            return TimeSpan.Zero;
        }
    }

    /// <summary>起動 (プロセスの開始) からの時間。単調時計で数える (時計を合わせ直しても戻らない)。</summary>
    public static TimeSpan Uptime => StartOffset + Stopwatch.GetElapsedTime(StartTimestamp);

    internal static string Format(Entry entry, bool scrub = true)
    {
        var elapsed = StartOffset + Stopwatch.GetElapsedTime(StartTimestamp, entry.Timestamp);
        var level = entry.Level switch
        {
            LogLevel.Debug => "DEBUG",
            LogLevel.Info => "INFO",
            LogLevel.Warning => "WARN",
            LogLevel.Error => "ERROR",
            _ => entry.Level.ToString().ToUpperInvariant(),
        };
        var source = entry.Source.Length == 0 ? "-" : Escape(entry.Source);
        var run = entry.Run > 0 ? "r" + entry.Run.ToString(CultureInfo.InvariantCulture) : "-";
        var connection = entry.Connection > 0 ? "c" + entry.Connection.ToString(CultureInfo.InvariantCulture) : "-";
        return string.Create(CultureInfo.InvariantCulture,
            $"{entry.Time:yyyy-MM-ddTHH:mm:ss.fffzzz}\t{elapsed.TotalSeconds:F3}\tT{entry.Thread}\t{level}\t{source}\t{run}\t{connection}\t{Escape(scrub ? DiagnosticSecrets.Scrub(entry.Message) : entry.Message)}\r\n");
    }

    private static string Escape(string text)
    {
        if (text.AsSpan().IndexOfAny('\t', '\r', '\n') < 0)
        {
            return text;
        }

        return text.Replace("\r\n", "\\n", StringComparison.Ordinal).Replace('\r', '\n').Replace("\n", "\\n", StringComparison.Ordinal).Replace("\t", "\\t", StringComparison.Ordinal);
    }

    internal readonly record struct Entry(DateTimeOffset Time, long Timestamp, int Thread, LogLevel Level, string Source, int Run, int Connection, string Message);
}
