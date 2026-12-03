using SftpWatcher.Core;

namespace SftpWatcher.Benchmark;

/// <summary>
/// 開発用: 認証の質問 (ワンタイムコードなど) に、環境変数に書いた答えで応じる。人が質問画面で答えるのを模擬する。
/// </summary>
/// <remarks>
/// 環境変数 <c>SFTPW_ANSWERS</c> に、<c>;;</c> 区切りで並べる:
/// <list type="bullet">
/// <item><c>質問文の一部=&gt;答え</c> — 質問文にその文字列が含まれていたら、何度でもその答えを返す。</item>
/// <item><c>質問文の一部=1&gt;答え</c> — 1 回だけ返す (使い捨てのコード)。同じ一部を複数書けば、書いた順に 1 つずつ使う。</item>
/// <item><c>質問文の一部=wait&gt;秒数</c> — 答えずに、その秒数 (または取り下げの合図) まで待って、取り消す (人が席にいない場合の模擬。1 回だけ)。</item>
/// <item><c>質問文の一部=slow&gt;秒数:答え</c> — その秒数だけ考えてから答える (1 回だけ)。</item>
/// </list>
/// 合うものが無い (使い切った) ときは、取り消し (null) を返す。答えそのものは、どこにも出力しない。
/// </remarks>
public sealed class ScriptedAnswers
{
    private readonly object _gate = new();
    private readonly List<Entry> _entries = [];
    private int _asked;

    private ScriptedAnswers()
    {
    }

    /// <summary>尋ねられた質問の数。</summary>
    public int Asked
    {
        get
        {
            lock (_gate)
            {
                return _asked;
            }
        }
    }

    public static ScriptedAnswers? FromEnvironment()
    {
        var text = Environment.GetEnvironmentVariable("SFTPW_ANSWERS");
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        var answers = new ScriptedAnswers();
        foreach (var item in text.Split(";;", StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var (marker, mode) in new[] { ("=1>", Mode.Once), ("=wait>", Mode.Wait), ("=slow>", Mode.Slow), ("=>", Mode.Always) })
            {
                var at = item.IndexOf(marker, StringComparison.Ordinal);
                if (at > 0)
                {
                    answers._entries.Add(new Entry(item[..at], item[(at + marker.Length)..], mode));
                    DiagnosticSecrets.Register(item[(at + marker.Length)..]); // 答えは、詳しいログで伏せる
                    break;
                }
            }
        }

        return answers;
    }

    public string? Answer(InteractivePrompt prompt)
    {
        Entry? chosen;
        int number;
        lock (_gate)
        {
            number = ++_asked;
            chosen = _entries.FirstOrDefault(e => !e.Used && prompt.Request.Contains(e.Pattern, StringComparison.OrdinalIgnoreCase));
            if (chosen is { Mode: Mode.Once or Mode.Slow or Mode.Wait })
            {
                chosen.Used = true;
            }
        }

        var head = $"[質問 {number}] 「{prompt.Request.Trim()}」 種類={prompt.Kind} ({prompt.Index}/{prompt.Count})"
            + (string.IsNullOrWhiteSpace(prompt.Instruction) ? string.Empty : $" 説明=「{prompt.Instruction.ReplaceLineEndings(" ")}」")
            + (prompt.SavedPasswordWasRejected ? " [設定のパスワードは通らなかった]" : string.Empty)
            + (prompt.SavedPasswordNotResentAfterCombinedFailure ? " [設定のパスワードはほかの答えと一緒に通らず、送り直していない]" : string.Empty)
            + (prompt.PreviousAnswerRejected ? " [前に入力した答えは通らなかった]" : string.Empty)
            + (prompt.Earlier.Count > 0 ? $" 先に済んだ質問=[{string.Join(", ", prompt.Earlier.Select(e => $"{e.Question}:{e.Answer}"))}]" : string.Empty);
        if (chosen is null)
        {
            Console.WriteLine(head + " → 答えを持っていない (取り消し)");
            return null;
        }

        if (chosen.Mode == Mode.Wait)
        {
            Console.WriteLine(head + $" → 答えずに {chosen.Value} 秒待つ");
            var seconds = double.Parse(chosen.Value, System.Globalization.CultureInfo.InvariantCulture);
            prompt.CancellationToken.WaitHandle.WaitOne(TimeSpan.FromSeconds(seconds));
            Console.WriteLine($"[質問 {number}] {(prompt.CancellationToken.IsCancellationRequested ? "取り下げの合図を受けた" : "待ち終えた")} (取り消し)");
            return null;
        }

        if (chosen.Mode == Mode.Slow)
        {
            var colon = chosen.Value.IndexOf(':');
            var seconds = double.Parse(chosen.Value[..colon], System.Globalization.CultureInfo.InvariantCulture);
            Console.WriteLine(head + $" → {seconds} 秒考えてから答える");
            if (prompt.CancellationToken.WaitHandle.WaitOne(TimeSpan.FromSeconds(seconds)))
            {
                Console.WriteLine($"[質問 {number}] 考えている間に取り下げの合図を受けた (取り消し)");
                return null;
            }

            Console.WriteLine($"[質問 {number}] 回答した");
            return chosen.Value[(colon + 1)..];
        }

        Console.WriteLine(head + " → 回答した");
        return chosen.Value;
    }

    public static void Notice(AuthenticationNotice notice) =>
        Console.WriteLine($"[お知らせ{(notice.IsBanner ? " (バナー)" : string.Empty)}] {notice.Text.ReplaceLineEndings(" ")}");

    private enum Mode
    {
        Always,
        Once,
        Wait,
        Slow,
    }

    private sealed class Entry(string pattern, string value, Mode mode)
    {
        public string Pattern { get; } = pattern;

        public string Value { get; } = value;

        public Mode Mode { get; } = mode;

        public bool Used { get; set; }
    }
}
