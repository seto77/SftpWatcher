using SftpWatcher.Core.Tests;
using Xunit;

namespace SftpWatcher.WinForms.Tests;

/// <summary>同じ設定ファイルでの二重起動を防ぐ仕組み。</summary>
public sealed class SingleInstanceTests : IDisposable
{
    private static readonly DateTime T0 = new(2026, 11, 26, 7, 0, 0, DateTimeKind.Utc);
    private readonly TempDirectory _dir = new();

    public void Dispose() => _dir.Dispose();

    private string LockFile => _dir.File("instance.lock");

    [Fact]
    public void 二重に開いた記録は_古い窓が古い内容を書き戻しうる()
    {
        // 二重起動を防ぐ理由の再現: 同じ記録を 2 つの窓がそれぞれ覚えていると、古い方が、窓を動かしただけで古い Run を書き戻す。
        var record = _dir.File("runtime.json");
        var first = new RunRecordStore(record);
        first.Load();
        first.BeginRun(new RunTarget { Host = "h", UserName = "u", RemoteDirectory = "/data/old", LocalDirectory = @"D:\old" }, T0);
        Assert.True(first.Flush(TimeSpan.FromSeconds(10)));

        var second = new RunRecordStore(record);
        second.Load();
        second.BeginRun(new RunTarget { Host = "h", UserName = "u", RemoteDirectory = "/data/new", LocalDirectory = @"D:\new" }, T0.AddHours(1));
        Assert.True(second.Flush(TimeSpan.FromSeconds(10)));
        Assert.Equal("/data/new", new RunRecordStore(record).Load().Record.LastRun!.Target.RemoteDirectory);

        // 古い窓を動かす (窓の位置を記録する)。
        first.SetWindow(new WindowInfo { Left = 10, Top = 10 });
        Assert.True(first.Flush(TimeSpan.FromSeconds(10)));
        Assert.Equal("/data/old", new RunRecordStore(record).Load().Record.LastRun!.Target.RemoteDirectory);
    }

    [Fact]
    public void 同じ設定の_2_つ目は_起動中と分かる()
    {
        using var first = SingleInstance.TryAcquire(LockFile, out var heldByOther);
        Assert.NotNull(first);
        Assert.False(heldByOther);

        Assert.Null(SingleInstance.TryAcquire(LockFile, out heldByOther));
        Assert.True(heldByOther);

        // 先のものが終われば、次は起動できる。
        first!.Dispose();
        using var next = SingleInstance.TryAcquire(LockFile, out heldByOther);
        Assert.NotNull(next);
        Assert.False(heldByOther);
    }

    [Fact]
    public void ロックのファイルが残っているだけでは_起動中と判定しない()
    {
        // 前のプロセスが落ちて、ファイルだけが残っている (誰も開いていない)。
        File.WriteAllText(LockFile, "99999");
        using var instance = SingleInstance.TryAcquire(LockFile, out var heldByOther);
        Assert.NotNull(instance);
        Assert.False(heldByOther);
    }

    [Fact]
    public void 別の設定ファイルを指した起動は_別扱いで動く()
    {
        var a = SingleInstance.LockPathFor(@"C:\Users\someone\AppData\Roaming\SftpWatcher\settings.json");
        var b = SingleInstance.LockPathFor(@"C:\tmp\scratch\settings-demo.json");
        Assert.NotEqual(a, b);
        Assert.Equal(b, SingleInstance.LockPathFor(@"c:\TMP\scratch\SETTINGS-demo.json"));
        Assert.EndsWith("instance.lock", a);

        using var first = SingleInstance.TryAcquire(_dir.File("a.lock"), out var heldA);
        using var second = SingleInstance.TryAcquire(_dir.File("b.lock"), out var heldB);
        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.False(heldA || heldB);
    }

