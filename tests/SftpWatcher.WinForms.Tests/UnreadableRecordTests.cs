using System.Security.AccessControl;
using System.Security.Principal;
using SftpWatcher.Core.Tests;
using Xunit;

namespace SftpWatcher.WinForms.Tests;

/// <summary>
/// 設定ファイルと前回の Run の記録を、権限が無くて属性も読めない間に読んだとき: 「無い」(初めて) とせず「読めない」として扱い、
/// 元のファイルを上書きしない。権限が戻れば、元の内容をそのまま読める。
/// </summary>
public sealed class UnreadableRecordTests : IDisposable
{
    private static readonly DateTime T0 = new(2026, 11, 27, 7, 0, 0, DateTimeKind.Utc);
    private readonly TempDirectory _dir = new();

    public void Dispose() => _dir.Dispose();

    /// <summary>
    /// このユーザーに、ファイルの中身と属性の読み取り、親のフォルダの一覧を禁じる (<see cref="File.Exists"/> が false になる状態)。
    /// 破棄すると元に戻す。
    /// </summary>
    private sealed class Unreadable : IDisposable
    {
        private readonly FileInfo _file;
        private readonly DirectoryInfo _parent;
        private readonly FileSystemAccessRule _fileRule;
        private readonly FileSystemAccessRule _parentRule;

        public Unreadable(string path)
        {
            var me = WindowsIdentity.GetCurrent().User!;
            _file = new FileInfo(path);
            _parent = _file.Directory!;
            _fileRule = new FileSystemAccessRule(me, FileSystemRights.ReadData | FileSystemRights.ReadAttributes | FileSystemRights.ReadExtendedAttributes, AccessControlType.Deny);
            _parentRule = new FileSystemAccessRule(me, FileSystemRights.ListDirectory, AccessControlType.Deny);
            var fileSecurity = _file.GetAccessControl();
            fileSecurity.AddAccessRule(_fileRule);
            _file.SetAccessControl(fileSecurity);
            var parentSecurity = _parent.GetAccessControl();
            parentSecurity.AddAccessRule(_parentRule);
            _parent.SetAccessControl(parentSecurity);
        }

        public void Dispose()
        {
            var parentSecurity = _parent.GetAccessControl();
            parentSecurity.RemoveAccessRule(_parentRule);
            _parent.SetAccessControl(parentSecurity);
            var fileSecurity = _file.GetAccessControl();
            fileSecurity.RemoveAccessRule(_fileRule);
            _file.SetAccessControl(fileSecurity);
        }
    }

    [Fact]
    public void 属性も読めない間に読んだ_Run_の記録は_初めて扱いせず_元の記録を上書きしない()
    {
        var folder = Path.Combine(_dir.Path, "profile");
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "runtime.json");
        var writer = new RunRecordStore(path);
        writer.Load();
        writer.BeginRun(new RunTarget { Host = "h", UserName = "u", RemoteDirectory = "/data/run1", LocalDirectory = @"D:\run1" }, T0, "0123456789abcdef0123456789abcdef");
        Assert.True(writer.Flush(TimeSpan.FromSeconds(10)));
        var original = File.ReadAllBytes(path);

        using (new Unreadable(path))
        {
            Assert.False(File.Exists(path)); // File.Exists では「無い」に見える状態

            var store = new RunRecordStore(path);
            var load = store.Load();
            Assert.Equal(RunRecordLoadKind.Broken, load.Kind);
            Assert.Contains("開けません", load.Problem);

            // 読めない間に書こうとしても、元の記録を写せないので、上書きしない。
            store.SetWindow(new WindowInfo { Left = 1, Top = 2 });
            Assert.True(store.Flush(TimeSpan.FromSeconds(10)));
            Assert.NotNull(store.WriteProblem);
        }

        Assert.Equal(original, File.ReadAllBytes(path));
        var reloaded = new RunRecordStore(path).Load();
        Assert.Equal(RunRecordLoadKind.Loaded, reloaded.Kind);
        Assert.Equal("/data/run1", reloaded.Record.LastRun!.Target.RemoteDirectory);
        Assert.Equal("0123456789abcdef0123456789abcdef", reloaded.Record.LastRun.DestinationId);

        // ファイルも親のフォルダも無いときだけ、「無い」(初めて)。
        Assert.Equal(RunRecordLoadKind.None, new RunRecordStore(Path.Combine(folder, "none.json")).Load().Kind);
        Assert.Equal(RunRecordLoadKind.None, new RunRecordStore(Path.Combine(_dir.Path, "no-folder", "runtime.json")).Load().Kind);
    }

    [Fact]
    public void 属性も読めない間に読んだ設定は_初めての起動とせず_元の設定を上書きしない()
    {
        var folder = Path.Combine(_dir.Path, "settings");
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "settings.json");
        Assert.True(new SettingsStore(path).Commit(new AppSettings { Host = "xhpcfep", UserName = "tanaka", RemotePath = "/data/run1" }).Ok);
        var original = File.ReadAllBytes(path);

        using (new Unreadable(path))
        {
            Assert.False(File.Exists(path));

            var store = new SettingsStore(path);
            var load = store.Load();
            Assert.Equal(SettingsLoadKind.Broken, load.Kind);
            Assert.Contains("開けません", load.Problem);

            // 読めない間の保存は、元のファイルを写せないので、上書きしない。
            Assert.False(store.Commit(new AppSettings { Host = "other" }).Ok);
        }

        Assert.Equal(original, File.ReadAllBytes(path));
        var reloaded = new SettingsStore(path);
        Assert.Equal(SettingsLoadKind.Loaded, reloaded.Load().Kind);
        Assert.Equal("xhpcfep", reloaded.Current.Host);

        Assert.Equal(SettingsLoadKind.FirstRun, new SettingsStore(Path.Combine(folder, "none.json")).Load().Kind);
        Assert.Equal(SettingsLoadKind.FirstRun, new SettingsStore(Path.Combine(_dir.Path, "no-folder", "settings.json")).Load().Kind);
    }
}
