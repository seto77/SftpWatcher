using System.Globalization;
using System.IO.Compression;
using System.Text;
using SftpWatcher.Core;

namespace SftpWatcher.WinForms;

/// <summary>[ログをまとめる] で 1 つの zip に入れる材料 (画面のスレッドで集める。重い読み書きは <see cref="LogBundle.Create"/> が裏で行う)。</summary>
internal sealed record LogBundleInput
{
    /// <summary>ログの置き場所 (詳しいログ・お知らせのログ・crash.log)。</summary>
    public required string LogDirectory { get; init; }

    public required string SettingsPath { get; init; }

    /// <summary>前回の Run の記録のファイル。</summary>
    public string? RecordPath { get; init; }

    /// <summary>いまの状態の全項目 (JSON)。監視していなければ null。</summary>
    public string? StatusJson { get; init; }

    /// <summary>切り戻しの情報 (画面の [WinSCP に戻すための情報をコピー] と同じ文)。</summary>
    public string? Handover { get; init; }

    /// <summary>画面に出ていた内容 ([詳細・ログ] の詳しい数字)。</summary>
    public string? ScreenText { get; init; }

    /// <summary>保存先 (実際に使っている、または前回の Run の保存先)。決まっていなければ空。</summary>
    public string LocalDirectory { get; init; } = string.Empty;

    /// <summary>zip を置くフォルダ (ふだんはデスクトップ)。</summary>
    public required string OutputDirectory { get; init; }

    /// <summary>画面に出ている版の情報や、知らせの全文など (MANIFEST の頭に書く)。</summary>
    public IReadOnlyList<string> Notes { get; init; } = [];

    /// <summary>詳しいログ (まとめる前に、書き残しを書き出させる)。</summary>
    public DiagnosticLog? Detail { get; init; }

    public DateTime NowLocal { get; init; } = DateTime.Now;
}

/// <summary>
/// 困ったときに、ログと記録を 1 つの zip にまとめる。開発者が、この zip だけで何が起きたかを組み立て直せるように。
/// </summary>
/// <remarks>
/// 入れるもの: 詳しいログ (直近の 3 日分、ただし合計 200 MB まで、新しい方から)、お知らせのログ、crash.log、
/// 設定 (秘密を除いた写し)、前回の Run の記録、いまの状態の全項目、切り戻しの情報、
/// 保存先の <c>.sftpwatcher</c> の記録 (持ち主・履歴の末尾・訂正の一覧・差し替えの記録・作業中の印、pending と replaced は名前と大きさの一覧だけ)、
/// 保存先の画像の件数と合計の大きさ、中身の一覧 (MANIFEST.txt)。画像の中身は入れない。
/// 文字のファイルは、入れる直前に、登録した秘密 (<see cref="DiagnosticSecrets"/>) を伏せる。
/// 保存先に届かない (ドライブが外れた・固まった) ときは、待ちすぎずに、取れるものだけで作る。
/// </remarks>
internal static class LogBundle
{
    public static readonly TimeSpan DetailAge = TimeSpan.FromDays(3);
    public const long DetailBytes = 200L * 1024 * 1024;
    public const int HistoryTailLines = 5000;

    /// <summary>保存先を読む処理に、これ以上は待たない (固まった保存先で、まとめる処理が終わらなくならないように)。</summary>
    public static readonly TimeSpan DestinationTimeout = TimeSpan.FromSeconds(60);

    /// <summary>zip の名前 (例: <c>SftpWatcher-ログ-20261126-143005.zip</c>)。</summary>
    public static string FileName(DateTime local) =>
        string.Create(CultureInfo.InvariantCulture, $"SftpWatcher-ログ-{local:yyyyMMdd-HHmmss}.zip");

