using System.Collections;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SftpWatcher.Core;

/// <summary>ビルドのときに埋め込んだ、版・コミット・ビルドの日時。</summary>
/// <param name="Product">製品名。</param>
/// <param name="Version">版 (例: 0.1.0)。</param>
/// <param name="Commit">git のコミット (40 桁)。ビルドした作業場の git から取れなかったら「不明」。</param>
/// <param name="Dirty">ビルドしたときに、作業場にコミットしていない変更があったか (分からなければ null)。</param>
/// <param name="BuiltUtc">ビルドの日時 (分からなければ null)。</param>
public sealed record BuildInfo(string Product, string Version, string Commit, bool? Dirty, DateTime? BuiltUtc)
{
    public const string UnknownCommit = "不明";

    /// <summary>画面に出す短い形 (例: <c>0.1.0 (f6f0e10)</c>、変更ありなら <c>0.1.0 (f6f0e10+変更)</c>)。</summary>
    public string Short => $"{Version} ({(Commit == UnknownCommit ? "コミット不明" : Commit[..Math.Min(7, Commit.Length)])}{(Dirty == true ? "+変更" : string.Empty)})";

    public static BuildInfo From(Assembly assembly)
    {
        var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? assembly.GetName().Version?.ToString() ?? "0.0.0";
        var plus = informational.IndexOf('+', StringComparison.Ordinal);
        var version = plus < 0 ? informational : informational[..plus];
        var commit = plus < 0 || plus == informational.Length - 1 ? UnknownCommit : informational[(plus + 1)..];
        var metadata = assembly.GetCustomAttributes<AssemblyMetadataAttribute>().ToDictionary(a => a.Key, a => a.Value, StringComparer.Ordinal);
        bool? dirty = metadata.TryGetValue("SourceDirty", out var d) ? d switch { "true" => true, "false" => false, _ => null } : null;
        DateTime? built = metadata.TryGetValue("BuildTimeUtc", out var t)
            && DateTime.TryParse(t, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var parsed)
            ? parsed : null;
        var product = assembly.GetCustomAttribute<AssemblyProductAttribute>()?.Product ?? assembly.GetName().Name ?? "SftpWatcher";
        return new BuildInfo(product, version, commit, dirty, built);
    }
}

/// <summary>詳しいログの見出しと、様子の記録の文を組み立てる。秘密 (パスワード・答え・パスフレーズ) は決して入れない。</summary>
public static class DiagnosticReport
{
    public const string StartupKey = "起動";
    public const string RunKey = "監視の開始";

