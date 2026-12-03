using Renci.SshNet.Sftp;
using SftpWatcher.Core.Sftp;

namespace SftpWatcher.Core.Tests;

/// <summary>
/// 一覧の後始末 (発行済みの要求の回収とディレクトリのクローズ) の期限: 最後まで読み終えた一覧のクローズは、遅い回線で
/// 数秒かかっても接続を捨てない (2026-11-27、0.4 Mbit/s で 1 枚も取れなかった件)。途中で抜けた一覧は、張り直しを遅らせないよう短い期限のまま。
/// </summary>
public sealed class SshNetInternalsCleanupTests
{
    private static readonly TimeSpan SlowClose = SshNetInternals.DrainTimeout + TimeSpan.FromSeconds(1.5);

    [Fact]
    public void 期限の関係_読み終えた後のクローズは途中で抜けたときより長く待つ()
    {
        Assert.True(SshNetInternals.CloseAfterCompletionTimeout > SlowClose);
        Assert.True(SshNetInternals.DrainTimeout < SlowClose);
    }

    [Fact]
    public async Task 最後まで読み終えた一覧は_クローズが短い期限を超えて遅くても_接続を捨てない()
    {
        var closed = 0;
        var internals = Create(batches: 2, closeDelay: SlowClose, onClose: () => closed++);

        var batches = 0;
        await foreach (var _ in internals.ReadDirectoryAsync("/data", maxDepth: 4, CancellationToken.None))
        {
            batches++;
        }

        Assert.Equal(2, batches);
        Assert.Equal(1, closed);
        Assert.False(internals.Tainted);
    }

    [Fact]
    public async Task 途中で抜けた一覧は_クローズが短い期限を超えたら_接続を張り直す印を付ける()
    {
        var internals = Create(batches: 5, closeDelay: SlowClose, onClose: () => { });

        await foreach (var _ in internals.ReadDirectoryAsync("/data", maxDepth: 1, CancellationToken.None))
        {
            break; // 呼び出し側の打ち切り
        }

        Assert.True(internals.Tainted);
    }

    [Fact]
    public async Task 最後まで読み終えた一覧でも_クローズが失敗したら_接続を張り直す印を付ける()
    {
        var internals = SshNetInternals.ForTests(
            (_, _) => Task.FromResult(new byte[] { 1 }),
            ReadDir(batches: 1),
            (_, _) => Task.FromException(new InvalidOperationException("close failed")));

        await foreach (var _ in internals.ReadDirectoryAsync("/data", maxDepth: 2, CancellationToken.None))
        {
        }

        Assert.True(internals.Tainted);
    }

    private static SshNetInternals Create(int batches, TimeSpan closeDelay, Action onClose) =>
        SshNetInternals.ForTests(
            (_, _) => Task.FromResult(new byte[] { 1 }),
            ReadDir(batches),
            async (_, token) =>
            {
                await Task.Delay(closeDelay, token);
                onClose();
            });

    /// <summary><paramref name="batches"/> 回ぶん空の応答を返し、その後は終端 (null) を返す READDIR。</summary>
    private static SshNetInternals.ReadDirDelegate ReadDir(int batches)
    {
        var issued = 0;
        return (_, _) => Task.FromResult(Interlocked.Increment(ref issued) <= batches ? Array.Empty<KeyValuePair<string, SftpFileAttributes>>() : null);
    }
}
