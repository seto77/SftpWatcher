using System.Diagnostics;
using SftpWatcher.Core;
using SftpWatcher.Core.Tests;
using Xunit;

namespace SftpWatcher.WinForms.Tests;

/// <summary>
/// [最新画像を開く] (画像と実験情報のテキストを一緒に取得するとき、保存先から最新画像を動かしたとき)。
/// 偽のサーバーで実際に取得し、起こすアプリ (画像を開くソフト・関連付け・エクスプローラー) は控えるだけにする。codex2 の点検、2026-11-27。
/// </summary>
public sealed class OpenLatestTests : IDisposable
{
    private static readonly DateTime T0 = DateTime.UtcNow.AddMinutes(-10);

    private readonly TempDirectory _dir = new();
    private readonly FakeRemote _remote = new();

    public void Dispose() => _dir.Dispose();

    private string SettingsFile => _dir.File("settings.json");

    private string Viewer => _dir.File("viewer.exe");

    private MainForm Open(bool viewer)
    {
        var settings = new AppSettings
        {
            Host = "fake", Port = 22, UserName = "u", RemotePath = "/data/run1", LocalDirectory = Path.Combine(_dir.Path, "data"), LocalSubfolder = true,
            ScanIntervalSeconds = 1, StabilitySeconds = 0.1, SavePassword = true, FilePattern = "*.img;*.txt",
            ViewerPath = viewer ? Viewer : string.Empty,
        };
        settings.SetPassword("pw");
        settings.TrustFingerprint("SHA256:fakefingerprint");
        Assert.True(new SettingsStore(SettingsFile).Commit(settings).Ok);
        File.WriteAllBytes(Viewer, [0x4d, 0x5a]); // 画像を開くソフトの代わり (在ることだけを見る。起こさない)
        return new MainForm(_remote, new SettingsStore(SettingsFile), new RunRecordStore(_dir.File("runtime.json")), _dir.File("logs"));
    }

    private static void Until(MainForm form, Func<bool> condition, string what, int timeoutMs = 20000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline)
            {
                Assert.Fail("時間内に条件が成り立ちませんでした: " + what);
            }

            Application.DoEvents();
            form.Tick();
            Thread.Sleep(10);
        }
    }

    private static void Wait(MainForm form, Task task, string what) => Until(form, () => task.IsCompleted, what);

    [Theory]
    [InlineData(false)] // 画像を開くソフトを決めていない (Windows の関連付けで開く)
    [InlineData(true)]  // 決めてある
    public void 画像の後に実験情報のテキストが届いても_画像を開き_画像を動かしたら次に新しい画像を開く(bool viewer) => Sta.Run(() =>
    {
        // 画像と、その後に書かれた実験情報のテキスト (更新日時はテキストの方が新しい) が 2 組。
        _remote.Put("det_0001.img", 100, T0);
        _remote.Put("det_0001.txt", 40, T0.AddSeconds(1));
        _remote.Put("det_0002.img", 100, T0.AddSeconds(3));
        _remote.Put("det_0002.txt", 40, T0.AddSeconds(4));

        var form = Open(viewer);
        var started = new List<ProcessStartInfo>();
        form.StartProcess = started.Add;
        try
        {
            Wait(form, form.StartAsync(), "開始");
            Until(form, () => form.Controller!.GetStatus().Counts.Completed == 4, "4 件の取得");
            var local = Path.GetDirectoryName(form.Controller!.GetStatus().LatestPath)!;

            Wait(form, form.OpenLatestImageAsync(), "最新画像を開く");
            AssertOpened(Assert.Single(started), Path.Combine(local, "det_0002.img"));

            // 利用者が、最新の画像を保存先から別のフォルダへ動かした。押すと、保存先にある次に新しい画像を開く (テキストではなく)。
            using var elsewhere = new TempDirectory();
            File.Move(Path.Combine(local, "det_0002.img"), elsewhere.File("det_0002.img"));
            started.Clear();
            Wait(form, form.OpenLatestImageAsync(), "最新画像を開く (動かした後)");
            AssertOpened(Assert.Single(started), Path.Combine(local, "det_0001.img"));
            form.Tick();
            // 開く画像は、場所ごと出す (サブフォルダの中の画像なら、どの Run の画像かが分かるように)。
            Assert.Contains($"最新画像 det_0002.img が保存先に見つからないので、その次に新しい {Path.Combine(local, "det_0001.img")} を開きます。", form.Find<TextBox>("txtLog").Text);
            Until(form, () => form.Controller!.GetStatus().LatestName == "det_0001.img", "表示の最新画像の選び直し");

            // 画像が保存先に 1 枚も無くなったら、テキストを開く (ソフトを決めていなければ、エクスプローラーで選んで見せるだけ)。
            File.Move(Path.Combine(local, "det_0001.img"), elsewhere.File("det_0001.img"));
            started.Clear();
            Wait(form, form.OpenLatestImageAsync(), "最新画像を開く (画像がすべて無いとき)");
            var text = Assert.Single(started);
            if (viewer)
            {
                AssertOpened(text, Path.Combine(local, "det_0002.txt"));
            }
            else
            {
                Assert.Equal("explorer.exe", text.FileName);
                Assert.Contains("det_0002.txt", text.Arguments, StringComparison.Ordinal);
            }
        }
        finally
        {
            form.Controller?.StopAsync(force: true).Wait(TimeSpan.FromSeconds(10));
            form.Dispose();
        }

        void AssertOpened(ProcessStartInfo info, string path)
        {
            if (viewer)
            {
                Assert.Equal(Viewer, info.FileName);
                Assert.Equal(path, Assert.Single(info.ArgumentList));
                Assert.False(info.UseShellExecute);
            }
            else
            {
                Assert.Equal(path, info.FileName);
                Assert.True(info.UseShellExecute);
            }
        }
    });
}