    private static readonly JsonSerializerOptions StatusJson = new()
    {
        IncludeFields = true,
        WriteIndented = false,
        Converters = { new JsonStringEnumConverter() },
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly JsonSerializerOptions StatusJsonIndented = new(StatusJson) { WriteIndented = true };

    /// <summary>起動の見出し (アプリ・exe・プロセス・Windows・.NET・言語と地域・時間帯・PC・ログの置き場所)。</summary>
    public static List<string> Startup(BuildInfo build, string logDirectory, IEnumerable<string>? extra = null)
    {
        var lines = new List<string>
        {
            $"[起動] アプリ: {build.Product} {build.Version}、コミット {build.Commit}、未コミットの変更 {(build.Dirty switch { true => "あり", false => "なし", _ => "不明" })}、"
                + $"ビルドの日時 {(build.BuiltUtc is { } b ? Time(b) : "埋め込みなし (発行したものではありません。exe の更新日時を参照)")}",
        };

        var exe = Environment.ProcessPath;
        if (exe is not null)
        {
            try
            {
                var info = new FileInfo(exe);
                lines.Add($"[起動] exe: {exe} ({info.Length:N0} バイト、更新 {Time(info.LastWriteTimeUtc)})");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                lines.Add($"[起動] exe: {exe} (属性を読めません: {ex.Message})");
            }
        }

        using (var process = Process.GetCurrentProcess())
        {
            var started = SafeGet(() => Time(process.StartTime.ToUniversalTime()), "不明");
            lines.Add($"[起動] プロセス: pid {Environment.ProcessId}、開始 {started}、{(Environment.Is64BitProcess ? "64" : "32")} ビット、"
                + $"引数 {(Environment.GetCommandLineArgs().Length <= 1 ? "なし" : string.Join(' ', Environment.GetCommandLineArgs().Skip(1)))}、作業フォルダ {Environment.CurrentDirectory}");
        }

        lines.Add($"[起動] Windows: {WindowsVersion()} / {RuntimeInformation.OSDescription} ({RuntimeInformation.OSArchitecture})");
        lines.Add($"[起動] .NET: {RuntimeInformation.FrameworkDescription} ({RuntimeInformation.RuntimeIdentifier})、GC {(System.Runtime.GCSettings.IsServerGC ? "サーバー" : "ワークステーション")}・"
            + $"{System.Runtime.GCSettings.LatencyMode}");
        lines.Add($"[起動] 言語と地域: 書式 {CultureInfo.CurrentCulture.Name}、表示 {CultureInfo.CurrentUICulture.Name}、ANSI コードページ {SafeGet(() => CultureInfo.CurrentCulture.TextInfo.ANSICodePage.ToString(CultureInfo.InvariantCulture), "不明")}");
        var zone = TimeZoneInfo.Local;
        lines.Add($"[起動] 時間帯: {zone.Id} ({zone.DisplayName})、いまの UTC からのずれ {Offset(zone.GetUtcOffset(DateTime.UtcNow))}、夏時間 {(zone.SupportsDaylightSavingTime ? "あり" : "なし")}");
        var memory = GC.GetGCMemoryInfo();
        lines.Add($"[起動] PC: {Environment.MachineName}、ユーザー {Environment.UserName}、論理プロセッサ {Environment.ProcessorCount}、"
            + $"使えるメモリ {Bytes(memory.TotalAvailableMemoryBytes)}");
        lines.Add($"[起動] ログの置き場所: {logDirectory} ({FreeSpace(logDirectory)})");
        if (extra is not null)
        {
            lines.AddRange(extra);
        }

        return lines;
    }

    /// <summary>exe の SHA-256 (大きいので、起動を遅らせないよう、呼び出し側が裏で呼ぶ)。</summary>
    public static string ExeHashLine()
    {
        var exe = Environment.ProcessPath;
        if (exe is null)
        {
            return "[起動] exe の SHA-256: 不明 (exe の場所が分かりません)";
        }

        try
        {
            using var stream = new FileStream(exe, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 20);
            return $"[起動] exe の SHA-256: {Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant()} ({exe})";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"[起動] exe の SHA-256: 読めません ({ex.Message})";
        }
    }

    /// <summary>
    /// 監視の開始の見出し: 実際に使う監視の指定の全部 (接続の秘密は「あり/なし」だけ)。保存先の空きは含めない
    /// (保存先が固まっていると戻らないことがあるので、<see cref="DestinationSpaceLine"/> を裏で呼ぶ)。
    /// </summary>
    public static List<string> RunStart(int run, WatchOptions options, IEnumerable<string>? extra = null)
    {
        var lines = new List<string>
        {
            $"[監視の開始] 実行 r{run}、開始 {Time(DateTime.UtcNow)}、取得元 {options.Connection.Identity}:{options.RemoteDirectory} → 保存先 {options.LocalDirectory}",
        };
        foreach (var (name, value) in Describe(options))
        {
            lines.Add($"[監視の開始] 指定 {name} = {value}");
        }

        if (extra is not null)
        {
            lines.AddRange(extra);
        }

        return lines;
    }

    /// <summary>保存先の空き (保存先が固まっていると戻らないことがあるので、裏で呼ぶ)。</summary>
    public static string DestinationSpaceLine(int run, string localDirectory) =>
        $"[監視の開始] 実行 r{run} の保存先の空き: {localDirectory} ({FreeSpace(localDirectory)})";

    /// <summary>
    /// 監視の指定を、項目ごとの (名前, 値) にする。接続の項目のうち、パスワード・パスフレーズと、利用者に尋ねる手段・答えを覚える入れ物は
    /// 「あり/なし」だけを出す。新しく足された項目も、ここを直さずに出る (秘密らしい名前の文字列は、値を出さない)。
    /// </summary>
    public static IEnumerable<(string Name, string Value)> Describe(WatchOptions options) => DescribeObject(options, string.Empty, depth: 0);

    private static IEnumerable<(string Name, string Value)> DescribeObject(object value, string prefix, int depth)
    {
        foreach (var property in value.GetType().GetProperties(BindingFlags.Instance | BindingFlags.Public)
                     .Where(p => p.GetIndexParameters().Length == 0 && p.Name != "EqualityContract")
                     .OrderBy(p => p.MetadataToken))
        {
            var name = prefix + property.Name;
            object? item;
            try
            {
                item = property.GetValue(value);
            }
            catch (TargetInvocationException ex)
            {
                item = $"(読めません: {ex.InnerException?.Message})";
            }

            if (IsSecretName(property.Name) || typeof(Delegate).IsAssignableFrom(property.PropertyType)
                || property.PropertyType == typeof(Sftp.AuthenticationMemory))
            {
                yield return (name, item switch
                {
                    null => "なし",
                    string { Length: 0 } => "なし",
                    _ => "あり",
                });
                continue;
            }

            if (item is not null && depth < 3 && IsComposite(item.GetType()))
            {
                foreach (var inner in DescribeObject(item, name + ".", depth + 1))
                {
                    yield return inner;
                }

                continue;
            }

            yield return (name, Plain(item));
        }
    }

    /// <summary>秘密が入っていそうな名前 (値を出さず、あり/なしだけを出す)。</summary>
    public static bool IsSecretName(string name) =>
        name.Contains("Password", StringComparison.OrdinalIgnoreCase)
        || name.Contains("Passphrase", StringComparison.OrdinalIgnoreCase)
        || name.Contains("Secret", StringComparison.OrdinalIgnoreCase)
        || name.Contains("Answer", StringComparison.OrdinalIgnoreCase) && !name.EndsWith("Timeout", StringComparison.Ordinal)
        || name.Contains("Protected", StringComparison.OrdinalIgnoreCase)
        || name.Contains("Token", StringComparison.OrdinalIgnoreCase);

    private static bool IsComposite(Type type) =>
        type.IsClass && type != typeof(string) && !typeof(IEnumerable).IsAssignableFrom(type) && type.Namespace?.StartsWith("SftpWatcher", StringComparison.Ordinal) == true;

    private static string Plain(object? value) => value switch
    {
        null => "なし",
        string s => s.Length == 0 ? "(空)" : s,
        TimeSpan t => Span(t),
        DateTime d => Time(d.Kind == DateTimeKind.Local ? d.ToUniversalTime() : d),
        bool b => b ? "はい" : "いいえ",
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        IEnumerable e => "[" + string.Join(", ", e.Cast<object?>().Select(Plain)) + "]",
        _ => value.ToString() ?? string.Empty,
    };

    // ---------------------------------------------------------------- 1 分ごとの様子

    /// <summary>プロセスの様子 (ハンドル・スレッド・メモリ・GC・スレッドプール)。</summary>
    public static string ProcessLine()
    {
        try
        {
            using var process = Process.GetCurrentProcess();
            var gc = GC.GetGCMemoryInfo();
            ThreadPool.GetAvailableThreads(out var workers, out var io);
            ThreadPool.GetMaxThreads(out var maxWorkers, out var maxIo);
            return string.Create(CultureInfo.InvariantCulture,
                $"[様子] プロセス: ハンドル {process.HandleCount}、スレッド {process.Threads.Count}、Private Bytes {Bytes(process.PrivateMemorySize64)}、"
                + $"作業セット {Bytes(process.WorkingSet64)}、GC ヒープ {Bytes(gc.HeapSizeBytes)} (使用中 {Bytes(GC.GetTotalMemory(false))}、断片化 {Bytes(gc.FragmentedBytes)})、"
                + $"GC 回数 0:{GC.CollectionCount(0)} 1:{GC.CollectionCount(1)} 2:{GC.CollectionCount(2)}、"
                + $"スレッドプール {ThreadPool.ThreadCount} (働き手の空き {workers}/{maxWorkers}、待ち {ThreadPool.PendingWorkItemCount})、"
                + $"CPU 時間 {Span(process.TotalProcessorTime)}、起動から {Span(DiagnosticLog.Uptime)}");
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            return $"[様子] プロセス: 読めません ({ex.Message})";
        }
    }

    /// <summary>状態の主な値を、人が読める 1 行にする。</summary>
    public static string StatusLine(WatcherStatus s, DateTime nowUtc)
    {
        var c = s.Counts;
        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture, $"[様子] 状態 {s.State}");
        if (!string.IsNullOrEmpty(s.Detail))
        {
            text.Append(CultureInfo.InvariantCulture, $" ({s.Detail})");
        }

        text.Append(CultureInfo.InvariantCulture,
            $"、件数 取得済 {c.Completed:N0} / 差し替え待ち {c.Unpublished:N0} / 未取得 {c.NotFetched:N0} / 照合待ち {c.VerificationPending:N0} / 要確認 {c.NeedsAttention:N0} (合計 {c.Tracked:N0}、サーバー {c.RemoteCountAtLastScan:N0})");
        text.Append(CultureInfo.InvariantCulture,
            $"、待ち行列 安定待ち {c.Stabilizing:N0}・転送待ち {c.Queued:N0}・転送中 {c.Downloading:N0}・再試行待ち {c.RetryWait:N0}、最長の転送待ち {Span(s.LongestQueueWait)} (新着 {Span(s.LongestLiveQueueWait)})");
        text.Append(CultureInfo.InvariantCulture,
            $"、最後のサーバー確認 {Ago(s.LastSuccessfulScanUtc, nowUtc)}、最後の新着保存 {Ago(s.LastNewArrivalSavedUtc, nowUtc)} (新着 {s.NewArrivalsSaved:N0} 件)");
        text.Append(CultureInfo.InvariantCulture,
            $"、走査 {(s.LastScanDuration is { } d ? Span(d) : "なし")} (間隔 {(s.ActualScanInterval is { } i ? Span(i) : "なし")}、先行発行 {(s.PipelinedListing switch { true => "あり", false => "なし", _ => "不明" })})");
        text.Append(CultureInfo.InvariantCulture,
            $"、接続 {s.ConnectionCount} 本{(s.SharedConnection ? " (監視と転送を 1 本で)" : string.Empty)}、転送 {s.EffectiveTransferConcurrency} 件同時・応答待ち {Span(s.TransferOperationTimeout)}"
            + $"、速さ {s.BytesPerSecond / 1e6:F1} MB/s、取得 {s.FilesDownloaded:N0} 件 {Bytes(s.TotalBytes)}、失敗 {s.Errors:N0}");
        text.Append(CultureInfo.InvariantCulture,
            $"、見張り 最長 {Activity(s.LongestIdle)}・止まり {Activity(s.Stalled)}");
        if (s.TransferThrottleNote is { } throttle)
        {
            text.Append("、転送の控え ").Append(throttle);
        }

        if (s.ServerProfile is { } profile)
        {
            text.Append("、").Append(profile);
        }

        if (s.Adjustments.Count > 0)
        {
            text.Append("、自動の調整 ").Append(string.Join(" / ", s.Adjustments));
        }

        if (s.StabilityNote is { } stability)
        {
            text.Append("、安定待ち ").Append(stability);
        }

        if (s.CountsAreStale)
        {
            text.Append("、件数は前回の写し (集計が時間内に戻りませんでした)");
        }

        if (s.UnfinishedNote is { } unfinished)
        {
            text.Append("、終わり待ち ").Append(unfinished);
        }

        if (s.LocalStallNote is { } local)
        {
            text.Append("、保存先 ").Append(local);
        }

        if (s.DiskSpaceLow)
        {
            text.Append("、保存先の空きが少ない");
        }

        return text.ToString();
    }

