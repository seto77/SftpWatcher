using System.Globalization;
using System.Text;
using SftpWatcher.Core;
using SftpWatcher.Core.Sftp;

namespace SftpWatcher.Benchmark;

/// <summary>開発用ツールの素朴な引数の解釈 (<c>--name value</c> 形式)。</summary>
public sealed class Args
{
    private readonly Dictionary<string, string> _values = new(StringComparer.OrdinalIgnoreCase);

    public Args(string[] args)
    {
        Command = args.Length > 0 && !args[0].StartsWith("--", StringComparison.Ordinal) ? args[0] : "help";
        for (var i = Command == "help" ? 0 : 1; i < args.Length; i++)
        {
            if (!args[i].StartsWith("--", StringComparison.Ordinal))
            {
                continue;
            }

            var key = args[i][2..];
            var hasValue = i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal);
            _values[key] = hasValue ? args[++i] : "true";
        }
    }

    public string Command { get; }

    public bool Has(string key) => _values.ContainsKey(key);

    public string? Get(string key) => _values.GetValueOrDefault(key) ?? Environment.GetEnvironmentVariable("SFTPW_" + key.Replace('-', '_').ToUpperInvariant());

    public string Require(string key) => Get(key) ?? throw new ArgumentException($"--{key} が必要です (環境変数 SFTPW_{key.Replace('-', '_').ToUpperInvariant()} でも可)。");

    public int Int(string key, int fallback) => Get(key) is { } v ? int.Parse(v, CultureInfo.InvariantCulture) : fallback;

    public double Double(string key, double fallback) => Get(key) is { } v ? double.Parse(v, CultureInfo.InvariantCulture) : fallback;

    public int[] IntList(string key, params int[] fallback) =>
        Get(key) is { } v ? [.. v.Split(',').Select(s => int.Parse(s, CultureInfo.InvariantCulture))] : fallback;

    /// <summary>
    /// 転送の順序。既定はアプリと同じ「古いものから」(2026-11-26 の作者の決定)。--newest-first で「新しいものを優先」を測る。
    /// --oldest-first は既定と同じ (前からの書き方を受け付ける)。<see cref="WatchOptions"/> を組み立てるコマンドは、どれもここで読む。
    /// </summary>
    public TransferOrder TransferOrder() => Has("newest-first") ? Core.TransferOrder.NewestFirst : Core.TransferOrder.OldestFirst;

    /// <summary>接続の設定を引数・環境変数から組み立てる。パスワードは環境変数 SFTPW_PASSWORD から読むのを勧める。</summary>
    public ConnectionSettings Connection(int? portOverride = null, string? hostOverride = null)
    {
        var fingerprints = Get("hostkey") is { } hk ? hk.Split(',', StringSplitOptions.RemoveEmptyEntries) : [];
        DiagnosticSecrets.Register(Get("password")); // 詳しいログで、万一紛れても伏せる
        DiagnosticSecrets.Register(Get("passphrase"));
        var settings = new ConnectionSettings
        {
            Host = hostOverride ?? Require("host"),
            Port = portOverride ?? Int("port", 22),
            UserName = Require("user"),
            Password = Get("password"),
            PrivateKeyPath = Get("key"),
            PrivateKeyPassphrase = Get("passphrase"),
            TrustedHostKeyFingerprints = fingerprints,

            // 認証の質問 (ワンタイムコードなど) には、環境変数 SFTPW_ANSWERS に書いた答えで応じる (ScriptedAnswers を参照)。
            InteractivePromptHandler = Answers is { } answers ? answers.Answer : null,
            AuthenticationNoticeHandler = ScriptedAnswers.Notice,
        };

        if (Get("answer-timeout") is not null)
        {
            settings = settings with { InteractiveAnswerTimeout = TimeSpan.FromSeconds(Double("answer-timeout", 120)) };
        }

        if (Get("connect-timeout") is not null)
        {
            settings = settings with { ConnectTimeout = TimeSpan.FromSeconds(Double("connect-timeout", 20)) };
        }

        // 要求の応答待ちの期限 (既定 60 秒)。延ばすと、通信が止まっても監視の本体が先に打ち切らないので、見張り (120 秒) の表示を確かめられる。
        if (Get("operation-timeout") is not null)
        {
            settings = settings with { OperationTimeout = TimeSpan.FromSeconds(Double("operation-timeout", 60)) };
        }

        if (Get("prompts-file") is { } promptsFile)
        {
            settings = settings with { AuthenticationMemory = LoadPasswordPrompts(promptsFile) };
        }

        return settings;
    }

    /// <summary>
    /// 「設定のパスワードで答える」と覚えた質問文の一覧を、ファイルから戻し、変わるたびに書き出す
    /// (画面が設定として保存するのと同じことを、開発用ツールで行う。--prompts-file または環境変数 SFTPW_PROMPTS_FILE)。
    /// ファイルには質問文だけが入る (1 行目が接続先、2 行目がホスト鍵、以降が質問文を 1 行ずつ Base64 にしたもの)。
    /// </summary>
    private static AuthenticationMemory LoadPasswordPrompts(string path)
    {
        var memory = new AuthenticationMemory();
        if (File.Exists(path))
        {
            var lines = File.ReadAllLines(path);
            if (lines.Length >= 2)
            {
                var prompts = lines.Skip(2).Where(l => l.Length > 0).Select(l => Encoding.UTF8.GetString(Convert.FromBase64String(l))).ToList();
                memory.ImportPasswordPrompts(new SavedPasswordPrompts(lines[0], lines[1], prompts));
                Console.WriteLine($"[覚えた質問文] {prompts.Count} 件を {Path.GetFileName(path)} から戻しました。");
            }
        }

        memory.PasswordPromptsChanged += changed =>
        {
            if (changed.ExportPasswordPrompts() is { } saved)
            {
                File.WriteAllLines(path, new[] { saved.Identity, saved.HostKey }.Concat(saved.Prompts.Select(p => Convert.ToBase64String(Encoding.UTF8.GetBytes(p)))));
                Console.WriteLine($"[覚えた質問文] {saved.Prompts.Count} 件を {Path.GetFileName(path)} に保存しました。");
            }
        };
        return memory;
    }

    /// <summary>認証の質問への答え (環境変数 SFTPW_ANSWERS)。無ければ null。</summary>
    public ScriptedAnswers? Answers { get; } = ScriptedAnswers.FromEnvironment();
}
