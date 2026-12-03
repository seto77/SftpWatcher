using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using SftpWatcher.Core;
using SftpWatcher.Core.Sftp;

namespace SftpWatcher.WinForms;

/// <summary>
/// 開発用: 画面を実際に描画して PNG に保存する (レイアウトと動作の確認用)。
/// 設定を保存せずに終わるので、利用者の設定ファイルは書き換えない。
/// </summary>
/// <remarks>
/// <c>SftpWatcher.exe --screenshot &lt;出力先.png&gt; [モード] [秒]</c>
/// <list type="bullet">
/// <item><c>main</c>: 小窓を開いた直後の見た目 (設定ファイルの内容で、止まっている状態)。</item>
/// <item><c>small-watching</c> / <c>small-waiting</c> / <c>small-attention</c> / <c>small-stopped</c> / <c>small-stopping</c> /
/// <c>small-behind</c> / <c>small-catching-up</c>: 小窓の通常表示を、作り物の状況で開く (監視中 / 再接続待ち / 要対応 / 停止 / 停止処理中 /
/// 転送待ちが増え続けている / 溜まった分を古い順に取得中)。
/// <c>small-</c> の代わりに <c>mini-</c> で最小表示、<c>details-</c> で [詳細・ログ] を開いた表示。サーバーへは接続しない。
/// ほかに <c>empty</c> (一覧は読めているが、対象が 1 件も無い) / <c>empty-links</c> (取得しない設定のリンクだけ) /
/// <c>unverified</c> (取得済みの内容を確かめられていないものがある)。</item>
/// <item><c>small-previous</c> / <c>small-previous-stopped</c> / <c>small-previous-diff</c>: 前回の Run の記録があるときの、起動した直後
/// (中断されていた / 利用者が止めていた / 保存してある設定が前回の Run と違う)。</item>
/// <item>取得後に変わった画像の、自動の取り直し: 上の <c>small-</c> / <c>mini-</c> / <c>details-</c> に <c>refetch-ok</c> (うまくいっている) /
/// <c>refetch-held</c> (入れ替えから手を引いた・確認待ち) / <c>refetch-suspended</c> (多すぎて止めた) を続ける。
/// <c>attention-list-refetch-held</c> などで、「要確認」の一覧の画面。<c>small-refetch-pending</c> は、[取り直す] を押した直後 (確認中)。</item>
/// <item>ログインの方式: <c>prompt-code</c> / <c>prompt-two</c> / <c>prompt-echo</c> / <c>prompt-rejected</c> / <c>prompt-retry</c> (サーバーの質問に答える画面:
/// 1 問 / 2 問目 / 文字を見せる欄と案内 / 設定のパスワードが通らなかった後 / 1 問目を自動で答え、前に入力したコードが通らなかった後)、<c>small-login</c> / <c>mini-login</c> (ログインの入力待ち)、
/// <c>ask-password</c> (開始の前にパスワードを尋ねる画面)、<c>test-result-code</c> / <c>test-result-plain</c> / <c>test-result-rejected</c>
/// (接続テストの結果)。</item>
/// <item><c>stop-confirm</c> / <c>abort-confirm</c> / <c>close-confirm</c> / <c>resume-choice</c>: 停止・中断・終了の確認と、
/// 前回の Run と設定が違うときの選択の画面 (Windows の標準のダイアログなので、画面そのものを写す。150 % の模擬は効かない)。</item>
/// <item><c>advanced</c> / <c>settings-1</c> 〜 <c>settings-4</c>: 設定画面の各タブ (<c>advanced</c> は「監視と転送」)。
/// <c>settings-first</c> (初回)、<c>settings-broken</c> (設定を読めなかったとき)、<c>settings-watching</c> (監視中)。<c>about</c> ([このソフトについて])。</item>
/// <item><c>run</c>: 設定ファイルの内容で「監視開始」を押し、指定の秒数だけ動かしてから写す
/// (環境変数 <c>SFTPWATCHER_SETTINGS</c> で試験用の設定を渡して使う。実際のサーバーへ接続する)。</item>
/// <item><c>browse</c>: 設定ファイルの接続先で、リモートのフォルダを選ぶ画面を開く (実際のサーバーへ接続する)。</item>
/// <item><c>browse-folders</c> / <c>browse-few</c> / <c>browse-many</c> / <c>browse-links</c> / <c>browse-empty</c>:
/// リモートのフォルダを選ぶ画面を、作り物のフォルダ (フォルダだけ / ファイルが少し / 数万件 / リンクばかり / 対象 0 件) で開く。
/// <c>browse-links-off</c> は、リンクを取得しない設定で、リンクばかりのフォルダを開いたとき。
/// <c>browse-reverted</c> は、開けないフォルダへ移ろうとして、前のフォルダの表示に戻った直後。サーバーへは接続しない。</item>
/// </list>
/// 環境変数 <c>SFTPWATCHER_SHOT_DPI</c> に 144 (= 150 %) などを入れると、窓を開いたあとで「表示の拡大率が違う画面へ移った」という
/// Windows の知らせ (WM_DPICHANGED) を送り、WinForms 自身の拡大の処理を通してから写す (画面をまたいで窓を動かしたときの確認)。
/// 環境変数 <c>SFTPWATCHER_SHOT_SCALE</c> に 150 などを入れると、文字と配置をその倍率に拡大して写す
/// (表示の拡大率 150 % の画面での、切れ・重なりを確かめるための模擬。実際の拡大率は変えられないので、
/// 文字の大きさと部品の位置・大きさを同じ比率で拡大している)。
/// 環境変数 <c>SFTPWATCHER_SHOT_GRAPH</c> に 20・5・1 を入れると、小窓の受信の速さのグラフを、その範囲 (直近の分) で写す (無ければ既定の 5 分)。
/// </remarks>
internal static class Screenshot
{
    /// <summary>撮影のときだけ使う、追加の拡大率 (1 = 等倍)。コードで決めている大きさにも掛ける。</summary>
    public static float ExtraScale { get; private set; } = 1f;

    /// <summary>
    /// 撮影のモードで動いているか。撮影のときは、窓を前面に出さず、フォーカスも取らず、どんな失敗でも画面には何も出さない
    /// (開発に使っている PC の、ふだんの作業を邪魔しないため)。
    /// </summary>
    public static bool Active { get; private set; }

    // 撮影のときに窓を置く場所 (どのモニターにも映らない所)。描画は窓の中身から取るので、画面に映っていなくても撮れる。
    private static readonly Point OffScreen = new(-30000, -30000);

    // 何が起きても、窓を開いたまま残さないための見張り。
    private static System.Threading.Timer? _watchdog;
    private static string _reportPath = string.Empty;

