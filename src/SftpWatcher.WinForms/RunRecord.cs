using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using SftpWatcher.Core;

namespace SftpWatcher.WinForms;

/// <summary>前回の Run が、どう終わったか。</summary>
public enum RunEndState
{
    /// <summary>
    /// 監視中。起動時にこの値が残っていたら、停止の操作をしないまま終わった (PC の再起動・電源断・強制終了) ということ。
    /// </summary>
    Running,

    /// <summary>利用者が [停止…] で止めた。</summary>
    UserStopped,

    /// <summary>利用者がアプリを終了した。</summary>
    UserExited,

    /// <summary>自動では回復できない失敗 (認証・ホスト鍵・保存先) で止まった。</summary>
    Failed,
}

/// <summary>
/// 利用者が明示的に開始した Run の対象と取得条件。秘密 (パスワード・パスフレーズ・鍵の中身) は入れない。
/// </summary>
/// <remarks>
/// 接続の設定 (<see cref="ConnectionSettings"/>) を丸ごと書き出すのではなく、ここに挙げた項目だけを 1 つずつ写す
/// (あとで接続の設定に秘密の項目が増えても、記録に紛れ込まないように)。
/// </remarks>
public sealed class RunTarget
{
    public string UserName { get; set; } = string.Empty;
    public string Host { get; set; } = string.Empty;
    public int Port { get; set; } = 22;

    /// <summary>取得元 (サーバー側のフォルダ)。</summary>
    public string RemoteDirectory { get; set; } = string.Empty;

    /// <summary>実際の保存先 (「フォルダ名で分ける」を反映した後のもの)。</summary>
    public string LocalDirectory { get; set; } = string.Empty;

    public string FilePattern { get; set; } = SettingsRules.DefaultPattern;

    /// <summary>
    /// 取得しないファイルの名前の条件 (空は外すものが無い。この Run で使ったもの)。この項目が無い古い記録は、外すものは無いとして読む。
    /// 変えても別の Run とはみなさない (<see cref="Differences"/> に入れない)。再開のときも、この値ではなく、いまの設定の値を使う
    /// (<see cref="ApplyTo"/>)。取得しないことにしたファイルを、同じ Run のまま「要確認」から外せるように (2026-12-04 作者の依頼)。
    /// </summary>
    public string ExcludePattern { get; set; } = string.Empty;

    /// <summary>
    /// 「指定した日時以降のファイルだけ取得する」の日時 (協定世界時。null は指定なし)。この項目が無い古い記録は、指定なしとして読む。
    /// 再開のときは、この Run の値を引き継ぐ。変えても別の Run とはみなさない (<see cref="Differences"/> に入れない。取得済みの画像は、そのまま)。
    /// </summary>
    public DateTime? ModifiedSinceUtc { get; set; }

    public bool FollowSymlinks { get; set; } = true;

    /// <summary>フォルダを指すシンボリックリンクの中も取得する。この項目が無い古い記録は、取得しないとして読む。</summary>
    public bool FollowFolderLinks { get; set; }

    public int ScanIntervalSeconds { get; set; } = 10;
    public double StabilitySeconds { get; set; } = 2;
    public long? ExpectedFileSize { get; set; }
    public bool TreatEmptyAsIncomplete { get; set; } = true;
    public bool UniformFileSize { get; set; } = true;

    /// <summary>取得後に変わった画像を自動で取り直すか (この項目が無い古い記録では、既定の true)。</summary>
    public bool AutoRefetchChanged { get; set; } = true;
    public int TransferConcurrency { get; set; } = 1;
    public int TransferConnections { get; set; } = 1;
    public TransferOrder TransferOrder { get; set; } = TransferOrder.NewestFirst;
    public bool FastListing { get; set; } = true;

    /// <summary>一覧が遅いときに名前を予測するか (この項目が無い古い記録では、既定の true)。取得の結果は変えないので、別の Run とはみなさない。</summary>
    public bool PredictNamesWhenListingSlow { get; set; } = true;

    /// <summary>一覧が遅いときに名前だけの一覧を使うか (この項目が無い古い記録では、既定の true)。取得の結果は変えないので、別の Run とはみなさない。</summary>
    public bool NameOnlyListingWhenSlow { get; set; } = true;

