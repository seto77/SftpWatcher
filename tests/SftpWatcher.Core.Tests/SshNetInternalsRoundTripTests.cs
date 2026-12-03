using Renci.SshNet.Sftp;
using SftpWatcher.Core.Sftp;

namespace SftpWatcher.Core.Tests;

/// <summary>
/// 一覧 1 回にかかる往復の数 (2026-12-03)。Run のフォルダが何千個も並ぶ形では、走査の時間は「フォルダの数 × フォルダ 1 個の往復の数」で決まる。
/// 小さいフォルダ (応答 1 回で全部が返る) は、READDIR の往復 1 回で読み終える — 最初に 2 件をまとめて出し、1 件目がデータ、2 件目が終端。
/// </summary>
public sealed class SshNetInternalsRoundTripTests
{
    /// <summary>出された READDIR を溜めておき、試験の側から「往復 1 回ぶん」ずつ応答を返すサーバー。</summary>
    private sealed class RoundTripServer(int batches)
    {
        private readonly object _gate = new();
        private readonly List<TaskCompletionSource<KeyValuePair<string, SftpFileAttributes>[]?>> _outstanding = [];
        private int _answered;

        public int Issued { get; private set; }

        public SshNetInternals.ReadDirDelegate ReadDir => (_, _) =>
        {
            var source = new TaskCompletionSource<KeyValuePair<string, SftpFileAttributes>[]?>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_gate)
            {
                Issued++;
                _outstanding.Add(source);
            }

            return source.Task;
        };