    /// <summary>画面を描画して画像に保存し、終了する。</summary>
    /// <returns>0: 撮れた。2: 予期しない失敗。3: 時間切れ。4: この画面は撮れなかった (標準のダイアログを、画面に頼らずに写せなかった)。</returns>
    public static int Capture(string outputPath, string which, int seconds)
    {
        Active = true;
        _reportPath = Path.GetFullPath(outputPath) + ".failed.txt";
        try
        {
            File.Delete(_reportPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        // 全体の時間切れ。待ちが残っても、必ず終わる (終わるときも、画面には何も出さない)。
        _watchdog = new System.Threading.Timer(
            _ => Fail(3, $"{which}: 時間内に終わりませんでした。"),
            null,
            TimeSpan.FromSeconds(Math.Clamp(seconds, 0, 120) + 20),
            Timeout.InfiniteTimeSpan);
        try
        {
            return Run(outputPath, which, seconds);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Fail(2, $"{which}: {ex}");
            return 2;
        }
    }

    /// <summary>
    /// 撮影の途中で、画面のスレッドに予期しない例外が出たときの扱い。画面には何も出さない。
    /// </summary>
    internal static void OnError(Exception? exception)
    {
        if (exception is ArgumentNullException { ParamName: "dc" })
        {
            // 窓の描き直し (WM_PAINT) で、Windows が描画先を渡してくれなかった (画面がロックされている、など)。
            // 撮影は、窓の中身を自前の描画先へ描かせて取るので、この失敗は結果に関係しない。記録だけして続ける。
            Note("窓の描き直しで、描画先を得られませんでした (画面がロックされている、など)。撮影は続けます。");
            return;
        }

        Fail(2, exception?.ToString() ?? "予期しないエラー");
    }

    private static void Note(string message)
    {
        try
        {
            File.AppendAllText(_reportPath.Length > 0 ? _reportPath + ".note.txt" : Path.Combine(Path.GetTempPath(), "sftpwatcher-screenshot.note.txt"), $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}\r\n");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
        }
    }

    /// <summary>
    /// 撮影のモードを、すぐに終える。ふつうの終わり方 (<see cref="Environment.Exit"/>) は、画面のスレッドが止まっていると
    /// 終了の後始末で待ち続けることがあり、見えない窓を持ったプロセスが残る。撮影では、後始末するものが無いので、待たずに終える。
    /// </summary>
    private static void Exit(int exitCode)
    {
        TerminateProcess(GetCurrentProcess(), (uint)exitCode);
        Environment.Exit(exitCode);
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateProcess(IntPtr process, uint exitCode);

    /// <summary>撮影の失敗を記録して終わる。画面には何も出さない。</summary>
    internal static void Fail(int exitCode, string message)
    {
        try
        {
            File.AppendAllText(_reportPath.Length > 0 ? _reportPath : Path.Combine(Path.GetTempPath(), "sftpwatcher-screenshot.failed.txt"), $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}\r\n");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
        }

        Exit(exitCode);
    }

    private static int Run(string outputPath, string which, int seconds)
    {
        if (int.TryParse(Environment.GetEnvironmentVariable("SFTPWATCHER_SHOT_SCALE"), out var percent) && percent is > 100 and <= 300)
        {
            ExtraScale = percent / 100f;
        }

        using var form = Create(which);
        ApplyExtraScale(form);

        // 画面の外に、前面に出さずに開く (フォームは ShowWithoutActivation で、フォーカスを取らない)。
        form.StartPosition = FormStartPosition.Manual;
        form.Location = OffScreen;
        form.ShowInTaskbar = false;
        var confirm = which is "stop-confirm" or "abort-confirm" or "close-confirm" or "resume-choice" or "ask-password"
            or "dest-rejected" or "dest-unknown" or "dest-rejected-resume" or "missing-drive" or "hostkey"
            || which.StartsWith("attention-list-", StringComparison.Ordinal) || which.StartsWith("test-result-", StringComparison.Ordinal);

        form.Shown += async (_, _) =>
        {
            // 前回の窓の位置を戻す処理が、画面の中へ動かしていることがある。
            form.Location = OffScreen;
            if (which == "run" && form is MainForm main)
            {
                main.StartForDemo();
                await Task.Delay(TimeSpan.FromSeconds(seconds));
            }
            else if (which == "browse")
            {
                // 接続して一覧が出るのを待つ。
                await Task.Delay(TimeSpan.FromSeconds(seconds));
            }
            else if (which == "browse-reverted" && form is RemoteFolderDialog browsing)
            {
                // 一覧が出てから、開けないフォルダへ移ろうとする (前のフォルダの表示に戻る)。
                await Task.Delay(900);
                await browsing.NavigateAsync("/xustrg0/2026A8001/detector/run/123456/dark");
                await Task.Delay(400);
            }
            else
            {
                // 最初の描画とタイマーの 1 周を待ってから写す。
                await Task.Delay(900);
            }

            if (int.TryParse(Environment.GetEnvironmentVariable("SFTPWATCHER_SHOT_DPI"), out var dpi) && dpi is > 96 and <= 288)
            {
                // 表示の拡大率が高い画面へ窓を移したときと同じ知らせ (WM_DPICHANGED) を送り、WinForms 自身の拡大の処理を通してから写す。
                SimulateDpiChange(form, dpi);
                await Task.Delay(1200);
            }

            if (confirm && form is MainForm owner)
            {
                // ダイアログを開くと、閉じるまで戻ってこない。開いている間に動くタイマーで、ダイアログが現れるのを待って写して終わる。
                // 標準のダイアログ (Windows が描くもの) は、現れたらすぐ画面の外へ動かし、窓の中身を直接写す (画面そのものは写さない)。
                var polls = 0;
                var movedAt = 0;
                var shot = new System.Windows.Forms.Timer { Interval = 50 };
                shot.Tick += (_, _) =>
                {
                    polls++;
                    var popup = GetWindow(owner.Handle, 6 /* GW_ENABLEDPOPUP */);
                    if (popup == IntPtr.Zero || popup == owner.Handle)
                    {
                        if (polls > 100)
                        {
                            shot.Stop();
                            Fail(4, $"{which}: 確認の画面が現れませんでした。");
                        }

                        return;
                    }

                    if (movedAt == 0)
                    {
                        // 位置だけを変える (大きさ・重なり順・フォーカスには触れない)。動かした後の描き直しを、少し待つ。
                        SetWindowPos(popup, IntPtr.Zero, OffScreen.X, OffScreen.Y, 0, 0, 0x0001 /* NOSIZE */ | 0x0004 /* NOZORDER */ | 0x0010 /* NOACTIVATE */);
                        movedAt = polls;
                        return;
                    }

                    if (polls - movedAt < 8)
                    {
                        return;
                    }

                    shot.Stop();
                    if (!SaveWindow(popup, outputPath))
                    {
                        Fail(4, $"{which}: 確認の画面を写せませんでした (画面に頼らない写し方が、このダイアログでは使えませんでした)。");
                    }

                    Exit(0);
                };
                shot.Start();
                switch (which)
                {
                    case "stop-confirm":
                        owner.ClickForDemo("btnStop");
                        break;
                    case "abort-confirm":
                        owner.ClickForDemo("btnAbort");
                        break;
                    case "resume-choice":
                        owner.ClickForDemo("btnStart");
                        break;
                    case var list when list.StartsWith("attention-list-", StringComparison.Ordinal):
                        owner.OpenAttentionListForDemo();
                        break;
                    case "ask-password":
                        owner.AskPassword("tanaka@xhpcfep.hpc.spring8.or.jp:22");
                        break;
                    case "dest-rejected":
                        owner.AskDestinationRejected(new MainForm.DestinationQuestion(
                            @"D:\SACLA\Data\2026A8001\123456", "tanaka@xhpcfep.hpc.spring8.or.jp:22:/xustrg0/2026A8001/detector/run/123455", null, @"D:\SACLA\Data\2026A8001\123456_2", false));
                        break;
                    case "dest-unknown":
                        owner.AskDestinationRejected(new MainForm.DestinationQuestion(
                            @"D:\SACLA\Data\2026A8001\123456", null, "持ち主の記録は無いが、ほかの取得元の履歴が残っています", @"D:\SACLA\Data\2026A8001\123456_2", false));
                        break;
                    case "dest-rejected-resume":
                        owner.AskDestinationRejected(new MainForm.DestinationQuestion(
                            @"D:\SACLA\Data\2026A8001\123456", "tanaka@xhpcfep.hpc.spring8.or.jp:22:/xustrg0/2026A8001/detector/run/123455", null, null, true));
                        break;
                    case "hostkey":
                        ConnectionUi.ConfirmHostKey(owner, new HostKeyInfo("xhpcfep.hpc.spring8.or.jp", 22, "ssh-ed25519", 256, "nThbg6kXUpJWGl7E1IGOCspRomTxdCARLviKw6E5SY8", "16:27:ac:a5:76:28:2d:36:63:1b:56:4d:eb:df:a6:48"));
                        break;
                    case "missing-drive":
                        owner.AskStartInNewDestination(@"E:\SACLA\Data\2026A8001\123456", @"D:\SACLA\Data\2026A8001\123456");
                        break;
                    case var test when test.StartsWith("test-result-", StringComparison.Ordinal):
                        ShowDemoTestResult(owner, test["test-result-".Length..]);
                        break;
                    default:
                        owner.Close();
                        break;
                }

                return;
            }

            if (which.StartsWith("details-", StringComparison.Ordinal) && form is MainForm detailed
                && Environment.GetEnvironmentVariable("SFTPWATCHER_SHOT_DETAILS_AT") is { Length: > 0 } marker)
            {
                // [詳細・ログ] の、指定した行のところまで送ってから写す。
                detailed.ScrollDetailsForDemo(marker);
                await Task.Delay(200);
            }

            Save(form, outputPath);
            if (form is MainForm window && Environment.GetEnvironmentVariable("SFTPWATCHER_SHOT_OVERLAY") is { Length: > 0 } overlayReport)
            {
                // タスクバーの印を付けられたか (0 なら成功) を、確認用に書き出す。
                File.WriteAllText(overlayReport, $"{which}: SetOverlayIcon = 0x{window.OverlayResult:X8}\r\n");
            }

            // 設定を保存せずに終わる (FormClosing の保存を通さない)。
            Exit(0);
        };

        Application.Run(form);
        return 0;
    }

    private static Form Create(string which)
    {
        var factory = new SshNetSftpSessionFactory();
        switch (which)
        {
            case "browse":
                return CreateBrowseDialog();

            case "browse-folders":
            case "browse-few":
            case "browse-many":
            case "browse-links":
            case "browse-links-off":
            case "browse-reverted":
            case "browse-empty":
            {
                var connection = new ConnectionSettings { Host = "xhpcfep.hpc.spring8.or.jp", UserName = "tanaka" };
                var path = which == "browse-folders" ? "/xustrg0/2026A8001/detector/run" : "/xustrg0/2026A8001/detector/run/123456";
                var scenario = which["browse-".Length..];
                return new RemoteFolderDialog(
                    new DemoRemote(scenario == "links-off" ? "links" : scenario),
                    connection,
                    path,
                    "*.img",
                    followSymlinks: scenario != "links-off");
            }

            case "advanced":
            case "settings-1":
            case "settings-2":
            case "settings-3":
            case "settings-4":
            case "settings-first":
            case "settings-broken":
            case "settings-watching":
            {
                var store = new SettingsStore();
                store.Load();
                var secrets = new SessionSecrets();
                secrets.RestoreFrom(store.Current);
                var reason = which switch
                {
                    "settings-first" => SettingsOpenReason.FirstRun,
                    "settings-broken" => SettingsOpenReason.Unreadable,
                    _ => SettingsOpenReason.Normal,
                };
                var form = new SettingsForm(store, secrets, factory, NullLog.Instance, watching: which == "settings-watching", reason);
                form.SelectTab(which switch
                {
                    "settings-2" => 1,
                    "advanced" or "settings-3" => 2,
                    "settings-4" or "settings-watching" => 3,
                    _ => 0,
                });
                return form;
            }

            case "prompt-code":
            case "prompt-two":
            case "prompt-echo":
            case "prompt-rejected":
            case "prompt-retry":
                return new AuthenticationPromptDialog(DemoQuestion(which["prompt-".Length..])) { StartPosition = FormStartPosition.Manual };

            case "about":
                return new AboutDialog(() => { }) { StartPosition = FormStartPosition.Manual };

            case "ask-password":
            case "hostkey":
            case "dest-rejected":
            case "dest-unknown":
            case "dest-rejected-resume":
            case "missing-drive":
                return new MainForm { SuppressStartupDialogs = true };

            case "corrections":
            {
                var at = new DateTime(2026, 11, 26, 1, 12, 3, DateTimeKind.Utc);
                return new CorrectionsDialog(
                [
                    new Correction(at, "det_018412.img", "3f9a1c2e77aa", "b81d04c95e10", "取得後にサーバー側で更新", @".sftpwatcher\replaced\det_018412.img.20261126-101203", "op-1"),
                    new Correction(at.AddMinutes(48), "det_018455.img", "0c44e1aa9b20", "7d2f3b6610ce", "取得後にサーバー側で更新", @".sftpwatcher\replaced\det_018455.img.20261126-110004", "op-2"),
                    new Correction(at.AddHours(3), "det_018412.img", "b81d04c95e10", "e5a7730f21d4", "取得後にサーバー側で更新", @".sftpwatcher\replaced\det_018412.img.20261126-131231", "op-3"),
                ],
                @"D:\SACLA\Data\2026A8001\123456");
            }

            case "stop-confirm":
            case "close-confirm":
                return CreateDemoWindow("watching", compact: false, details: false);

            case "abort-confirm":
                return CreateDemoWindow("stopping", compact: false, details: false);

            case "small-previous":
            case "small-previous-stopped":
            case "small-previous-diff":
            case "resume-choice":
            {
                // 前回の Run の記録があるときの、起動した直後。対象は設定ファイルのものを使い、-diff と resume-choice では別の Run にする。
                var target = RunTarget.FromSettings(AppSettings.Load());
                if (which is "small-previous-diff" or "resume-choice")
                {
                    target.RemoteDirectory = "/xustrg0/2026A8001/detector/run/123455";
                    target.LocalDirectory = @"D:\SACLA\Data\2026A8001\123455";
                }

                var now = DateTime.UtcNow;
                var form = new MainForm { SuppressStartupDialogs = true };
                form.ShowDemoPrevious(new RunInfo
                {
                    RunId = "demo",
                    Target = target,
                    StartedUtc = now.AddHours(-20),
                    LastScanUtc = now.AddHours(-9),
                    LastNewSaveUtc = now.AddHours(-9).AddSeconds(-40),
                    State = which == "small-previous-stopped" ? RunEndState.UserStopped : RunEndState.Running,
                });
                return form;
            }
        }

        if (which.StartsWith("test-result-", StringComparison.Ordinal))
        {
            return CreateDemoWindow("stopped", compact: false, details: false);
        }

        foreach (var (prefix, compact, details) in new[] { ("small-", false, false), ("mini-", true, false), ("details-", false, true), ("attention-list-", false, false) })
        {
            if (which.StartsWith(prefix, StringComparison.Ordinal))
            {
                return CreateDemoWindow(which[prefix.Length..], compact, details);
            }
        }

        return new MainForm { SuppressStartupDialogs = true };
    }

    // ---------------------------------------------------------------- 小窓の、作り物の状況

    private static MainForm CreateDemoWindow(string state, bool compact, bool details)
    {
        var options = new WatchOptions
        {
            Connection = new ConnectionSettings { Host = "xhpcfep.hpc.spring8.or.jp", UserName = "tanaka" },
            RemoteDirectory = "/xustrg0/2026A8001/detector/run/123456",
            LocalDirectory = @"D:\SACLA\Data\2026A8001\123456",
        };
        var form = new MainForm { SuppressStartupDialogs = true };
        var (status, reason) = DemoStatus(state);
        form.ShowDemo(status, options, compact, details, reason, DemoChanged(state));

        // 環境変数 SFTPWATCHER_SHOT_GRAPH に 20・5・1 を入れると、受信の速さのグラフを、その範囲 (分) で写す (無ければ既定の 5 分)。
        if (int.TryParse(Environment.GetEnvironmentVariable("SFTPWATCHER_SHOT_GRAPH"), out var graphMinutes))
        {
            form.SelectSpeedRange(SpeedRanges.FromMinutes(graphMinutes));
        }

        // 切り戻しの情報に出す、まだ取得していない画像の名前 (件数は、2 行目の「未取得」と同じ)。
        if (status is { } shown)
        {
            var now = DateTime.UtcNow;
            var notFetched = Enumerable.Range(0, Math.Min(shown.Counts.NotFetched, NotFetchedSnapshot.Shown))
                .Select(i => new NotFetchedFile($"det_{18531 - i:000000}.img", 29_495_296, now.AddSeconds(-3 - i * 4), i == 0 ? FileState.Stabilizing : FileState.Queued, IsRefetch: false))
                .ToList();
            form.ShowDemoNotFetched(new NotFetchedList(notFetched, shown.Counts.NotFetched));
        }

        if (state == "login")
        {
            // 夜中に入力待ちに入って、朝まで誰も気付かなかった、という状況。
            form.ShowDemoLogin(DateTime.UtcNow.AddHours(-4).AddMinutes(-20), null);
        }
        else if (state == "confirm")
        {
            form.ShowDemoCorrections(2);
        }
        else if (state == "slept")
        {
            // ふたを閉じて一晩。朝、開けた直後。
            form.ShowDemoSlept(DateTime.UtcNow.AddHours(-6).AddMinutes(-28).AddSeconds(-40), DateTime.UtcNow.AddSeconds(-40));
        }
        else if (state == "refetch-pending")
        {
            // [取り直す] を押した直後 (置き換わるまで 30 秒以上かかる)。
            form.ShowDemoRefetchPending(["det_018412.img", "det_018455.img", "det_018390.img"]);
        }
        else if (state == "approve")
        {
            form.ShowDemoLogin(null, new ServerNotice("スマートフォンのアプリに通知を送りました。承認してください。", IsBanner: false, DateTime.UtcNow.AddSeconds(-8)));
        }

        return form;
    }

    // ---------------------------------------------------------------- ログインの方式の、作り物

    /// <summary>サーバーの質問に答える画面の、作り物の質問。</summary>
    private static LoginQuestion DemoQuestion(string kind)
    {
        const string identity = "tanaka@xhpcfep.hpc.spring8.or.jp:22";
        var deadline = Environment.TickCount64 + 88_000;
        return kind switch
        {
            "two" => new LoginQuestion(
                new InteractivePrompt(string.Empty, "Verification code:", IsEchoed: false) { Index = 2, Count = 2, Kind = InteractivePromptKind.OneTimeCode },
                identity,
                Environment.TickCount64 + 17_000,
                [new EarlierPrompt("Password:", EarlierAnswer.Typed)]),
            "retry" => new LoginQuestion(
                new InteractivePrompt(string.Empty, "Verification code:", IsEchoed: false)
                {
                    Index = 2, Count = 2, Kind = InteractivePromptKind.OneTimeCode, PreviousAnswer = PreviousAnswer.RejectedWithSavedPassword,
                    Earlier = [new EarlierPrompt("Password:", EarlierAnswer.SavedPassword)],
                },
                identity,
                deadline,
                [new EarlierPrompt("Password:", EarlierAnswer.SavedPassword)]),
            "echo" => new LoginQuestion(
                new InteractivePrompt("スマートフォンの認証アプリを開き、「SACLA HPC」に表示されている 6 桁の数字を入力してください。", "ワンタイムパスワード (6 桁):", IsEchoed: true)
                {
                    Banner = "*** SACLA HPC system ***\r\nThis system is for authorized use only. All activities are logged.\r\nメンテナンス: 12 月 3 日 9:00 - 17:00 は利用できません。",
                    Kind = InteractivePromptKind.OneTimeCode,
                },
                identity,
                deadline,
                []),
            "rejected" => new LoginQuestion(
                new InteractivePrompt(string.Empty, "Password:", IsEchoed: false) { Kind = InteractivePromptKind.Password, SavedPasswordWasRejected = true },
                identity,
                deadline,
                []),
            _ => new LoginQuestion(
                new InteractivePrompt(string.Empty, "Verification code:", IsEchoed: false) { Kind = InteractivePromptKind.OneTimeCode },
                identity,
                deadline,
                []),
        };
    }

    /// <summary>接続テストの結果の画面を、作り物の結果で開く。</summary>
    private static void ShowDemoTestResult(MainForm owner, string kind)
    {
        var connection = new ConnectionSettings { Host = "xhpcfep.hpc.spring8.or.jp", UserName = "tanaka", Password = "x" };
        var options = new WatchOptions { Connection = connection, RemoteDirectory = "/xustrg0/2026A8001/detector/run/123456", LocalDirectory = @"D:\SACLA\Data\2026A8001\123456" };
        var key = new ConnectionTestStep("ホスト鍵", true, "ssh-ed25519 SHA256:nThbg6kXUpJWGl7E1IGOCspRomTxdCARLviKw6E5SY8");
        var rest = new[]
        {
            new ConnectionTestStep("リモートディレクトリ", true, "/xustrg0/2026A8001/detector/run/123456 を読めました。"),
            new ConnectionTestStep("保存先", true, @"D:\SACLA\Data\2026A8001\123456 に書き込めます (空き 812.4 GB)。"),
        };
        var outcome = kind switch
        {
            "code" => new ConnectionUi.TestOutcome(new ConnectionTestResult([key, new("認証", true, "tanaka でログインできました (14.2 秒)。"), .. rest], null), 1, true, []),
            "rejected" => new ConnectionUi.TestOutcome(
                new ConnectionTestResult(
                    [key, new("認証", false, "認証に失敗しました。保存してあるパスワードが通りませんでした (サーバーに拒否されました)。パスワードを確かめて入力し直してから、監視を始め直してください。")],
                    null),
                0,
                false,
                []),
            _ => new ConnectionUi.TestOutcome(new ConnectionTestResult([key, new("認証", true, "tanaka でログインできました (0.8 秒)。"), .. rest], null), 0, false, []),
        };
        ConnectionUi.ShowTest(owner, options, outcome);
    }

    /// <summary>「取得後に変わった」の一覧の、作り物 (「要確認」の一覧の画面用)。</summary>
    private static IReadOnlyList<ChangedAfterCompletion> DemoChanged(string state)
    {
        var at = DateTime.UtcNow.AddMinutes(-12);
        return state switch
        {
            "refetch-held" =>
            [
                new ChangedAfterCompletion("det_018390.img", 29_495_296, at.AddMinutes(-1), 29_495_296, at.AddMinutes(-1).AddSeconds(6))
                {
                    Withdrawn = true,
                    Note = HeldNoteDemo,
                },
                new ChangedAfterCompletion("det_018412.img", 29_495_296, at, 29_495_296, at.AddSeconds(41))
                {
                    AutoRefetchGivenUp = true,
                    Note = "自動で 3 回取り直した後も、サーバー側で変わり続けています。自動の取り直しをやめました (手動では取り直せます)。",
                },
                new ChangedAfterCompletion("det_018455.img", 12_288_000, at.AddMinutes(2), 29_495_296, at.AddMinutes(2).AddSeconds(8)),
            ],
            "refetch-suspended" =>
            [
                .. Enumerable.Range(0, 240).Select(i => new ChangedAfterCompletion($"det_{17000 + i:000000}.img", 29_495_296, at.AddSeconds(i * 3), 29_495_296, at.AddHours(9).AddSeconds(i * 3))),
            ],
            _ => [],
        };
    }

    /// <summary>入れ替えから手を引いたときの、要確認の文 (作り物)。</summary>
    private const string HeldNoteDemo = @"サーバー側で更新された新しい版を取得しましたが、ほかのソフトが det_018390.img を開いていたので、入れ替えていません。閉じてから [取り直す] を押してください。  新しい版: D:\SACLA\Data\2026A8001\123456\.sftpwatcher\pending\det_018390.img.20261126-081502-114";

    private static (WatcherStatus? Status, string? StoppedReason) DemoStatus(string state)
    {
        var now = DateTime.UtcNow;
        var counts = default(TrackerCounts) with { Completed = 12485, Stabilizing = 1, Queued = 1, RemoteCountAtLastScan = 12487, PendingLive = 2, PendingBytes = 58_990_592 };
        var watching = new WatcherStatus
        {
            State = WatcherState.Watching,
            DirectoryState = RemoteDirectoryState.Ok,
            Counts = counts,
            LastSuccessfulScan = now.AddSeconds(-6).ToLocalTime(),
            LastSuccessfulScanUtc = now.AddSeconds(-6),
            LastNewArrivalSavedUtc = now.AddSeconds(-18),
            NewArrivalsSaved = 2310,
            ScanSucceededThisConnection = true,
            LastScanDuration = TimeSpan.FromSeconds(0.42),
            ActualScanInterval = TimeSpan.FromSeconds(5),
            ConnectionCount = 2,
            EffectiveTransferConcurrency = 1,
            TransferOperationTimeout = TimeSpan.FromSeconds(60),
            PipelinedListing = true,
            BytesPerSecond = 61.3 * 1024 * 1024,
            FilesDownloaded = 12485,
            LatestName = "det_018529.img",
            LatestPath = @"D:\SACLA\Data\2026A8001\123456\det_018529.img",
            StabilityInterval = TimeSpan.FromSeconds(2),
            ServerProfile = "サーバーの判定: 通常 (1 万件の一覧 0.4 秒、1 応答 100 件、往復 5 ms、リンク 0 件)",
        };

        return state switch
        {
            "watching" or "refetch-pending" or "slept" => (watching, null),
            // ---- 保存先にあるのが古い版のまま (新しい版は取得済み。入れ替えを 1 回試して、手を引いた 2 枚)
            "old" => (watching with
            {
                Counts = counts with { Unpublished = 2, ChangedAfterCompletion = 2 },
                RefetchHeldForUser = 2,
                UnresolvedChanges = 2,
                RefetchAttention =
                [
                    "det_018390.img: " + HeldNoteDemo,
                    @"det_018391.img: サーバー側で更新された新しい版を取得しましたが、保存先の det_018391.img の内容が取得の履歴と違うので、入れ替えていません。det_018391.img を見てください。  新しい版: D:\SACLA\Data\2026A8001\123456\.sftpwatcher\pending\det_018391.img.20261126-081507-503",
                ],
            }, null),
            // ---- 小窓の 3 行: 画像に確認が要る (取得は続いている) / 保存先に前からあった画像を照合している
            "confirm" => (watching with
            {
                Counts = counts with { NeedsAttention = 2 },
                UnverifiedCompletedLinks = 1,
            }, null),
            "verifying" => (watching with
            {
                Counts = counts with { Completed = 240, Stabilizing = 1, Queued = 20, VerificationPending = 18, PendingLive = 3 },
                UnresolvedChanges = 2,
                AutoRefetchInProgress = 2,
            }, null),
            "waiting" => (watching with
            {
                State = WatcherState.ReconnectWait,
                Detail = "16 秒後に再接続します (サーバーからの応答がありません)",
                ScanSucceededThisConnection = false,
                LastSuccessfulScanUtc = now.AddSeconds(-84),
                LastNewArrivalSavedUtc = now.AddSeconds(-98),
                BytesPerSecond = 0,
            }, null),
            "attention" => (watching with
            {
                DiskSpaceLow = true,
                Counts = counts with { Queued = 37, NeedsAttention = 2, PendingBytes = 38L * 29_495_296, PendingLive = 38 },
                LastSuccessfulScanUtc = now.AddSeconds(-4),
                LastNewArrivalSavedUtc = now.AddSeconds(-192),
                Errors = 3,
                BytesPerSecond = 0,
                StabilityNote = "安定待ちを 4.0 秒に延ばしています (取得後に内容が変わったファイルがあったため)",
            }, null),
            "behind" => (watching with
            {
                LongestLiveQueueWait = TimeSpan.FromMinutes(3.4),
                Counts = counts with { Queued = 212, PendingBytes = 213L * 29_495_296, PendingLive = 213, ChangedAfterCompletion = 1 },
                Backlog = new TransferBacklog
                {
                    State = TransferBacklogState.FallingBehind,
                    Queued = 212,
                    QueuedMinuteAgo = 206,
                    LongestNewWait = TimeSpan.FromMinutes(3.4),
                    Observed = TimeSpan.FromSeconds(60),
                    ArrivedLastMinute = 20,
                    SavedLastMinute = 14,
                    RisingInBothWindows = true,
                },
            }, null),
            // ---- 開始・再接続・再開の直後に溜まった分を、古い順に取っていて、転送待ちが減っている (新着は待つことがある)。赤にはしない。
            "catching-up" => (watching with
            {
                LongestLiveQueueWait = TimeSpan.FromSeconds(110),
                LastNewArrivalSavedUtc = null,
                NewArrivalsSaved = 0,
                LatestName = "det_013329.img",
                Counts = counts with { Completed = 13_329, Stabilizing = 4, Queued = 36_708, PendingBytes = 36_712L * 29_495_296, PendingLive = 37 },
                Backlog = new TransferBacklog
                {
                    State = TransferBacklogState.CatchingUp,
                    Queued = 36_708,
                    QueuedMinuteAgo = 43_552,
                    LongestNewWait = TimeSpan.FromSeconds(110),
                    Observed = TimeSpan.FromSeconds(60),
                    ArrivedLastMinute = 20,
                    SavedLastMinute = 6_864,
                },
            }, null),
            // ---- 保存先に書けないので待機している (外付けのドライブが外れた)。元のドライブが戻れば、自動で続ける。
            "dest-unavailable" => (watching with
            {
                State = WatcherState.DestinationUnavailable,
                Detail = @"保存先 D:\SACLA\Data\2026A8001\123456 に書けません (デバイスの準備ができていません)",
                ConnectionCount = 0,
                LastSuccessfulScanUtc = now.AddMinutes(-2).AddSeconds(-14),
                LastNewArrivalSavedUtc = now.AddMinutes(-2).AddSeconds(-20),
                BytesPerSecond = 0,
            }, null),
            "stopping" => (watching with
            {
                State = WatcherState.Stopping,
                Detail = "進行中の転送の完了を待っています",
                Counts = counts with { Stabilizing = 0, Queued = 0, Downloading = 2 },
            }, null),
            "stopped" => (watching with
            {
                State = WatcherState.Stopped,
                Counts = counts with { Completed = 12517, Stabilizing = 0, Queued = 0, NeedsAttention = 2 },
                LastSuccessfulScanUtc = now.AddMinutes(-12),
                LastNewArrivalSavedUtc = now.AddMinutes(-12).AddSeconds(-12),
                LatestName = "det_018561.img",
                BytesPerSecond = 0,
            }, "利用者が停止"),
            // ---- 取得後に変わった画像の、自動の取り直し
            "refetch-ok" => (watching with
            {
                AutoRefetched = 3,
                RefetchReplaced = 3,
                ReplacedFiles = 3,
                ReplacedBytes = 3L * 29_495_296,
                RefetchNote = "取得した後でサーバー側が変わったファイルを、自動で取り直しました: 3 件 (古い方を .sftpwatcher\\replaced へ退避 3 件)。",
            }, null),

            "refetch-held" => (watching with
            {
                AutoRefetched = 5,
                RefetchReplaced = 4,
                RefetchHeldForUser = 1,
                AutoRefetchGivenUp = 1,
                AutoRefetchInProgress = 1,
                // 手を引いた 1 件は、Core の区分では差し替え待ち (未公開) に入り、「取得後に変わった」にも入る。
                Counts = counts with { ChangedAfterCompletion = 3, AutoRefetchGivenUp = 1, AutoRefetchActive = 1, Unpublished = 1 },
                ReplacedFiles = 4,
                ReplacedBytes = 4L * 29_495_296,
                Errors = 1,
                RefetchNote = "取得した後でサーバー側が変わったファイルを、自動で取り直しました: 5 件 (古い方を .sftpwatcher\\replaced へ退避 4 件)。1 件は、保存先のファイルを入れ替えていません (確認が要ります。新しい版は .sftpwatcher\\pending にあります)。1 件は、3 回取り直しても変わり続けたので、自動の取り直しをやめました。",
                RefetchAttention =
                [
                    "det_018390.img: " + HeldNoteDemo,
                    "det_018412.img: 自動で 3 回取り直した後も、サーバー側で変わり続けています。自動の取り直しをやめました (手動では取り直せます)。",
                ],
            }, null),
            "refetch-suspended" => (watching with
            {
                AutoRefetchSuspended = true,
                AutoRefetchSuspendReason = "一度に 240 件が変わったと判定されました (サーバー側で日時が付け替えられた、などの恐れがあります)",
                Counts = counts with { ChangedAfterCompletion = 240, AutoRefetchSuspended = true },
                AutoRefetched = 1,
                RefetchReplaced = 1,
                ReplacedFiles = 1,
                ReplacedBytes = 29_495_296,
                RefetchNote = "自動の取り直しを止めています: 一度に 240 件が変わったと判定されました (変わったままのファイル 240 件は「要確認」の一覧にあり、手動で取り直せます)。",
            }, null),
            // ---- 一覧が遅いサーバーで、新しい画像を名前で先に探している (正常な自動の調整) / 早く見つける手段が使えない
            "fast-discovery" => (watching with
            {
                LastScanDuration = TimeSpan.FromSeconds(14.2),
                ActualScanInterval = TimeSpan.FromSeconds(60),
                ServerProfile = "サーバーの判定: 原因は判定できませんが、一覧の取得に時間がかかっています (1 万件の一覧 14 秒、1 応答 100 件、往復 5 ms、リンク 0 件)",
                FastDiscovery = new FastDiscoveryStatus(
                    FastDiscoveryMode.Prediction,
                    "一覧に 14 秒かかる (直近 3 回の中央値。閾値 2.5 秒) ので、名前の予測 (det_ + 6 桁の番号 + .img) で新しい画像を探しています。全体の一覧は 60 秒ごとに続け、直近に取得した画像は 5 秒ごとに確かめ直します",
                    "名前だけの一覧: このサーバーではコマンドを使えません (find: 拒否されました。ls -f: 拒否されました)。名前の予測だけを使います"),
                Adjustments = ["一覧に 14 秒かかる (直近 3 回の中央値。閾値 2.5 秒) ので、名前の予測 (det_ + 6 桁の番号 + .img) で新しい画像を探しています。全体の一覧は 60 秒ごとに続け、直近に取得した画像は 5 秒ごとに確かめ直します"],
            }, null),
            "slow-listing" => (watching with
            {
                LastScanDuration = TimeSpan.FromSeconds(14.2),
                ServerProfile = "サーバーの判定: 原因は判定できませんが、一覧の取得に時間がかかっています (1 万件の一覧 14 秒、1 応答 100 件、往復 5 ms、リンク 0 件)",
                FastDiscovery = new FastDiscoveryStatus(
                    FastDiscoveryMode.SlowWithoutShortcut,
                    "一覧に 14 秒かかっています (直近 3 回の中央値) が、名前の予測が当たらない (名前だけの一覧は、このサーバーでは使えません) ので、全体の一覧をふつうの間隔で続けています",
                    "名前だけの一覧: このサーバーではコマンドを使えません (find: 拒否されました。ls -f: 拒否されました)。名前の予測だけを使います"),
            }, null),
            // ---- 一覧は読めているが、取得するものが無い
            "empty" => (Nothing(watching), null),
            "empty-links" => (Nothing(watching) with { SkippedSymlinks = 9000 }, null),
            // ---- 取得済みの内容を、確かめられていないものがある
            "unverified" => (watching with
            {
                UnverifiedCompletedLinks = 3,
                ContentRechecksAbandoned = 2,
                ContentRechecksDropped = 40,
            }, null),
            // ---- ログインの入力待ち (夜中の再接続で、ワンタイムコードが要った)
            "login" => (watching with
            {
                State = WatcherState.AuthenticationRequired,
                Detail = "認証の入力が必要です。前の接続では、サーバーの質問「Verification code:」に利用者が答えていました。同じ入力が要る見込みなので、接続は試みていません。",
                AuthenticationQuestion = "Verification code:",
                ScanSucceededThisConnection = false,
                LastSuccessfulScanUtc = now.AddHours(-4).AddMinutes(-21),
                LastNewArrivalSavedUtc = now.AddHours(-4).AddMinutes(-22),
                BytesPerSecond = 0,
                Counts = counts with { Stabilizing = 0, Queued = 0, PendingLive = 0, PendingBytes = 0 },
            }, null),
            "approve" => (watching with
            {
                State = WatcherState.Connecting,
                Detail = "xhpcfep.hpc.spring8.or.jp へ接続しています",
                ScanSucceededThisConnection = false,
                BytesPerSecond = 0,
            }, null),
            "error" => (watching with
            {
                State = WatcherState.Error,
                Detail = "認証に失敗しました。ユーザー名とパスワード (または鍵) を確認してください。",
                LastSuccessfulScanUtc = now.AddMinutes(-3),
                BytesPerSecond = 0,
            }, null),
            _ => (null, null),
        };
    }

    /// <summary>監視は動いていて一覧も読めているが、対象のファイルを 1 件も見つけていない状況。</summary>
    private static WatcherStatus Nothing(WatcherStatus watching) => watching with
    {
        Counts = default,
        LastNewArrivalSavedUtc = null,
        NewArrivalsSaved = 0,
        FilesDownloaded = 0,
        BytesPerSecond = 0,
        LatestName = null,
        LatestPath = null,
    };

    // ---------------------------------------------------------------- 画像への保存

    private static void Save(Form form, string outputPath)
    {
        using var bitmap = new Bitmap(form.Width, form.Height);
        form.DrawToBitmap(bitmap, new Rectangle(Point.Empty, form.Size));
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputPath))!);
        bitmap.Save(outputPath, ImageFormat.Png);
    }