    [JsonIgnore]
    public string Identity => $"{UserName}@{Host}:{Port}";

    /// <summary>設定から決まる対象 (いまの設定で開始したら、こうなる)。</summary>
    public static RunTarget FromSettings(AppSettings settings) => new()
    {
        UserName = settings.UserName.Trim(),
        Host = settings.Host.Trim(),
        Port = settings.Port,
        RemoteDirectory = settings.RemotePath.Trim(),
        LocalDirectory = SettingsRules.ResolveLocalDirectory(settings),
        FilePattern = SettingsRules.NormalizePattern(settings.FilePattern),
        ExcludePattern = SettingsRules.NormalizeExclude(settings.ExcludePattern),
        ModifiedSinceUtc = ModifiedSince.ToUtc(settings.ModifiedSinceUtc),
        FollowSymlinks = settings.FollowSymlinks,
        FollowFolderLinks = settings.FollowFolderLinks,
        ScanIntervalSeconds = settings.ScanIntervalSeconds,
        StabilitySeconds = settings.StabilitySeconds,
        ExpectedFileSize = settings.ExpectedFileSize,
        TreatEmptyAsIncomplete = settings.TreatEmptyAsIncomplete,
        UniformFileSize = settings.UniformFileSize,
        AutoRefetchChanged = settings.AutoRefetchChanged,
        TransferConcurrency = settings.TransferConcurrency,
        TransferConnections = settings.TransferConnections,
        TransferOrder = settings.TransferOrder,
        FastListing = settings.FastListing,
        PredictNamesWhenListingSlow = settings.PredictNamesWhenListingSlow,
        NameOnlyListingWhenSlow = settings.NameOnlyListingWhenSlow,
    };

    /// <summary>
    /// この対象で監視を始めるための設定を作る。認証 (秘密鍵のファイル・ホスト鍵の登録・パスワードの保存) は、いまの設定のものを使う。
    /// </summary>
    public AppSettings ApplyTo(AppSettings current)
    {
        var settings = current.Clone();
        settings.UserName = UserName;
        settings.Host = Host;
        settings.Port = Port;
        settings.RemotePath = RemoteDirectory;

        // 記録してあるのは「実際の保存先」。もう一度フォルダ名を足さないよう、分ける指定は外す。
        settings.LocalDirectory = LocalDirectory;
        settings.LocalSubfolder = false;
        settings.FilePattern = FilePattern;

        // 取得しないファイルの名前は、いまの設定のものを使う (利用者が外したファイルを、再開で取得し直さない・要確認に戻さない)。
        settings.ExcludePattern = current.ExcludePattern;
        settings.ModifiedSinceUtc = ModifiedSince.ToUtc(ModifiedSinceUtc);
        settings.FollowSymlinks = FollowSymlinks;
        settings.FollowFolderLinks = FollowFolderLinks;
        settings.ScanIntervalSeconds = ScanIntervalSeconds;
        settings.StabilitySeconds = StabilitySeconds;
        settings.ExpectedFileSize = ExpectedFileSize;
        settings.TreatEmptyAsIncomplete = TreatEmptyAsIncomplete;
        settings.UniformFileSize = UniformFileSize;
        settings.AutoRefetchChanged = AutoRefetchChanged;
        settings.TransferConcurrency = TransferConcurrency;
        settings.TransferConnections = TransferConnections;
        settings.TransferOrder = TransferOrder;
        settings.FastListing = FastListing;
        settings.PredictNamesWhenListingSlow = PredictNamesWhenListingSlow;
        settings.NameOnlyListingWhenSlow = NameOnlyListingWhenSlow;
        return settings;
    }

    /// <summary>
    /// 同じ Run か (接続先・取得元・保存先と、取得の結果を変える条件 — ファイル名の条件・期待サイズ・リンクの扱い・
    /// 自動の取り直し・期待サイズが無いときの 0 バイトのファイルの扱い — が同じ)。監視間隔や同時転送数の違いは、取得する対象も結果も変えないので、別の Run とはみなさない。取得しないファイルの名前の違いも、別の Run とはみなさない (取得済みのファイルは、そのまま)。
    /// </summary>
    public bool SameRunAs(RunTarget other) => Differences(other).Count == 0;

