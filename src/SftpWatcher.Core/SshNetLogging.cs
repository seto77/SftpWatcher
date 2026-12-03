using Microsoft.Extensions.Logging;
using MsLogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace SftpWatcher.Core;

/// <summary>
/// SSH.NET 自身の記録 (<see cref="Renci.SshNet.SshNetLoggingConfiguration"/>) を、詳しいログへ <see cref="LogLevel.Debug"/> で流す。
/// </summary>
/// <remarks>
/// <para>
/// SSH.NET 2026.0.1 が出す記録 (逆コンパイルして全部を確かめた): 接続の開始 (相手のアドレス)、サーバーの版、鍵交換と暗号の方式
/// (こちらとサーバーが示した一覧)、送受信した SSH のメッセージの名前と番号 (Trace)、切断の理由、内部で起きた例外、後始末。
/// メッセージの中身は、名前と、認証の方式名 (<c>SSH_MSG_USERAUTH_REQUEST (password)</c> など)・チャネルの番号だけで、
/// パスワード・質問への答え・鍵・転送の中身は出ない (<c>Message.ToString()</c> の上書きを全部確かめた)。
/// </para>
/// <para>
/// 転送の中身に当たるデータのメッセージ (CHANNEL_DATA・EXTENDED_DATA・WINDOW_ADJUST) は、名前だけでも 1 ファイルあたり数千行になるので、
/// 書かずに数だけ数える (<see cref="Counts"/>。1 分ごとの様子の記録に出す)。万一の取りこぼしは、<see cref="DiagnosticSecrets"/> が伏せる。
/// </para>
/// <para>
/// SSH.NET は、接続を作るときに記録の作り手を受け取るので、作り手はプロセスに 1 つだけ登録し、行き先 (<see cref="Attach"/>) を差し替える。
/// </para>
/// </remarks>
public static class SshNetLogging
{
    /// <summary>書かずに数だけ数えるメッセージ (転送の中身に当たるもの)。</summary>
    internal static readonly HashSet<string> BulkMessages = new(StringComparer.Ordinal)
    {
        "SSH_MSG_CHANNEL_DATA",
        "SSH_MSG_CHANNEL_EXTENDED_DATA",
        "SSH_MSG_CHANNEL_WINDOW_ADJUST",
    };

    private static IWatcherLog? s_sink;
    private static int s_installed;
    private static long s_written;
    private static long s_skipped;

    /// <summary>SSH.NET の記録を、このログへ流し始める (何度呼んでもよい。最後に渡したものへ流す)。</summary>
    public static void Attach(IWatcherLog sink)
    {
        Volatile.Write(ref s_sink, sink);
        if (Interlocked.Exchange(ref s_installed, 1) == 0)
        {
            Renci.SshNet.SshNetLoggingConfiguration.InitializeLogging(Factory.Instance);
        }
    }

    /// <summary>流すのをやめる (そのログに流していたときだけ)。</summary>
    public static void Detach(IWatcherLog sink) => Interlocked.CompareExchange(ref s_sink, null, sink);

    /// <summary>書いた行の数と、データのメッセージとして書かずに数えた数。</summary>
    public static (long Written, long Skipped) Counts => (Interlocked.Read(ref s_written), Interlocked.Read(ref s_skipped));

    /// <summary>試験用: SSH.NET が使うのと同じ作り手。</summary>
    internal static ILoggerFactory LoggerFactory => Factory.Instance;

    private sealed class Factory : ILoggerFactory
    {
        public static readonly Factory Instance = new();

        public ILogger CreateLogger(string categoryName) => new Logger(ShortName(categoryName));

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public void Dispose()
        {
        }

        private static string ShortName(string category) =>
            "SSH.NET." + (category.LastIndexOf('.') is var dot and >= 0 ? category[(dot + 1)..] : category);
    }

    private sealed class Logger(string source) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(MsLogLevel logLevel) => logLevel != MsLogLevel.None && Volatile.Read(ref s_sink) is not null;

        public void Log<TState>(MsLogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (Volatile.Read(ref s_sink) is not { } sink || logLevel == MsLogLevel.None)
            {
                return;
            }

            if (IsBulk(state))
            {
                Interlocked.Increment(ref s_skipped);
                return;
            }

            string text;
            try
            {
                text = formatter(state, exception);
            }
            catch (Exception ex) when (ex is FormatException or ArgumentException or InvalidOperationException)
            {
                text = $"(記録の文を作れません: {ex.Message})";
            }

            // 接続の識別子 (鍵交換のハッシュ。秘密ではない) は 128 桁あるので、頭の 8 桁に縮める (同じ接続の行を見分けるには足りる)。
            if (SessionId(state) is { Length: > 12 } id)
            {
                text = text.Replace(id, id[..8] + "…", StringComparison.Ordinal);
            }

            if (exception is not null)
            {
                text += " | " + exception;
            }

            Interlocked.Increment(ref s_written);
            sink.Write(LogLevel.Debug, $"[{logLevel}] {text}", source);
        }

        private static string? SessionId<TState>(TState state)
        {
            if (state is IReadOnlyList<KeyValuePair<string, object?>> values)
            {
                for (var i = 0; i < values.Count; i++)
                {
                    if (values[i] is { Key: "SessionId", Value: string id })
                    {
                        return id;
                    }
                }
            }

            return null;
        }

        private static bool IsBulk<TState>(TState state)
        {
            if (state is not IReadOnlyList<KeyValuePair<string, object?>> values)
            {
                return false;
            }

            for (var i = 0; i < values.Count; i++)
            {
                if (values[i] is { Key: "MessageName", Value: string name } && BulkMessages.Contains(name))
                {
                    return true;
                }
            }

            return false;
        }
    }
}
