using SftpWatcher.Core;
using Xunit;

namespace SftpWatcher.WinForms.Tests;

/// <summary>
/// 点検の指摘 8・9 (対象が 0 件でも緑の「監視中」のまま、取得済みの内容を確かめられないことがログにしか出ない) の再現と、
/// 直したことの確認。最初の 2 つの試験は、直す前の版で不合格になることを確かめてある。
/// </summary>
public sealed class ReviewReproTests
{
    private static readonly DateTime Now = new(2026, 11, 26, 7, 0, 0, DateTimeKind.Utc);

    private static readonly WatchOptions Options = new()
    {
        Connection = new ConnectionSettings { Host = "h", UserName = "u" },
        RemoteDirectory = "/xustrg0/2026A8001/123456",
        LocalDirectory = @"D:\Data\123456",
    };

    private static StatusView Build(WatcherStatus status) => StatusPresenter.Build(
        status,
        new StatusContext { Host = "h", Identity = "u@h:22", RemoteDirectory = Options.RemoteDirectory, LocalDirectory = Options.LocalDirectory, Options = Options },
        Now);

    /// <summary>一覧は最後まで読めているが、対象が 1 件も無い (取得先やファイル名の条件を間違えている、または Run が始まる前)。</summary>
    private static WatcherStatus Empty() => new()
    {
        State = WatcherState.Watching,
        DirectoryState = RemoteDirectoryState.Ok,
        LastSuccessfulScan = Now.AddSeconds(-5).ToLocalTime(),
        LastSuccessfulScanUtc = Now.AddSeconds(-5),
        ScanSucceededThisConnection = true,
        StabilityInterval = TimeSpan.FromSeconds(2),
    };

    [Fact]
    public void 一覧は正常でも_対象が_0_件なら_緑の監視中にしない()
    {
        var view = Build(Empty());
        Assert.NotEqual(StatusKind.Watching, view.Kind);
        Assert.NotEqual("監視中", view.Headline);
        Assert.Contains(view.Notices, n => n.Contains("対象のファイルが、まだ 1 件もありません", StringComparison.Ordinal));
    }

    [Fact]
    public void 取得済みの内容を確かめられないことを_知らせに出す()
    {
        var view = Build(Empty() with { Counts = default(TrackerCounts) with { Completed = 100 }, UnverifiedCompletedLinks = 3 });
        Assert.Contains(view.Notices, n => n.Contains("確かめ", StringComparison.Ordinal));
    }

    [Fact]
    public void 対象が_0_件のあいだは_待機の印にして_確かめることを出し続ける()
    {
        var view = Build(Empty());
        Assert.Equal(StatusKind.Waiting, view.Kind);
        Assert.Equal("◷", view.Mark);
        Assert.Equal("待機　対象のファイルがまだありません", view.Headline);
        Assert.Equal("◷ 待機 123456 — SftpWatcher", view.Title);
        Assert.Equal("対象のファイルが、まだ 1 件もありません。  Run が始まる前なら、このまま待てます。始まっているのに出ないときは、[設定] の「取得元と保存先」で、フォルダとファイル名の条件を確かめてください。 (いまの条件: [*.img])", view.NoticeLine);

        // Run が始まる前のフォルダを先に指定しておく使い方があるので、注意の色 (赤) にはしない。
        Assert.False(view.NoticeWarning);
        Assert.True(view.Running);

        // 1 件でも見つければ、ふつうの表示に戻る (取得を待っているだけでも)。
        Assert.Equal("監視中", Build(Empty() with { Counts = default(TrackerCounts) with { Stabilizing = 1 } }).Headline);
        Assert.Equal("監視中", Build(Empty() with { Counts = default(TrackerCounts) with { Completed = 1 } }).Headline);
        Assert.Equal("要確認　画像 1 件 (監視中)", Build(Empty() with { Counts = default(TrackerCounts) with { NeedsAttention = 1 } }).Headline);
    }

    [Fact]
    public void 取得できないリンクだけのときは_分かっている原因と件数を先に言う()
    {
        // 名前の合うものは在るが、リンクなので取得していない (設定で、リンクを取得しないことにしている)。
        var skipped = Build(Empty() with { SkippedSymlinks = 9000 });
        Assert.Equal(StatusKind.Waiting, skipped.Kind);
        Assert.Equal("待機　リンク 9,000 件は設定で対象外", skipped.Headline);
        Assert.StartsWith("名前の合うシンボリックリンク 9,000 件は、設定で取得しないことにしているので、対象外です。", skipped.NoticeLine);
        Assert.Contains("「シンボリックリンクも取得する」を有効にしてください", skipped.NoticeLine);
        Assert.True(skipped.NoticeWarning);

        // 同じことを、2 つの知らせに分けて出さない。
        Assert.Single(skipped.Notices, n => n.Contains("シンボリックリンク", StringComparison.Ordinal));

        // リンクの先を読めない (リンク切れなど)。
        var unresolved = Build(Empty() with { UnresolvedSymlinks = 3 });
        Assert.Equal("待機　3 件のリンク先を読めません", unresolved.Headline);
        Assert.StartsWith("名前の合うシンボリックリンク 3 件は、リンクの先を読めないので取得できません", unresolved.NoticeLine);
        Assert.Single(unresolved.Notices, n => n.Contains("シンボリックリンク", StringComparison.Ordinal));
    }