    /// <summary>取得する対象に関わる違いを、(項目, こちらの値, 相手の値) で挙げる。</summary>
    public IReadOnlyList<(string Label, string This, string Other)> Differences(RunTarget other)
    {
        var differences = new List<(string, string, string)>();
        if (!string.Equals(UserName, other.UserName, StringComparison.Ordinal)
            || !string.Equals(Host, other.Host, StringComparison.OrdinalIgnoreCase)
            || Port != other.Port)
        {
            differences.Add(("接続先", Identity, other.Identity));
        }

        if (!string.Equals(RemoteDirectory.TrimEnd('/'), other.RemoteDirectory.TrimEnd('/'), StringComparison.Ordinal))
        {
            differences.Add(("取得元", Show(RemoteDirectory), Show(other.RemoteDirectory)));
        }

        if (!string.Equals(LocalDirectory.TrimEnd('\\', '/'), other.LocalDirectory.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase))
        {
            differences.Add(("保存先", Show(LocalDirectory), Show(other.LocalDirectory)));
        }

        if (!string.Equals(FilePattern, other.FilePattern, StringComparison.Ordinal))
        {
            differences.Add(("取得するファイルの名前", FilePattern, other.FilePattern));
        }

        if (FollowSymlinks != other.FollowSymlinks)
        {
            differences.Add(("シンボリックリンク", FollowSymlinks ? "取得する" : "取得しない", other.FollowSymlinks ? "取得する" : "取得しない"));
        }

        if (FollowFolderLinks != other.FollowFolderLinks)
        {
            differences.Add(("フォルダへのシンボリックリンク", FollowFolderLinks ? "中も取得する" : "中は取得しない", other.FollowFolderLinks ? "中も取得する" : "中は取得しない"));
        }

        if (ExpectedFileSize != other.ExpectedFileSize)
        {
            differences.Add(("期待サイズ", Size(ExpectedFileSize), Size(other.ExpectedFileSize)));
        }
        else if (ExpectedFileSize is null && TreatEmptyAsIncomplete != other.TreatEmptyAsIncomplete)
        {
            // 期待サイズを指定していないときだけ、0 バイトのファイルを取るかどうかが、この設定で変わる (指定していれば、そのサイズだけを取る)。
            differences.Add(("空 (0 バイト) のファイル", Empty(TreatEmptyAsIncomplete), Empty(other.TreatEmptyAsIncomplete)));
        }

        if (AutoRefetchChanged != other.AutoRefetchChanged)
        {
            differences.Add(("取得後に変わった画像の自動の取り直し", AutoRefetchChanged ? "する" : "しない", other.AutoRefetchChanged ? "する" : "しない"));
        }

        return differences;

        static string Show(string value) => value.Length == 0 ? "(未設定)" : value;

        static string Size(long? bytes) => bytes is { } value ? $"{value:N0} バイト" : "指定なし";

        static string Empty(bool incomplete) => incomplete ? "書き込み前とみなして待つ" : "取得する";
    }

    /// <summary>「指定した日時以降」の項目名 (<see cref="SinceDifference"/> を出すとき)。</summary>
    public const string SinceLabel = "取得するファイルの更新日時";

    /// <summary>
    /// 「指定した日時以降のファイルだけ取得する」の違いを、(こちらの値, 相手の値) で返す。同じなら null。
    /// 別の Run とはみなさないので <see cref="Differences"/> には入れない。ほかの項目の違いで、どちらで始めるかを尋ねるときに添える
    /// (前の Run を選ぶと、その Run の日時に戻るため。codex2_261126b r7-out.md B)。
    /// </summary>
    public (string This, string Other)? SinceDifference(RunTarget other)
    {
        var mine = ModifiedSince.ToUtc(ModifiedSinceUtc);
        var theirs = ModifiedSince.ToUtc(other.ModifiedSinceUtc);
        return mine == theirs ? null : (Text(mine), Text(theirs));

        static string Text(DateTime? utc) => utc is { } value ? $"{ModifiedSince.Text(value)} 以降" : "指定なし";
    }
}