    [Fact]
    public void ロックのファイルを作れなくても_二重起動を見分けられる()
    {
        // ロックを置くはずのフォルダの名前で、ファイルが在る (設定のフォルダに書けない)。
        File.WriteAllText(_dir.File("blocked"), "x");
        var lockPath = Path.Combine(_dir.File("blocked"), "instance.lock");

        // 1 つ目は起動できる。
        using (var first = SingleInstance.TryAcquire(lockPath, out var firstHeld))
        {
            Assert.NotNull(first);
            Assert.False(firstHeld);

            // 2 つ目は、起動中のものが居ると分かる (排他なしで、2 つの窓が別々の記録を書くことが無いように)。
            Assert.Null(SingleInstance.TryAcquire(lockPath, out var secondHeld));
            Assert.True(secondHeld);

            // 起動中の窓へ、合図も届く。
            using var shown = new ManualResetEventSlim();
            first!.ShowRequested += shown.Set;
            Assert.True(SingleInstance.SignalExisting(lockPath));
            Assert.True(shown.Wait(TimeSpan.FromSeconds(10)));
        }

        // 終わった後は、また起動できる (残骸で、起動中と誤って判定しない)。
        using var again = SingleInstance.TryAcquire(lockPath, out var heldAfter);
        Assert.NotNull(again);
        Assert.False(heldAfter);
    }

    [Fact]
    public void 書けない間に起動した_1_つ目が居れば_書けるようになってから起動した_2_つ目も通さず_元の記録を保つ()
    {
        // 設定のフォルダ (記録とロックの置き場所) に書けない間に、1 つ目が起動した (合図だけで排他している)。
        var profile = _dir.File("profile");
        File.WriteAllText(profile, "x");
        var lockPath = Path.Combine(profile, "instance.lock");
        using var first = SingleInstance.TryAcquire(lockPath, out var firstHeld);
        Assert.NotNull(first);
        Assert.False(firstHeld);

        // 権限が戻った (書けるようになった)。1 つ目は、記録を書けるようになった。
        File.Delete(profile);
        var record = Path.Combine(profile, "runtime.json");
        var store = new RunRecordStore(record);
        store.Load();
        store.BeginRun(new RunTarget { Host = "h", UserName = "u", RemoteDirectory = "/data/first", LocalDirectory = @"D:\first" }, T0);
        Assert.True(store.Flush(TimeSpan.FromSeconds(10)));

        // 2 つ目は、ロック用のファイルを作れても、起動中のものが居ると分かる。前面に出す合図は 1 つ目に届く。
        Assert.Null(SingleInstance.TryAcquire(lockPath, out var secondHeld));
        Assert.True(secondHeld);
        using var shown = new ManualResetEventSlim();
        first!.ShowRequested += shown.Set;
        Assert.True(SingleInstance.SignalExisting(lockPath));
        Assert.True(shown.Wait(TimeSpan.FromSeconds(10)));
        Assert.Equal("/data/first", new RunRecordStore(record).Load().Record.LastRun!.Target.RemoteDirectory);

        // 1 つ目が終われば、次は起動できる (ファイルで排他する)。
        first.Dispose();
        using var next = SingleInstance.TryAcquire(lockPath, out var nextHeld);
        Assert.NotNull(next);
        Assert.False(nextHeld);
        Assert.Null(SingleInstance.TryAcquire(lockPath, out var thirdHeld));
        Assert.True(thirdHeld);
    }

    [Fact]
    public void 起動中の窓へ_前面に出すよう合図できる()
    {
        // 起動中のものが無ければ、合図は届かない。
        Assert.False(SingleInstance.SignalExisting(LockFile));

        using var first = SingleInstance.TryAcquire(LockFile, out _);
        Assert.NotNull(first);
        using var shown = new ManualResetEventSlim();
        first!.ShowRequested += shown.Set;

        Assert.True(SingleInstance.SignalExisting(LockFile));
        Assert.True(shown.Wait(TimeSpan.FromSeconds(10)));

        // 何度でも届く。
        shown.Reset();
        Assert.True(SingleInstance.SignalExisting(LockFile));
        Assert.True(shown.Wait(TimeSpan.FromSeconds(10)));

        // 終わった後は、届かない。
        first.Dispose();
        Assert.False(SingleInstance.SignalExisting(LockFile));
    }
}
