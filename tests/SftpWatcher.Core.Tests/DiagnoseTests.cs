using Microsoft.Extensions.Time.Testing;
using SftpWatcher.Benchmark;
using SftpWatcher.Core.Sftp;

namespace SftpWatcher.Core.Tests;

public sealed class DiagnoseTests
{
    private static readonly ListingNumbers Normal = new(10, 1000, 80, 80, 100);
    private static readonly DiagnosisEvidence Typical = new(Normal, Normal, 1, 100, 0, 5, 5.1, null, false, false)
    {
        RoundTripSamples = 3,
        FileLstatSamples = 32,
        LinkStatSamples = 16,
    };

    [Fact]
    public void LinksWithExpensiveTargetMakeACandidate()
    {
        var result = DiagnoseAnalysis.Evaluate(Typical with { Links = 90, LinkStatMs = 8 });
        Assert.Equal("有力", result.Findings[0].Status);
        Assert.Equal("判定保留", result.Findings[1].Status);
    }

    [Fact]
    public void PerEntryTimeAndSeparateLstatAgree()
    {
        var slow = new ListingNumbers(10, 1000, 3050, 3050, 100);
        var result = DiagnoseAnalysis.Evaluate(Typical with { Warm = slow, Pipeline = slow, FileLstatMs = 8 });
        Assert.Equal(3, result.ResidualMs);
        Assert.Equal(30.5, result.SecondsForTenThousand);
        Assert.Equal("有力", result.Findings[1].Status);
    }

    [Fact]
    public void ManySmallResponsesAndFasterPipelineMakeCCandidate()
    {
        var small = new ListingNumbers(10, 20, 60, 60, 2);
        var result = DiagnoseAnalysis.Evaluate(Typical with { Warm = small, Pipeline = small with { WallMs = 22 } });
        Assert.Equal("有力", result.Findings[2].Status);
    }

    [Fact]
    public void DifferentPrefixesDoNotProveServerCost()
    {
        var slow = new ListingNumbers(10, 1000, 3050, 3050, 100);
        var result = DiagnoseAnalysis.Evaluate(Typical with { Warm = slow, Pipeline = slow, FileLstatMs = 8, Overlap = .3 });
        Assert.Null(result.Speedup);
        Assert.All(result.Findings.Take(3), f => Assert.Equal("判定保留", f.Status));
        Assert.Equal("未測定", result.Findings[4].Status);
    }

    [Theory]
    [InlineData(5, "判定保留")]
    [InlineData(6, "有力")]
    public void PerEntryCandidateNeedsEnoughFileLstatSamples(int samples, string expected)
    {
        var slow = new ListingNumbers(10, 1000, 3050, 3050, 100);
        var result = DiagnoseAnalysis.Evaluate(Typical with { Warm = slow, Pipeline = slow, FileLstatMs = 8, FileLstatSamples = samples });
        Assert.Equal(expected, result.Findings[1].Status);

        // 一覧が遅いこと自体は、LSTAT の標本が無くても言える。内訳だけが決まらない。
        Assert.Contains("サーバー側の一覧生成が遅い (", result.Summary);
        Assert.Equal(samples < 6, result.Summary.Contains("内訳の B・F は分けられていない"));
        Assert.Equal(samples < 6, result.Findings[1].Reason.Contains("標本が 5 回 (6 回以上が必要)"));
        Assert.Equal("判定保留", result.Findings[5].Status);
    }

