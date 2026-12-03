using System.Diagnostics;
using System.Text.Json.Nodes;
using SftpWatcher.Core;

namespace SftpWatcher.WinForms;

/// <summary>
/// 画面の操作の記録 (現地で原因をすぐに突き止めるため)。利用者の操作・出した確認の画面と選ばれたボタン・設定の変更を、詳しいログに残す。
/// </summary>
/// <remarks>
/// 秘密 (パスワード・パスフレーズ・サーバーの質問への答え) は、値も長さも書かない。設定の変更は、秘密の項目を「変わった」とだけ書く。
/// 画面のログ (お知らせのログ) にも出すのは、利用者が自分でした操作の結果だけ (<see cref="LogLevel.Info"/>)。
/// 確認の画面を出した・閉じた、窓の大きさ、などの細かい記録は <see cref="LogLevel.Debug"/> (詳しいログにだけ残る)。
/// </remarks>
internal static class UiLog
{
    /// <summary>
    /// 確認の画面 (Windows の標準のダイアログ) を出し、出したことと選ばれたボタンを詳しいログに残す。
    /// </summary>
    /// <param name="owner">画面の持ち主。</param>
    /// <param name="page">出す画面。</param>
    /// <param name="log">ログ。</param>
    /// <param name="what">どの確認か (ログに出す名前。例: 「停止の確認」)。</param>
    public static TaskDialogButton Ask(IWin32Window owner, TaskDialogPage page, IWatcherLog log, string what)
    {
        log.Write(LogLevel.Debug, $"確認の画面を出します: {what} 「{OneLine(page.Heading)}」 (ボタン: {string.Join(" / ", page.Buttons.Select(b => "[" + b.Text + "]"))}、既定 [{page.DefaultButton?.Text ?? "-"}])", "UiLog.Ask");
        var watch = Stopwatch.StartNew();
        var chosen = TaskDialog.ShowDialog(owner, page);
        log.Write(LogLevel.Debug, $"確認の画面を閉じました: {what} — {Chosen(chosen)} ({watch.Elapsed.TotalSeconds:F1} 秒)", "UiLog.Ask");
        return chosen;
    }

    /// <summary>選ばれたボタンを、ログに出す言葉にする (× や Esc で閉じたときは、そのことを言う)。</summary>
    public static string Chosen(TaskDialogButton? button) =>
        button is null || button.Equals(TaskDialogButton.Cancel) ?"× または Esc で閉じました" : $"[{button.Text}] が選ばれました";

    /// <summary>名前の一覧を、先頭の数件だけにして並べる (「a.img, b.img, c.img ほか 12 件」)。</summary>
    public static string Names(IReadOnlyCollection<string> names, int shown = 5)
    {
        var head = string.Join(", ", names.Take(shown));
        return names.Count > shown ? $"{head} ほか {names.Count - shown:N0} 件" : head;
    }

    /// <summary>窓の表示の名前 (最小 / 通常 / 通常 + 詳細)。</summary>
    public static string ViewName(bool compact, bool details) => compact ? "最小表示" : details ? "通常表示 + [詳細・ログ]" : "通常表示";

    private static string OneLine(string? text) => (text ?? string.Empty).ReplaceLineEndings(" ");

    // ---------------------------------------------------------------- 設定の変更

    /// <summary>
    /// 設定を保存したときに、変わった項目と前後の値を挙げる。秘密の項目 (暗号化したパスワードなど) は、値を書かずに「変わりました」とだけ。
    /// 暗号化したパスワードとその接続先は、同じ内容でも暗号化のたびに別の文字列になるので、比べない (パスワードの変更は、呼び出し側が別に書く)。
    /// 覚えた質問は、設定画面の [保存] では変わらない (別の経路で書く) ので、比べない。
    /// </summary>
    public static List<string> SettingsChanges(AppSettings before, AppSettings after)
    {
        var changes = new List<string>();
        if (JsonNode.Parse(before.ToJson()) is not JsonObject old || JsonNode.Parse(after.ToJson()) is not JsonObject now
            || AppDiagnostics.RedactSettings(before.ToJson()) is not JsonObject oldShown || AppDiagnostics.RedactSettings(after.ToJson()) is not JsonObject nowShown)
        {
            return changes;
        }

        foreach (var name in old.Select(p => p.Key).Union(now.Select(p => p.Key)))
        {
            if (name is nameof(AppSettings.ProtectedPassword) or nameof(AppSettings.PasswordTarget) or nameof(AppSettings.LearnedPrompts))
            {
                continue;
            }

            var from = old[name]?.ToJsonString() ?? "null";
            var to = now[name]?.ToJsonString() ?? "null";
            if (from == to)
            {
                continue;
            }

            var shownFrom = oldShown[name]?.ToJsonString() ?? "null";
            var shownTo = nowShown[name]?.ToJsonString() ?? "null";
            changes.Add(shownFrom.Contains(AppDiagnostics.Removed, StringComparison.Ordinal) || shownTo.Contains(AppDiagnostics.Removed, StringComparison.Ordinal)
                ? $"{name}: 変わりました (秘密の項目なので、値は書きません)"
                : $"{name}: {Unescape(shownFrom)} → {Unescape(shownTo)}");
        }

        return changes;

        // JSON の書き方 (あ など) のままだと読みにくいので、文字に戻す。
        static string Unescape(string json) => JsonNode.Parse(json) is JsonValue value && value.TryGetValue<string>(out var text) ? $"\"{text}\"" : json;
    }
}
