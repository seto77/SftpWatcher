using System.Runtime.InteropServices;

namespace SftpWatcher.WinForms;

/// <summary>
/// 監視している間、Windows が自動でスリープしないようにする (放置の間に PC がスリープすると、取得が黙って止まるため)。
/// </summary>
/// <remarks>
/// <para>
/// 止めるのは、放置による自動のスリープだけ。画面が消えるのは妨げない (<c>ES_DISPLAY_REQUIRED</c> は付けない)。
/// ふたを閉じる・電源ボタン・電池切れによるスリープは、防げない (それは <c>SystemEvents.PowerModeChanged</c> で知って、小窓に出す)。
/// </para>
/// <para>
/// Windows の <c>SetThreadExecutionState</c> は、呼んだスレッドに付く。必ず、終了しない同じスレッド (画面のスレッド) から呼ぶこと。
/// 始めたら、止まった・エラーで止まった・終了した、のどの経路でも必ず解除する (<see cref="Update"/> に false を渡すか、<see cref="Release"/>)。
/// </para>
/// </remarks>
public sealed class SleepGuard
{
    /// <summary>この後も、指定を続ける。</summary>
    public const uint Continuous = 0x80000000;

    /// <summary>システムを動かし続ける (自動のスリープに入らない)。</summary>
    public const uint SystemRequired = 0x00000001;

    private readonly Func<uint, uint> _setState;

    /// <param name="setState">Windows の呼び出し (試験では、呼ばれた値を控えるだけのものに差し替える)。</param>
    public SleepGuard(Func<uint, uint>? setState = null)
    {
        _setState = setState ?? SetThreadExecutionState;
    }

    /// <summary>いま、スリープを防いでいるか。</summary>
    public bool Active { get; private set; }

    /// <summary>防ぐ・防がないを、いまの状況に合わせる。変わったときだけ Windows を呼ぶ。</summary>
    /// <returns>状態が変わったら true。</returns>
    public bool Update(bool prevent)
    {
        if (prevent == Active)
        {
            return false;
        }

        _setState(prevent ? Continuous | SystemRequired : Continuous);
        Active = prevent;
        return true;
    }

    /// <summary>防ぐのをやめる (もう防いでいなければ、何もしない)。</summary>
    public void Release() => Update(false);

    [DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint flags);
}