/// <summary>最後に明示的に開始した Run の記録。</summary>
public sealed class RunInfo
{
    /// <summary>開始のたびに新しく振る番号 (古い監視からの遅れた更新を、新しい Run の記録に混ぜないため)。</summary>
    public string RunId { get; set; } = string.Empty;

    public RunTarget Target { get; set; } = new();

    /// <summary>
    /// この Run の保存先 ID (監視を始めて確かめた、保存先の <c>.sftpwatcher\owner.json</c> の ID)。再開するときは、保存先がこの ID のものかを
    /// 照合してから始める (同じドライブ文字の別の USB や、作り直した同じ名前のフォルダへ、続きを書かないため)。
    /// この項目が無い古い記録・まだ準備できていない Run では null。
    /// </summary>
    public string? DestinationId { get; set; }

    public DateTime StartedUtc { get; set; }

    /// <summary>最後に、一覧を最後まで読めた時刻 (記録を書いた時点までのもの)。</summary>
    public DateTime? LastScanUtc { get; set; }

    /// <summary>最後に、新着の画像を保存できた時刻。</summary>
    public DateTime? LastNewSaveUtc { get; set; }

    public RunEndState State { get; set; }

    public DateTime? EndedUtc { get; set; }

    /// <summary>失敗で止まったときの理由。</summary>
    public string? EndDetail { get; set; }

    /// <summary>この Run の間に PC がスリープした、最後の回の、入った時刻と戻った時刻 (戻っていなければ、戻った時刻は null)。</summary>
    public DateTime? LastSleepStartUtc { get; set; }

    public DateTime? LastSleepEndUtc { get; set; }

    /// <summary>
    /// ログインの入力待ちに入った時刻 (入力待ちでなければ null)。アプリを起動し直しても、いつから取得が止まっていたかを失わないために残す。
    /// </summary>
    public DateTime? LoginWaitSinceUtc { get; set; }
}

/// <summary>窓の位置と表示の大きさ。</summary>
public sealed class WindowInfo
{
    public int Left { get; set; }
    public int Top { get; set; }

    /// <summary>最小表示か。</summary>
    public bool Compact { get; set; }

    /// <summary>[詳細・ログ] を開いているか。</summary>
    public bool DetailsOpen { get; set; }

    /// <summary>通常表示の幅と、詳細の高さ (表示の拡大率 100 % での値。0 なら既定)。</summary>
    public int NormalWidth { get; set; }
    public int CompactWidth { get; set; }
    public int DetailsHeight { get; set; }

    /// <summary>
    /// <see cref="DetailsHeight"/> を記録したときの、[詳細・ログ] の配置の版 (この項目が無い古い記録は 0)。
    /// 版 2 で [ログをまとめる] の行 (32) を足したので、それより前の高さには、その分を足して戻す (ログの欄が狭くならないように)。
    /// </summary>
    public int DetailsLayout { get; set; }

    /// <summary>いまの [詳細・ログ] の配置の版。</summary>
    public const int CurrentDetailsLayout = 2;

    /// <summary>受信の速さのグラフの横軸の範囲 (分。20・5・1)。この項目が無い古い記録は 0 で、既定の 5 分として読む。</summary>
    public int GraphMinutes { get; set; }
}

/// <summary>この PC・このユーザー・この設定ファイルについての、小さな記録 (設定とは別のファイル)。</summary>
public sealed class RunRecord
{
    public const int CurrentFormatVersion = 1;

    public int FormatVersion { get; set; } = CurrentFormatVersion;

    /// <summary>書くたびに増える番号。</summary>
    public long Generation { get; set; }

    public DateTime SavedUtc { get; set; }

    public WindowInfo? Window { get; set; }

    public RunInfo? LastRun { get; set; }
}

/// <summary>記録を読んだ結果の種類。</summary>
public enum RunRecordLoadKind
{
    /// <summary>記録がまだ無い。</summary>
    None,

    Loaded,

    /// <summary>ファイルはあるのに読めない。元のファイルは残してある。</summary>
    Broken,
}

/// <summary>記録を読んだ結果。</summary>
public sealed record RunRecordLoad(RunRecordLoadKind Kind, RunRecord Record, string? Problem);

