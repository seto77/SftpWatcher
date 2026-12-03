using System.Diagnostics;
using System.Runtime.InteropServices;
using SftpWatcher.Core;
using SftpWatcher.Core.Tests;
using Xunit;

namespace SftpWatcher.WinForms.Tests;

/// <summary>
/// 画面の資源の上限 (codex2 の点検、2026-11-27): ログの欄へまだ足していない行と 1 回に足す量、拡大率の違う画面の間を移ったときの書体。
/// 窓は出さない。GDI と USER の資源の数を数えるので、ほかの試験と並べて走らせない。
/// </summary>
[Collection(nameof(GuiResourceCollection))]
public sealed class ScreenResourceTests : IDisposable
{
    private const uint GdiObjects = 0;
    private const uint UserObjects = 1;
    private const int WmDpiChanged = 0x02E0;

    private readonly TempDirectory _dir = new();
    private readonly FakeRemote _remote = new();

    public void Dispose() => _dir.Dispose();

    [DllImport("user32.dll")]
    private static extern uint GetGuiResources(IntPtr process, uint flags);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left, Top, Right, Bottom;
    }

    [DllImport("user32.dll")]
    private static extern nint SendMessage(nint hWnd, int msg, nint wParam, ref Rect lParam);

    private static (uint Gdi, uint User) Count()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        var process = GetCurrentProcess();
        return (GetGuiResources(process, GdiObjects), GetGuiResources(process, UserObjects));
    }

    private MainForm Open()
    {
        var settings = new AppSettings { Host = "fake", UserName = "u", RemotePath = "/data/run1", LocalDirectory = Path.Combine(_dir.Path, "data") };
        Assert.True(new SettingsStore(_dir.File("settings.json")).Commit(settings).Ok);
        var form = new MainForm(_remote, new SettingsStore(_dir.File("settings.json")), new RunRecordStore(_dir.File("runtime.json")), _dir.File("logs"));
        form.CreateControl();
        return form;
    }

    [Fact]
    public void 画面の更新が止まっている間にログが大量に来ても_貯めるのは欄に残せる行数までで_1_回に足す量にも上限がある() => Sta.Run(() =>
    {
        using var form = Open();
        form.ShowDetails(true);
        var box = form.Find<TextBox>("txtLog");
        form.Tick();
        static int Fetched(TextBox box) => box.Lines.Count(line => line.Contains("取得しました: det_", StringComparison.Ordinal));
        static int Dropped(TextBox box) => box.Lines.Count(line => line.Contains("行をここには出していません", StringComparison.Ordinal));

        // 多数の取得の間、画面の更新が止まっていた (取得の側は、ログを書き続ける)。
        const int Written = 100_000;
        var already = form.PendingLogCountForTest;   // 最初の更新の後に書かれた行 (あれば)
        for (var i = 0; i < Written; i++)
        {
            form.UiLogForTest.Info($"取得しました: det_{i:000000}.img");
        }

        Assert.Equal(3000, form.PendingLogCountForTest);

        // 戻った最初の更新: 足すのは上限の行数と、捨てた行の知らせ 1 行だけ。すぐ戻る。
        var watch = Stopwatch.StartNew();
        form.Tick();
        watch.Stop();
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), $"1 回の更新に {watch.Elapsed.TotalMilliseconds:F0} ms かかりました。");
        Assert.Equal(MainForm.MaxLogLinesPerTick, Fetched(box));
        Assert.Contains(MainForm.DroppedLogLine(already + Written - 3000), box.Text, StringComparison.Ordinal);
        Assert.Contains("取得しました: det_097000.img", box.Text, StringComparison.Ordinal);   // 残した中で最も古い行
        Assert.DoesNotContain("取得しました: det_096999.img", box.Text, StringComparison.Ordinal);

        // 残りは次の更新から。6 回で追いつき、最後の行まで出る。欄は 3,000 行までのまま。
        for (var i = 0; i < 5; i++)
        {
            Assert.NotEqual(0, form.PendingLogCountForTest);
            form.Tick();
        }

        Assert.Equal(0, form.PendingLogCountForTest);
        Assert.EndsWith("取得しました: det_099999.img\r\n", box.Text, StringComparison.Ordinal);
        Assert.True(box.Lines.Length <= 3001, $"{box.Lines.Length} 行あります。");
        Assert.True(Dropped(box) <= 1);

        // 追いついた後は、ふつうに足していく (捨てた知らせは、もう出さない)。
        var droppedLines = Dropped(box);
        form.UiLogForTest.Info("その後の 1 行");
        form.Tick();
        Assert.EndsWith("その後の 1 行\r\n", box.Text, StringComparison.Ordinal);
        Assert.Equal(droppedLines, Dropped(box));
    });

    [Fact]
    public void あふれても_小窓の知らせに拾う行は捨てずに渡す()
    {
        var pending = new PendingLog(3, entry => entry.Message.StartsWith("鍵", StringComparison.Ordinal));
        pending.Add(new LogEntry(DateTime.Now, LogLevel.Info, "鍵が違います"));
        for (var i = 0; i < 10; i++)
        {
            pending.Add(new LogEntry(DateTime.Now, LogLevel.Info, $"行 {i}"));
        }

        var (entries, dropped) = pending.Take(2);
        Assert.Equal(7, dropped);   // 「鍵」の 1 行は残し、行 0〜6 の 7 行を捨てた
        Assert.Equal(["鍵が違います", "行 7", "行 8"], entries.Select(e => e.Message));
        var (rest, droppedAgain) = pending.Take(10);
        Assert.Equal(0, droppedAgain);
        Assert.Equal(["行 9"], rest.Select(e => e.Message));
        Assert.True(pending.IsEmpty);
    }

    // WM_DPICHANGED (Windows が、拡大率の違う画面へ窓を移したときに送る) を模して送る。
    private static void MoveToDpi(Form form, int dpi)
    {
        var bounds = form.Bounds;
        var rect = new Rect { Left = bounds.Left, Top = bounds.Top, Right = bounds.Right, Bottom = bounds.Bottom };
        SendMessage(form.Handle, WmDpiChanged, (dpi << 16) | dpi, ref rect);
        Application.DoEvents();
    }

    private static bool IsDisposed(Font font)
    {
        try
        {
            _ = font.GetHeight();
            return false;
        }
        catch (ArgumentException)
        {
            return true;
        }
    }

    [Fact]
    public void 拡大率の違う画面の間を何度往復しても_書体は元の大きさに戻り_作った書体だけを解放し_GDI_も増えない() => Sta.Run(() =>
    {
        using var form = Open();
        _ = form.Handle;
        var state = form.Find<Label>("lblState");
        var log = form.Find<TextBox>("txtLog");
        var designed = (State: state.Font, Log: log.Font);
        var home = form.DeviceDpi;
        var away = home * 3 / 2;

        // 150 % の画面へ。個別に書体を指定している部品は、ここで作った書体になる。
        MoveToDpi(form, away);
        Assert.True(DpiFonts.Owns(state));
        Assert.True(DpiFonts.Owns(log));
        var created = state.Font;
        Assert.Equal(designed.State.SizeInPoints * away / home, created.SizeInPoints, 2);
        Assert.Equal(designed.State.Style, created.Style);

        // 戻る。元の書体そのものに戻り、ここで作った書体は解放してある。元の書体 (画面の設計の持ち物) は解放しない。
        MoveToDpi(form, home);
        Assert.Same(designed.State, state.Font);
        Assert.Same(designed.Log, log.Font);
        Assert.False(DpiFonts.Owns(state));
        Assert.True(IsDisposed(created));
        Assert.False(IsDisposed(designed.State));

        // 100 往復。大きさはずれず、GDI と USER の資源の数も増えない。1 往復は短い時間で終わる (画面が固まらない)。
        var before = Count();
        var watch = Stopwatch.StartNew();
        var fonts = new List<Font>();
        for (var i = 0; i < 100; i++)
        {
            MoveToDpi(form, away);
            fonts.Add(state.Font);
            MoveToDpi(form, home);
        }

        watch.Stop();
        var after = Count();
        Assert.Same(designed.State, state.Font);
        Assert.All(fonts, font => Assert.True(IsDisposed(font)));
        MoveToDpi(form, away);
        Assert.Equal(designed.State.SizeInPoints * away / home, state.Font.SizeInPoints, 2);
        MoveToDpi(form, home);
        Assert.True(after.Gdi <= before.Gdi + 5, $"GDI {before.Gdi} → {after.Gdi}");
        Assert.True(after.User <= before.User + 5, $"USER {before.User} → {after.User}");
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20), $"100 往復に {watch.Elapsed.TotalSeconds:F1} 秒かかりました。");
    });

    [Fact]
    public void 画面の側が書体を替えた部品は_替えた書体を元にし_前に作った書体を解放する() => Sta.Run(() =>
    {
        using var host = new Form();
        var label = new Label { Font = new Font("Yu Gothic UI", 10F, FontStyle.Bold) };
        host.Controls.Add(label);
        host.CreateControl();
        DpiFonts.Rescale(host, 96, 144);
        var created = label.Font;
        Assert.True(DpiFonts.Owns(label));

        // 画面の側が、別の書体に替えた (その書体は画面の側の持ち物)。
        using var replaced = new Font("Consolas", 9F);
        label.Font = replaced;
        DpiFonts.Rescale(host, 144, 96);
        Assert.True(IsDisposed(created));
        Assert.Equal(6F, label.Font.SizeInPoints, 2);   // 替えた書体 (144 での 9 pt) を元に、96 では 6 pt
        DpiFonts.Rescale(host, 96, 144);
        Assert.Same(replaced, label.Font);
        Assert.False(IsDisposed(replaced));

        // 部品を破棄したら、ここで作った書体も解放する。
        DpiFonts.Rescale(host, 144, 120);
        var last = label.Font;
        label.Dispose();
        Assert.True(IsDisposed(last));
        Assert.False(IsDisposed(replaced));
    });
}
