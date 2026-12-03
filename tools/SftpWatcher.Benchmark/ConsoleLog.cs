using SftpWatcher.Core;

namespace SftpWatcher.Benchmark;

/// <summary>
/// 開発用: ログをコンソールへ出す。件数が多い「Downloaded」の行は、--verbose のときだけ出す。
/// 詳しいログにだけ残す Debug の行は出さない (--detail-log で、ファイルに残す)。
/// </summary>
public sealed class ConsoleLog(bool verbose) : IWatcherLog
{
    public void Write(LogLevel level, string message)
    {
        if (level < LogLevel.Info || (!verbose && level == LogLevel.Info && message.StartsWith("Downloaded:", StringComparison.Ordinal)))
        {
            return;
        }

        Console.WriteLine(new LogEntry(DateTime.Now, level, message).ToString());
    }
}