/// <summary>
/// 前回の Run の記録の読み書き。書き手はこのクラス 1 つで、変更は覚えている内容 (メモリ) へ先に入れ、
/// ファイルへは裏のスレッドが「いちばん新しい内容」をまとめて書く (画面のスレッドでディスクを待たない)。
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>一時ファイルへ書いてディスクまで書き出してから置き換えるので、途中で電源が落ちても、前の記録が読める形で残る。</item>
/// <item>時刻の更新 (<see cref="UpdateTimes"/>) は、同じ Run のものだけを受け付け、状態 (監視中 / 停止) は変えない。
/// 停止した後に遅れて届いた更新が、記録を「監視中」に戻すことはない。時刻も後戻りさせない。</item>
/// <item>書けなかったときは <see cref="WriteProblem"/> に理由が入る (小窓に出す)。監視そのものは止めない。</item>
/// </list>
/// </remarks>
public sealed class RunRecordStore
{
    /// <summary>記録を開けなかったときに、読み直す回数 (最初の 1 回を含む) と、その間隔。</summary>
    private const int ReadAttempts = 6;
    private const int ReadRetryDelayMs = 100;

    /// <summary>書いた記録で置き換えられなかったときに、試す回数 (最初の 1 回を含む) と、その間隔。裏のスレッドで待つ。</summary>
    private const int ReplaceAttempts = 5;
    private const int ReplaceRetryDelayMs = 100;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly object _gate = new();
    private RunRecord _record = new();
    private bool _preserveUnreadable;

    // 読めなかった元の記録を残した先 (この読み込みについて、もう残してあれば、その名前)。書き手のスレッドが入れる。
    private volatile string? _preservedAs;
    private bool _dirty;
    private bool _writing;
    private Task _writer = Task.CompletedTask;
    private string? _writeProblem;
    private DateTime? _lastWrittenUtc;

    public RunRecordStore(string path)
    {
        Path = System.IO.Path.GetFullPath(path);
    }

    public string Path { get; }

    /// <summary>最後に、ファイルへ書けた時刻 (この起動で、まだ 1 度も書けていなければ null)。</summary>
    public DateTime? LastWrittenUtc
    {
        get
        {
            lock (_gate)
            {
                return _lastWrittenUtc;
            }
        }
    }

    /// <summary>
    /// 覚えている内容が、すべてファイルに書けているか (書きかけ・書き込み待ちが無く、直近の書き込みも成功している)。
    /// </summary>
    public bool IsPersisted
    {
        get
        {
            lock (_gate)
            {
                return !_dirty && !_writing && _writeProblem is null;
            }
        }
    }

    /// <summary>書けなかった内容を、もう一度書いてみる (原因が解消したかもしれないとき・終了のとき)。</summary>
    public void RetryWrite()
    {
        lock (_gate)
        {
            if (_writeProblem is null && !_dirty)
            {
                return;
            }

            _dirty = true;
            if (!_writing)
            {
                _writing = true;
                _writer = Task.Run(WriteLoop);
            }
        }
    }

    /// <summary>直近の書き込みが失敗していれば、その理由。成功したら null に戻る。</summary>
    public string? WriteProblem
    {
        get
        {
            lock (_gate)
            {
                return _writeProblem;
            }
        }
    }

