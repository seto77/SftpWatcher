using SftpWatcher.Core;

namespace SftpWatcher.Core.Tests;

/// <summary>
/// サブフォルダの試験 (<see cref="SubfolderTests"/>) を、変わっていないフォルダの中を読まずに済ませる仕組みを最大に効かせた状態で、もう一度回す
/// (2026-12-03)。落ち着くのを待たずに 2 回目の一覧で覚え、取得の直後でも・新しいフォルダでも省く。順繰りの読み直しは、試験の間には回らない
/// 長さにする。結果は、省かないとき (毎回、全部のフォルダを読むとき) と同じでなければならない。
/// </summary>
public sealed class SubfolderFolderSkipTests : SubfolderTests
{
    private static readonly RemoteMonitor.FolderSkipTuning Tuning = new()
    {
        Settle = TimeSpan.Zero,
        Quiet = TimeSpan.Zero,
        Newest = 0,
        SweepPeriod = TimeSpan.FromHours(1),
    };

    internal override RemoteMonitor.FolderSkipTuning? FolderSkip => Tuning;

    [Fact]
    public async Task この組の試験では_省く仕組みが実際に働いている()
    {
        _remote.Put("123456/data_000001.img", 100);
        _remote.Put("123457/data_000001.img", 100);
        await using var controller = Start();
        await Until(() => controller.GetStatus().Counts.Completed == 2, "2 件の取得");
        await Until(() => _log.Contains("読まずに済ませました"), "変わっていないフォルダを省いた知らせ");

        // 省いている間に増えたファイルも、新しい Run のフォルダも、これまでどおり見つける。
        _remote.Put("123456/data_000002.img", 120);
        _remote.Put("123458/data_000001.img", 140);
        await Until(() => controller.GetStatus().Counts.Completed == 4, "省いた後に増えた 2 件");
    }
}
