using System.Diagnostics;
using System.Reflection;
using System.Text;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace SftpWatcher.Core.Sftp;

/// <summary>名前だけの一覧 (サーバーでの読み取り専用のコマンド) を、SFTP と同じ SSH の接続の上で実行する。</summary>
/// <remarks>
/// <para>
/// 新しい接続は張らない (ワンタイムコードが要るサーバーで、もう一度入力を求めないため)。SFTP が動いている SSH の接続の上に、
/// コマンド用のチャンネルを 1 本開く。SSH.NET (2026.0.1) は、<see cref="SftpClient"/> の接続からコマンドを作る公開の手段を持たないので、
/// 内部のプロパティ (<c>BaseClient.Session</c>) と内部のコンストラクタ (<c>SshCommand(ISession, string, Encoding)</c>) を
/// リフレクションで使う (<see cref="SshNetInternals"/> と同じ考え方。形が違えば「使えない」を返し、取得は名前の予測と全体の一覧で続く)。
/// </para>
/// <para>
/// 期限: 最初のバイトか終わりが <see cref="NameListingLimits.FirstResponse"/> までに届かなければ打ち切る。SFTP だけを許すサーバーは、
/// コマンドの代わりに SFTP のサーバーを動かし、入力を待ったまま返さない。打ち切ったら、止める合図と入力の終わりを送ってチャンネルを閉じ、
/// 閉じ終わるのを短い期限で待ってから戻る (チャンネルを残さない)。
/// </para>
/// </remarks>
public sealed partial class SshNetSftpSession
{
    private static readonly PropertyInfo? ClientSessionProperty =
        typeof(BaseClient).GetProperty("Session", BindingFlags.Instance | BindingFlags.NonPublic);