    /// <summary>
    /// 設定ファイルごとの、記録の置き場所。<c>%LOCALAPPDATA%\SftpWatcher\profiles\&lt;設定ファイルの場所から作った名前&gt;\runtime.json</c>。
    /// 実験ごとに設定ファイルを分けている場合に、それぞれの「前回の Run」が混ざらないようにする。
    /// </summary>
    public static string DefaultPath(string settingsPath)
    {
        var normalized = System.IO.Path.GetFullPath(settingsPath).ToUpperInvariant();
        var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)))[..16].ToLowerInvariant();
        return System.IO.Path.Combine(AppSettings.StateDirectory, "profiles", id, "runtime.json");
    }

    /// <summary>記録を読む。無い・読めないときも例外にはせず、空の記録と理由を返す。</summary>
    /// <remarks>
    /// 「無い」(初めて) と決めるのは、実際に開いて、ファイルか親のフォルダが無いと分かったときだけ。<see cref="File.Exists"/> は、
    /// 権限が無くて属性も読めないときにも false を返すので、それで決めると、読めない間に起動したときに、ある記録を初めて扱いして、
    /// 後で上書きしてしまう。開けないときは「読めない」として、元のファイルを残す。
    /// </remarks>
    public RunRecordLoad Load()
    {
        RunRecordLoad result;
        try
        {
            var record = Parse(ReadText());
            result = record.FormatVersion > RunRecord.CurrentFormatVersion
                ? Broken("より新しい版の SftpWatcher が書いた記録です。")
                : new RunRecordLoad(RunRecordLoadKind.Loaded, record, null);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            result = new RunRecordLoad(RunRecordLoadKind.None, new RunRecord(), null);
        }
        catch (JsonException ex)
        {
            result = Broken($"内容が壊れています ({ex.Message.Split('\r', '\n')[0]})。");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            result = Broken($"開けません ({ex.Message})。");
        }

        lock (_gate)
        {
            _record = Parse(Serialize(result.Record));
            _preserveUnreadable = result.Kind == RunRecordLoadKind.Broken;
            _preservedAs = null;
        }

        return result;

        static RunRecordLoad Broken(string problem) => new(RunRecordLoadKind.Broken, new RunRecord(), problem);
    }

    /// <summary>
    /// 記録のファイルを読む。開けなかったときは、少し間を置いて数回まで読み直す。
    /// </summary>
    /// <remarks>
    /// ほかのプログラム (ウイルス対策、バックアップ、置き換えの最中の書き手) が、一瞬だけ開いていることがある。
    /// 1 回開けなかっただけで「読めない記録」と扱うと、前回の Run を示せず、1 回の操作で再開できなくなる。
    /// 起動のときに 1 回だけ通る道なので、最悪でも 0.5 秒ほど待つだけで済む。
    /// </remarks>
    private string ReadText()
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return File.ReadAllText(Path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && ex is not (FileNotFoundException or DirectoryNotFoundException) && attempt < ReadAttempts)
            {
                Thread.Sleep(ReadRetryDelayMs);
            }
        }
    }

    /// <summary>いま覚えている記録の写し。</summary>
    public RunRecord Snapshot()
    {
        lock (_gate)
        {
            return Parse(Serialize(_record));
        }
    }

    /// <summary>利用者が監視を開始した (開始が受理された)。新しい Run として記録し、すぐに書く。</summary>
    /// <param name="destinationId">
    /// 再開なら、続ける Run の保存先 ID (照合して始める)。引き継いでおけば、この開始が保存先を確かめる前に止まっても、次の再開で同じ照合をする。
    /// 新しい Run なら null (保存先を準備できたら <see cref="SetDestinationId"/> で入れる)。
    /// </param>
    /// <returns>この Run の番号。以後の更新に添える。</returns>
    public string BeginRun(RunTarget target, DateTime startedUtc, string? destinationId = null)
    {
        var id = Guid.NewGuid().ToString("N");
        Change(record => record.LastRun = new RunInfo
        {
            RunId = id,
            Target = JsonSerializer.Deserialize<RunTarget>(JsonSerializer.Serialize(target, JsonOptions), JsonOptions)!,
            DestinationId = destinationId,
            StartedUtc = startedUtc,
            State = RunEndState.Running,
        });
        return id;
    }

    /// <summary>この Run の保存先 ID を記録する (監視が保存先を準備して、確かめた ID。同じ Run のものだけを受け付ける)。</summary>
    /// <returns>記録を変えたら true。</returns>
    public bool SetDestinationId(string runId, string destinationId) => Annotate(runId, run =>
    {
        if (string.Equals(run.DestinationId, destinationId, StringComparison.Ordinal))
        {
            return false;
        }

        run.DestinationId = destinationId;
        return true;
    });

    /// <summary>
    /// 最後の正常走査と新着保存の時刻を更新する。同じ Run のものだけを受け付け、時刻は後戻りさせない。状態は変えない。
    /// </summary>
    /// <returns>記録を変えたら true。</returns>
    /// <summary>この Run について、スリープの時刻や、ログインの入力待ちの開始時刻などを書き足す (同じ Run のものだけを受け付ける)。</summary>
    /// <param name="change">記録を書き換える。変えたら true を返す。</param>
    public bool Annotate(string runId, Func<RunInfo, bool> change) =>
        Change(record => record.LastRun is { } run && run.RunId == runId && change(run));

    public bool UpdateTimes(string runId, DateTime? lastScanUtc, DateTime? lastNewSaveUtc)
    {
        return Change(record =>
        {
            if (record.LastRun is not { } run || run.RunId != runId)
            {
                return false;
            }

            var changed = false;
            if (lastScanUtc is { } scan && (run.LastScanUtc is null || scan > run.LastScanUtc))
            {
                run.LastScanUtc = scan;
                changed = true;
            }

            if (lastNewSaveUtc is { } save && (run.LastNewSaveUtc is null || save > run.LastNewSaveUtc))
            {
                run.LastNewSaveUtc = save;
                changed = true;
            }

            return changed;
        });
    }

    /// <summary>
    /// Run が終わった (利用者の停止・終了、または失敗)。同じ Run のものだけを受け付ける。
    /// いったん利用者の停止・終了として記録したものは、あとから別の終わり方で上書きしない。
    /// </summary>
    public bool EndRun(string runId, RunEndState state, DateTime endedUtc, string? detail = null)
    {
        return Change(record =>
        {
            if (record.LastRun is not { } run || run.RunId != runId || state == RunEndState.Running
                || run.State is RunEndState.UserStopped or RunEndState.UserExited)
            {
                return false;
            }

            run.State = state;
            run.EndedUtc = endedUtc;
            run.EndDetail = detail;
            return true;
        });
    }

    /// <summary>窓の位置と表示の大きさを記録する。</summary>
    public void SetWindow(WindowInfo window) => Change(record =>
    {
        var json = JsonSerializer.Serialize(window, JsonOptions);
        if (record.Window is not null && JsonSerializer.Serialize(record.Window, JsonOptions) == json)
        {
            return false;
        }

        record.Window = JsonSerializer.Deserialize<WindowInfo>(json, JsonOptions);
        return true;
    });

    private void Change(Action<RunRecord> change) => Change(record =>
    {
        change(record);
        return true;
    });

    private bool Change(Func<RunRecord, bool> change)
    {
        lock (_gate)
        {
            if (!change(_record))
            {
                return false;
            }

            _record.Generation++;
            _record.SavedUtc = DateTime.UtcNow;
            _dirty = true;
            if (!_writing)
            {
                // 書き手が居なければ起こす (居れば、いま書いている分のあとで、この変更も書いてくれる)。
                _writing = true;
                _writer = Task.Run(WriteLoop);
            }

            return true;
        }
    }

    /// <summary>裏のスレッドで、変更が無くなるまで「いちばん新しい内容」を書く。同時に動くのは 1 つだけ。</summary>
    private void WriteLoop()
    {
        try
        {
            while (true)
            {
                string json;
                bool preserve;
                lock (_gate)
                {
                    if (!_dirty)
                    {
                        // 「もう書くものが無い」と決めるのと、書き手が居なくなったことの印は、同じロックの中で行う
                        // (その間に入った変更が、誰にも書かれずに残ることがないように)。
                        _writing = false;
                        return;
                    }

                    _dirty = false;
                    json = Serialize(_record);
                    preserve = _preserveUnreadable;
                }

                var problem = Write(json, preserve);
                lock (_gate)
                {
                    _writeProblem = problem;
                    if (problem is null)
                    {
                        _preserveUnreadable = false;
                        _lastWrittenUtc = DateTime.UtcNow;
                    }
                }
            }
        }
        catch
        {
            // 想定していない失敗。次の変更で書き直せるよう、書き手が居ない状態に戻す。
            lock (_gate)
            {
                _writing = false;
                _writeProblem ??= "記録の書き込みで予期しないエラーが起きました。";
            }

            throw;
        }
    }

    private string? Write(string json, bool preserveUnreadable)
    {
        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
            if (preserveUnreadable && _preservedAs is null)
            {
                // 読めなかった元の記録は、上書きする前に別名で残す。写せなければ (まだ読めない)、上書きしない (外の catch で失敗として返す)。
                // 有るかどうかは File.Exists で決めない (読めない間は、有っても false になる)。
                var kept = $"{Path}.unreadable-{DateTime.Now:yyyyMMdd-HHmmss}";
                try
                {
                    File.Copy(Path, kept, overwrite: true);

                    // 残すのは 1 回だけ。この後の置き換えに失敗して書き直すたびに、写しを増やさない
                    // (書けない間は数秒おきに書き直すので、増やすと、同じ内容の写しが溜まり続ける)。
                    _preservedAs = kept;
                }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                {
                    // 元の記録が無くなっている。残すものは無い。
                }
            }

            var temp = Path + ".tmp";
            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                stream.Write(new UTF8Encoding(false).GetBytes(json));

                // 置き換える前に、内容をディスクまで書き出させる (電源断のあとに、空の記録を残さないため)。
                stream.Flush(flushToDisk: true);
            }

            // 置き換えの瞬間だけ、ほかのプログラム (ウイルス対策・バックアップ・記録を開いて見ている人) が、
            // 記録を開いていることがある。少し待てば済むことを「保存できません」と知らせないよう、数回まで試す。
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    File.Move(temp, Path, overwrite: true);
                    return null;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < ReplaceAttempts)
                {
                    Thread.Sleep(ReplaceRetryDelayMs);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or System.Security.SecurityException)
        {
            return ex.Message;
        }
    }

    /// <summary>書き終わるのを待つ (終了のとき)。</summary>
    /// <returns>時間内に書き終わったら true。</returns>
    public bool Flush(TimeSpan timeout)
    {
        var deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
        while (true)
        {
            Task writer;
            lock (_gate)
            {
                if (!_writing)
                {
                    return true;
                }

                writer = _writer;
            }

            var remaining = deadline - Environment.TickCount64;
            if (remaining <= 0)
            {
                return false;
            }

            try
            {
                writer.Wait(TimeSpan.FromMilliseconds(Math.Min(remaining, 50)));
            }
            catch (AggregateException)
            {
            }
        }
    }

    private static string Serialize(RunRecord record) => JsonSerializer.Serialize(record, JsonOptions);

    private static RunRecord Parse(string json)
    {
        var record = JsonSerializer.Deserialize<RunRecord>(json, JsonOptions) ?? throw new JsonException("中身が空です。");
        if (record.LastRun is { } run)
        {
            // 手で書き換えられたファイルなどで、対象が欠けていたら「読めない」として扱う (欠けた対象で再開させない)。
            if (run.Target is null || string.IsNullOrWhiteSpace(run.RunId)
                || run.Target.Host is null || run.Target.UserName is null || run.Target.RemoteDirectory is null
                || run.Target.LocalDirectory is null || run.Target.FilePattern is null)
            {
                throw new JsonException("前回の Run の対象が欠けています。");
            }

            // 取得しないファイルの名前の条件は、無くても (古い記録・手で書き換えた記録) 外すものが無いとして読む。
            run.Target.ExcludePattern ??= string.Empty;
        }

        return record;
    }
}

