using SftpWatcher.Core;

namespace SftpWatcher.WinForms;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        ApplicationConfiguration.Initialize();

        // 想定外の例外でいきなり落ちず、何が起きたかを見せてログに残す。
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => ReportCrash(e.Exception, "画面のスレッドで、捕まえていない例外");
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            ReportCrash(e.ExceptionObject as Exception, $"捕まえていない例外 (この後、アプリが終わる: {(e.IsTerminating ? "はい" : "いいえ")})");

        // 待たれないまま失敗した裏の処理 (Task)。アプリは止まらないが、原因を調べるために、スタックつきで詳しいログに残す。
        TaskScheduler.UnobservedTaskException += (_, e) =>
            DiagnosticLog.Shared?.Write(LogLevel.Warning, $"待たれないまま失敗した裏の処理があります: {e.Exception}", "Program.UnobservedTaskException");

        // 詳しいログ (常に記録する。利用者が何も設定しなくても残る)。起動の見出しを書き、SSH.NET の記録もここへ流す。
        using var detail = AppDiagnostics.Start(AppSettings.LogDirectory, AppSettings.SettingsPath);

        // Environment.Exit などで、ここへ戻らずに終わるときも、書き残しを書き出す (待つのは最長 2 秒)。
        AppDomain.CurrentDomain.ProcessExit += (_, _) => DiagnosticLog.Shared?.Flush(TimeSpan.FromSeconds(2));
        try
        {
            return Run(args);
        }
        finally
        {
            detail.Write(LogLevel.Info, "[終了] アプリを終えます。", "Program.Main");
        }
    }

    private static int Run(string[] args)
    {
        // 開発用: 画面を描画して画像に保存し、すぐ終了する (見た目の確認用)。
        //   SftpWatcher.exe --screenshot <出力先.png> [main|advanced|run|browse|small-watching|settings-1|...] [秒]
        //   (モードの一覧は Screenshot.cs の説明を参照)
        if (args.Length >= 2 && args[0] == "--screenshot")
        {
            var seconds = args.Length >= 4 && int.TryParse(args[3], out var parsed) ? parsed : 10;
            return Screenshot.Capture(args[1], args.Length >= 3 ? args[2] : "main", seconds);
        }

        // 同じ設定ファイルで、もう起動しているなら、その窓を前面に出して、こちらは終わる
        // (窓が 2 つ動くと、古い方の窓が、古い設定や古い「前回の Run」を書き戻してしまう)。
        // 上の撮影のモードは、ここを通らない (設定も記録も書かないので、起動中の窓があっても動かしてよい)。
        var lockPath = SingleInstance.LockPathFor(AppSettings.SettingsPath);
        using var instance = SingleInstance.TryAcquire(lockPath, out var alreadyRunning);
        if (alreadyRunning)
        {
            DiagnosticLog.Shared?.Write(LogLevel.Info, "[終了] この設定で、もう起動している窓があるので、そちらを前面に出して終わります。", "Program.Run");
            if (!SingleInstance.SignalExisting(lockPath))
            {
                MessageBox.Show(
                    "SftpWatcher は、この設定ですでに起動しています。\r\nタスクバーから、起動中の窓を開いてください。",
                    "SftpWatcher",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Information);
            }

            return 0;
        }

        using var form = new MainForm();
        if (instance is not null)
        {
            instance.ShowRequested += form.ShowFromAnotherInstance;
        }

        Application.Run(form);
        return 0;
    }

    private static void ReportCrash(Exception? exception, string what)
    {
        // 詳しいログにも、スタックつきで残す (落ちる直前でも残るよう、書き出しを少しだけ待つ)。
        if (DiagnosticLog.Shared is { } detail)
        {
            detail.Write(LogLevel.Error, $"{what}: {exception}", "Program.ReportCrash");
            detail.Flush(TimeSpan.FromSeconds(2));
        }

        try
        {
            Directory.CreateDirectory(AppSettings.LogDirectory);
            File.AppendAllText(
                Path.Combine(AppSettings.LogDirectory, "crash.log"),
                $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}\r\n{exception}\r\n\r\n");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        if (Screenshot.Active)
        {
            // 開発用の撮影の途中。画面には何も出さず、記録して終わる (0 以外の終了コード)。
            Screenshot.OnError(exception);
            return;
        }

        MessageBox.Show(
            $"予期しないエラーが起きました。\r\n\r\n{exception?.Message}\r\n\r\n詳しい内容は次のフォルダの crash.log に記録しました:\r\n{AppSettings.LogDirectory}\r\n\r\n"
            + "[詳細・ログ] の [ログをまとめる] を押すと、送るための zip をデスクトップに作れます。",
            "SftpWatcher",
            MessageBoxButtons.OK,
            MessageBoxIcon.Error);
    }
}
