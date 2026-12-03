using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;

namespace SftpWatcher.Core;

/// <summary>
/// ログの水準。<see cref="Debug"/> は詳しいログ (<see cref="DiagnosticLog"/>) にだけ残し、画面とお知らせのログには出さない。
/// </summary>
/// <remarks>
/// 既存の値 (Info = 0, Warning = 1, Error = 2) と並びは変えない。Debug は、それより小さい値にして、
/// 「Warning 以上」のような比較がそのまま成り立つようにしてある。
/// </remarks>
public enum LogLevel
{
    /// <summary>詳しいログにだけ残す、原因を調べるための細かい記録。</summary>
    Debug = -1,
    Info = 0,
    Warning = 1,
    Error = 2,
}

/// <summary>ログ 1 行。</summary>
public readonly record struct LogEntry(DateTime Time, LogLevel Level, string Message)
{
    public override string ToString()
    {
        var mark = Level switch { LogLevel.Warning => "[警告] ", LogLevel.Error => "[エラー] ", LogLevel.Debug => "[詳細] ", _ => string.Empty };
        return $"{Time.ToString("HH:mm:ss", CultureInfo.InvariantCulture)}  {mark}{Message}";
    }
}

/// <summary>ログの出力先。パスワード・秘密鍵・パスフレーズ・サーバーの質問への答えは決して渡さないこと。</summary>
public interface IWatcherLog
{
    void Write(LogLevel level, string message);

    /// <summary>
    /// 発生元 (部品の名前。例: <c>RemoteMonitor.ScanAsync</c>) を添えて書く。発生元を使わない出力先は、そのまま
    /// <see cref="Write(LogLevel, string)"/> に回す。
    /// </summary>
    void Write(LogLevel level, string message, string source) => Write(level, message);

    /// <summary>
    /// 詳しいログにだけ書く (画面とお知らせのログには出さない)。<paramref name="level"/> は、詳しいログの中での重さ
    /// (原因を調べるときの目印。WARN なら、すぐにディスクまで書き出す)。
    /// 詳しいログでない出力先は、<see cref="LogLevel.Debug"/> の行として受け取る (画面とお知らせのログは、Debug の行を出さない)。
    /// </summary>
    void WriteDetail(LogLevel level, string message, string source) => Write(LogLevel.Debug, message, source);
}

public static class WatcherLogExtensions
{
    // 発生元は、呼び出した側のファイル名とメソッド名を、コンパイラーが埋め込む (呼び出し側を書き換えずに、どこから出た行かが分かる)。
    public static void Debug(this IWatcherLog log, string message, [CallerFilePath] string file = "", [CallerMemberName] string member = "") =>
        log.Write(LogLevel.Debug, message, SourceOf(file, member));

    public static void Info(this IWatcherLog log, string message, [CallerFilePath] string file = "", [CallerMemberName] string member = "") =>
        log.Write(LogLevel.Info, message, SourceOf(file, member));

    public static void Warn(this IWatcherLog log, string message, [CallerFilePath] string file = "", [CallerMemberName] string member = "") =>
        log.Write(LogLevel.Warning, message, SourceOf(file, member));

    public static void Error(this IWatcherLog log, string message, [CallerFilePath] string file = "", [CallerMemberName] string member = "") =>
        log.Write(LogLevel.Error, message, SourceOf(file, member));

    /// <summary>詳しいログにだけ、INFO の重さで書く (画面とお知らせのログには出さない。状態の移り変わりなど、後で筋道を追うための記録)。</summary>
    public static void DetailInfo(this IWatcherLog log, string message, [CallerFilePath] string file = "", [CallerMemberName] string member = "") =>
        log.WriteDetail(LogLevel.Info, message, SourceOf(file, member));

    /// <summary>詳しいログにだけ、WARN の重さで書く (画面とお知らせのログには出さない。原因を調べるときに目を引きたい記録)。</summary>
    public static void DetailWarn(this IWatcherLog log, string message, [CallerFilePath] string file = "", [CallerMemberName] string member = "") =>
        log.WriteDetail(LogLevel.Warning, message, SourceOf(file, member));

    /// <summary>例外を、型・メッセージ・スタックつきで詳しいログにだけ残す (画面には出さない)。</summary>
    public static void DebugException(this IWatcherLog log, string what, Exception exception, [CallerFilePath] string file = "", [CallerMemberName] string member = "") =>
        log.Write(LogLevel.Debug, $"{what}: {exception}", SourceOf(file, member));

