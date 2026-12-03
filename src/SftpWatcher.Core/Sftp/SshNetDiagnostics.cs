using System.Reflection;
using Renci.SshNet;

namespace SftpWatcher.Core.Sftp;

internal sealed partial class SshNetInternals
{
    internal async Task<DirectorySample> ProbeDirectoryAsync(string path, int depth, int count,
        ProbeDeadline issue, ProbeDeadline finish)
    {
        var sample = await DirectoryProbe.RunAsync(depth, count, issue, finish,
            token => _openDir(path, token), async (handle, token) =>
            {
                var files = await _readDir(handle, token).ConfigureAwait(false);
                return files is null ? null : Array.ConvertAll(files, f => SshNetSftpSession.DiagnosticEntry(f.Key, f.Value));
            }, (handle, token) => _close(handle, token)).ConfigureAwait(false);
        Tainted |= sample.DiscardSession;
        return sample;
    }

    internal static string[]? AdvertisedExtensions(SftpClient client)
    {
        var session = SessionField?.GetValue(client);
        var field = session?.GetType().GetField("_supportedExtensions", BindingFlags.Instance | BindingFlags.NonPublic);
        return field?.GetValue(session) is IDictionary<string, string> extensions
            ? [.. extensions.Keys.Order(StringComparer.Ordinal)] : null;
    }

    internal static Func<byte[], ulong, uint, byte[]>? BindRead(SftpClient client)
    {
        var session = SessionField?.GetValue(client);
        return session is null ? null : Bind<Func<byte[], ulong, uint, byte[]>>(session.GetType(), session,
            "RequestRead", typeof(byte[]), typeof(ulong), typeof(uint));
    }
}

/// <summary>
/// ファイルの先頭を、32 KiB ずつ 1 本で順に読んだ標本。1 回読むたびに応答を待つので、速さは往復遅延で頭打ちになる。
/// 回線の速さの目安ではない (本体の転送は要求を先に並べて送る)。
/// </summary>
internal sealed class PrefixSample
{
    public int Bytes { get; set; }

    /// <summary>応答を受け取った READ の回数。</summary>
    public int Reads { get; set; }

    public TimeSpan? Open { get; set; }
    public TimeSpan Data { get; set; }

    /// <summary>読み出しの持ち時間を使い切って止めた。往復の遅い回線では普通に起こり、読めた分は有効。</summary>
    public bool TimedOut { get; set; }

    public Exception? Error { get; set; }

    internal async Task ReadAsync(Func<ulong, uint, byte[]> read, CancellationToken token)
    {
        const int limit = 4 * 1024 * 1024;
        while (Bytes < limit)
        {
            var offset = (ulong)Bytes;
            var count = (uint)Math.Min(32 * 1024, limit - Bytes);
            var data = await Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                return read(offset, count);
            }, token).WaitAsync(token).ConfigureAwait(false);
            if (data.Length == 0)
            {
                break;
            }

            if (data.Length > count)
            {
                throw new RemoteOperationException("要求の長さを超えた READ 応答です。");
            }

            Bytes += data.Length;
            Reads++;
        }
    }
}

public sealed partial class SshNetSftpSession
{
    internal bool CanProbeDirectory => _internals is not null;
    internal bool CanProbeTarget => _internals?.CanStat == true;
    internal int DiagnosticVersion => RequireClient().ProtocolVersion;
    internal string[]? DiagnosticExtensions => SshNetInternals.AdvertisedExtensions(RequireClient());

    internal static RemoteEntry DiagnosticEntry(string name, Renci.SshNet.Sftp.SftpFileAttributes attributes) =>
        ToEntry(name, attributes);

    internal async Task<DirectorySample> ProbeDirectoryAsync(string path, int depth, int count,
        ProbeDeadline issue, ProbeDeadline finish)
    {
        RequireClient();
        var internals = _internals ?? throw new NotSupportedException("直接の READDIR を使えません。");
        var sample = await internals.ProbeDirectoryAsync(path, depth, count, issue, finish).ConfigureAwait(false);
        if (sample.Error is { } error)
        {
            sample.Error = Translate(error, "一覧取得") ?? error;
        }

        return sample;
    }

    /// <summary>通常のストリームの先読みを通すと 4 MiB の外も要求する。公開の読み取り専用 OPEN と、長さを指定する単発 READ を組み合わせる。</summary>
    internal async Task<PrefixSample> ProbePrefixAsync(string path, ProbeDeadline finish)
    {
        var result = new PrefixSample();
        var client = RequireClient();
        var read = SshNetInternals.BindRead(client) ?? throw new NotSupportedException("範囲 READ を使えません。");
        var budget = finish.Limit(TimeSpan.FromSeconds(2));
        using var timer = budget.Timer();
        using var cleanup = finish.Limit(TimeSpan.FromSeconds(3)).Timer();
        var began = budget.Elapsed;
        Renci.SshNet.Sftp.SftpFileStream? stream = null;
        try
        {
            timer.Token.ThrowIfCancellationRequested();
            stream = await client.OpenAsync(path, FileMode.Open, FileAccess.Read, timer.Token).WaitAsync(timer.Token).ConfigureAwait(false);
            result.Open = budget.Elapsed - began;
            began = budget.Elapsed;
            var handle = stream.Handle;
            await result.ReadAsync((offset, count) => read(handle, offset, count), timer.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (result.Open.HasValue && timer.IsCancellationRequested)
        {
            // 開けた後で持ち時間が尽きた。失敗ではなく、時間で区切った標本として扱う。
            result.TimedOut = true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            result.Error = Translate(ex, "範囲読み出し") ?? ex;
        }
        finally
        {
            if (result.Open.HasValue)
            {
                result.Data = budget.Elapsed - began;
            }

            if (stream is not null)
            {
                try
                {
                    await stream.DisposeAsync().AsTask().WaitAsync(cleanup.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    result.Error ??= Translate(ex, "ファイルを閉じる") ?? ex;
                }
            }
        }

        return result;
    }
}
