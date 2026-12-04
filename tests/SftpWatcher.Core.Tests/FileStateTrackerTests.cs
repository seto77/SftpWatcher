using Microsoft.Extensions.Time.Testing;
using SftpWatcher.Core;

namespace SftpWatcher.Core.Tests;

public sealed class FileStateTrackerTests : IDisposable
{
    private static readonly DateTime T0 = new(2026, 11, 25, 0, 0, 0, DateTimeKind.Utc);

    private readonly TempDirectory _dir = new();
    private readonly FakeTimeProvider _time = new();
    private LocalFileStore? _store;
    private long _scan = 1000; // 走査番号を明示しない観測に、呼ぶたびに別の番号を振る

    private FileStateTracker Create(Func<WatchOptions, WatchOptions>? configure = null)
    {
        var options = new WatchOptions
        {
            Connection = new ConnectionSettings { Host = "h", UserName = "u", Password = "p" },
            RemoteDirectory = "/data",
            LocalDirectory = _dir.Path,
            ScanInterval = TimeSpan.FromSeconds(10), // 既定の値には頼らない
            StabilityInterval = TimeSpan.FromSeconds(2),
        };
        options = configure?.Invoke(options) ?? options;
        _store = new LocalFileStore(_dir.Path, "id");
        _store.Initialize();
        return new FileStateTracker(options, _store, _time);
    }

    private static RemoteEntry File(string name, long size, int mtimeSeconds = 0) =>
        new(name, size, T0.AddSeconds(mtimeSeconds), RemoteEntryKind.File);

    public void Dispose()
    {
        _store?.Dispose();
        _dir.Dispose();
    }

    [Fact]
    public void 一度見ただけでは完成とみなさない()
    {
        var tracker = Create();
        Assert.Equal(ObserveOutcome.Discovered, tracker.Observe(File("a.img", 100), ++_scan));
        Assert.False(tracker.TryDequeue(out _, out _, out _));

        // 間隔が足りない再観測でも、まだ完成とみなさない。
        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(ObserveOutcome.None, tracker.Observe(File("a.img", 100), ++_scan));
        Assert.False(tracker.TryDequeue(out _, out _, out _));
    }

    [Fact]
    public void サイズと更新日時が間隔を空けた二回の観測で同じなら転送待ちになる()
    {
        var tracker = Create();
        tracker.Observe(File("a.img", 100), ++_scan);
        _time.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(ObserveOutcome.Queued, tracker.Observe(File("a.img", 100), ++_scan));
        Assert.True(tracker.TryDequeue(out var file, out _, out _));
        Assert.Equal("a.img", file.Name);
        Assert.Equal(FileState.Downloading, file.State);

        // 同じファイルを二重に取り出さない。
        Assert.False(tracker.TryDequeue(out _, out _, out _));
    }

    [Fact]
    public void 書き込みが続いている間は待ち_止まってから間隔を数え直す()
    {
        var tracker = Create();
        tracker.Observe(File("a.img", 100, 0), ++_scan);
        _time.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(ObserveOutcome.None, tracker.Observe(File("a.img", 200, 2), ++_scan)); // 大きくなった
        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(ObserveOutcome.None, tracker.Observe(File("a.img", 200, 2), ++_scan)); // 止まってまだ 1 秒
        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(ObserveOutcome.Queued, tracker.Observe(File("a.img", 200, 2), ++_scan));
    }

    [Fact]
    public void サイズが同じでも更新日時が変われば数え直す()
    {
        var tracker = Create();
        tracker.Observe(File("a.img", 100, 0), ++_scan);
        _time.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(ObserveOutcome.None, tracker.Observe(File("a.img", 100, 1), ++_scan));
        _time.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(ObserveOutcome.Queued, tracker.Observe(File("a.img", 100, 1), ++_scan));
    }

    [Fact]
    public void 空のファイルは既定では完成とみなさない()
    {
        var tracker = Create();
        tracker.Observe(File("a.img", 0), ++_scan);
        _time.Advance(TimeSpan.FromSeconds(10));
        Assert.Equal(ObserveOutcome.None, tracker.Observe(File("a.img", 0), ++_scan));
        Assert.False(tracker.TryDequeue(out _, out _, out _));

        // 中身が入れば、そこから安定を待って転送待ちになる。
        tracker.Observe(File("a.img", 50, 1), ++_scan);
        _time.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(ObserveOutcome.Queued, tracker.Observe(File("a.img", 50, 1), ++_scan));
    }

