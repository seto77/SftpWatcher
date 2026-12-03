using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace SftpWatcher.WinForms;

/// <summary>
/// 同じ設定ファイルでの二重起動を防ぐ。2 つ目を起動したら、先に動いている窓を前面に出して、2 つ目は終わる。
/// </summary>
/// <remarks>
/// 同じ設定で窓が 2 つ動くと、それぞれが設定と「前回の Run」の記録を別々に覚えていて、古い方の窓が (窓を動かしただけでも)
/// 古い内容を書き戻してしまう。解除したはずのパスワードの保存や、古いホスト鍵、別の Run の記録が戻りうる。
/// <para>
/// 起動中かどうかは、ロック用のファイルを「書き込みで開いたまま」にしておくことで示す。ファイルが残っているだけ
/// (前のプロセスが落ちた後など) では、誰も開いていないので、起動中とは判定しない。
/// 起動中のものは、名前付きの合図も持つ。ロック用のファイルを開けた場合も、合図が既にあれば起動中と判定する
/// (設定のフォルダに書けない間に起動したものは、合図だけを持っている。後で書けるようになっても、2 つ目を通さない)。
/// ロックは設定ファイルごとなので、環境変数で別の設定ファイルを指して起動したもの (実験ごとの設定、開発時の試験) は、別扱いで動く。
/// </para>
/// </remarks>
internal sealed class SingleInstance : IDisposable
{
    private readonly FileStream? _lock;
    private readonly EventWaitHandle _signal;
    private readonly RegisteredWaitHandle _wait;
    private bool _disposed;

    private SingleInstance(FileStream? lockFile, EventWaitHandle signal)
    {
        _lock = lockFile;
        _signal = signal;

        // 2 つ目のプロセスからの「窓を出して」の合図を待つ (合図は、待ち受け用のスレッドに届く)。
        _wait = ThreadPool.RegisterWaitForSingleObject(signal, (_, _) => ShowRequested?.Invoke(), null, Timeout.Infinite, executeOnlyOnce: false);
    }

    /// <summary>ほかのプロセスが、同じ設定で起動しようとした (この窓を前面に出してほしい)。画面のスレッドではないスレッドから呼ばれる。</summary>
    public event Action? ShowRequested;

    /// <summary>設定ファイルごとの、ロック用のファイルの場所 (前回の Run の記録と同じフォルダ)。</summary>
    public static string LockPathFor(string settingsPath) =>
        Path.Combine(Path.GetDirectoryName(RunRecordStore.DefaultPath(settingsPath))!, "instance.lock");

    /// <summary>
    /// この設定での「起動中」の印を取る。
    /// </summary>
    /// <param name="lockPath">ロック用のファイル。</param>
    /// <param name="heldByOther">ほかのプロセスが、同じ設定で起動中か。</param>
    /// <returns>
    /// 印を取れたら、それを持つもの (アプリを終えるときに手放す)。ほかのプロセスが起動中、または、ロック用のファイルを作れない
    /// (フォルダに書けない、など。このときは二重起動を防げないが、アプリは動かす) なら null。
    /// </returns>
    public static SingleInstance? TryAcquire(string lockPath, out bool heldByOther)
    {
        heldByOther = false;
        FileStream? stream = null;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(lockPath)!);

            // ほかのプロセスが読むこと (起動中のプロセスの番号を知るため) だけを許して、書き込みで開く。
            // すでに誰かが書き込みで開いていれば、共有違反で失敗する = 起動中。
            stream = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);

            // ファイルを開けても、名前付きの合図が既にあれば、先に起動しているものが居る (ロック用のファイルを作れない間に起動して、
            // 合図だけで排他しているもの)。ファイルを作れない側と同じ見分け方を、こちらでも使う。番号は書き換えない (相手の番号を残す)。
            var signal = new EventWaitHandle(false, EventResetMode.AutoReset, SignalName(lockPath), out var createdNew);
            if (!createdNew)
            {
                signal.Dispose();
                stream.Dispose();
                heldByOther = true;
                return null;
            }

            try
            {
                stream.SetLength(0);
                stream.Write(Encoding.ASCII.GetBytes(Environment.ProcessId.ToString(CultureInfo.InvariantCulture)));
                stream.Flush();
            }
            catch
            {
                signal.Dispose();
                throw;
            }

            return new SingleInstance(stream, signal);
        }
        catch (IOException ex) when (stream is null && IsSharingViolation(ex))
        {
            heldByOther = true;
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or System.Security.SecurityException or WaitHandleCannotBeOpenedException)
        {
            stream?.Dispose();
            return TryAcquireWithoutFile(lockPath, out heldByOther);
        }
    }

    /// <summary>
    /// ロック用のファイルを作れない (設定のフォルダに書けない) ときの見分け方: 名前付きの合図 (名前は、設定ファイルの場所から決まる) が
    /// 既にあれば、先に起動しているものが居る。合図は、持っているプロセスが終われば消えるので、残骸で誤って判定することは無い。
    /// </summary>
    /// <remarks>
    /// フォルダに書けないときに排他なしで起動すると、あとで書けるようになったときに、2 つの窓が別々の「前回の Run」を書いてしまう。
    /// </remarks>
    private static SingleInstance? TryAcquireWithoutFile(string lockPath, out bool heldByOther)
    {
        heldByOther = false;
        try
        {
            var signal = new EventWaitHandle(false, EventResetMode.AutoReset, SignalName(lockPath), out var createdNew);
            if (!createdNew)
            {
                signal.Dispose();
                heldByOther = true;
                return null;
            }

            return new SingleInstance(null, signal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or WaitHandleCannotBeOpenedException)
        {
            return null;
        }
    }

    /// <summary>先に起動しているプロセスに、窓を前面に出すよう合図する。</summary>
    /// <returns>合図を送れたら true。</returns>
    public static bool SignalExisting(string lockPath)
    {
        try
        {
            // 相手が自分の窓を前面に出せるよう、許可を渡す (Windows は、ほかのプロセスが勝手に前面へ出ることを制限している)。
            using (var stream = new FileStream(lockPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var reader = new StreamReader(stream, Encoding.ASCII))
            {
                if (int.TryParse(reader.ReadToEnd().Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var processId))
                {
                    AllowSetForegroundWindow(processId);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 番号を読めなくても、合図は送る。
        }

        try
        {
            if (!EventWaitHandle.TryOpenExisting(SignalName(lockPath), out var signal))
            {
                return false;
            }

            using (signal)
            {
                return signal.Set();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or WaitHandleCannotBeOpenedException)
        {
            return false;
        }
    }

    /// <summary>窓を前面に出す (最小化していたら戻す)。画面のスレッドで呼ぶ。</summary>
    public static void BringToFront(Form window)
    {
        if (window.IsDisposed || !window.IsHandleCreated)
        {
            return;
        }

        if (window.WindowState == FormWindowState.Minimized)
        {
            window.WindowState = FormWindowState.Normal;
        }

        window.Show();
        window.Activate();
        SetForegroundWindow(window.Handle);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _wait.Unregister(null);
        _signal.Dispose();
        _lock?.Dispose();
    }

    /// <summary>合図の名前。ロック用のファイルの場所ごとに決まる (この Windows のセッションの中だけで通じる)。</summary>
    private static string SignalName(string lockPath)
    {
        var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(lockPath).ToUpperInvariant())))[..24];
        return @"Local\SftpWatcher.Show." + id;
    }

    private static bool IsSharingViolation(IOException ex) => (ex.HResult & 0xFFFF) is 32 or 33; // ERROR_SHARING_VIOLATION / ERROR_LOCK_VIOLATION

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(int processId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr window);
}
