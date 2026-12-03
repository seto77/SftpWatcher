using SftpWatcher.Core;
using SftpWatcher.Core.Sftp;

namespace SftpWatcher.Benchmark;

/// <summary>
/// 診断が接続に求める操作。読み取り系だけで、応答を遅らせた偽の接続に差し替えて手順と期限を試験できる。
/// </summary>
internal interface IDiagnoseSession : IAsyncDisposable
{
    Task ConnectAsync(CancellationToken token);

    int Version { get; }

    string[]? Extensions { get; }

    string? Negotiated { get; }

    bool CanProbeDirectory { get; }

    bool CanProbeTarget { get; }

    Task<DirectorySample> ProbeDirectoryAsync(string path, int depth, int count, ProbeDeadline issue, ProbeDeadline finish);

    Task<RemoteEntry?> GetAttributesAsync(string path, CancellationToken token);

    Task<RemoteEntry?> GetTargetAttributesAsync(string path, CancellationToken token);

    Task<PrefixSample> ProbePrefixAsync(string path, ProbeDeadline finish);
}

/// <summary>SSH.NET の接続をそのまま使う、本番の実装。</summary>
internal sealed class SshNetDiagnoseSession(ConnectionSettings settings) : IDiagnoseSession
{
    private readonly SshNetSftpSession _inner = new(settings);

    // 鍵の読み込みや名前解決は同期的に待つ場合があるので、呼び出し側の期限で打ち切れるよう別スレッドに載せる。
    public Task ConnectAsync(CancellationToken token) => Task.Run(() => _inner.ConnectAsync(token), token);

    public int Version => _inner.DiagnosticVersion;

    public string[]? Extensions => _inner.DiagnosticExtensions;

    public string? Negotiated => _inner.NegotiatedSummary;

    public bool CanProbeDirectory => _inner.CanProbeDirectory;

    public bool CanProbeTarget => _inner.CanProbeTarget;

    public Task<DirectorySample> ProbeDirectoryAsync(string path, int depth, int count, ProbeDeadline issue, ProbeDeadline finish) =>
        _inner.ProbeDirectoryAsync(path, depth, count, issue, finish);

    public Task<RemoteEntry?> GetAttributesAsync(string path, CancellationToken token) => _inner.GetAttributesAsync(path, token);

    public Task<RemoteEntry?> GetTargetAttributesAsync(string path, CancellationToken token) => _inner.GetTargetAttributesAsync(path, token);

    public Task<PrefixSample> ProbePrefixAsync(string path, ProbeDeadline finish) => _inner.ProbePrefixAsync(path, finish);

    // Dispose は同期的に SSH の切断を待つ場合がある。
    public ValueTask DisposeAsync() => new(Task.Run(async () => await _inner.DisposeAsync().ConfigureAwait(false)));
}