    private static readonly ConstructorInfo? CommandConstructor = typeof(SshCommand)
        .GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic)
        .FirstOrDefault(c => c.GetParameters() is [var session, var text, var encoding]
            && session.ParameterType.Name == "ISession" && text.ParameterType == typeof(string) && encoding.ParameterType == typeof(Encoding));

    /// <summary>止めた後、チャンネルが閉じ終わるのを待つ上限。</summary>
    private static readonly TimeSpan CommandCleanupTimeout = TimeSpan.FromSeconds(3);

    /// <summary>SFTP と同じ接続の上でコマンドを作れるか (SSH.NET の内部の形が想定どおりか)。試験用。</summary>
    internal static bool CanCreateCommandOnSameConnection => ClientSessionProperty is not null && CommandConstructor is not null;

    public async Task<NameListingResult> ListNamesAsync(string directory, NameListingCommand command, NameListingLimits limits, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var client = _client;
        if (client is null || !client.IsConnected)
        {
            return new NameListingResult { Status = NameListingStatus.ConnectionLost, Detail = "SFTP 接続がありません。" };
        }

        var nonce = NameListingScript.NewNonce();
        var text = NameListingScript.Build(directory, command, nonce);
        SshCommand? ssh;
        try
        {
            var session = ClientSessionProperty?.GetValue(client);
            ssh = session is null || CommandConstructor is null ? null : (SshCommand)CommandConstructor.Invoke([session, text, Encoding.UTF8]);
        }
        catch (Exception ex) when (ex is TargetInvocationException or ArgumentException or MemberAccessException or InvalidCastException or NotSupportedException)
        {
            ssh = null;
        }

        if (ssh is null)
        {
            return NameListingResult.NotSupported("SSH ライブラリの内部の形が想定と違うため、SFTP と同じ接続の上でコマンドを実行できません。") with { Command = text };
        }

        var watch = Stopwatch.StartNew();

        // チャンネルを開く・実行を求める部分は、応答を待つ同期処理なので、別のスレッドで行う (外側の Task はその部分の終わり)。
        var starting = Task.Factory.StartNew(() => ssh.ExecuteAsync(CancellationToken.None), CancellationToken.None, TaskCreationOptions.DenyChildAttach, TaskScheduler.Default);
        var running = starting.Unwrap();
        NameListingStatus? stopped = null;
        try
        {
            while (!running.IsCompleted)
            {
                await Task.WhenAny(running, Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken)).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (running.IsCompleted)
                {
                    break;
                }

                var buffered = ssh.OutputStream.Length + ssh.ExtendedOutputStream.Length;
                if (ssh.OutputStream.Length > limits.MaxBytes)
                {
                    stopped = NameListingStatus.TooLarge;
                }
                else if ((buffered == 0 && watch.Elapsed > limits.FirstResponse) || watch.Elapsed > limits.Total)
                {
                    stopped = NameListingStatus.TimedOut;
                }

                if (stopped is not null)
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            await StopCommandAsync(ssh, starting).ConfigureAwait(false);
            throw;
        }

        if (stopped is { } why)
        {
            var elapsed = watch.Elapsed;
            if (!await StopCommandAsync(ssh, starting).ConfigureAwait(false))
            {
                Log.Debug($"名前だけの一覧: 止めたコマンドのチャンネルが {CommandCleanupTimeout.TotalSeconds:0} 秒で閉じ終わりませんでした (背景で閉じ続けます)");
            }

            return new NameListingResult
            {
                Status = why,
                Command = text,
                Elapsed = elapsed,
                Detail = why == NameListingStatus.TimedOut
                    ? $"コマンドが {NameListingScript.Seconds(elapsed)} 秒以内に返りませんでした (SFTP だけを許すサーバーでは、コマンドの代わりに SFTP が動き、返ってきません)"
                    : $"出力が上限 ({limits.MaxBytes / (1024 * 1024)} MiB) を超えました",
            };
        }

        try
        {
            try
            {
                await running.ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is SshException or ObjectDisposedException or InvalidOperationException or System.Net.Sockets.SocketException)
            {
                var lost = !client.IsConnected;
                return new NameListingResult
                {
                    Status = lost ? NameListingStatus.ConnectionLost : NameListingStatus.Refused,
                    Command = text,
                    Elapsed = watch.Elapsed,
                    Detail = lost ? "接続が切れました" : $"サーバーがコマンドの実行を受け付けませんでした ({LoginPrompts.Sanitize(ex.Message, 200)})",
                };
            }

            var elapsed = watch.Elapsed;
            var output = ReadAll(ssh.OutputStream, limits.MaxBytes + 1);
            if (output.Length > limits.MaxBytes)
            {
                return new NameListingResult { Status = NameListingStatus.TooLarge, Command = text, Elapsed = elapsed, Detail = "出力が上限を超えました" };
            }

            var (names, problem) = NameListingScript.Parse(output, command, nonce);
            if (names is null)
            {
                var error = ssh.ExtendedOutputStream.Length > 0 ? Encoding.UTF8.GetString(ReadAll(ssh.ExtendedOutputStream, 4096)) : string.Empty;
                var exit = ssh.ExitStatus is { } code ? $"終了コード {code}" : ssh.ExitSignal is { } signal ? $"シグナル {signal}" : "終了コードなし";
                var detail = $"{problem}。{exit}" + (error.Length > 0 ? $"、標準エラー「{LoginPrompts.Sanitize(error, 200)}」" : string.Empty);
                return new NameListingResult
                {
                    Status = ssh.ExitStatus is { } failed && failed != 0 ? NameListingStatus.Failed : NameListingStatus.Malformed,
                    Command = text,
                    Elapsed = elapsed,
                    Detail = detail,
                };
            }

            return new NameListingResult { Status = NameListingStatus.Ok, Names = names, Command = text, Elapsed = elapsed };
        }
        finally
        {
            ssh.Dispose();
        }
    }

    /// <summary>終わっていないコマンドを止め、チャンネルを閉じる (閉じ終わるのを短い期限で待つ)。</summary>
    private static async Task<bool> StopCommandAsync(SshCommand ssh, Task<Task> starting)
    {
        var cleanup = Task.Run(async () =>
        {
            try
            {
                // チャンネルを開く部分が終わってから止める (開いている途中で捨てると、開いたチャンネルが残る)。
                await starting.ConfigureAwait(false);
            }
            catch (Exception)
            {
                // 開けなかった。閉じるものも無い。
            }

            try
            {
                ssh.CancelAsync(forceKill: true, millisecondsTimeout: 500);
            }
            catch (Exception)
            {
                // 既に終わっている・始まっていない。
            }
            finally
            {
                try
                {
                    // 入力の終わりと、チャンネルを閉じる知らせを送る (SFTP のサーバーが代わりに動いていても、これで終わる)。
                    ssh.Dispose();
                }
                catch (Exception)
                {
                    // 切れた接続の後始末で出る例外は、意味が無い。
                }
            }
        });

        try
        {
            await cleanup.WaitAsync(CommandCleanupTimeout).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException)
        {
            // 応答の無い接続。閉じる処理は背景で続く (接続を閉じれば、チャンネルも一緒に無くなる)。
            return false;
        }
    }

    private static byte[] ReadAll(Stream stream, long limit)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        while (buffer.Length < limit)
        {
            var read = stream.Read(chunk, 0, chunk.Length);
            if (read == 0)
            {
                break;
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }
}
