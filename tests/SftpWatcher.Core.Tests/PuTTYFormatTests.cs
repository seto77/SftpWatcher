using SftpWatcher.Core.Sftp;

namespace SftpWatcher.Core.Tests;

public class PuTTYFormatTests
{
    [Theory]
    [InlineData(2, "4e614cd34e6c5d87e288f902c0cd6336a61c1410")]
    [InlineData(3, "94e4c1d0ebf7e80db1917c7ed854123b4f15221f7fcbf029fcc1dad584fcb782")]
    public void PuTTY形式を秘密鍵として読める(int version, string mac)
    {
        // RFC 8032 §7.1 の公開試験ベクトル。利用者の鍵を必要としない。
        using var dir = new TempDirectory();
        var path = dir.File("example.ppk");
        File.WriteAllText(path, $"""
            PuTTY-User-Key-File-{version}: ssh-ed25519
            Encryption: none
            Comment: RFC8032
            Public-Lines: 2
            AAAAC3NzaC1lZDI1NTE5AAAAINdamAGCsQq31Uv+08lkBzoO4XLz2qYjJa8CGmj3
            B1Ea
            Private-Lines: 1
            AAAAIJ1hsZ3v/VpguoRK9JLsLMREScVpezJpGXA7rAMcrn9g
            Private-MAC: {mac}
            """);
        Assert.Equal(PrivateKeyCheck.Result.Ok, PrivateKeyCheck.Check(path, null, out _));
        File.WriteAllText(path, "broken");
        Assert.Equal(PrivateKeyCheck.Result.Unreadable, PrivateKeyCheck.Check(path, null, out var problem));
        Assert.Contains(".ppk バージョン 2・3", problem);
    }
}