    [Theory]
    [InlineData(5, "観測された")]
    [InlineData(6, "有力")]
    public void LinkCandidateNeedsEnoughStatSamples(int samples, string expected)
    {
        var result = DiagnoseAnalysis.Evaluate(Typical with { Links = 90, LinkStatMs = 8, LinkStatSamples = samples });
        Assert.Equal(expected, result.Findings[0].Status);
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, true)]
    public void RoundTripBaselineNeedsTwoSamples(int samples, bool usable)
    {
        var slow = new ListingNumbers(10, 1000, 3050, 3050, 100);
        var result = DiagnoseAnalysis.Evaluate(Typical with { Warm = slow, Pipeline = slow, FileLstatMs = 8, RoundTripSamples = samples });
        Assert.Equal(usable, result.ResidualMs.HasValue);
        Assert.Equal(usable ? "有力" : "未測定", result.Findings[1].Status);
        Assert.Equal(!usable, result.Summary.StartsWith("判定できない (往復の基準の標本が 1 回", StringComparison.Ordinal));
    }

    [Fact]
    public void BaselineThatIncludesStatNeverAssertsServerOrLine()
    {
        // 往復の基準を属性取得つきの要求でしか測れなかったときは、当てはまっても「観測された」まで。
        var slow = new ListingNumbers(10, 1000, 3050, 3050, 100);
        var perEntry = DiagnoseAnalysis.Evaluate(Typical with { Warm = slow, Pipeline = slow, FileLstatMs = 8, BaselineIncludesStat = true });
        Assert.Equal("観測された", perEntry.Findings[1].Status);
        Assert.Contains("断定しない", perEntry.Findings[1].Reason);
        Assert.Contains("サーバー側が遅いのか回線が遅いのかは断定しない", perEntry.Summary);
        Assert.DoesNotContain("サーバー側の一覧生成が遅い", perEntry.Summary);

        var listOnly = DiagnoseAnalysis.Evaluate(Typical with { Warm = slow, Pipeline = slow, FileLstatMs = 5.1, BaselineIncludesStat = true });
        Assert.Equal("観測された", listOnly.Findings[5].Status);

        var small = new ListingNumbers(10, 20, 60, 60, 2);
        var roundTrips = DiagnoseAnalysis.Evaluate(Typical with { Warm = small, Pipeline = small with { WallMs = 22 }, BaselineIncludesStat = true });
        Assert.Equal("観測された", roundTrips.Findings[2].Status);
        Assert.Contains("往復が支配的とは断定しない", roundTrips.Summary);
        Assert.All(new[] { perEntry, listOnly, roundTrips }, d => Assert.DoesNotContain(d.Findings, f => f.Status == "有力"));
    }

    private static RemoteEntry[] One(string name = "one.img") =>
        [new(name, 10, DateTime.UnixEpoch, RemoteEntryKind.File)];

    [Fact]
    public void AttributeCeilingIsSharedAcrossLanes()
    {
        var budget = new Diagnose.AttributeBudget();
        Parallel.For(0, 128, _ => budget.Claim(CancellationToken.None));
        Assert.Throws<InvalidOperationException>(() => budget.Claim(CancellationToken.None));
        Assert.Equal(128, budget.Count);
    }

    [Fact]
    public async Task ShortReadDoesNotSkipBytesOrRequestPastFourMiB()
    {
        const int limit = 4 * 1024 * 1024;
        var sample = new PrefixSample();
        ulong next = 0;
        await sample.ReadAsync((offset, count) =>
        {
            Assert.Equal(next, offset);
            Assert.True(offset + count <= limit);
            var bytes = offset == 0 ? 13 : (int)count;
            next += (uint)bytes;
            return new byte[bytes];
        }, CancellationToken.None);
        Assert.Equal(limit, sample.Bytes);
    }

    // ハンドル 1 本の偽セッション。応答する順番と時刻をテスト側で決める。
    private sealed class FakeDirectory
    {
        public FakeTimeProvider Time { get; } = new();
        public List<TaskCompletionSource<RemoteEntry[]?>> Reads { get; } = [];
        public int Opens { get; private set; }
        public int Closes { get; private set; }

        public Task<DirectorySample> Start(int depth, int count)
        {
            var finish = ProbeDeadline.Start(TimeSpan.FromSeconds(8), Time);
            return DirectoryProbe.RunAsync(depth, count, finish.Limit(TimeSpan.FromSeconds(6)), finish,
                token =>
                {
                    token.ThrowIfCancellationRequested();
                    Opens++;
                    return Task.FromResult<byte[]>([1]);
                }, (_, _) =>
                {
                    var reply = new TaskCompletionSource<RemoteEntry[]?>(TaskCreationOptions.RunContinuationsAsynchronously);
                    Reads.Add(reply);
                    return reply.Task;
                }, (_, token) =>
                {
                    token.ThrowIfCancellationRequested();
                    Closes++;
                    return Task.CompletedTask;
                });
        }
    }

    [Fact]
    public async Task IssueCeilingCountsOutstandingAndClosesAfterDrain()
    {
        var fake = new FakeDirectory();
        var running = fake.Start(4, 3);
        Assert.Equal(3, fake.Reads.Count);
        fake.Reads[1].SetResult(One("b"));
        fake.Reads[2].SetResult(One("c"));
        Assert.Equal(0, fake.Closes);
        fake.Reads[0].SetResult(One("a"));
        var result = await running.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal([1, 2, 3], result.Requests.Select(r => r.Outstanding));
        Assert.All(result.Requests, r => Assert.True(r.Completed >= r.Issued));
        Assert.Equal(3, fake.Reads.Count);
        Assert.False(result.Partial);
        Assert.Equal(1, fake.Closes);
    }

    [Fact]
    public async Task EofDoesNotDropEarlierOutstandingNames()
    {
        var fake = new FakeDirectory();
        var running = fake.Start(2, 2);
        fake.Reads[0].SetResult(null);
        fake.Reads[1].SetResult(One());
        var result = await running.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(result.Eof);
        Assert.Contains(result.Requests, r => r.Entries?.Length == 1);
        Assert.Equal(1, fake.Closes);
    }

    [Fact]
    public async Task SoftDeadlineStopsIssuingButDrainsAndCloses()
    {
        var fake = new FakeDirectory();
        var running = fake.Start(1, 12);
        fake.Time.Advance(TimeSpan.FromSeconds(6));
        fake.Reads[0].SetResult(One());
        var result = await running.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(result.TimedOut);
        Assert.False(result.DiscardSession);
        Assert.Single(result.Requests);
        Assert.Single(result.Requests[0].Entries!);
        Assert.Equal(1, fake.Closes);

        // 発行の期限は、遅いサーバーでは普通の終わり方。失敗にすると、診断全体がそこで打ち切られてしまう。
        Assert.Null(result.Error);
        Assert.False(result.Partial);
        Assert.Equal(1, result.Answered);
    }

    [Fact]
    public async Task SlowReplyStopsIssuingWhenAnotherCouldNotFinishInTime()
    {
        // 1 回の応答に 5 秒かかった。回収の期限 (7.7 秒) までに次の応答は返らないので、次は出さない。
        var fake = new FakeDirectory();
        var running = fake.Start(1, 12);
        fake.Time.Advance(TimeSpan.FromSeconds(5));
        fake.Reads[0].SetResult(One());
        var result = await running.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Single(fake.Reads);
        Assert.True(result.TimedOut);
        Assert.False(result.Partial);
        Assert.Equal(1, fake.Closes);
    }

    [Fact]
    public async Task SlowReplyStillAllowsAnotherThatFitsBeforeTheDeadline()
    {
        // 1 回の応答に 3 秒。もう 1 回は回収の期限までに返る見込みなので出す。その次は出さない。
        var fake = new FakeDirectory();
        var running = fake.Start(1, 12);
        fake.Time.Advance(TimeSpan.FromSeconds(3));
        fake.Reads[0].SetResult(One("a"));
        await Until(() => fake.Reads.Count == 2);
        fake.Time.Advance(TimeSpan.FromSeconds(3));
        fake.Reads[1].SetResult(One("b"));
        var result = await running.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(2, fake.Reads.Count);
        Assert.Equal(2, result.Answered);
        Assert.True(result.TimedOut);
        Assert.False(result.Partial);
        Assert.Equal(1, fake.Closes);
    }

    private static async Task Until(Func<bool> condition)
    {
        for (var i = 0; i < 2000 && !condition(); i++)
        {
            await Task.Delay(1);
        }

        Assert.True(condition());
    }

    [Fact]
    public async Task UnresponsiveServerCannotHoldTheHandlePastDeadline()
    {
        var fake = new FakeDirectory();
        var running = fake.Start(1, 12);
        fake.Time.Advance(TimeSpan.FromSeconds(7.8));
        var result = await running.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(result.DiscardSession);
        Assert.Single(result.Requests);
        Assert.Equal(1, fake.Closes);
        fake.Reads[0].SetResult(One());
    }

    [Fact]
    public async Task ElapsedAbsoluteDeadlineDoesNotOpenDirectory()
    {
        var calls = 0;
        var deadline = ProbeDeadline.Start(TimeSpan.Zero);
        var result = await DirectoryProbe.RunAsync(1, 1, deadline, deadline, _ =>
        {
            calls++;
            return Task.FromResult<byte[]>([1]);
        }, (_, _) => Task.FromResult<RemoteEntry[]?>(One()), (_, _) => Task.CompletedTask);
        Assert.Equal(0, calls);
        Assert.True(result.Partial);
        Assert.Empty(result.Requests);
    }
}