    [Fact]
    public void 期待サイズを指定したら_それに達するまで完成とみなさない()
    {
        var tracker = Create(o => o with { ExpectedFileSize = 1000 });
        tracker.Observe(File("a.img", 600), ++_scan);
        _time.Advance(TimeSpan.FromSeconds(60));
        Assert.Equal(ObserveOutcome.None, tracker.Observe(File("a.img", 600), ++_scan)); // 事前確保や書き込み停止を完成扱いしない
        tracker.Observe(File("a.img", 1000, 1), ++_scan);
        _time.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(ObserveOutcome.Queued, tracker.Observe(File("a.img", 1000, 1), ++_scan));
    }

    [Fact]
    public void 転送待ちの間にリモートが変わったら安定待ちへ戻す()
    {
        var tracker = Create();
        tracker.Observe(File("a.img", 100), ++_scan);
        _time.Advance(TimeSpan.FromSeconds(2));
        tracker.Observe(File("a.img", 100), ++_scan);
        tracker.Observe(File("a.img", 150, 5), ++_scan);
        Assert.False(tracker.TryDequeue(out _, out _, out _));
        Assert.Equal(1, tracker.GetCounts().Stabilizing);
    }

    [Fact]
    public void 新しいもの優先では新しい順に取り_四回に一回は最も古いものを取る()
    {
        var tracker = Create(o => o with { TransferOrder = TransferOrder.NewestFirst });
        for (var i = 1; i <= 8; i++)
        {
            tracker.Observe(File($"f{i}.img", 100, i), ++_scan);
        }

        _time.Advance(TimeSpan.FromSeconds(2));
        for (var i = 1; i <= 8; i++)
        {
            tracker.Observe(File($"f{i}.img", 100, i), ++_scan);
        }

        var order = new List<string>();
        while (tracker.TryDequeue(out var file, out _, out _))
        {
            order.Add(file.Name);
        }

        Assert.Equal(["f8.img", "f7.img", "f6.img", "f1.img", "f5.img", "f4.img", "f3.img", "f2.img"], order);
    }

    [Theory]
    [InlineData(TransferOrder.OldestFirst)]
    [InlineData(TransferOrder.NewestFirst)]
    public void 間を空けているフォルダの下のファイルは_転送に取り出さず_ほかのRunを先に取り_読めるようになってから取る(TransferOrder order)
    {
        // 中を読むと続けて接続が切れるフォルダ (走査の側が間を空けている) の下のファイルを転送すると、応答が返らずに時間切れになり、
        // 接続を張り直すので、ほかの Run の転送まで巻き添えで打ち切られる。次の接続でも同じファイルを先に取り出して、繰り返していた (点検の指摘)。
        var tracker = Create(o => o with { TransferOrder = order });
        string[] names = ["100001/a.img", "100001/b.img", "100002/c.img", "100003/d.img"];
        for (var i = 0; i < names.Length; i++)
        {
            tracker.Observe(File(names[i], 100, i), ++_scan);
        }

        _time.Advance(TimeSpan.FromSeconds(2));
        for (var i = 0; i < names.Length; i++)
        {
            tracker.Observe(File(names[i], 100, i), ++_scan);
        }

        // 古いもの優先なら 100001 が、新しいもの優先なら 100003 が先頭。どちらの順でも、間を空けているフォルダの下は飛ばす。
        var held = order == TransferOrder.OldestFirst ? "100001" : "100003";
        tracker.SetHeldFolders([held]);
        var taken = new List<string>();
        while (tracker.TryDequeue(out var file, out _, out _))
        {
            taken.Add(file.Name);
        }

        Assert.DoesNotContain(taken, name => name.StartsWith(held + "/", StringComparison.Ordinal));
        Assert.Equal(names.Count(name => !name.StartsWith(held + "/", StringComparison.Ordinal)), taken.Count);
        Assert.True(tracker.GetCounts().Queued > 0, "間を空けているフォルダの下のファイルは、転送待ちのまま残る");

        // 読めるようになれば (間を空けるのをやめれば)、残りも取り出す。
        tracker.SetHeldFolders([]);
        var rest = new List<string>();
        while (tracker.TryDequeue(out var file, out _, out _))
        {
            rest.Add(file.Name);
        }

        Assert.All(rest, name => Assert.StartsWith(held + "/", name, StringComparison.Ordinal));
        Assert.Equal(names.Length, taken.Count + rest.Count);
    }

