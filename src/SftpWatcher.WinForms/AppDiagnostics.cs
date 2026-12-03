using System.Text.Json;
using System.Text.Json.Nodes;
using SftpWatcher.Core;

namespace SftpWatcher.WinForms;

/// <summary>
/// アプリの詳しいログ (<see cref="DiagnosticLog"/>) の始末: 起動のときに始めて見出しを書き、予期しない例外と SSH.NET の記録をつなぐ。
/// 監視の開始の見出しと、設定の写し (秘密を除く) もここで作る。
/// </summary>
internal static class AppDiagnostics
{
    public const string Source = "見出し";

    /// <summary>このアプリの版・コミット・ビルドの日時。</summary>
    public static BuildInfo Build { get; } = BuildInfo.From(typeof(AppDiagnostics).Assembly);

    /// <summary>詳しいログを始め、起動の見出しを書く。SSH.NET の記録もここへ流す。</summary>
    public static DiagnosticLog Start(string logDirectory, string settingsPath)
    {
        var log = DiagnosticLog.Open(logDirectory);
        DiagnosticLog.Shared = log;
        SshNetLogging.Attach(log);
        WriteStartup(log, logDirectory, settingsPath);
        return log;
    }

    /// <summary>起動の見出しを書く (exe の SHA-256 は、起動を遅らせないよう裏で求めて足す)。</summary>
    public static void WriteStartup(DiagnosticLog log, string logDirectory, string settingsPath)
    {
        log.WriteBlock(Source, DiagnosticReport.Startup(Build, logDirectory, SettingsFileLines("[起動]", settingsPath)), DiagnosticReport.StartupKey);
        _ = Task.Run(() => log.AppendToPreamble(DiagnosticReport.StartupKey, Source, DiagnosticReport.ExeHashLine()));
    }

    /// <summary>設定ファイルの中身を、秘密を除いて、項目ごとの行にする。</summary>
    public static List<string> SettingsFileLines(string prefix, string settingsPath)
    {
        var lines = new List<string>();
        try
        {
            var info = new FileInfo(settingsPath);
            if (!info.Exists)
            {
                lines.Add($"{prefix} 設定ファイル: {settingsPath} (まだありません)");
                return lines;
            }

            lines.Add($"{prefix} 設定ファイル: {settingsPath} ({info.Length:N0} バイト、更新 {DiagnosticReport.Time(info.LastWriteTimeUtc)})");
            lines.AddRange(SettingsJsonLines(prefix, File.ReadAllText(settingsPath)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            lines.Add($"{prefix} 設定ファイル: {settingsPath} を読めません ({ex.Message})");
        }

        return lines;
    }

    /// <summary>設定 (JSON の文字列) を、秘密を除いて、項目ごとの行にする。</summary>
    public static IEnumerable<string> SettingsLines(string prefix, AppSettings settings) => SettingsJsonLines(prefix, settings.ToJson());

    private static IEnumerable<string> SettingsJsonLines(string prefix, string json)
    {
        if (RedactSettings(json) is not JsonObject root)
        {
            return [$"{prefix} 設定: JSON として読めません (壊れているか、形式が違います)"];
        }

        return root.Select(p => $"{prefix} 設定 {p.Key} = {p.Value?.ToJsonString(Compact) ?? "null"}");
    }

    private static readonly JsonSerializerOptions Compact = new()
    {
        WriteIndented = false,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly JsonSerializerOptions Indented = new(Compact) { WriteIndented = true };

    /// <summary>秘密を残しておいてよい項目 (名前に「Password」を含むが、秘密ではない)。</summary>
    private static readonly HashSet<string> KeepNames = new(StringComparer.Ordinal) { "SavePassword", "PasswordTarget" };

    public const string Removed = "(除外)";

    /// <summary>
    /// 設定ファイルの JSON から、秘密 (DPAPI で暗号化したパスワード、パスフレーズ、答えなど) を除く。読めなければ null。
    /// 除くのは、名前が秘密らしい項目の文字列・配列・入れ子の値 (はい/いいえや数は残す)。覚えた質問文は残す (答えは入っていない)。
    /// </summary>
    public static JsonNode? RedactSettings(string json)
    {
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(json);
        }
        catch (JsonException)
        {
            return null;
        }

        Redact(root);
        return root;
    }

    /// <summary>設定ファイルの、秘密を除いた写し (字下げした JSON)。読めなければ null。</summary>
    public static string? RedactedSettingsText(string json) => RedactSettings(json)?.ToJsonString(Indented);

    private static void Redact(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var name in obj.Select(p => p.Key).ToList())
                {
                    var value = obj[name];
                    if (!KeepNames.Contains(name) && DiagnosticReport.IsSecretName(name)
                        && value is not null && value.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False or JsonValueKind.Number or JsonValueKind.Null))
                    {
                        obj[name] = Removed;
                        continue;
                    }

                    Redact(value);
                }

                break;
            case JsonArray array:
                foreach (var item in array)
                {
                    Redact(item);
                }

                break;
        }
    }

    /// <summary>監視の開始の見出しに足す行 (どの設定で、再開か)。</summary>
    public static List<string> RunExtra(AppSettings source, bool resume, string? previousRunId)
    {
        var lines = new List<string>
        {
            $"[監視の開始] 種類: {(resume ? "前回の Run (または止めた Run) の再開" : "新しい Run")}、前回の Run の記録の番号 {previousRunId ?? "なし"}、"
                + $"アプリ {Build.Short}、取得元のフォルダを分ける {(source.LocalSubfolder ? "はい" : "いいえ")}",
        };
        lines.AddRange(SettingsLines("[監視の開始]", source));
        return lines;
    }

    /// <summary>画面の拡大率と画面の数 (起動の見出しに足す)。</summary>
    public static string ScreenLine(int deviceDpi)
    {
        var screens = Screen.AllScreens;
        var primary = Screen.PrimaryScreen;
        return $"[起動] 画面: この窓の拡大率 {deviceDpi * 100 / 96}% ({deviceDpi} dpi)、画面 {screens.Length} 枚、主画面 {primary?.Bounds.Width}x{primary?.Bounds.Height} "
            + $"(作業領域 {primary?.WorkingArea.Width}x{primary?.WorkingArea.Height})、"
            + string.Join(" / ", screens.Select(s => $"{s.DeviceName} {s.Bounds.Width}x{s.Bounds.Height}@{s.Bounds.X},{s.Bounds.Y}"));
    }
}
