using System.Reflection;
using Renci.SshNet.Sftp;
using SftpWatcher.Core.Sftp;

namespace SftpWatcher.Core.Tests;

public sealed class RemoteModeTests
{
    [Theory]
    [InlineData(0, RemoteEntryKind.Unknown)]
    [InlineData(0x1000, RemoteEntryKind.Other)]
    [InlineData(0xC000, RemoteEntryKind.Other)]
    [InlineData(0x8000, RemoteEntryKind.File)]
    public void 種別ビットを省略した応答を特殊ファイルと区別する(int mode, RemoteEntryKind expected)
    {
        var date = DateTime.UnixEpoch.AddDays(1);
        var attributes = Activator.CreateInstance(typeof(SftpFileAttributes), BindingFlags.NonPublic | BindingFlags.Instance,
            null, [date, date, 10L, 0, 0, (uint)mode, null], null);
        var convert = typeof(SshNetSftpSession).GetMethod("ToEntry", BindingFlags.Static | BindingFlags.NonPublic)!;
        var entry = Assert.IsType<RemoteEntry>(convert.Invoke(null, ["image.img", attributes]));
        Assert.Equal(expected, entry.Kind);
    }
}