    [Fact]
    public void 新しいもの優先の公平枠は_間を空けているフォルダの下を飛ばし_次に長く待っているものを取る()
    {
        // 公平枠 (4 回に 1 回、最も長く待っているもの) が、間を空けているフォルダの下のファイルで塞がると、代わりに最も新しいものを取り、
        // ほかに長く待っているものが、いつまでも取られなかった (codex2 m5 B)。間を空けているものを除いて、いつもの順番を当てる。
        var tracker = Create(o => o with { TransferOrder = TransferOrder.NewestFirst });
        void Queue(string name, int seconds)
        {
            tracker.Observe(File(name, 100, seconds), ++_scan);
            _time.Advance(TimeSpan.FromSeconds(2));
            tracker.Observe(File(name, 100, seconds), ++_scan);
        }

        Queue("100001/a.img", 1); // 最も長く待つ (間を空けているフォルダの下)
        Queue("100002/b.img", 2); // 次に長く待つ
        for (var i = 0; i < 8; i++)
        {
            Queue($"100003/n{i}.img", 100 + i);
        }

        tracker.SetHeldFolders(["100001"]);
        var taken = new List<string>();
        for (var i = 0; i < 4 && tracker.TryDequeue(out var file, out _, out _); i++)
        {
            taken.Add(file.Name);
        }

        Assert.Equal(["100003/n7.img", "100003/n6.img", "100003/n5.img", "100002/b.img"], taken);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void 既定は古いもの順で_明示しても同じ(bool explicitOrder)
    {
        // 既定は「古いものから」(作者の決定、2026-11-26。実験の順に届くように)。公平枠も無い。
        var tracker = explicitOrder ? Create(o => o with { TransferOrder = TransferOrder.OldestFirst }) : Create();
        foreach (var i in new[] { 3, 1, 2 })
        {
            tracker.Observe(File($"f{i}.img", 100, i), ++_scan);
        }

        _time.Advance(TimeSpan.FromSeconds(2));
        foreach (var i in new[] { 3, 1, 2 })
        {
            tracker.Observe(File($"f{i}.img", 100, i), ++_scan);
        }

        var order = new List<string>();
        while (tracker.TryDequeue(out var file, out _, out _))
        {
            order.Add(file.Name);
        }

        Assert.Equal(["f1.img", "f2.img", "f3.img"], order);
    }

    [Fact]
    public void 失敗は間隔を広げて再試行し_上限で要確認になる()
    {
        var tracker = Create(o => o with { MaxAttemptsPerFile = 3 });
        tracker.Observe(File("a.img", 100), ++_scan);
        _time.Advance(TimeSpan.FromSeconds(2));
        tracker.Observe(File("a.img", 100), ++_scan);

        Assert.True(tracker.TryDequeue(out var file, out _, out _));
        Assert.False(tracker.MarkFailed(file, "boom"));
        Assert.Equal(FileState.RetryWait, file.State);

        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.False(tracker.TryDequeue(out _, out _, out _)); // まだ再試行の時刻ではない (2 秒後)
        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.True(tracker.TryDequeue(out file, out _, out _));
        Assert.False(tracker.MarkFailed(file, "boom"));

        _time.Advance(TimeSpan.FromSeconds(4));
        Assert.True(tracker.TryDequeue(out file, out _, out _));
        Assert.True(tracker.MarkFailed(file, "boom"));
        Assert.Equal(FileState.NeedsAttention, file.State);
        Assert.Equal(("a.img", "boom"), Assert.Single(tracker.GetAttentionList()));
    }

    [Fact]
    public void 走査が完走したときだけ_見えなかった未取得ファイルの追跡をやめる()
    {
        var tracker = Create();
        tracker.Observe(File("a.img", 100), scanId: 1);
        tracker.Observe(File("b.img", 100), scanId: 1);
        Assert.Equal(0, tracker.CompleteScan(1));
        Assert.Equal(2, tracker.GetCounts().RemoteCountAtLastScan);

        // 走査 2 は途中で失敗した (CompleteScan を呼ばない) → b.img を「消えた」とはみなさない。
        tracker.Observe(File("a.img", 100), scanId: 2);
        Assert.Equal(2, tracker.GetCounts().Stabilizing);

        // 走査 3 は完走し、b.img は見えなかった。
        tracker.Observe(File("a.img", 100), scanId: 3);
        Assert.Equal(1, tracker.CompleteScan(3));
        Assert.Equal(1, tracker.GetCounts().Stabilizing);
    }

    [Fact]
    public void 取得済みはリモートから消えても取得済みのまま()
    {
        var tracker = Create();
        tracker.Observe(File("a.img", 100), scanId: 1);
        _time.Advance(TimeSpan.FromSeconds(2));
        tracker.Observe(File("a.img", 100), scanId: 2);
        Assert.True(tracker.TryDequeue(out var file, out _, out _));
        tracker.MarkCompleted(file, "x");

        Assert.Equal(0, tracker.CompleteScan(3));
        Assert.Equal(1, tracker.GetCounts().Completed);
    }

    [Fact]
    public void 取得後にリモートが変わったら一度だけ知らせ_再取得はしない()
    {
        var tracker = Create();
        tracker.Observe(File("a.img", 100), ++_scan);
        _time.Advance(TimeSpan.FromSeconds(2));
        tracker.Observe(File("a.img", 100), ++_scan);
        Assert.True(tracker.TryDequeue(out var file, out _, out _));
        tracker.MarkCompleted(file, "x");

        Assert.Equal(ObserveOutcome.ChangedAfterCompletion, tracker.Observe(File("a.img", 120, 9), ++_scan));
        Assert.Equal(ObserveOutcome.None, tracker.Observe(File("a.img", 120, 9), ++_scan));
        Assert.Equal(FileState.Completed, file.State);
        Assert.False(tracker.TryDequeue(out _, out _, out _));
    }

    [Fact]
    public void 先に受けた一覧は_読み始めた後に変わった追跡には当てはめず_見えたことだけを使う()
    {
        // サブフォルダを同時に読むと、一覧を読み始めてから処理するまでに間がある。その間に追跡が変わったら (個別の確かめで新しい大きさを
        // 見た、取得を終えた、など)、一覧の大きさ・日時は古いので当てはめない。名前が見えたことだけを使う (0.3.6)。
        var tracker = Create();
        tracker.Observe(File("a.img", 100), scanId: 1);
        _time.Advance(TimeSpan.FromSeconds(2));
        tracker.Observe(File("a.img", 100), scanId: 2);
        Assert.True(tracker.TryDequeue(out var file, out _, out _));
        tracker.MarkCompleted(file, "x");
        tracker.Observe(File("b.img", 100), scanId: 2);

        // 一覧を読み始めた (a.img・b.img とも 100 バイト)。その後、a.img の書き足しを個別の確かめで見て、b.img も別の確かめで大きくなったと見た。
        var began = TrackedFile.ChangeSeqNow;
        var ticket = Assert.Single(tracker.TakeRecentCompleted(1, TimeSpan.FromMinutes(1), 10));
        Assert.Equal(ObserveOutcome.ChangedAfterCompletion, tracker.ApplyRecentRecheck(ticket, File("a.img", 120, 9)));
        tracker.Observe(File("b.img", 150, 3), scanId: 3);

        // 先に受けた一覧を、後で処理する。大きさは、新しく見た方のまま (100 に戻さない)。
        Assert.Equal(ObserveOutcome.None, tracker.Observe(File("a.img", 100), scanId: 4, seenSeq: began));
        Assert.Equal(ObserveOutcome.None, tracker.Observe(File("b.img", 100), scanId: 4, seenSeq: began));
        Assert.Equal(120, file.RemoteSizeNow);
        Assert.Equal(FileState.Completed, file.State);

        // 名前が見えたことは使う: 走査 4 を最後まで終えても、b.img (取得前) を消えたとはみなさない。
        Assert.Equal(0, tracker.CompleteScan(4));
        Assert.Equal(1, tracker.GetCounts().Stabilizing);

        // 読み始めた後に変わっていなければ、これまでどおり当てはめる。
        _time.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(ObserveOutcome.Queued, tracker.Observe(File("b.img", 150, 3), scanId: 5, seenSeq: TrackedFile.ChangeSeqNow));
    }

    [Fact]
    public void 先に受けた一覧で当てはめなかった名前も_同じ走査の後の観測では属性を当てる()
    {
        // 当てはめなかったときに「属性を当てた」印を付けると、同じ走査の後の観測 (種別の分からない項目の LSTAT など) で、新しい属性を
        // 2 回目の観測として捨てていた (codex2 f3 B)。
        var tracker = Create();
        tracker.Observe(File("b.img", 100), scanId: 1);
        var began = TrackedFile.ChangeSeqNow;
        tracker.Observe(File("b.img", 150, 3), scanId: 2); // 読み始めた後に、新しい大きさを見た
        _time.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(ObserveOutcome.None, tracker.Observe(File("b.img", 100), scanId: 3, seenSeq: began));
        Assert.Equal(ObserveOutcome.Queued, tracker.Observe(File("b.img", 150, 3), scanId: 3));
    }

    [Fact]
    public void 先に受けた一覧に残っていても_読み始めた後に追跡を外した名前は_戻さない()
    {
        // 一覧を読み始めた後で、転送しようとしたら消えていた (追跡を外した)。先に受けた一覧に名前が残っていても、新しく見つけたことにしない
        // (codex2 f3 B)。後の観測 (新しい一覧) では、これまでどおり見つける。
        var tracker = Create();
        tracker.Observe(File("a.img", 100), scanId: 1);
        _time.Advance(TimeSpan.FromSeconds(2));
        tracker.Observe(File("a.img", 100), scanId: 2);
        Assert.True(tracker.TryDequeue(out var file, out _, out _));
        var began = TrackedFile.ChangeSeqNow;
        tracker.MarkGone(file);
        Assert.False(tracker.IsTracked("a.img"));

        Assert.Equal(ObserveOutcome.None, tracker.Observe(File("a.img", 100), scanId: 3, seenSeq: began));
        Assert.False(tracker.IsTracked("a.img"));

        // 外した名前の記録は、次の走査の始めに捨てる (その走査の一覧は、どれも後で読み始める)。その後は、これまでどおり見つける。
        tracker.BeginListing();
        Assert.Equal(ObserveOutcome.Discovered, tracker.Observe(File("a.img", 100), scanId: 4, seenSeq: began));
        Assert.True(tracker.IsTracked("a.img"));
    }

    [Fact]
    public void 先に受けた一覧のリンクの項目も_読み始めた後に変わった追跡には当てはめない()
    {
        var tracker = Create();
        tracker.Observe(File("b.img", 100), scanId: 1);
        var began = TrackedFile.ChangeSeqNow;
        Assert.False(tracker.SeenAfterChange("b.img", 2, began)); // 変わっていない: これまでどおり当てはめる
        Assert.False(tracker.SeenAfterChange("b.img", 2, null)); // 先に受けた一覧ではない
        tracker.Observe(File("b.img", 150, 3), scanId: 2);
        Assert.True(tracker.SeenAfterChange("b.img", 3, began));

        // 名前が見えたことは使う: 走査 3 を最後まで終えても、消えたとはみなさない。
        Assert.Equal(0, tracker.CompleteScan(3));
        Assert.Equal(1, tracker.GetCounts().Stabilizing);
    }

    [Fact]
    public void 先に受けた一覧のリンクの項目は_読み始めた後に変わった追跡を_リンクに置き換えない()
    {
        // 呼び出し側で古さを確かめた後、鍵を放した間に追跡が変わっても (転送を終えた、など)、リンクとして当てはめる所で、同じ鍵の中で
        // 確かめ直す (古い一覧のリンクの項目で、通常のファイルの追跡をリンクに置き換えていた。codex2 f4 B)。
        var tracker = Create();
        tracker.Observe(File("b.img", 100), scanId: 1);
        var began = TrackedFile.ChangeSeqNow;
        tracker.Observe(File("b.img", 150, 3), scanId: 2);
        Assert.False(tracker.NoteLinkSeen("b.img", 3, out _, began));
        Assert.False(tracker.IsLink("b.img"));

        // 名前が見えたことは使う: 走査 3 を最後まで終えても、消えたとはみなさない。
        Assert.Equal(0, tracker.CompleteScan(3));
        Assert.Equal(1, tracker.GetCounts().Stabilizing);

        // 先に受けた一覧でなければ、これまでどおり、リンクに置き換わったとみなす (完成待ちなので、すぐに先を問い合わせる)。
        Assert.True(tracker.NoteLinkSeen("b.img", 4, out _));
        Assert.True(tracker.IsLink("b.img"));
    }

    [Fact]
    public void 危ない名前と保存先の衝突は要確認にして転送しない()
    {
        System.IO.File.WriteAllBytes(_dir.File("exists.img"), new byte[5]);
        var tracker = Create();

        Assert.Equal(ObserveOutcome.NeedsAttention, tracker.Observe(File("../evil.img", 100), ++_scan));
        Assert.Equal(ObserveOutcome.NeedsAttention, tracker.Observe(File("exists.img", 100), ++_scan));
        Assert.Equal(ObserveOutcome.Discovered, tracker.Observe(File("Data.img", 100), ++_scan));
        Assert.Equal(ObserveOutcome.NeedsAttention, tracker.Observe(File("data.IMG", 100), ++_scan));

        _time.Advance(TimeSpan.FromSeconds(5));
        foreach (var name in new[] { "../evil.img", "exists.img", "Data.img", "data.IMG" })
        {
            tracker.Observe(File(name, 100), ++_scan);
        }

        Assert.True(tracker.TryDequeue(out var only, out _, out _));
        Assert.Equal("Data.img", only.Name);
        Assert.False(tracker.TryDequeue(out _, out _, out _));
        Assert.Equal(3, tracker.GetCounts().NeedsAttention);
        Assert.Equal(5, new FileInfo(_dir.File("exists.img")).Length);
    }

    [Fact]
    public void 履歴の無い既存ファイルは_属性が同じでも取得済みにせず_照合のための取得に回す()
    {
        System.IO.File.WriteAllBytes(_dir.File("old.img"), new byte[100]);
        System.IO.File.SetLastWriteTimeUtc(_dir.File("old.img"), T0);
        System.IO.File.WriteAllBytes(_dir.File("otherrun.img"), new byte[100]);
        System.IO.File.SetLastWriteTimeUtc(_dir.File("otherrun.img"), T0.AddDays(-1));
        System.IO.File.WriteAllBytes(_dir.File("resized.img"), new byte[100]);
        var tracker = Create();

        // 大きさも日時もサーバーと同じ既存ファイルでも、それだけでは取得済みにしない。完成判定を通してから、
        // 全量を取得して内容を見比べる (照合待ち)。
        Assert.Equal(ObserveOutcome.Discovered, tracker.Observe(File("old.img", 100), ++_scan));
        Assert.Equal(0, tracker.GetCounts().Completed);
        _time.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(ObserveOutcome.Queued, tracker.Observe(File("old.img", 100), ++_scan));
        Assert.Equal(0, tracker.GetCounts().AdoptedWithoutHistory);
        Assert.Equal(0, tracker.GetCounts().Completed);
        Assert.Equal(1, tracker.GetCounts().VerificationPending);

        // 日時が違うもの (別の Run の同名ファイルかもしれないし、日時を保たない道具で取得したのかもしれない) も、照合の対象。
        tracker.Observe(File("otherrun.img", 100), ++_scan);
        Assert.Equal(2, tracker.GetCounts().VerificationPending);
        Assert.Equal(0, tracker.GetCounts().NeedsAttention);

        // 大きさが違うものは、内容も必ず違う。取得せずに要確認にする (上書きしない)。
        Assert.Equal(ObserveOutcome.NeedsAttention, tracker.Observe(File("resized.img", 150), ++_scan));
    }

    [Fact]
    public void 安定待ちが少なければ個別確認の対象になり_多ければ走査に任せる()
    {
        var tracker = Create(o => o with { IndividualConfirmLimit = 3 });
        tracker.Observe(File("a.img", 100), ++_scan);
        Assert.Empty(tracker.TakeDueConfirmations()); // まだ間隔が経っていない
        _time.Advance(TimeSpan.FromSeconds(2));
        Assert.Single(tracker.TakeDueConfirmations());
        Assert.Empty(tracker.TakeDueConfirmations()); // 問い合わせ中に重ねて取り出さない
        Assert.False(tracker.HasBulkConfirmationsPending());

        for (var i = 0; i < 5; i++)
        {
            tracker.Observe(File($"b{i}.img", 100), ++_scan);
        }

        _time.Advance(TimeSpan.FromSeconds(2));
        Assert.Empty(tracker.TakeDueConfirmations());
        Assert.True(tracker.HasBulkConfirmationsPending());
    }

    [Fact]
    public void 転送の前後で変わっていたら安定待ちからやり直す()
    {
        var tracker = Create();
        tracker.Observe(File("a.img", 100), ++_scan);
        _time.Advance(TimeSpan.FromSeconds(2));
        tracker.Observe(File("a.img", 100), ++_scan);
        Assert.True(tracker.TryDequeue(out var file, out _, out _));

        tracker.MarkChanged(file, File("a.img", 150, 3));
        Assert.Equal(FileState.Stabilizing, file.State);
        Assert.Equal(ObserveOutcome.None, tracker.Observe(File("a.img", 150, 3), ++_scan));
        _time.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(ObserveOutcome.Queued, tracker.Observe(File("a.img", 150, 3), ++_scan));
    }

    [Fact]
    public void 古い順で_先に着いた1件が待ち続けても_到着順の記録が溜まり続けない()
    {
        var tracker = Create(o => o with { TransferOrder = TransferOrder.OldestFirst });

        // 更新日時が最も新しいファイルが、最初に転送待ちに入る。古い順では、最後まで選ばれずに待ち続ける。
        var newest = File("z_newest.img", 100, 1_000_000);
        tracker.Observe(newest, ++_scan);
        _time.Advance(TimeSpan.FromSeconds(3));
        tracker.Observe(newest, ++_scan);

        // その後、それより古い日時のファイルが次々に現れては、転送されていく。
        for (var i = 0; i < 5000; i++)
        {
            var entry = File($"f{i:D5}.img", 100, i);
            tracker.Observe(entry, ++_scan);
            _time.Advance(TimeSpan.FromSeconds(3));
            tracker.Observe(entry, ++_scan);
            Assert.True(tracker.TryDequeue(out var file, out _, out _));
            Assert.Equal(entry.Name, file.Name);
            tracker.MarkCompleted(file, _dir.File(file.Name));
        }

        // 待っているのは 1 件だけ。到着順の記録は、済んだ 5,000 件ぶんを抱え続けない。
        Assert.Equal(1, tracker.GetCounts().Queued);
        var arrival = (System.Collections.ICollection)typeof(FileStateTracker)
            .GetField("_arrival", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .GetValue(tracker)!;
        Assert.InRange(arrival.Count, 1, 1100);

        // 最も長く待っているものは、正しく分かる。
        Assert.True(tracker.LongestQueueWait(liveOnly: false) >= TimeSpan.FromSeconds(15000));
    }

    [Fact]
    public void 再試行待ちは_時刻の来たものだけを_早い順に転送待ちへ戻す()
    {
        var tracker = Create();
        var entries = Enumerable.Range(0, 3).Select(i => File($"r{i}.img", 100, i)).ToArray();
        Array.ForEach(entries, e => tracker.Observe(e, 1));
        _time.Advance(TimeSpan.FromSeconds(3));
        Array.ForEach(entries, e => tracker.Observe(e, 2));
        var files = new List<TrackedFile>();
        while (tracker.TryDequeue(out var file, out _, out _))
        {
            files.Add(file);
        }

        // 失敗の回数が違うので、再試行までの間隔が違う (2 秒・4 秒・8 秒)。
        var slowest = files[0];
        var middle = files[1];
        var fastest = files[2];
        tracker.MarkFailed(slowest, "x");
        tracker.MarkFailed(middle, "x");
        tracker.MarkFailed(fastest, "x");
        Assert.Equal(3, tracker.GetCounts().RetryWait);
        Assert.False(tracker.TryDequeue(out _, out _, out _));

        _time.Advance(TimeSpan.FromSeconds(2));
        var promoted = 0;
        while (tracker.TryDequeue(out var again, out _, out _))
        {
            promoted++;
            tracker.MarkCompleted(again, _dir.File(again.Name));
        }

        Assert.Equal(3, promoted);
        Assert.Equal(0, tracker.GetCounts().RetryWait);
    }
}
