using SftpWatcher.Core;

namespace SftpWatcher.Benchmark;

/// <summary>
/// 開発用ツールでも、アプリと同じ詳しいログを書く (<c>--detail-log &lt;フォルダ&gt;</c>)。詳しいログを有効にしても速さが変わらないかを測るため。
/// </summary>
public static class BenchDiagnostics
{
    /// <summary>詳しいログ (<c>--detail-log</c> を指定したときだけ)。</summary>
    public static DiagnosticLog? Detail { get; private set; }

    /// <summary>引数に <c>--detail-log</c> があれば、詳しいログを始め、起動の見出しを書き、SSH.NET の記録も流す。</summary>
    public static void Start(Args a)
    {
        if (a.Get("detail-log") is not { Length: > 0 } directory)
        {
            return;
        }

        var log = DiagnosticLog.Open(directory);
        Detail = log;
        DiagnosticLog.Shared = log;
        SshNetLogging.Attach(log);
        log.WriteBlock("見出し", DiagnosticReport.Startup(BuildInfo.From(typeof(BenchDiagnostics).Assembly), log.Directory), DiagnosticReport.StartupKey);
        log.AppendToPreamble(DiagnosticReport.StartupKey, "見出し", DiagnosticReport.ExeHashLine());
        Console.WriteLine($"[詳しいログ] {log.CurrentPath}");
    }

    /// <summary>詳しいログがあれば、それにも流すログにする。</summary>
    public static IWatcherLog With(IWatcherLog log) => Detail is null ? log : new CompositeLog(log, Detail);

    /// <summary>監視を始める。詳しいログがあれば、実行の番号を付けて見出しを書き、1 分ごとの様子を記録する (返したものを Dispose で止める)。</summary>
    public static IDisposable? Start(WatcherController controller, WatchOptions options, Args a)
    {
        var run = DiagnosticContext.NewRun();
        using (DiagnosticContext.EnterRun(run))
        {
            Detail?.WriteBlock("見出し", DiagnosticReport.RunStart(run, options), DiagnosticReport.RunKey);
            controller.Start();
        }

        if (Detail is not { } detail)
        {
            return null;
        }

        detail.AppendToPreamble(DiagnosticReport.RunKey, "見出し", DiagnosticReport.DestinationSpaceLine(run, options.LocalDirectory));
        var heartbeat = new DiagnosticHeartbeat(detail, TimeSpan.FromSeconds(a.Double("heartbeat", 60)));
        heartbeat.Track(run, controller.GetStatus);
        return heartbeat;
    }

    /// <summary>詳しいログを書き終えて閉じる。</summary>
    public static void Stop()
    {
        if (Detail is { } detail)
        {
            detail.Flush(TimeSpan.FromSeconds(10));
            SshNetLogging.Detach(detail);
            detail.Dispose();
            Detail = null;
        }
    }
}
