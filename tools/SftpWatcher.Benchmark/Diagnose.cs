using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using SftpWatcher.Core;
using SftpWatcher.Core.Sftp;

namespace SftpWatcher.Benchmark;

/// <summary>現地で 1 回だけ行う読み取り専用診断。保存先の初期化や完全な同期は行わない。</summary>
/// <remarks>
/// 接続・時計・出力先は差し替えられる。応答を遅らせた偽の接続と偽の時計で、期限の配分と判定を試験するため。
/// </remarks>
internal sealed class Diagnose(Args args, Func<ConnectionSettings, IDiagnoseSession>? open = null,
    TimeProvider? time = null, TextWriter? output = null)
{
    // 一覧の標本 3 回 (初回・再読・深さ 4) の深さ。発行数は 1 回あたり最大 12。
    private static readonly int[] ListDepths = [1, 1, 4];

    private readonly ProbeDeadline _hard = ProbeDeadline.Start(TimeSpan.FromSeconds(35), time);
    private readonly Func<ConnectionSettings, IDiagnoseSession> _open = open ?? (s => new SshNetDiagnoseSession(s));
    private readonly TextWriter _out = output ?? Console.Out;
    private readonly List<DirectorySample> _lists = [];
    private readonly List<AttributeProbe> _attributes = [];
    private readonly List<string> _problems = [];
    private readonly string _dir = args.Require("dir");
    private readonly FileNameFilter _filter = new(args.Get("pattern") ?? "*.img");
    private readonly bool _show = args.Has("show-names");
    private readonly AttributeBudget _requests = new();
    private int? _version;
    private string[]? _extensions;
    private string? _negotiated;
    private TimeSpan? _connect;
    private PrefixSample? _prefix;
    private (int Count, TimeSpan Duration, bool Eof)? _local;
    private (int Count, double One, double Two)? _pair;
    private bool _partial;
    private bool _stalled;
    private string _phase = "接続";

    /// <summary>判定の結果 (報告を書いた後に入る)。</summary>
    internal Diagnosis? Result { get; private set; }

    /// <param name="Missing">応答はあったが、対象が無かった (リンク切れ、一覧の後で消えた名前)。失敗ではなく、その名前の事情。</param>
    private sealed record AttributeProbe(string Operation, RemoteEntryKind Kind, int Round, double? Ms, bool Missing = false);

    public static Task<int> RunAsync(Args args)
    {
        if (args.Has("password"))
        {
            throw new ArgumentException("診断のパスワードは環境変数 SFTPW_PASSWORD に指定してください。");
        }

        return new Diagnose(args).MeasureAsync();
    }

    internal async Task<int> MeasureAsync()
    {
        var work = _hard.Reserve(TimeSpan.FromSeconds(3));
        using var timer = work.Timer();

        // 個々の要求は、下で渡す期限 (トークン) で打ち切る。SSH.NET 側の応答の期限を短くすると、
        // 1 回の READDIR に数秒かかるサーバー (この診断の本来の対象) を「接続断」と取り違えて何も測れなくなる。
        var settings = args.Connection() with { OperationTimeout = TimeSpan.FromSeconds(30) };
        var session = _open(settings);
        try
        {
            var started = _hard.Elapsed;
            await session.ConnectAsync(timer.Token).WaitAsync(timer.Token).ConfigureAwait(false);
            _connect = _hard.Elapsed - started;
            _version = session.Version;
            _extensions = session.Extensions;
            _negotiated = session.Negotiated;
            _phase = "一覧の準備";
            if (!session.CanProbeDirectory)
            {
                throw new NotSupportedException("直接の要求を使えません。");
            }

            _phase = "基準往復";
            await BaselineAsync(session, 6, 1, timer.Token).ConfigureAwait(false);
            var count = 12;
            for (var i = 0; i < ListDepths.Length; i++)
            {
                _phase = $"一覧 {i + 1}";
                timer.Token.ThrowIfCancellationRequested();

                // 残り時間を残りの標本で等分する (1 回あたり最大 8 秒)。後ろの個別属性と READ のために 4 秒を残す。
                // 発行はその 3/4 まで。残りは、出してある要求の回収とハンドルのクローズに使う。
                var share = (work.Remaining - TimeSpan.FromSeconds(4)).Ticks / (ListDepths.Length - i);
                var slice = TimeSpan.FromTicks(Math.Min(TimeSpan.FromSeconds(8).Ticks, share));
                if (slice < TimeSpan.FromSeconds(1.5))
                {
                    _partial = true;
                    _problems.Add($"{_phase}　残り時間が足りないため省略");
                    break;
                }

                var sample = await session.ProbeDirectoryAsync(_dir, ListDepths[i], count, work.Limit(slice * 0.75),
                    _hard.Limit(slice)).ConfigureAwait(false);
                _lists.Add(sample);
                _partial |= sample.Partial;
                if (sample.DiscardSession && sample.Answered == 0 && sample.Requests.Count > 0)
                {
                    // 最初の READDIR が回収の期限までに返らなかった。これ自体が「一覧の応答が極端に遅い」という所見。
                    _stalled = true;
                    _problems.Add($"{_phase}　READDIR の最初の応答が {Num(slice.TotalSeconds)} 秒以内に返らず、接続を捨てた");
                    break;
                }

                if (sample.Error is not null || sample.DiscardSession)
                {
                    throw sample.Error ?? new SftpConnectionLostException("一覧の後始末を確認できません。");
                }

                if (sample.Answered == 0)
                {
                    throw new TimeoutException();
                }

                // 期限で発行を打ち切った標本も有効。次の標本は、応答を受け取れた回数までにそろえる (同じ範囲を読み比べるため)。
                count = Math.Min(count, sample.Answered);
            }

            // 接続を捨てたときは、個別の属性は調べられない。分かったところまでを報告する。
            if (!_stalled && _lists.Count > 0)
            {
                await ProbeItemsAsync(session, settings, work, timer.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Problem(ex);
        }
        finally
        {
            await CloseAsync(session).ConfigureAwait(false);
        }

        if (args.Get("local") is { } local)
        {
            _phase = "保存先の列挙";
            try
            {
                await InspectLocalAsync(local, work).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Problem(ex);
            }
        }

        WriteReport(settings);
        return !_connect.HasValue ? 1 : _partial ? 3 : 0;
    }

    /// <summary>一覧の後に行う、名前ごとの属性取得・接続の比較・ファイル先頭の読み出し。</summary>
    private async Task ProbeItemsAsync(IDiagnoseSession session, ConnectionSettings settings, ProbeDeadline work, CancellationToken token)
    {
        var names = SelectNames(_lists[0], _filter);
        string? readName = null;
        _phase = "個別属性";
        if (names.Length == 0)
        {
            // 黙って省くと、属性取得も READ も「測って問題が無かった」ように見えてしまう。
            var seen = Entries(_lists[0]).Count(e => SafeName(e.Name));
            _partial = true;
            _problems.Add($"個別属性　初回の標本 {seen} 件の中に、--pattern{(_show ? $" ({_filter.Pattern})" : string.Empty)} に合う通常ファイルもリンクも無い。" +
                "個別の属性取得と逐次 READ を省いた。--pattern (既定 *.img) を対象のファイル名に合わせて実行し直す");
        }

        var cut = false;
        for (var round = 1; round <= 2 && !cut; round++)
        {
            foreach (var entry in names)
            {
                // 属性取得そのものが遅いサーバーでは、全部を待つと末尾の基準往復と READ の時間が無くなる。測れた分で止める。
                if (work.Remaining < TimeSpan.FromSeconds(3))
                {
                    cut = true;
                    _problems.Add($"個別属性　残り時間が少ないため {_requests.Count} 件で打ち切り (測れた分は有効)");
                    break;
                }

                var current = await AttributeAsync(session, PathOf(entry.Name), "LSTAT", entry.Kind, round, token).ConfigureAwait(false);
                if (entry.Kind == RemoteEntryKind.File && current is { Kind: RemoteEntryKind.File, Size: > 0 })
                {
                    readName ??= entry.Name;
                }

                if (session.CanProbeTarget)
                {
                    await AttributeAsync(session, PathOf(entry.Name), "STAT", entry.Kind, round, token).ConfigureAwait(false);
                }
            }
        }

        if (!session.CanProbeTarget && names.Length > 0)
        {
            _partial = true;
            _problems.Add("直接 STAT を利用できません。");
        }

        // リンク切れや、一覧の後で消えた名前は、動いているディレクトリでは普通にある。1 件あるだけで全体を部分結果にしない。
        // 同じ種類の要求の半数を超えて測れなかったときだけ、標本として信用できないので部分結果にする。
        foreach (var probes in _attributes.Where(a => a.Operation is "LSTAT" or "STAT").GroupBy(a => a.Operation))
        {
            var missing = probes.Count(a => a.Missing);
            var refused = probes.Count(a => !a.Ms.HasValue && !a.Missing);
            if (missing + refused == 0)
            {
                continue;
            }

            _problems.Add($"個別属性　{probes.Key} {probes.Count()} 件のうち、対象が無い (リンク切れ・一覧の後で消えた) {missing} 件、読めない {refused} 件を中央値から除いた");
            if ((missing + refused) * 2 > probes.Count())
            {
                _partial = true;
                _problems.Add($"個別属性　{probes.Key} は半数を超えて測れなかったため、数字は参考にとどめる");
            }
        }

        if (args.Has("two-connections") && names.Length >= 2)
        {
            _phase = "2 接続比較";
            await CompareConnectionsAsync(session, settings, names, token).ConfigureAwait(false);
        }

        _phase = "末尾の基準往復";
        await BaselineAsync(session, 2, 2, token).ConfigureAwait(false);
        if (readName is not null)
        {
            _phase = "範囲 READ";
            token.ThrowIfCancellationRequested();
            _prefix = await session.ProbePrefixAsync(PathOf(readName), work).ConfigureAwait(false);
            if (_prefix.Error is { } error)
            {
                Problem(error);
            }
        }
    }

    private string PathOf(string name) => _dir.TrimEnd('/') + "/" + name;

    private static IEnumerable<RemoteEntry> Entries(DirectorySample? sample) =>
        sample?.Requests.SelectMany(r => r.Entries ?? []) ?? [];

    /// <summary>
    /// 個別に属性を調べる名前を、初回の標本から最大 16 件選ぶ。通常ファイルを 8 件以上 (あるだけ)、残りをリンクに充てる。
    /// </summary>
    internal static RemoteEntry[] SelectNames(DirectorySample sample, FileNameFilter filter)
    {
        // バッチごとに 1 件ずつ巡回し、先頭バッチだけに偏らないようにする。
        var candidates = sample.Requests.Where(r => r.Entries is not null)
            .SelectMany(r => r.Entries!.Where(e => SafeName(e.Name) && filter.IsMatch(e.Name))
                .Select((e, index) => (e, index)))
            .OrderBy(p => p.index).Select(p => p.e).DistinctBy(e => e.Name, StringComparer.Ordinal).ToArray();
        var regular = candidates.Where(e => e.Kind == RemoteEntryKind.File).Take(16).ToArray();
        var links = candidates.Where(e => e.Kind == RemoteEntryKind.Symlink).Take(16).ToArray();
        var files = Math.Min(regular.Length, Math.Max(8, 16 - links.Length));
        return [.. regular.Take(files), .. links.Take(16 - files)];
    }

    private static bool SafeName(string name) => name.Length > 0 && name is not ("." or "..") && name.IndexOfAny(['/', '\0']) < 0;

    internal sealed class AttributeBudget
    {
        private int _count;
        public int Count => Volatile.Read(ref _count);

        public void Claim(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (Interlocked.Increment(ref _count) > 128)
            {
                Interlocked.Decrement(ref _count);
                throw new InvalidOperationException("個別要求の上限です。");
            }
        }
    }

    private async Task<RemoteEntry?> AttributeAsync(IDiagnoseSession session, string path, string op, RemoteEntryKind kind, int round, CancellationToken token)
    {
        _requests.Claim(token);
        var started = _hard.Elapsed;
        double? elapsed = null;
        var missing = false;
        try
        {
            var entry = op == "STAT"
                ? await session.GetTargetAttributesAsync(path, token).WaitAsync(token).ConfigureAwait(false)
                : await session.GetAttributesAsync(path, token).WaitAsync(token).ConfigureAwait(false);
            if (entry.HasValue)
            {
                elapsed = (_hard.Elapsed - started).TotalMilliseconds;
            }

            missing = !entry.HasValue;
            return entry;
        }
        catch (Exception ex) when (ex is RemoteOperationException or RemoteAccessDeniedException)
        {
            // ほかの名前は引き続き測れる。失敗件数に含め、中央値からは除く。
            return null;
        }
        finally
        {
            _attributes.Add(new(op, kind, round, elapsed, missing));

            // 基準の往復 (監視するディレクトリそのもの) が測れないのは、診断の前提が崩れている。名前ごとの分は後でまとめて見る。
            _partial |= !elapsed.HasValue && op == "基準LSTAT";
        }
    }

    private async Task BaselineAsync(IDiagnoseSession session, int count, int round, CancellationToken token)
    {
        for (var i = 0; i < count; i++)
        {
            await AttributeAsync(session, _dir, "基準LSTAT", RemoteEntryKind.Directory, round, token).ConfigureAwait(false);
        }
    }

    private async Task CompareConnectionsAsync(IDiagnoseSession first, ConnectionSettings settings, RemoteEntry[] names, CancellationToken token)
    {
        var second = _open(settings);
        try
        {
            await second.ConnectAsync(token).WaitAsync(token).ConfigureAwait(false);
            if (!second.CanProbeDirectory)
            {
                throw new NotSupportedException();
            }

            async Task Lane(IDiagnoseSession session, int parity)
            {
                for (var i = parity; i < names.Length; i += 2)
                {
                    _requests.Claim(token);
                    if (await session.GetAttributesAsync(PathOf(names[i].Name), token).WaitAsync(token).ConfigureAwait(false) is null)
                    {
                        throw new RemoteNotFoundException("比較中に項目が消えました。");
                    }
                }
            }

            var started = _hard.Elapsed;
            await Task.WhenAll(Lane(first, 0), Lane(first, 1)).ConfigureAwait(false);
            var one = (_hard.Elapsed - started).TotalMilliseconds;
            started = _hard.Elapsed;
            await Task.WhenAll(Lane(first, 0), Lane(second, 1)).ConfigureAwait(false);
            _pair = (names.Length, one, (_hard.Elapsed - started).TotalMilliseconds);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
        {
            Problem(ex);
        }
        finally
        {
            await CloseAsync(second).ConfigureAwait(false);
        }
    }

    private async Task CloseAsync(IDiagnoseSession session)
    {
        using var timer = _hard.Timer();
        try
        {
            await session.DisposeAsync().AsTask().WaitAsync(timer.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _partial = true;
            _problems.Add("接続の後始末を確認できません。");
        }
    }

    private async Task InspectLocalAsync(string path, ProbeDeadline work)
    {
        var budget = work.Limit(TimeSpan.FromSeconds(1));
        using var timer = budget.Timer();
        var token = timer.Token;
        var count = 0;
        var started = _hard.Elapsed;
        var eof = false;
        var opened = 0;
        try
        {
            eof = await Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                using var items = Directory.EnumerateFileSystemEntries(path).GetEnumerator();
                Volatile.Write(ref opened, 1);
                while (Volatile.Read(ref count) < 512)
                {
                    token.ThrowIfCancellationRequested();
                    if (!items.MoveNext())
                    {
                        return true;
                    }

                    Interlocked.Increment(ref count);
                }

                return false;
            }, token).WaitAsync(token).ConfigureAwait(false);
        }
        finally
        {
            if (Volatile.Read(ref opened) != 0 && (eof || Volatile.Read(ref count) > 0))
            {
                _local = (Volatile.Read(ref count), _hard.Elapsed - started, eof);
            }
        }
    }

    private void Problem(Exception ex)
    {
        _partial = true;
        var reason = ex switch
        {
            OperationCanceledException or TimeoutException => "診断の期限に到達",
            // 鍵の種類と指紋は秘密ではなく、これが無いと現地で --hostkey に何を渡せばよいか分からない。接続は続けない。
            SftpHostKeyException { IsMismatch: true } key =>
                $"ホスト鍵が --hostkey の指定と一致しないため、接続していない。提示された鍵: {key.Presented.Algorithm} {key.Presented.DisplaySha256}。" +
                "指定の誤りか、接続先の取り違え・なりすましの恐れがある。サーバーの管理者に正しい指紋を確かめること",
            SftpHostKeyException key =>
                $"ホスト鍵が未登録のため、接続していない。提示された鍵: {key.Presented.Algorithm} {key.Presented.DisplaySha256}。" +
                $"サーバーの管理者が示す指紋と同じことを確かめたうえで、--hostkey {key.Presented.DisplaySha256} を付けて実行し直す",
            SftpAuthenticationException => "認証失敗",
            RemoteNotFoundException or DirectoryNotFoundException => "対象が存在しない",
            RemoteAccessDeniedException or UnauthorizedAccessException => "読み取り権限がない",
            // 応答が遅いだけなのか、接続が切れたのかで、次に調べる先が変わる。
            SftpConnectionLostException { InnerException: Renci.SshNet.Common.SshOperationTimeoutException } => "応答の期限超過 (接続は切れていない)",
            SftpConnectionLostException => "接続断",
            NotSupportedException => "必要な操作を利用できない",
            _ => ex.GetType().Name
        };
        _problems.Add($"{_phase}　{reason}");
    }

    private static string Num(double? value) => value?.ToString("0.##", CultureInfo.InvariantCulture) ?? "—";
    private static string Distribution(IEnumerable<double> values)
    {
        var times = values.ToArray();
        return $"{Num(DiagnoseAnalysis.Percentile(times, .5))}/{Num(DiagnoseAnalysis.Percentile(times, .95))}";
    }

    private void WriteReport(ConnectionSettings settings)
    {
        var first = _lists.ElementAtOrDefault(0);
        var warm = _lists.ElementAtOrDefault(1);
        var pipeline = _lists.ElementAtOrDefault(2);
        var all = Entries(first).ToArray();
        var real = all.Where(e => e.Name is not ("." or "..")).ToArray();
        var matched = real.Where(e => _filter.IsMatch(e.Name)).ToArray();
        var left = Entries(warm).Select(e => e.Name).Where(SafeName).ToHashSet(StringComparer.Ordinal);
        var right = Entries(pipeline).Select(e => e.Name).Where(SafeName).ToHashSet(StringComparer.Ordinal);
        // 期限で打ち切ると読めた回数が標本ごとに少し違う。同じ範囲を読んだかは、少ない方がもう一方に含まれる割合で見る。
        var fewer = Math.Min(left.Count, right.Count);
        var overlap = fewer > 0 ? (double)left.Intersect(right).Count() / fewer : 0;
        double? Median(string op, RemoteEntryKind kind) => DiagnoseAnalysis.Percentile(
            _attributes.Where(a => a.Operation == op && a.Kind == kind && a.Ms.HasValue).Select(a => a.Ms!.Value), .5);

        // 往復の基準は、ディレクトリのハンドルを閉じる CLOSE の往復で測る。サーバーは属性を取らずに答えるので、
        // 属性取得が一律に遅いサーバーでも基準が引きずられない (ディレクトリへの LSTAT を基準にすると、
        // ファイルの LSTAT との差が消えて「項目ごとの属性取得」を見逃す)。
        // CLOSE の標本が 2 回に満たないときだけ LSTAT で代用し、その場合は判定を断定しない。
        var closes = _lists.Where(l => l.Close.HasValue).Select(l => l.Close!.Value.TotalMilliseconds).ToArray();
        var plainTrip = closes.Length >= 2 ? DiagnoseAnalysis.Percentile(closes, .5) : null;
        var statTrip = Median("基準LSTAT", RemoteEntryKind.Directory);
        int Samples(string op, RemoteEntryKind kind) => _attributes.Count(a => a.Operation == op && a.Kind == kind && a.Ms.HasValue);
        var diagnosis = DiagnoseAnalysis.Evaluate(new(warm is null ? null : ListingNumbers.From(warm),
            pipeline is null ? null : ListingNumbers.From(pipeline), warm?.Partial == false && pipeline?.Partial == false
                && pipeline.Requests.Any(r => r.Outstanding > 1) ? overlap : 0,
            matched.Length, matched.Count(e => e.Kind == RemoteEntryKind.Symlink), plainTrip ?? statTrip,
            Median("LSTAT", RemoteEntryKind.File), Median("STAT", RemoteEntryKind.Symlink), _prefix?.Bytes > 0, _local.HasValue)
        {
            ListingStalled = _stalled,
            BaselineIncludesStat = plainTrip is null,
            RoundTripSamples = plainTrip is null ? Samples("基準LSTAT", RemoteEntryKind.Directory) : closes.Length,
            FileLstatSamples = Samples("LSTAT", RemoteEntryKind.File),
            LinkStatSamples = Samples("STAT", RemoteEntryKind.Symlink),
        });
        Result = diagnosis;

        _out.WriteLine($"診断　{(!_connect.HasValue ? "接続失敗" : _partial ? "部分結果" : "完了")}　経過 {Num(_hard.Elapsed.TotalSeconds)} 秒");
        _out.WriteLine($"総合　{diagnosis.Summary}");
        foreach (var finding in diagnosis.Findings)
        {
            _out.WriteLine($"  {finding.Candidate}　{finding.Status}　{finding.Reason}");
        }

        // 任意の SSH バナー、独自拡張名、例外メッセージにもホスト名やパスが入り得る。
        string[] known = ["limits@openssh.com", "users-groups-by-id@openssh.com", "posix-rename@openssh.com",
            "statvfs@openssh.com", "fstatvfs@openssh.com", "hardlink@openssh.com", "fsync@openssh.com",
            "lsetstat@openssh.com", "expand-path@openssh.com", "home-directory", "copy-data"];
        var extensions = _extensions is null ? "未測定" : _show ? JsonSerializer.Serialize(_extensions)
            : string.Join(" ", _extensions.Intersect(known)) + $" (独自ほか {_extensions.Except(known).Count()} 件)";
        var version = Regex.Match(_negotiated ?? "", @"^SSH-[0-9]+\.[0-9]+(?:-OpenSSH_[0-9]+\.[0-9]+(?:p[0-9]+)?)?").Value;
        _out.WriteLine($"接続 {Num(_connect?.TotalSeconds)} 秒　{version}　SFTP v{_version?.ToString() ?? "—"}　SSH.NET {typeof(Renci.SshNet.SftpClient).Assembly.GetName().Version}　広告拡張 {extensions}");
        if (_show)
        {
            _out.WriteLine($"識別情報 {JsonSerializer.Serialize(new { settings.Host, settings.UserName, Directory = _dir, Local = args.Get("local"), Negotiated = _negotiated, Names = SelectVisibleNames() })}");
        }

        static string Kinds(RemoteEntry[] rows)
        {
            int Count(RemoteEntryKind kind) => rows.Count(e => e.Kind == kind);
            return $"通常 {Count(RemoteEntryKind.File)}、リンク {Count(RemoteEntryKind.Symlink)}、ディレクトリ {Count(RemoteEntryKind.Directory)}、その他 {Count(RemoteEntryKind.Other)}、属性不明 {Count(RemoteEntryKind.Unknown)}";
        }
        string[] SelectVisibleNames() => [.. matched.Select(e => e.Name).Distinct().Take(16)];
        _out.WriteLine($"初回標本　生 {all.Length} 件 (点項目 {all.Length - real.Length})　全体 {Kinds(real)}");
        _out.WriteLine($"対象名 {matched.Length} 件　{Kinds(matched)}");
        foreach (var sample in _lists)
        {
            var n = ListingNumbers.From(sample);
            var replies = sample.Requests.Where(r => r.Entries is not null && r.Completed.HasValue).ToArray();
            var firstMs = replies.Length > 0 ? (replies.Min(r => r.Completed!.Value) - sample.Requests[0].Issued).TotalMilliseconds : (double?)null;
            _out.WriteLine($"一覧 d{sample.Depth}　発行 {sample.Requests.Count}、NAME {n.Responses}、EOF応答 {sample.Requests.Count(r => r.Eof)}、最大未完了 {sample.Requests.Select(r => r.Outstanding).DefaultIfEmpty().Max()}、{n.Entries} 件、{Num(n.WallMs)} ms、{Num(n.EntriesPerSecond)} 件/秒　{(sample.Partial ? "失敗または未回収" : sample.Eof ? "終端" : sample.TimedOut ? "期限で打ち切り (届いた分は有効)" : "発行上限")}");
            _out.WriteLine($"  OPENDIR/最初のNAME/CLOSE ms {Num(sample.Open?.TotalMilliseconds)}/{Num(firstMs)}/{Num(sample.Close?.TotalMilliseconds)}　NAME 件数 p50/p95 {Distribution(replies.Select(r => (double)r.Entries!.Length))}　応答 ms p50/p95 {Distribution(replies.Select(r => (r.Completed!.Value - r.Issued).TotalMilliseconds))}");
        }

        _out.WriteLine(plainTrip is null
            ? $"往復の基準　ディレクトリへの LSTAT p50 {Num(statTrip)} ms (属性取得を含む。CLOSE の標本が {closes.Length} 回しか無いための代用)"
            : $"往復の基準　CLOSE n={closes.Length} p50 {Num(plainTrip)} ms (属性取得を含まない)　参考: ディレクトリへの LSTAT p50 {Num(statTrip)} ms");
        _out.WriteLine($"再読の名前一致 {Num(overlap * 100)}%　速度比 {Num(diagnosis.Speedup)}　残余 {Num(diagnosis.ResidualMs)} ms/件　1 万件換算 {Num(diagnosis.SecondsForTenThousand)} 秒 (逐次標本の外挿)");
        foreach (var group in _attributes.GroupBy(a => (a.Operation, a.Kind, a.Round)))
        {
            var kind = group.Key.Kind switch { RemoteEntryKind.File => "通常", RemoteEntryKind.Symlink => "リンク", _ => "ディレクトリ" };
            _out.WriteLine($"{group.Key.Operation} {kind} {group.Key.Round} 回目　n={group.Count()} 対象なし {group.Count(a => a.Missing)} 失敗 {group.Count(a => !a.Ms.HasValue && !a.Missing)}　p50/p95 {Distribution(group.Where(a => a.Ms.HasValue).Select(a => a.Ms!.Value))} ms");
        }

        _out.WriteLine($"個別属性要求 {_requests.Count}/128　READLINK・limits 要求は未測定");
        if (_prefix is { } p)
        {
            // 1 回読むたびに応答を待つ読み方なので、速さは「32 KiB ÷ 往復」で頭打ちになる。回線の速さと読み違えられないように書く。
            var end = p.TimedOut ? "持ち時間 2 秒で区切り (読めた分は有効)" : p.Bytes >= 4 << 20 ? "4 MiB まで" : "ファイルの終わりまで";
            _out.WriteLine($"逐次 READ (32 KiB ずつ 1 本。往復が上限で、回線の速さではない)　{p.Bytes} バイト　OPEN {Num(p.Open?.TotalMilliseconds)} ms　READ {p.Reads} 回 {Num(p.Data.TotalMilliseconds)} ms (1 回 {Num(p.Reads > 0 ? p.Data.TotalMilliseconds / p.Reads : null)} ms)　この読み方での上限 {Num(p.Data > TimeSpan.Zero ? p.Bytes / 1e6 / p.Data.TotalSeconds : null)} MB/s　{end}");
        }
        else
        {
            _out.WriteLine("逐次 READ　未測定");
        }
        _out.WriteLine(_local is { } l ? $"保存先列挙 {l.Count} 件、{Num(l.Duration.TotalMilliseconds)} ms、{(l.Eof ? "終端" : "標本")}　書き込み未測定" : "保存先　未測定");
        if (_pair is { } pair)
        {
            _out.WriteLine($"接続比較　各 {pair.Count} 件　1 本/2 本 {Num(pair.One)}/{Num(pair.Two)} ms");
        }

        foreach (var problem in _problems)
        {
            _out.WriteLine($"備考　{problem}");
        }
    }
}
