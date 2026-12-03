using System.Diagnostics;
using SftpWatcher.Core.Sftp;

namespace SftpWatcher.Core;

/// <summary>接続テストの 1 項目の結果。</summary>
public sealed record ConnectionTestStep(string Name, bool Ok, string Message);

/// <summary>接続テスト全体の結果。</summary>
public sealed record ConnectionTestResult(IReadOnlyList<ConnectionTestStep> Steps, HostKeyInfo? HostKey)
{
    public bool Ok => Steps.Count > 0 && Steps.All(s => s.Ok);
}

/// <summary>
/// 接続テスト (SPEC 4.1): ホスト鍵と認証、リモートディレクトリの読み取り、保存先への書き込みを順に確かめる。
/// リモートには何も書かない。
/// </summary>
public static class ConnectionTester
{
    public static async Task<ConnectionTestResult> RunAsync(WatchOptions options, ISftpSessionFactory factory, CancellationToken cancellationToken)
    {
        var steps = new List<ConnectionTestStep>();
        HostKeyInfo? hostKey = null;

        var session = factory.Create(options.Connection);
        await using (session.ConfigureAwait(false))
        {
            var watch = Stopwatch.StartNew();
            try
            {
                await session.ConnectAsync(cancellationToken).ConfigureAwait(false);
                hostKey = session.HostKey;
                steps.Add(new("ホスト鍵", true, hostKey is null ? "確認しました。" : $"{hostKey.Algorithm} {hostKey.DisplaySha256}"));
                steps.Add(new("認証", true, $"{options.Connection.UserName} でログインできました ({watch.Elapsed.TotalSeconds:F1} 秒)。"));
            }
            catch (SftpHostKeyException ex)
            {
                hostKey = ex.Presented;
                steps.Add(new("ホスト鍵", false, ex.Message));
                return new(steps, hostKey);
            }
            catch (Exception ex) when (ex is SftpAuthenticationException or SftpInteractionRequiredException)
            {
                // 認証の失敗も、質問への入力が得られなかった場合 (取り消し・時間切れ) も、認証の項目として知らせる。
                steps.Add(new("ホスト鍵", true, session.HostKey is { } k ? $"{k.Algorithm} {k.DisplaySha256}" : "確認しました。"));
                steps.Add(new("認証", false, ex.Message));
                return new(steps, session.HostKey);
            }
            catch (Exception ex) when (ex is SftpWatcherException or System.Net.Sockets.SocketException or TimeoutException)
            {
                steps.Add(new("接続", false, $"サーバーへ接続できません: {ex.Message}"));
                return new(steps, hostKey);
            }

            // リモートディレクトリ: 最初の何件かを読めれば十分 (全件を待たない)。
            watch.Restart();
            try
            {
                var seen = 0;
                await foreach (var _ in session.ListDirectoryAsync(options.RemoteDirectory, 1, cancellationToken).ConfigureAwait(false))
                {
                    if (++seen >= 100)
                    {
                        break;
                    }
                }

                steps.Add(new("リモートディレクトリ", true, $"{options.RemoteDirectory} を読めました。"));
            }
            catch (RemoteNotFoundException)
            {
                // 監視そのものは、現れるまで待つので始められる。ただしテストとしては知らせる。
                steps.Add(new("リモートディレクトリ", false, $"{options.RemoteDirectory} がありません。Proposal と Run の番号を確認してください (Run の開始前なら、監視を始めれば現れるまで待ちます)。"));
            }
            catch (RemoteAccessDeniedException)
            {
                steps.Add(new("リモートディレクトリ", false, $"{options.RemoteDirectory} を読む権限がありません。"));
            }
            catch (SftpWatcherException ex)
            {
                steps.Add(new("リモートディレクトリ", false, ex.Message));
            }
        }

        try
        {
            LocalFileStore.ProbeWritable(options.LocalDirectory);
            var free = LocalFileStore.GetAvailableFreeSpace(options.LocalDirectory);
            var freeText = free >= 0 ? $" (空き {free / (1024.0 * 1024 * 1024):F1} GB)" : string.Empty;
            steps.Add(new("保存先", true, $"{options.LocalDirectory} に書き込めます{freeText}。"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            steps.Add(new("保存先", false, $"{options.LocalDirectory} に書き込めません: {ex.Message}"));
        }

        return new(steps, hostKey);
    }
}
