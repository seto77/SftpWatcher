using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace SftpWatcher.WinForms;

/// <summary>
/// タスクバーのボタンに、状態の小さな印を重ねる (最小化していても、監視中か・対応が要るかが分かるように)。
/// </summary>
/// <remarks>
/// Windows の <c>ITaskbarList3::SetOverlayIcon</c> を使う。印は色だけでなく形も変える (丸 / 時計 / 「!」 / 四角)。
/// うまく動かない環境 (タスクバーの無いシェル、古い Windows など) では、何もせずに黙って諦める
/// (状態は窓のタイトルにも入れてあるので、表示の手段が無くなるわけではない)。監視の動作には影響させない。
/// </remarks>
internal sealed class TaskbarOverlay : IDisposable
{
    private readonly Dictionary<StatusKind, Icon> _icons = [];
    private readonly List<IntPtr> _handles = [];
    private ITaskbarList3? _taskbar;
    private bool _failed;
    private StatusKind? _shown;

    /// <summary>
    /// タスクバーのボタンが作られた (作り直された) ことを知らせるメッセージの番号。エクスプローラーが再起動したときにも届くので、
    /// そのたびに印を付け直す。
    /// </summary>
    public static readonly int TaskbarButtonCreatedMessage = RegisterWindowMessage("TaskbarButtonCreated");

    /// <summary>直近の <c>SetOverlayIcon</c> の結果 (0 なら成功)。開発時の確認用。</summary>
    public int LastResult { get; private set; } = -1;

    /// <summary>状態の印を付ける。前と同じ状態なら何もしない。</summary>
    /// <param name="window">小窓。</param>
    /// <param name="kind">状態の種類。</param>
    /// <param name="description">印の説明 (読み上げソフト向け)。</param>
    /// <param name="force">前と同じ状態でも付け直す (タスクバーのボタンが作り直されたとき)。</param>
    public void Show(Form window, StatusKind kind, string description, bool force = false)
    {
        if (_failed || !window.IsHandleCreated || (!force && _shown == kind))
        {
            return;
        }

        try
        {
            if (_taskbar is null)
            {
                _taskbar = (ITaskbarList3)new TaskbarInstance();
                var initialized = _taskbar.HrInit();
                if (initialized != 0)
                {
                    Marshal.ThrowExceptionForHR(initialized);
                }
            }

            LastResult = _taskbar.SetOverlayIcon(window.Handle, IconFor(kind).Handle, description);

            // ボタンがまだ無い (窓を表示する前) などで失敗しても、次の機会に付け直す。成功したときだけ「表示済み」にする。
            _shown = LastResult == 0 ? kind : null;
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or InvalidOperationException or ExternalException or NotSupportedException or UnauthorizedAccessException or ArgumentException)
        {
            // この環境では使えない。以後は試さない。
            _failed = true;
        }
    }

    private Icon IconFor(StatusKind kind)
    {
        if (_icons.TryGetValue(kind, out var icon))
        {
            return icon;
        }

        // 重ねる印は小さく表示されるので、大きめに描いて縮めてもらう。
        const int size = 32;
        using var bitmap = new Bitmap(size, size);
        using (var graphics = Graphics.FromImage(bitmap))
        {
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            graphics.Clear(Color.Transparent);
            using var white = new Pen(Color.White, 4f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            switch (kind)
            {
                case StatusKind.Watching:
                    // 緑の丸。
                    using (var brush = new SolidBrush(Color.FromArgb(34, 160, 60)))
                    {
                        graphics.FillEllipse(brush, 3, 3, size - 6, size - 6);
                    }

                    break;

                case StatusKind.Waiting:
                    // 黄土色の丸に、時計の針。
                    using (var brush = new SolidBrush(Color.FromArgb(214, 150, 20)))
                    {
                        graphics.FillEllipse(brush, 3, 3, size - 6, size - 6);
                    }

                    graphics.DrawLine(white, 16, 16, 16, 8);
                    graphics.DrawLine(white, 16, 16, 22, 19);
                    break;

                case StatusKind.Attention:
                    // 赤い丸に「!」。
                    using (var brush = new SolidBrush(Color.FromArgb(200, 30, 30)))
                    {
                        graphics.FillEllipse(brush, 2, 2, size - 4, size - 4);
                    }

                    graphics.DrawLine(white, 16, 7, 16, 18);
                    graphics.FillEllipse(Brushes.White, 13.5f, 22, 5, 5);
                    break;

                default:
                    // 灰色の四角。
                    using (var brush = new SolidBrush(Color.FromArgb(96, 96, 96)))
                    {
                        graphics.FillRectangle(brush, 6, 6, size - 12, size - 12);
                    }

                    break;
            }
        }

        var handle = bitmap.GetHicon();
        _handles.Add(handle);
        icon = Icon.FromHandle(handle);
        _icons[kind] = icon;
        return icon;
    }

    public void Dispose()
    {
        foreach (var icon in _icons.Values)
        {
            icon.Dispose();
        }

        foreach (var handle in _handles)
        {
            DestroyIcon(handle);
        }

        _icons.Clear();
        _handles.Clear();
        if (_taskbar is not null)
        {
            try
            {
                Marshal.ReleaseComObject(_taskbar);
            }
            catch (Exception ex) when (ex is COMException or InvalidCastException or ArgumentException)
            {
            }

            _taskbar = null;
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegisterWindowMessage(string name);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr icon);

    // ITaskbarList3 (shobjidl_core.h)。使うのは HrInit と SetOverlayIcon だけだが、呼び出し先の並びを合わせるため、
    // それより前にある関数も順番どおりに宣言しておく。
    [ComImport]
    [Guid("ea1afb91-9e28-4b86-90e9-9e9f8a5eefaf")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ITaskbarList3
    {
        [PreserveSig] int HrInit();
        [PreserveSig] int AddTab(IntPtr window);
        [PreserveSig] int DeleteTab(IntPtr window);
        [PreserveSig] int ActivateTab(IntPtr window);
        [PreserveSig] int SetActiveAlt(IntPtr window);
        [PreserveSig] int MarkFullscreenWindow(IntPtr window, [MarshalAs(UnmanagedType.Bool)] bool fullscreen);
        [PreserveSig] int SetProgressValue(IntPtr window, ulong completed, ulong total);
        [PreserveSig] int SetProgressState(IntPtr window, int flags);
        [PreserveSig] int RegisterTab(IntPtr tab, IntPtr mdi);
        [PreserveSig] int UnregisterTab(IntPtr tab);
        [PreserveSig] int SetTabOrder(IntPtr tab, IntPtr insertBefore);
        [PreserveSig] int SetTabActive(IntPtr tab, IntPtr mdi, uint reserved);
        [PreserveSig] int ThumbBarAddButtons(IntPtr window, uint count, IntPtr buttons);
        [PreserveSig] int ThumbBarUpdateButtons(IntPtr window, uint count, IntPtr buttons);
        [PreserveSig] int ThumbBarSetImageList(IntPtr window, IntPtr imageList);
        [PreserveSig] int SetOverlayIcon(IntPtr window, IntPtr icon, [MarshalAs(UnmanagedType.LPWStr)] string? description);
    }

    [ComImport]
    [Guid("56FDF344-FD6D-11d0-958A-006097C9A090")]
    [ClassInterface(ClassInterfaceType.None)]
    private class TaskbarInstance
    {
    }
}