/// <summary>窓の位置を、いまある画面の中に収める。</summary>
public static class WindowPlacement
{
    /// <summary>
    /// 記録してあった位置に窓を置いてよいかを調べ、外したモニターに隠れないよう、いまある画面の作業領域の中に収める。
    /// </summary>
    /// <param name="window">置きたい位置と大きさ。</param>
    /// <param name="workingAreas">いまある画面の作業領域 (先頭が主画面)。</param>
    /// <returns>収めた位置 (左上)。</returns>
    public static Point Fit(Rectangle window, IReadOnlyList<Rectangle> workingAreas)
    {
        if (workingAreas.Count == 0)
        {
            return window.Location;
        }

        // 窓がいちばん多く重なっている画面に収める。どの画面にも掛かっていなければ (外したモニターに置いてあった)、主画面へ。
        var best = workingAreas[0];
        long bestArea = 0;
        foreach (var area in workingAreas)
        {
            var overlap = Rectangle.Intersect(area, window);
            var size = (long)overlap.Width * overlap.Height;
            if (size > bestArea)
            {
                bestArea = size;
                best = area;
            }
        }

        var left = Math.Max(best.Left, Math.Min(window.Left, best.Right - window.Width));
        var top = Math.Max(best.Top, Math.Min(window.Top, best.Bottom - window.Height));
        return new Point(left, top);
    }
}