    [Fact]
    public void 対象が_0_件の知らせは_一覧を読めているときだけ出す()
    {
        // フォルダがまだ無い・初回の走査がまだ・止まっている、のときは、それぞれの表示のまま。
        Assert.Equal("待機　取得元フォルダが見つかりません", Build(Empty() with { DirectoryState = RemoteDirectoryState.Missing }).Headline);
        Assert.StartsWith("初回の確認中", Build(Empty() with { ScanSucceededThisConnection = false, LastSuccessfulScanUtc = null, LastSuccessfulScan = null }).Headline);
        var stopped = Build(Empty() with { State = WatcherState.Stopped });
        Assert.Equal("停止中", stopped.Headline);
        Assert.Empty(stopped.Notices);
    }

    [Fact]
    public void 取得済みの内容を確かめられているかを_詳細と知らせに出す()
    {
        var healthy = Build(Empty() with { Counts = default(TrackerCounts) with { Completed = 100 } });
        Assert.Contains("保存済みの内容の確かめ: できています", healthy.Details);
        Assert.Empty(healthy.Notices);

        var view = Build(Empty() with
        {
            Counts = default(TrackerCounts) with { Completed = 100 },
            UnverifiedCompletedLinks = 3,
            ContentRechecksAbandoned = 2,
            ContentRechecksDropped = 40,
        });

        // 確かめられないものがあることは、見出しに件数を出し、注意の色で知らせる (取得は続いているので、監視中のまま)。
        Assert.Equal("要確認　画像 5 件 (監視中)", view.Headline);
        Assert.Equal("未確認 5", view.Attention);
        Assert.Equal("取得後に変わったかどうかを確認できていない画像の数は、「未確認」を見てください (リンクの先を確かめ直せないもの 3 件、サーバー側の内容を読み直せなかったもの 2 件)。  " + StatusHelp.Unverified.Action, view.NoticeLine);
        Assert.True(view.NoticeWarning);

        // 追いつかずに省いた分は、仕組みどおりの動作なので、色は付けずに知らせる。
        Assert.Contains(view.Notices, n => n.StartsWith("画像の生成が速く、取得した後の内容の確かめ直しが追いついていません (40 件を省きました", StringComparison.Ordinal));
        Assert.Contains("保存済みの内容の確かめ: 確かめられていないものがあります — リンクの先を確かめ直せない 3 件 / 内容を読み直せずあきらめた 2 件 / 追いつかず読み直しを省いた 40 件", view.Details);

        var dropped = Build(Empty() with { Counts = default(TrackerCounts) with { Completed = 100 }, ContentRechecksDropped = 5 });
        Assert.False(dropped.NoticeWarning);
    }

    [Fact]
    public void 同じ番号の_Run_を区別できるよう_パスの中の課題番号を持つ()
    {
        Assert.Equal("2026A8001", Build(Empty()).ProposalName);
        Assert.Equal("2026A8001", StatusText.ProposalName("/xustrg0/2026A8001/123456/"));

        // 決まった位置ではなく、形で探す (Run の 1 つ上が、区別に使えない名前のことがある)。
        Assert.Equal("2026A8001", StatusText.ProposalName("/xustrg0/2026A8001/detector/run/123456"));
        Assert.Equal("2025B12345", StatusText.ProposalName("/work/2025B12345/123456"));
        Assert.Equal("2026a8001", StatusText.ProposalName("/work/2026a8001/data/123456"));

        // それらしいものが無ければ、何も添えない (run のような名前に、幅を使わない)。
        Assert.Equal(string.Empty, StatusText.ProposalName("/data/detector/run/123456"));
        Assert.Equal(string.Empty, StatusText.ProposalName("/home/tanaka/20261126/123456"));
        Assert.Equal(string.Empty, StatusText.ProposalName("/123456"));
        Assert.Equal(string.Empty, StatusText.ProposalName(string.Empty));

        // Run のフォルダそのものが、たまたま同じ形でも、それは Run の名前。
        Assert.Equal(string.Empty, StatusText.ProposalName("/data/2026A8001"));
    }
}