    /// <summary>呼び出し元のファイル名 (拡張子なし) とメソッド名から、発生元の名前を作る。</summary>
    public static string SourceOf(string file, string member)
    {
        var name = file.Length == 0 ? string.Empty : Path.GetFileNameWithoutExtension(file);
        return name.Length == 0 ? member : member.Length == 0 ? name : name + "." + member;
    }
}

/// <summary>何もしないログ (試験用)。</summary>
public sealed class NullLog : IWatcherLog
{
    public static readonly NullLog Instance = new();

    public void Write(LogLevel level, string message)
    {
    }
}

/// <summary>複数の出力先へ同じ内容を流す。</summary>
public sealed class CompositeLog(params IWatcherLog[] targets) : IWatcherLog
{
    public void Write(LogLevel level, string message) => Write(level, message, string.Empty);

    public void Write(LogLevel level, string message, string source)
    {
        foreach (var target in targets)
        {
            target.Write(level, message, source);
        }
    }

    public void WriteDetail(LogLevel level, string message, string source)
    {
        foreach (var target in targets)
        {
            target.WriteDetail(level, message, source);
        }
    }
}

/// <summary>受け取った行をイベントで通知する (画面表示用)。<see cref="LogLevel.Debug"/> の行は通知しない。</summary>
public sealed class EventLog : IWatcherLog
{
    public event Action<LogEntry>? Written;

    public void Write(LogLevel level, string message)
    {
        if (level >= LogLevel.Info)
        {
            Written?.Invoke(new LogEntry(DateTime.Now, level, message));
        }
    }
}

/// <summary>
/// ローカルのファイルへ書くログ (お知らせのログ)。一定の大きさを超えたら世代を繰り上げる
/// (<c>sftpwatcher.log</c> → <c>sftpwatcher.1.log</c> → ...)。<see cref="LogLevel.Debug"/> の行は書かない (詳しいログにだけ残す)。
/// </summary>
public sealed class RotatingFileLog : IWatcherLog, IDisposable
{
    private readonly object _gate = new();
    private readonly string _directory;
    private readonly string _baseName;
    private readonly long _maxBytes;
    private readonly int _maxFiles;
    private StreamWriter? _writer;
    private long _size;

    public RotatingFileLog(string directory, string baseName = "sftpwatcher", long maxBytes = 5 * 1024 * 1024, int maxFiles = 5)
    {
        _directory = directory;
        _baseName = baseName;
        _maxBytes = maxBytes;
        _maxFiles = maxFiles;
    }

    public string CurrentPath => Path.Combine(_directory, _baseName + ".log");

    public void Write(LogLevel level, string message)
    {
        if (level < LogLevel.Info)
        {
            return;
        }

        var line = string.Create(CultureInfo.InvariantCulture, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}\t{level}\t{message.ReplaceLineEndings(" ")}");
        lock (_gate)
        {
            try
            {
                if (_writer is null)
                {
                    Open();
                }
                else if (_size >= _maxBytes)
                {
                    Rotate();
                }

                _writer!.WriteLine(line);
                _writer.Flush();
                _size += Encoding.UTF8.GetByteCount(line) + 2;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // ログを書けないことで監視そのものを止めない。
            }
        }
    }

    private void Open()
    {
        Directory.CreateDirectory(_directory);
        var stream = new FileStream(CurrentPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        _size = stream.Length;
        _writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    private void Rotate()
    {
        _writer?.Dispose();
        _writer = null;

        var oldest = Path.Combine(_directory, $"{_baseName}.{_maxFiles - 1}.log");
        if (File.Exists(oldest))
        {
            File.Delete(oldest);
        }

        for (var i = _maxFiles - 2; i >= 1; i--)
        {
            var from = Path.Combine(_directory, $"{_baseName}.{i}.log");
            if (File.Exists(from))
            {
                File.Move(from, Path.Combine(_directory, $"{_baseName}.{i + 1}.log"), overwrite: true);
            }
        }

        File.Move(CurrentPath, Path.Combine(_directory, $"{_baseName}.1.log"), overwrite: true);
        Open();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _writer?.Dispose();
            _writer = null;
        }
    }
}