    /// <summary>状態の全項目の JSON (1 行)。</summary>
    public static string StatusJsonLine(WatcherStatus s) => "[状態の全項目] " + ToJson(s, indented: false);

    /// <summary>状態の全項目の JSON。</summary>
    public static string ToJson(WatcherStatus? s, bool indented)
    {
        try
        {
            return JsonSerializer.Serialize(s, indented ? StatusJsonIndented : StatusJson);
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException or JsonException)
        {
            return $"{{\"error\":\"状態を JSON にできません: {JsonEncodedText.Encode(ex.Message)}\"}}";
        }
    }

    private static string Activity(ActivitySnapshot? a) =>
        a is null ? "なし" : $"「{a.StageText}」{Span(a.SinceProgress)} 進まず ({a.Connection}{(a.Subject is null ? string.Empty : "、" + a.Subject)}、{a.Bytes:N0} バイト)";

    // ---------------------------------------------------------------- 書式

    public static string Time(DateTime utc)
    {
        var local = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), TimeZoneInfo.Local);
        return new DateTimeOffset(local, TimeZoneInfo.Local.GetUtcOffset(local)).ToString("yyyy-MM-dd HH:mm:ss.fff zzz", CultureInfo.InvariantCulture);
    }

    private static string Ago(DateTime? utc, DateTime nowUtc) =>
        utc is { } t ? $"{Time(t)} ({Span(nowUtc - t)} 前)" : "なし";

    public static string Span(TimeSpan t) =>
        t.TotalSeconds < 0 ? "-" + Span(t.Negate())
        : t.TotalSeconds < 120 ? t.TotalSeconds.ToString("F1", CultureInfo.InvariantCulture) + " 秒"
        : t.TotalHours < 2 ? t.TotalMinutes.ToString("F1", CultureInfo.InvariantCulture) + " 分"
        : t.TotalHours.ToString("F1", CultureInfo.InvariantCulture) + " 時間";

    private static string Offset(TimeSpan offset) =>
        (offset < TimeSpan.Zero ? "-" : "+") + offset.Duration().ToString(@"hh\:mm", CultureInfo.InvariantCulture);

    public static string Bytes(long bytes) =>
        bytes >= 1L << 30 ? (bytes / (double)(1L << 30)).ToString("F2", CultureInfo.InvariantCulture) + " GB"
        : bytes >= 1L << 20 ? (bytes / (double)(1L << 20)).ToString("F1", CultureInfo.InvariantCulture) + " MB"
        : bytes >= 1L << 10 ? (bytes / 1024.0).ToString("F1", CultureInfo.InvariantCulture) + " KB"
        : bytes.ToString(CultureInfo.InvariantCulture) + " B";

    private static string SafeGet(Func<string> get, string fallback)
    {
        try
        {
            return get();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return fallback;
        }
    }

    /// <summary>そのフォルダのあるドライブの空き (UNC のパスでもよい)。フォルダがまだ無ければ、在る所まで上る。</summary>
    public static string FreeSpace(string path)
    {
        try
        {
            var probe = Path.GetFullPath(path);
            while (!System.IO.Directory.Exists(probe) && Path.GetDirectoryName(probe) is { } parent && parent != probe)
            {
                probe = parent;
            }

            if (OperatingSystem.IsWindows() && GetDiskFreeSpaceEx(probe.EndsWith('\\') ? probe : probe + "\\", out var free, out var total, out _))
            {
                return $"空き {Bytes((long)free)} / 全体 {Bytes((long)total)}";
            }

            var drive = new DriveInfo(Path.GetPathRoot(probe)!);
            return $"空き {Bytes(drive.AvailableFreeSpace)} / 全体 {Bytes(drive.TotalSize)}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            return $"空きを読めません: {ex.Message}";
        }
    }

    [DllImport("kernel32.dll", EntryPoint = "GetDiskFreeSpaceExW", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceEx(string directory, out ulong freeBytesAvailable, out ulong totalBytes, out ulong totalFreeBytes);

    /// <summary>Windows の製品名と版 (例: Windows 11 Pro 25H2、ビルド 26300.1234)。</summary>
    private static string WindowsVersion()
    {
        if (!OperatingSystem.IsWindows())
        {
            return Environment.OSVersion.VersionString;
        }

        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            if (key is null)
            {
                return Environment.OSVersion.VersionString;
            }

            var product = key.GetValue("ProductName") as string ?? "Windows";
            var build = key.GetValue("CurrentBuildNumber") as string ?? key.GetValue("CurrentBuild") as string ?? "?";
            if (int.TryParse(build, CultureInfo.InvariantCulture, out var number) && number >= 22000)
            {
                // Windows 11 でも、レジストリの製品名は「Windows 10」のままのことがある。
                product = product.Replace("Windows 10", "Windows 11", StringComparison.Ordinal);
            }

            var display = key.GetValue("DisplayVersion") as string;
            var ubr = key.GetValue("UBR") is int u ? "." + u.ToString(CultureInfo.InvariantCulture) : string.Empty;
            return $"{product}{(display is null ? string.Empty : " " + display)}、ビルド {build}{ubr}";
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return Environment.OSVersion.VersionString;
        }
    }
}