        /// <summary>いま届いている要求に、出された順に応答する (データを batches 回、その後は終端)。応答した数を返す。</summary>
        public int Answer()
        {
            List<TaskCompletionSource<KeyValuePair<string, SftpFileAttributes>[]?>> taken;
            lock (_gate)
            {
                taken = [.. _outstanding];
                _outstanding.Clear();
            }

            foreach (var source in taken)
            {
                source.SetResult(_answered++ < batches ? [new("f" + _answered, null!)] : null);
            }

            return taken.Count;
        }

    }

    private static readonly TimeSpan StepTimeout = TimeSpan.FromSeconds(20);

    /// <summary>一覧を最後まで読み、READDIR の往復の数と、出した要求の数、受け取った応答 (データ) の数を返す。</summary>
    /// <remarks>
    /// 時間には頼らない。一覧を 1 歩ずつ進め、「応答を待って止まった」ときだけ、届いている要求の全部に応答して、往復 1 回と数える
    /// (一覧は、応答を待つ前に、出せる要求を出し終えている。次の 1 歩を進めるのは、応答を返し終えた後)。
    /// </remarks>
    private static async Task<(int RoundTrips, int Issued, int Batches)> ListAsync(int batches, int maxDepth)
    {
        var server = new RoundTripServer(batches);
        var internals = SshNetInternals.ForTests((_, _) => Task.FromResult(new byte[] { 1 }), server.ReadDir, (_, _) => Task.CompletedTask);
        var received = 0;
        var roundTrips = 0;
        await using (var listing = internals.ReadDirectoryAsync("/data", maxDepth, CancellationToken.None).GetAsyncEnumerator())
        {
            while (true)
            {
                var step = listing.MoveNextAsync();
                if (!step.IsCompleted)
                {
                    Assert.True(server.Answer() > 0, "一覧が応答を待っているのに、出した要求がありません");
                    roundTrips++;
                }

                if (!await step.AsTask().WaitAsync(StepTimeout))
                {
                    break;
                }

                received++;
            }
        }

        Assert.False(internals.Tainted);
        return (roundTrips, server.Issued, received);
    }

    private static KeyValuePair<string, SftpFileAttributes>[] Entries(string name) => [new(name, null!)];

    private static TaskCompletionSource<KeyValuePair<string, SftpFileAttributes>[]?> Pending() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    [Fact]
    public async Task 小さいフォルダは_READDIRの往復1回で読み終える()
    {
        var (roundTrips, issued, batches) = await ListAsync(batches: 1, maxDepth: 16);
        Assert.Equal(1, batches);
        Assert.Equal(1, roundTrips); // これまでは 2 回 (データ、その後で終端を確かめる)
        Assert.Equal(2, issued);     // データと終端。余分な要求を出さない
    }

    [Fact]
    public async Task 空のフォルダも_READDIRの往復1回で読み終える()
    {
        var (roundTrips, issued, batches) = await ListAsync(batches: 0, maxDepth: 16);
        Assert.Equal(0, batches);
        Assert.Equal(1, roundTrips);
        Assert.Equal(2, issued);
    }

    [Fact]
    public async Task 大きいフォルダは_これまでどおり_応答が来るたびに先に出す数を増やす()
    {
        // 応答 30 回ぶんのフォルダ。往復ごとに 2・4・16・16 件の応答を受け取り、最後に、終端の手前で出していた要求の応答を受け取る。
        // これまでは 1・2・8・16・16 件と最後の 1 回で、往復が 1 回多かった。
        var (roundTrips, _, batches) = await ListAsync(batches: 30, maxDepth: 16);
        Assert.Equal(30, batches);
        Assert.Equal(5, roundTrips);
    }

    [Fact]
    public async Task 先に出す数の上限が1なら_1件ずつ出す()
    {
        var (roundTrips, issued, batches) = await ListAsync(batches: 3, maxDepth: 1);
        Assert.Equal(3, batches);
        Assert.Equal(4, roundTrips);
        Assert.Equal(4, issued);
    }

    [Fact]
    public async Task 最初の2件の応答が_終端の後にデータの順でも_データを取りこぼさない()
    {
        // 要求を順不同に処理するサーバー: 1 件目の応答が終端、2 件目の応答がデータ。小さいフォルダを、空と読まない。
        var issued = 0;
        var closes = 0;
        var internals = SshNetInternals.ForTests(
            (_, _) => Task.FromResult(new byte[] { 1 }),
            (_, _) => Task.FromResult(Interlocked.Increment(ref issued) == 2 ? Entries("only.img") : null),
            (_, _) =>
            {
                closes++;
                return Task.CompletedTask;
            });

        var names = new List<string>();
        await foreach (var batch in internals.ReadDirectoryAsync("/data", maxDepth: 16, CancellationToken.None))
        {
            names.AddRange(batch.Select(e => e.Key));
        }

        Assert.Equal(["only.img"], names);
        Assert.Equal(2, issued);
        Assert.Equal(1, closes);
        Assert.False(internals.Tainted);
    }

    [Fact]
    public async Task 最初の2件のうち1件目が失敗したら_2件目の応答を受け取ってから_閉じる()
    {
        var second = Pending();
        var issued = 0;
        var closes = 0;
        bool? secondAnsweredAtClose = null;
        var internals = SshNetInternals.ForTests(
            (_, _) => Task.FromResult(new byte[] { 1 }),
            (_, _) => Interlocked.Increment(ref issued) == 1
                ? Task.FromException<KeyValuePair<string, SftpFileAttributes>[]?>(new InvalidOperationException("1 件目の失敗"))
                : second.Task,
            (_, _) =>
            {
                closes++;
                secondAnsweredAtClose = second.Task.IsCompleted;
                return Task.CompletedTask;
            });

        await using var listing = internals.ReadDirectoryAsync("/data", maxDepth: 16, CancellationToken.None).GetAsyncEnumerator();
        var step = listing.MoveNextAsync();

        // 1 件目の失敗を受け取った。後始末は、出してある 2 件目の応答を待っている (まだ閉じない)。
        Assert.False(step.IsCompleted);
        Assert.Equal(2, issued);
        Assert.Equal(0, closes);

        second.SetResult(null);
        await Assert.ThrowsAsync<InvalidOperationException>(() => step.AsTask().WaitAsync(StepTimeout));
        Assert.Equal(1, closes);
        Assert.True(secondAnsweredAtClose);
        Assert.False(internals.Tainted);
    }

    [Fact]
    public async Task 最初の2件のうち2件目が失敗しても_1件目のデータは渡し_1回だけ閉じる()
    {
        var issued = 0;
        var closes = 0;
        var internals = SshNetInternals.ForTests(
            (_, _) => Task.FromResult(new byte[] { 1 }),
            (_, _) => Interlocked.Increment(ref issued) == 1
                ? Task.FromResult<KeyValuePair<string, SftpFileAttributes>[]?>(Entries("a.img"))
                : Task.FromException<KeyValuePair<string, SftpFileAttributes>[]?>(new InvalidOperationException("2 件目の失敗")),
            (_, _) =>
            {
                closes++;
                return Task.CompletedTask;
            });

        await using var listing = internals.ReadDirectoryAsync("/data", maxDepth: 16, CancellationToken.None).GetAsyncEnumerator();
        Assert.True(await listing.MoveNextAsync());
        Assert.Equal("a.img", listing.Current[0].Key);

        // 終端を確かめられなかったので、「最後まで読めた」にはしない (呼び出し側へ失敗を伝える)。
        await Assert.ThrowsAsync<InvalidOperationException>(() => listing.MoveNextAsync().AsTask().WaitAsync(StepTimeout));
        Assert.Equal(2, issued);
        Assert.Equal(1, closes);
        Assert.False(internals.Tainted);
    }

    [Fact]
    public async Task 最初の2件の応答を待っている間に取り消されたら_2件とも回収してから_閉じる()
    {
        using var cancel = new CancellationTokenSource();
        var sources = new List<TaskCompletionSource<KeyValuePair<string, SftpFileAttributes>[]?>>();
        var closes = 0;
        var answeredAtClose = false;
        var internals = SshNetInternals.ForTests(
            (_, _) => Task.FromResult(new byte[] { 1 }),
            (_, token) =>
            {
                // 本物と同じく、取り消されたら、その要求の待ちを解く。
                var source = Pending();
                token.Register(() => source.TrySetCanceled(token));
                sources.Add(source);
                return source.Task;
            },
            (_, _) =>
            {
                closes++;
                answeredAtClose = sources.All(s => s.Task.IsCompleted);
                return Task.CompletedTask;
            });

        await using var listing = internals.ReadDirectoryAsync("/data", maxDepth: 16, cancel.Token).GetAsyncEnumerator();
        var step = listing.MoveNextAsync();
        Assert.False(step.IsCompleted);
        Assert.Equal(2, sources.Count);

        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => step.AsTask().WaitAsync(StepTimeout));
        Assert.Equal(1, closes);
        Assert.True(answeredAtClose);
        Assert.False(internals.Tainted);
    }

    [Fact]
    public async Task 呼び出し側が1件目の後で打ち切っても_出してある2件目を回収してから_閉じる()
    {
        var second = Pending();
        var issued = 0;
        var closes = 0;
        bool? secondAnsweredAtClose = null;
        var internals = SshNetInternals.ForTests(
            (_, _) => Task.FromResult(new byte[] { 1 }),
            (_, _) => Interlocked.Increment(ref issued) == 1
                ? Task.FromResult<KeyValuePair<string, SftpFileAttributes>[]?>(Entries("a.img"))
                : second.Task,
            (_, _) =>
            {
                closes++;
                secondAnsweredAtClose = second.Task.IsCompleted;
                return Task.CompletedTask;
            });

        var listing = internals.ReadDirectoryAsync("/data", maxDepth: 16, CancellationToken.None).GetAsyncEnumerator();
        Assert.True(await listing.MoveNextAsync());

        // 打ち切り。後始末は、出してある 2 件目の応答を待つ。
        var dispose = listing.DisposeAsync();
        Assert.False(dispose.IsCompleted);
        Assert.Equal(0, closes);

        second.SetResult(null);
        await dispose.AsTask().WaitAsync(StepTimeout);
        Assert.Equal(2, issued);
        Assert.Equal(1, closes);
        Assert.True(secondAnsweredAtClose);
        Assert.False(internals.Tainted);
    }
}