    /// <summary>
    /// 窓の中身を、窓そのものから写す (画面からは写さない)。窓が前面に無くても、画面の外にあっても、画面がロックされていても写せる。
    /// </summary>
    /// <returns>写せたら true。</returns>
    private static bool SaveWindow(IntPtr window, string outputPath)
    {
        if (!GetWindowRect(window, out var rect))
        {
            return false;
        }

        var width = rect.Right - rect.Left;
        var height = rect.Bottom - rect.Top;
        if (width <= 0 || height <= 0)
        {
            return false;
        }

        using var bitmap = new Bitmap(width, height);
        bool printed;
        using (var graphics = Graphics.FromImage(bitmap))
        {
            var dc = graphics.GetHdc();
            try
            {
                printed = PrintWindow(window, dc, 2 /* PW_RENDERFULLCONTENT */);
            }
            finally
            {
                graphics.ReleaseHdc(dc);
            }
        }

        if (!printed)
        {
            return false;
        }

        // 窓の矩形には、見えない枠 (影と、大きさを変えるための縁) の分が含まれる。見えている範囲だけを残す。
        var visible = new Rectangle(0, 0, width, height);
        if (DwmGetWindowAttribute(window, 9 /* DWMWA_EXTENDED_FRAME_BOUNDS */, out var frame, Marshal.SizeOf<NativeRect>()) == 0)
        {
            visible = Rectangle.Intersect(visible, Rectangle.FromLTRB(frame.Left - rect.Left, frame.Top - rect.Top, frame.Right - rect.Left, frame.Bottom - rect.Top));
        }

        if (visible.Width <= 0 || visible.Height <= 0)
        {
            return false;
        }

        using var cropped = bitmap.Clone(visible, bitmap.PixelFormat);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputPath))!);
        cropped.Save(outputPath, ImageFormat.Png);
        return true;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PrintWindow(IntPtr window, IntPtr dc, uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr window, IntPtr insertAfter, int x, int y, int width, int height, uint flags);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out NativeRect value, int size);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr window, uint command);

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr window, int message, IntPtr wParam, ref NativeRect lParam);

    /// <summary>
    /// 「表示の拡大率が違う画面へ移った」という Windows からの知らせを、窓へ送る。実際の画面の拡大率は変えられないが、
    /// これで WinForms 自身の拡大の処理 (書体と配置の拡大、<c>DeviceDpi</c> の更新) と、このアプリの大きさの決め直しが動く。
    /// </summary>
    private static void SimulateDpiChange(Form form, int dpi)
    {
        const int WmDpiChanged = 0x02E0;
        var scale = dpi / (float)form.DeviceDpi;
        var bounds = form.Bounds;
        var suggested = new NativeRect
        {
            Left = bounds.Left,
            Top = bounds.Top,
            Right = bounds.Left + (int)Math.Round(bounds.Width * scale),
            Bottom = bounds.Top + (int)Math.Round(bounds.Height * scale),
        };
        SendMessage(form.Handle, WmDpiChanged, (dpi << 16) | dpi, ref suggested);
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr window, out NativeRect rect);

    /// <summary>
    /// 表示の拡大率が高い画面を模擬する: 文字の大きさと、部品の位置・大きさを同じ比率で拡大する。
    /// </summary>
    private static void ApplyExtraScale(Form form)
    {
        if (ExtraScale <= 1f)
        {
            return;
        }

        // 個別に書体を指定している部品 (親と違う書体のもの) は、フォームの書体を変えても追随しないので、先に拾っておく。
        var explicitFonts = new List<(Control Control, Font Font)>();
        Collect(form);
        form.Font = new Font(form.Font.FontFamily, form.Font.SizeInPoints * ExtraScale, form.Font.Style);
        foreach (var (control, font) in explicitFonts)
        {
            control.Font = new Font(font.FontFamily, font.SizeInPoints * ExtraScale, font.Style);
        }

        form.Scale(new SizeF(ExtraScale, ExtraScale));

        void Collect(Control parent)
        {
            foreach (Control child in parent.Controls)
            {
                if (!child.Font.Equals(parent.Font))
                {
                    explicitFonts.Add((child, child.Font));
                }

                Collect(child);
            }
        }
    }

    /// <summary>設定ファイルの接続先 (鍵認証・ホスト鍵は登録済み) で、リモートのフォルダを選ぶ画面を開く。</summary>
    private static RemoteFolderDialog CreateBrowseDialog()
    {
        var settings = AppSettings.Load();
        var connection = new ConnectionSettings
        {
            Host = settings.Host,
            Port = settings.Port,
            UserName = settings.UserName,
            PrivateKeyPath = settings.PrivateKeyPath,
            TrustedHostKeyFingerprints = [.. settings.TrustedFingerprintsForCurrentHost()],
        };
        return new RemoteFolderDialog(new SshNetSftpSessionFactory(), connection, settings.RemotePath, settings.FilePattern);
    }

    /// <summary>画面の撮影用の、作り物のサーバー。どこにも接続しない。</summary>
    private sealed class DemoRemote(string scenario) : ISftpSessionFactory
    {
        public ISftpSession Create(ConnectionSettings settings) => new Session(scenario);

        private sealed class Session(string scenario) : ISftpSession
        {
            public bool IsConnected => true;

            public HostKeyInfo? HostKey => null;

            public string? InitialDirectory => "/home/tanaka";

            public bool LastListingWasPipelined => false;

            public Task ConnectAsync(CancellationToken cancellationToken) => Task.CompletedTask;

            public async IAsyncEnumerable<RemoteEntry> ListDirectoryAsync(string path, int pipelineDepth, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
            {
                await Task.Yield();
                var start = new DateTime(2026, 11, 26, 7, 30, 0, DateTimeKind.Utc);
                switch (scenario)
                {
                    case "folders":
                        for (var run = 123450; run <= 123457; run++)
                        {
                            yield return new RemoteEntry(run.ToString(), 0, start.AddMinutes((run - 123450) * 17), RemoteEntryKind.Directory);
                        }

                        yield return new RemoteEntry("latest", 0, start, RemoteEntryKind.Symlink);
                        break;

                    case "reverted" when path.EndsWith("/dark", StringComparison.Ordinal):
                        throw new RemoteAccessDeniedException("読む権限がありません。");

                    case "few":
                    case "reverted":
                        yield return new RemoteEntry("dark", 0, start, RemoteEntryKind.Directory);
                        yield return new RemoteEntry("calibration", 0, start.AddMinutes(-40), RemoteEntryKind.Directory);
                        for (var i = 1; i <= 6; i++)
                        {
                            yield return new RemoteEntry($"det_{i:000000}.img", 29495296, start.AddSeconds(i * 9), RemoteEntryKind.File);
                        }

                        yield return new RemoteEntry("run_info.txt", 1834, start.AddSeconds(-30), RemoteEntryKind.File);
                        yield return new RemoteEntry("det_000007.img.tmp", 12288000, start.AddSeconds(63), RemoteEntryKind.File);
                        break;

                    case "many":
                        for (var i = 1; i <= 12480; i++)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            yield return new RemoteEntry($"det_{i:000000}.img", 29495296, start.AddSeconds(i * 3), RemoteEntryKind.File);
                        }

                        yield return new RemoteEntry("run_info.txt", 1834, start.AddSeconds(-30), RemoteEntryKind.File);
                        break;

                    case "links":
                        yield return new RemoteEntry("raw", 0, start, RemoteEntryKind.Directory);
                        for (var i = 1; i <= 9000; i++)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            yield return new RemoteEntry($"det_{i:000000}.img", 48, start.AddSeconds(i * 3), RemoteEntryKind.Symlink);
                        }

                        break;

                    default:
                        yield return new RemoteEntry("run_info.txt", 1834, start, RemoteEntryKind.File);
                        break;
                }
            }

            public Task<RemoteEntry?> GetAttributesAsync(string path, CancellationToken cancellationToken) => Task.FromResult<RemoteEntry?>(null);

            public Task<RemoteEntry?> GetTargetAttributesAsync(string path, CancellationToken cancellationToken) => Task.FromResult<RemoteEntry?>(null);

            public Task DownloadAsync(string path, Stream output, CancellationToken cancellationToken) => Task.CompletedTask;

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