    /// <summary>zip を作る。作ったファイルのパスを返す。</summary>
    public static string Create(LogBundleInput input, IProgress<string>? progress = null, long detailBytes = DetailBytes, TimeSpan? destinationTimeout = null)
    {
        progress?.Report("詳しいログを書き出しています…");
        input.Detail?.Flush(TimeSpan.FromSeconds(3));

        Directory.CreateDirectory(input.OutputDirectory);
        var path = Path.Combine(input.OutputDirectory, FileName(input.NowLocal));
        for (var i = 2; File.Exists(path); i++)
        {
            path = Path.Combine(input.OutputDirectory, Path.GetFileNameWithoutExtension(FileName(input.NowLocal)) + $"-{i}.zip");
        }

        var partial = path + ".part";
        var manifest = new Manifest();
        try
        {
            using (var zip = new ZipArchive(new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None), ZipArchiveMode.Create))
            {
                AddLogs(zip, input, manifest, progress, detailBytes);
                progress?.Report("設定と記録を入れています…");
                AddSettings(zip, input, manifest);
                AddRecord(zip, input, manifest);
                AddText(zip, manifest, "status.json", input.StatusJson ?? "監視していません (この起動では、まだ監視を始めていません)。", "いまの状態の全項目");
                AddText(zip, manifest, "handover.txt", input.Handover ?? "(WinSCP に戻すための情報はありません)", "WinSCP に戻すための情報 (画面の [WinSCP に戻すための情報をコピー] と同じ)");
                if (input.ScreenText is { } screen)
                {
                    AddText(zip, manifest, "screen.txt", screen, "画面に出ていた内容 ([詳細・ログ] の詳しい数字)");
                }
                progress?.Report("保存先の記録を読んでいます…");
                AddDestination(zip, input, manifest, destinationTimeout ?? DestinationTimeout);
                AddText(zip, manifest, "MANIFEST.txt", manifest.Render(input), null);
            }

            File.Move(partial, path);
            return path;
        }
        catch
        {
            TryDelete(partial);
            throw;
        }
    }

    // ---------------------------------------------------------------- ログ

    private static void AddLogs(ZipArchive zip, LogBundleInput input, Manifest manifest, IProgress<string>? progress, long detailBytes)
    {
        var files = DiagnosticLog.ListFiles(input.LogDirectory);
        long total = 0;
        var cutoff = input.NowLocal - DetailAge;
        var skipped = 0;
        var taken = 0;
        foreach (var file in files)
        {
            var recent = file.LastWriteTime >= cutoff || taken == 0;
            if (!recent || total + file.Length > detailBytes)
            {
                skipped++;
                continue;
            }

            progress?.Report($"詳しいログを入れています… ({taken + 1} / {files.Count})");
            if (AddTextFile(zip, manifest, "logs/" + file.Name, file.FullName, "詳しいログ"))
            {
                total += file.Length;
                taken++;
            }
        }

        if (files.Count == 0)
        {
            manifest.Note($"詳しいログ: {input.LogDirectory} にありません。");
        }
        else
        {
            manifest.Note($"詳しいログ: {files.Count} ファイルのうち {taken} ファイル ({DiagnosticReport.Bytes(total)}) を入れました"
                + (skipped > 0 ? $"。{skipped} ファイルは、3 日より古いか 200 MB を超えるので入れていません" : string.Empty) + "。");
        }

        try
        {
            foreach (var notice in Directory.EnumerateFiles(input.LogDirectory, "sftpwatcher*.log").Order(StringComparer.OrdinalIgnoreCase))
            {
                AddTextFile(zip, manifest, "logs/" + Path.GetFileName(notice), notice, "お知らせのログ");
            }

            var crash = Path.Combine(input.LogDirectory, "crash.log");
            if (File.Exists(crash))
            {
                AddTextFile(zip, manifest, "logs/crash.log", crash, "予期しないエラーの記録");
            }
            else
            {
                manifest.Note("crash.log: ありません (予期しないエラーは記録されていません)。");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            manifest.Note($"ログの置き場所を読めません: {ex.Message}");
        }
    }

    // ---------------------------------------------------------------- 設定と記録

    private static void AddSettings(ZipArchive zip, LogBundleInput input, Manifest manifest)
    {
        try
        {
            if (!File.Exists(input.SettingsPath))
            {
                manifest.Note($"設定ファイル: {input.SettingsPath} はありません。");
                return;
            }

            var redacted = AppDiagnostics.RedactedSettingsText(File.ReadAllText(input.SettingsPath));
            if (redacted is null)
            {
                // 壊れていて読めない。秘密を確実に除けないので、中身は入れない。
                manifest.Note($"設定ファイル: {input.SettingsPath} は JSON として読めないので、中身は入れていません。");
                return;
            }

            AddText(zip, manifest, "settings.redacted.json", redacted, $"設定 ({input.SettingsPath}) の写し。パスワード (暗号化した値) などの秘密は「{AppDiagnostics.Removed}」に置き換えた");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            manifest.Note($"設定ファイルを読めません: {ex.Message}");
        }
    }

    private static void AddRecord(ZipArchive zip, LogBundleInput input, Manifest manifest)
    {
        if (input.RecordPath is not { } record)
        {
            return;
        }

        if (File.Exists(record))
        {
            AddTextFile(zip, manifest, "runtime.json", record, "前回の Run の記録");
        }
        else
        {
            manifest.Note($"前回の Run の記録: {record} はありません。");
        }
    }

    // ---------------------------------------------------------------- 保存先

    private static void AddDestination(ZipArchive zip, LogBundleInput input, Manifest manifest, TimeSpan timeout)
    {
        if (input.LocalDirectory.Length == 0)
        {
            manifest.Note("保存先: 決まっていません (設定されていません)。");
            return;
        }

        // 保存先は、外れていたり固まっていたりすることがある。別のスレッドで読み、待ちすぎない (zip には、読めた分だけ入れる)。
        var collected = new DestinationRecords(input.LocalDirectory);
        var reading = Task.Run(collected.Read);
        if (!reading.Wait(timeout))
        {
            manifest.Note($"保存先: {input.LocalDirectory} が {timeout.TotalSeconds:F0} 秒のうちに応えなかったので、読めた所までを入れました。");
        }

        foreach (var (name, text, what) in collected.Take())
        {
            AddText(zip, manifest, "destination/" + name, text, what);
        }
    }

    /// <summary>保存先の記録を、メモリーに集める (zip へ書くのは呼び出し側。こちらが固まっても、zip は作れる)。</summary>
    private sealed class DestinationRecords(string directory)
    {
        private readonly object _gate = new();
        private readonly List<(string Name, string Text, string What)> _items = [];

        public List<(string Name, string Text, string What)> Take()
        {
            lock (_gate)
            {
                return [.. _items];
            }
        }

        private void Add(string name, string text, string what)
        {
            lock (_gate)
            {
                _items.Add((name, text, what));
            }
        }

        public void Read()
        {
            var summary = new StringBuilder();
            summary.AppendLine($"保存先: {directory}");
            try
            {
                if (!Directory.Exists(directory))
                {
                    summary.AppendLine("保存先のフォルダが見つかりません (ドライブが外れている、名前が変わった、など)。");
                    Add("summary.txt", summary.ToString(), "保存先のまとめ");
                    return;
                }

                // 画像 (保存先の直下のファイル) の件数と合計の大きさ。中身は読まない。
                long count = 0;
                long bytes = 0;
                var byExtension = new SortedDictionary<string, (long Count, long Bytes)>(StringComparer.OrdinalIgnoreCase);
                foreach (var file in new DirectoryInfo(directory).EnumerateFiles())
                {
                    count++;
                    bytes += file.Length;
                    var extension = file.Extension.Length == 0 ? "(拡張子なし)" : file.Extension;
                    var (c, b) = byExtension.GetValueOrDefault(extension);
                    byExtension[extension] = (c + 1, b + file.Length);
                }

                summary.AppendLine($"保存先の直下のファイル: {count:N0} 件、合計 {bytes:N0} バイト ({DiagnosticReport.Bytes(bytes)})");
                foreach (var (extension, (c, b)) in byExtension)
                {
                    summary.AppendLine($"  {extension}: {c:N0} 件、{b:N0} バイト");
                }

                summary.AppendLine("保存先の直下のフォルダ: " + string.Join(", ", new DirectoryInfo(directory).EnumerateDirectories().Select(d => d.Name)));
                Add("summary.txt", summary.ToString(), "保存先のまとめ (画像の件数と大きさ)");
                summary.Clear();

                var state = Path.Combine(directory, LocalFileStore.StateDirectoryName);
                if (!Directory.Exists(state))
                {
                    Add("state.txt", $"{state} はありません (このアプリが、まだ使っていない保存先)。\r\n", "保存先の記録の一覧");
                    return;
                }

                ReadState(state);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                summary.AppendLine($"保存先を読めません: {ex.GetType().Name}: {ex.Message}");
                Add("error.txt", summary.ToString(), "保存先を読めなかった理由");
            }
        }

        private void ReadState(string state)
        {
            var listing = new StringBuilder();
            listing.AppendLine($"{state} の中身 (名前・大きさ・更新日時):");
            foreach (var entry in new DirectoryInfo(state).EnumerateFileSystemInfos().OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase))
            {
                listing.AppendLine(entry is FileInfo f
                    ? $"  {f.Name}\t{f.Length:N0} バイト\t{DiagnosticReport.Time(f.LastWriteTimeUtc)}"
                    : $"  {entry.Name}\\\t(フォルダ、{SafeCount(entry.FullName):N0} 件)\t{DiagnosticReport.Time(entry.LastWriteTimeUtc)}");
            }

            listing.AppendLine($"作業中の印 (running): {(File.Exists(Path.Combine(state, "running")) ? "あり (監視中か、前回は止めずに終わった)" : "なし")}");
            Add("state.txt", listing.ToString(), "保存先の記録の一覧");

            foreach (var name in new[] { LocalFileStore.OwnerFileName, LocalFileStore.CorrectionsFileName, "running" })
            {
                var path = Path.Combine(state, name);
                if (File.Exists(path))
                {
                    Add(name, ReadShared(path), name == "running" ? "作業中の印の中身" : name == LocalFileStore.OwnerFileName ? "保存先の持ち主の記録" : "訂正の一覧");
                }
            }

            foreach (var history in Directory.EnumerateFiles(state, "history-*.tsv").Order(StringComparer.OrdinalIgnoreCase))
            {
                var (tail, lines, size) = Tail(history, HistoryTailLines);
                Add(Path.GetFileNameWithoutExtension(history) + ".tail.tsv",
                    $"# {Path.GetFileName(history)}: 全体 {lines:N0} 行、{size:N0} バイト。ここには末尾の {Math.Min(lines, HistoryTailLines):N0} 行。\n" + tail,
                    $"取得の履歴の末尾 ({HistoryTailLines:N0} 行まで)");
            }

            var journals = new StringBuilder();
            var journalCount = 0;
            foreach (var journal in Directory.EnumerateFiles(state, "*.journal").Order(StringComparer.OrdinalIgnoreCase))
            {
                journalCount++;
                var info = new FileInfo(journal);
                journals.AppendLine($"=== {info.Name} ({info.Length:N0} バイト、{DiagnosticReport.Time(info.LastWriteTimeUtc)})");
                journals.AppendLine(ReadShared(journal).TrimEnd());
            }

            Add("journals.txt", journalCount == 0 ? "差し替えの途中の記録 (*.journal) はありません。\r\n" : journals.ToString(), "差し替えの途中の記録 (一覧と中身)");

            foreach (var folder in new[] { "pending", "replaced" })
            {
                Add(folder + ".txt", ListNames(Path.Combine(state, folder)), $"{folder} の名前と大きさの一覧 (中身は入れていない)");
            }
        }

        private static long SafeCount(string folder)
        {
            try
            {
                return Directory.EnumerateFileSystemEntries(folder).LongCount();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return -1;
            }
        }

        private static string ListNames(string folder)
        {
            if (!Directory.Exists(folder))
            {
                return $"{folder} はありません。\r\n";
            }

            var text = new StringBuilder();
            long count = 0;
            long bytes = 0;
            foreach (var file in new DirectoryInfo(folder).EnumerateFiles("*", SearchOption.AllDirectories).OrderBy(f => f.FullName, StringComparer.OrdinalIgnoreCase))
            {
                count++;
                bytes += file.Length;
                text.AppendLine($"{Path.GetRelativePath(folder, file.FullName)}\t{file.Length:N0}\t{DiagnosticReport.Time(file.LastWriteTimeUtc)}");
            }

            return $"# {folder}: {count:N0} 件、合計 {bytes:N0} バイト ({DiagnosticReport.Bytes(bytes)})。列: 名前、大きさ (バイト)、更新日時\r\n" + text;
        }

        /// <summary>ファイルの末尾の行と、全体の行数・大きさ。</summary>
        private static (string Tail, long Lines, long Size) Tail(string path, int keep)
        {
            var queue = new Queue<string>(keep + 1);
            long lines = 0;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            while (reader.ReadLine() is { } line)
            {
                lines++;
                queue.Enqueue(line);
                if (queue.Count > keep)
                {
                    queue.Dequeue();
                }
            }

            return (string.Join("\n", queue) + (queue.Count > 0 ? "\n" : string.Empty), lines, stream.Length);
        }
    }

    // ---------------------------------------------------------------- zip へ書く

    private static string ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private static void AddText(ZipArchive zip, Manifest manifest, string name, string text, string? what)
    {
        var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
        using (var writer = new StreamWriter(entry.Open(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
        {
            writer.Write(DiagnosticSecrets.Scrub(text));
        }

        if (what is not null)
        {
            manifest.Add(name, Encoding.UTF8.GetByteCount(text), what);
        }
    }

    /// <summary>文字のファイルを、1 行ずつ秘密を伏せながら入れる (書いている途中のファイルでも読める)。入れられたら true。</summary>
    private static bool AddTextFile(ZipArchive zip, Manifest manifest, string name, string path, string what)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
            long bytes = 0;
            using (var writer = new StreamWriter(entry.Open(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), 1 << 16))
            {
                while (reader.ReadLine() is { } line)
                {
                    var clean = DiagnosticSecrets.Scrub(line);
                    writer.Write(clean);
                    writer.Write("\r\n");
                    bytes += Encoding.UTF8.GetByteCount(clean) + 2;
                }
            }

            manifest.Add(name, bytes, $"{what} ({path})");
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            manifest.Note($"{path} を読めません: {ex.Message}");
            return false;
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>zip の中身の一覧 (MANIFEST.txt)。</summary>
    private sealed class Manifest
    {
        private readonly List<(string Name, long Bytes, string What)> _entries = [];
        private readonly List<string> _notes = [];

        public void Add(string name, long bytes, string what) => _entries.Add((name, bytes, what));

        public void Note(string text) => _notes.Add(text);

        public string Render(LogBundleInput input)
        {
            var text = new StringBuilder();
            text.AppendLine("SftpWatcher のログの写し (開発者に送るためのもの)");
            text.AppendLine($"作った日時: {DiagnosticReport.Time(input.NowLocal.ToUniversalTime())}");
            text.AppendLine($"アプリ: {AppDiagnostics.Build.Product} {AppDiagnostics.Build.Version}、コミット {AppDiagnostics.Build.Commit}"
                + $"{(AppDiagnostics.Build.Dirty == true ? " (未コミットの変更あり)" : string.Empty)}、プロセス {Environment.ProcessId}、PC {Environment.MachineName}");
            text.AppendLine($"ログの置き場所: {input.LogDirectory}");
            text.AppendLine($"保存先: {(input.LocalDirectory.Length == 0 ? "(未設定)" : input.LocalDirectory)}");
            text.AppendLine("パスワード・サーバーの質問への答え・鍵のパスフレーズ・秘密鍵の中身・画像の中身は入れていません。");
            foreach (var note in input.Notes)
            {
                text.AppendLine(note);
            }

            text.AppendLine();
            text.AppendLine("中身 (名前、大きさ、何か):");
            foreach (var (name, bytes, what) in _entries)
            {
                text.AppendLine($"  {name}\t{bytes:N0} バイト\t{what}");
            }

            text.AppendLine("  MANIFEST.txt\t-\tこの一覧");
            if (_notes.Count > 0)
            {
                text.AppendLine();
                text.AppendLine("備考:");
                foreach (var note in _notes)
                {
                    text.AppendLine("  " + note);
                }
            }

            return text.ToString();
        }
    }
}
