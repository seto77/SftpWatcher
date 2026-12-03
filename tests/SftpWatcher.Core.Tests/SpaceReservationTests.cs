using SftpWatcher.Core;

namespace SftpWatcher.Core.Tests;

/// <summary>同時に走る転送のあいだで分け合う、空き容量の予約の数え方。</summary>
public sealed class SpaceReservationTests : IDisposable
{
    private readonly TempDirectory _dir = new();

    public void Dispose() => _dir.Dispose();

    [Fact]
    public void 事前に確保した分は_空きと予約の両方からは引かない()
    {
        var free = 100L;
        using var store = new LocalFileStore(_dir.Path, "id", () => free);
        using var first = store.ReserveSpace(60, 0, out _);
        Assert.NotNull(first);

        // 一時ファイルが 60 バイトを事前に確保した: ディスクの空きは 40 に減った。同じ 60 を予約としても引き続けると、残りは 0 に見える。
        free = 40;
        first.NoteAllocated(64); // 確保はクラスタの単位に切り上がる。予約した量を超えては外さない。
        using var second = store.ReserveSpace(40, 0, out _);
        Assert.NotNull(second);
        Assert.Null(store.ReserveSpace(1, 0, out _));

        // 確保済みの領域へ書いても、空きも予約も変わらない。
        first.Written(60);
        Assert.Equal(0, first.Remaining);
        first.Dispose();
        Assert.Null(store.ReserveSpace(1, 0, out _));
    }

    [Fact]
    public void 一部だけ確保できたときは_確保を書き切った先から予約を減らす()
    {
        var free = 100L;
        using var store = new LocalFileStore(_dir.Path, "id", () => free);
        using var first = store.ReserveSpace(60, 0, out _);
        Assert.NotNull(first);

        free = 80;
        first.NoteAllocated(20); // 残りの予約は 40
        Assert.Null(store.ReserveSpace(41, 0, out _));

        first.Written(20); // 確保済みの 20 を書いた。空きは 80 のまま、予約も 40 のまま。
        Assert.Null(store.ReserveSpace(41, 0, out _));

        first.Written(10); // 確保の先へ 10 書いた。空きは 70、予約は 30。
        free = 70;
        Assert.Null(store.ReserveSpace(41, 0, out _));
        using var second = store.ReserveSpace(40, 0, out _);
        Assert.NotNull(second);
    }

    [Fact]
    public void 事前の確保が効かない保存先では_これまでどおり書いた分だけ予約を減らす()
    {
        var free = 100L;
        using var store = new LocalFileStore(_dir.Path, "id", () => free);
        using var first = store.ReserveSpace(60, 0, out _);
        Assert.NotNull(first);
        first.NoteAllocated(0);
        Assert.Null(store.ReserveSpace(41, 0, out _));

        first.Written(25);
        free = 75;
        Assert.Equal(35, first.Remaining);
        Assert.Null(store.ReserveSpace(41, 0, out _));
        using var second = store.ReserveSpace(40, 0, out _);
        Assert.NotNull(second);
    }

    [Fact]
    public void 空き容量の問い合わせ中も_ほかの転送の書き込みを止めず_その間の消費を二重に数えない()
    {
        var free = 100L;
        var busy = false;
        LocalFileStore.SpaceReservation? other = null;
        using var store = new LocalFileStore(_dir.Path, "id", () =>
        {
            var answered = free;
            if (busy)
            {
                // 問い合わせが滞っている間に、別の転送が 30 バイト書く。ロックを握ったまま問い合わせていると、この書き込みが進まない。
                Assert.True(Task.Run(() => other!.Written(30)).Wait(TimeSpan.FromSeconds(5)), "問い合わせの間、書き込みが止まった");
                free -= 30;
            }

            return answered; // 書き込みの前の値 (古い値) を答える
        });

        other = store.ReserveSpace(50, 0, out _);
        Assert.NotNull(other);

        // 古い答え (100) のまま、減った後の予約 (20) だけを引くと、80 バイト使えるように見える。本当に使えるのは 70 - 20 = 50 バイト。
        busy = true;
        Assert.Null(store.ReserveSpace(51, 0, out _));
        busy = false;
        using var next = store.ReserveSpace(50, 0, out _);
        Assert.NotNull(next);
        other.Dispose();
    }

    [Fact]
    public void 一時ファイルに確保された領域の大きさは_分からなければ0_分かれば予定サイズ以上()
    {
        const int Size = 1 << 20;
        using var store = new LocalFileStore(_dir.Path, "id");
        store.Initialize();
        string? path = null;
        try
        {
            using var temp = store.CreateTemp(Size, out path);
            var allocated = LocalFileStore.GetAllocatedBytes(temp);
            Assert.True(allocated == 0 || allocated >= Size, $"確保された領域: {allocated:N0} バイト");

            // 尋ねた後も、ふつうに書ける。
            temp.Write(new byte[10]);
            Assert.Equal(10, temp.Position);
        }
        finally
        {
            LocalFileStore.DeleteTemp(path);
        }
    }
}
