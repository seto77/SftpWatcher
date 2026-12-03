using System.Globalization;

namespace SftpWatcher.Core;

/// <summary>
/// 詳しいログの本文に入れる数値の書き方 (単位つき、文化に依らない)。どれも軽い (ロックの外で呼ぶ前提だが、中で呼んでも重くない)。
/// </summary>
internal static class DiagnosticText
{
    private static readonly CultureInfo C = CultureInfo.InvariantCulture;

    /// <summary>バイト数 (3 桁区切り + " B")。</summary>
    public static string Bytes(long bytes) => bytes.ToString("N0", C) + " B";

    /// <summary>件数 (3 桁区切り)。</summary>
    public static string Count(long count) => count.ToString("N0", C);

    /// <summary>秒 (小数 3 桁 + " 秒")。</summary>
    public static string Seconds(TimeSpan span) => span.TotalSeconds.ToString("0.000", C) + " 秒";

    /// <summary>ミリ秒 (整数 + " ms"。1 秒以上なら秒で)。</summary>
    public static string Ms(TimeSpan span) =>
        span.TotalSeconds >= 1 ? span.TotalSeconds.ToString("0.000", C) + " 秒" : span.TotalMilliseconds.ToString("0.0", C) + " ms";

    /// <summary>リモートの更新日時 (UTC、ミリ秒まで)。</summary>
    public static string Utc(DateTime utc) =>
        utc == DateTime.MinValue ? "(不明)" : utc.ToString("yyyy-MM-dd HH:mm:ss.fff", C) + "Z";

    /// <summary>速さ (MB/s、小数 1 桁)。</summary>
    public static string Rate(long bytes, TimeSpan span) =>
        span.TotalSeconds > 0 ? (bytes / span.TotalSeconds / (1024 * 1024)).ToString("0.0", C) + " MB/s" : "- MB/s";

    /// <summary>取得の状態の呼び名。</summary>
    public static string State(FileState state) => state switch
    {
        FileState.Stabilizing => "安定待ち",
        FileState.Queued => "転送待ち",
        FileState.Downloading => "転送中",
        FileState.RetryWait => "再試行待ち",
        FileState.Completed => "取得済み",
        FileState.NeedsAttention => "要確認",
        _ => state.ToString(),
    };

    /// <summary>はい/いいえ。</summary>
    public static string YesNo(bool value) => value ? "はい" : "いいえ";

    /// <summary>例外の型と、内側の例外の型 (原因の切り分けに使う 1 行。スタックは DebugException で別に残す)。</summary>
    public static string Kind(Exception ex) =>
        ex.InnerException is { } inner ? $"{ex.GetType().Name} (内側 {inner.GetType().Name}: {OneLine(inner.Message, 160)})" : ex.GetType().Name;

    /// <summary>1 行に収める (改行を空白にし、長さを抑える)。</summary>
    public static string OneLine(string? text, int max = 200)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var line = text.ReplaceLineEndings(" ");
        return line.Length <= max ? line : line[..max] + "…";
    }
}
