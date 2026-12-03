using SftpWatcher.Core;
using SftpWatcher.Core.Sftp;

namespace SftpWatcher.Core.Tests;

/// <summary>試験用: 別のセッションへそのまま渡すセッション。必要な操作だけを上書きして、失敗や遅れを差し込む。</summary>
internal class DelegatingSession(ISftpSession inner) : ISftpSession
{
    protected ISftpSession Inner { get; } = inner;

    public virtual bool IsConnected => Inner.IsConnected;

    public virtual HostKeyInfo? HostKey => Inner.HostKey;

    public virtual string? InitialDirectory => Inner.InitialDirectory;

    public virtual bool LastListingWasPipelined => Inner.LastListingWasPipelined;

    public virtual ListingMeasurement? LastListing => Inner.LastListing;

    public virtual bool UsedInteractiveInput => Inner.UsedInteractiveInput;

    public virtual bool HumanActionLikely => Inner.HumanActionLikely;

    public virtual Task ConnectAsync(CancellationToken cancellationToken) => Inner.ConnectAsync(cancellationToken);

    public virtual IAsyncEnumerable<RemoteEntry> ListDirectoryAsync(string path, int pipelineDepth, CancellationToken cancellationToken) =>
        Inner.ListDirectoryAsync(path, pipelineDepth, cancellationToken);

    public virtual Task<RemoteEntry?> GetAttributesAsync(string path, CancellationToken cancellationToken) => Inner.GetAttributesAsync(path, cancellationToken);

    public virtual Task<RemoteEntry?> GetTargetAttributesAsync(string path, CancellationToken cancellationToken) => Inner.GetTargetAttributesAsync(path, cancellationToken);

    public virtual Task<string?> GetRealPathAsync(string path, CancellationToken cancellationToken) => Inner.GetRealPathAsync(path, cancellationToken);

    public virtual Task DownloadAsync(string path, Stream output, CancellationToken cancellationToken) => Inner.DownloadAsync(path, output, cancellationToken);

    public virtual Task<byte[][]?> ReadRangesAsync(string path, IReadOnlyList<(long Offset, int Length)> ranges, CancellationToken cancellationToken) =>
        Inner.ReadRangesAsync(path, ranges, cancellationToken);

    public virtual ValueTask DisposeAsync() => Inner.DisposeAsync();
}

/// <summary>試験用: 作ったセッションを包んで返すファクトリ。</summary>
internal sealed class WrappingFactory(ISftpSessionFactory inner, Func<ISftpSession, ConnectionSettings, ISftpSession> wrap) : ISftpSessionFactory
{
    private int _created;

    /// <summary>作ったセッションの数。</summary>
    public int Created => Volatile.Read(ref _created);

    public ISftpSession Create(ConnectionSettings settings)
    {
        Interlocked.Increment(ref _created);
        return wrap(inner.Create(settings), settings);
    }
}
