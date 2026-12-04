using System.Globalization;
using System.Text.RegularExpressions;
using SftpWatcher.Core;

namespace SftpWatcher.WinForms;

/// <summary>設定の項目 (入力の誤りを、どの欄のものか示すために使う)。</summary>
public enum SettingsField
{
    Host,
    Port,
    UserName,
    Password,
    PrivateKey,
    HostKeys,
    RemotePath,
    LocalDirectory,
    FilePattern,
    ExcludePattern,
    ExpectedSize,
    Transfer,
    Viewer,
    Other,
}

/// <summary>入力の誤り 1 件。</summary>
/// <param name="Field">どの欄か。</param>
/// <param name="Message">利用者に見せる文。</param>
public sealed record SettingsProblem(SettingsField Field, string Message);

/// <summary>
/// 設定の検証と、設定から接続・監視の指定を組み立てる処理。画面を持たない純粋な関数だけを置く
/// (設定画面・小窓・前回の Run の再開が同じ規則を使い、画面を出さずに試験できるように)。
/// どの関数も設定ファイルには触れない。
/// </summary>
public static class SettingsRules
{
    /// <summary>ファイル名の条件が空のときに使う既定値 (すべてのファイル。0.3.0 から。それまでは <c>*.img</c>)。</summary>
    public const string DefaultPattern = FileNameFilter.AllFiles;

    /// <summary>
    /// 実際に保存するフォルダ。「リモートのフォルダ名で分ける」を選んでいれば、保存先の下に、
    /// リモートのフォルダの最後の名前 (たとえば Run の番号) のフォルダを作ってそこへ保存する。
    /// 監視するリモートのフォルダを変えたときに保存先を変え忘れて、別のフォルダの画像と混ざるのを防ぐため。
    /// </summary>
    public static string ResolveLocalDirectory(string baseDirectory, string remotePath, bool subfolder)
    {
        baseDirectory = baseDirectory.Trim();
        if (baseDirectory.Length == 0)
        {
            return string.Empty;
        }

        return subfolder && LastRemoteSegment(remotePath) is { } segment
            ? Path.Combine(baseDirectory, segment)
            : baseDirectory;
    }

    /// <summary>設定から決まる、実際に保存するフォルダ。</summary>
    public static string ResolveLocalDirectory(AppSettings settings) =>
        ResolveLocalDirectory(settings.LocalDirectory, settings.RemotePath, settings.LocalSubfolder);

    /// <summary>リモートのパスの最後の名前。Windows のフォルダ名として安全に使えないときは null。</summary>
    public static string? LastRemoteSegment(string remotePath)
    {
        var remote = remotePath.Trim().TrimEnd('/');
        var segment = remote[(remote.LastIndexOf('/') + 1)..];
        if (segment.Length == 0 || segment is "." or ".."
            || segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
            || WindowsNames.Problem(segment) is not null)
        {
            return null;
        }

        return segment;
    }

    /// <summary>
    /// 「リモートのフォルダ名で分ける」を選んでいるのに、分けられない (最後の名前を Windows のフォルダ名に使えない) ときの知らせ。
    /// 問題が無ければ null。黙って保存先の直下に保存してしまうことに、利用者が気付けるようにする。
    /// </summary>
    public static string? SubfolderWarning(string baseDirectory, string remotePath, bool subfolder)
    {
        if (!subfolder || baseDirectory.Trim().Length == 0 || remotePath.Trim().Length == 0 || LastRemoteSegment(remotePath) is not null)
        {
            return null;
        }

        return "サーバー側のフォルダの名前を、この PC のフォルダ名に使えません。保存先のフォルダへ直接保存します。";
    }

    /// <summary>
    /// 期待サイズの入力を読む。受け付けるのは「数字だけ (桁区切りのカンマは可)」か、一覧の選択肢「29495296 (16 bit)」の形だけ。
    /// 「29.5 MB」のような書き方を、先頭の数字だけ読んで 29 バイトと解釈してしまわないようにする。
    /// </summary>
    /// <returns>読めたら true (空欄は「指定しない」として true、<paramref name="size"/> は null)。</returns>
    public static bool TryParseExpectedSize(string text, out long? size)
    {
        size = null;
        text = text.Trim();
        if (text.Length == 0)
        {
            return true;
        }

        var match = Regex.Match(text, @"^(\d[\d,]*)(\s*\(\d+ bit\))?$");
        if (!match.Success
            || !long.TryParse(match.Groups[1].Value.Replace(",", string.Empty), NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)
            || parsed <= 0)
        {
            return false;
        }

        size = parsed;
        return true;
    }

    public const string ExpectedSizeProblem =
        "期待サイズは、バイト数を整数で入力してください (例: 29495296)。MB などの単位は使えません。指定しないときは空欄にします。";

    /// <summary>ホスト鍵の欄 (, ; 空白 改行で区切った複数の値) を、値の並びにする。</summary>
    public static string[] ParseFingerprints(string text) =>
        text.Split([',', ';', ' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>ファイル名の条件。空欄なら既定の <c>*</c> (すべてのファイル)。</summary>
    public static string NormalizePattern(string pattern) =>
        string.IsNullOrWhiteSpace(pattern) ? DefaultPattern : pattern.Trim();

    /// <summary>取得しないファイルの名前の条件。空欄なら空 (外すものは無い)。</summary>
    public static string NormalizeExclude(string? pattern) => pattern?.Trim() ?? string.Empty;

    /// <summary>
    /// [保存] のときの検証。空欄は許す (最初の設定を途中まで入れて保存できるように)。
    /// 入っている値の形がおかしいものだけを誤りにする。
    /// </summary>
    public static IReadOnlyList<SettingsProblem> ValidateForSave(AppSettings s)
    {
        var problems = new List<SettingsProblem>();
        var host = s.Host.Trim();
        if (host.Contains("://", StringComparison.Ordinal) || host.Contains('/') || host.Contains('\\') || host.Contains(' '))
        {
            problems.Add(new(SettingsField.Host, "サーバーには、サーバーの名前か IP アドレスだけを入力してください (例: xhpcfep.hpc.spring8.or.jp)。フォルダは「取得元と保存先」で指定します。"));
        }

        if (s.Port is < 1 or > 65535)
        {
            problems.Add(new(SettingsField.Port, "ポート番号は 1 から 65535 の間で指定してください (ふつうは 22 です)。"));
        }

        var key = s.PrivateKeyPath.Trim();
        if (key.Length > 0 && !File.Exists(key))
        {
            problems.Add(new(SettingsField.PrivateKey, "秘密鍵のファイルが見つかりません。"));
        }

        var remote = s.RemotePath.Trim();
        if (remote.Length > 0 && !remote.StartsWith('/'))
        {
            problems.Add(new(SettingsField.RemotePath, "サーバー側のフォルダは、/ で始まる場所で指定してください (例: /xustrg0/2026A8001)。「サーバーを参照」で選ぶこともできます。"));
        }

        var local = s.LocalDirectory.Trim();
        if (local.Length > 0 && !IsFullyQualified(local))
        {
            problems.Add(new(SettingsField.LocalDirectory, @"保存先は、ドライブ名から始まる場所で指定してください (例: D:\SACLA\Data)。「参照」で選ぶこともできます。"));
        }

        if (s.FilePattern.Trim().Length > 0
            && s.FilePattern.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Length == 0)
        {
            problems.Add(new(SettingsField.FilePattern, "取得するファイル名の条件が、区切りの ; だけになっています (例: *.img)。"));
        }

        var exclude = (s.ExcludePattern ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if ((s.ExcludePattern ?? string.Empty).Trim().Length > 0 && exclude.Length == 0)
        {
            problems.Add(new(SettingsField.ExcludePattern, "取得しないファイル名の条件が、区切りの ; だけになっています (例: *.tmp)。外さないときは空欄にします。"));
        }
        else if (exclude.Any(static part => part.Trim('*').Length == 0))
        {
            // * だけの条件は、すべての名前に合う。保存すると、何も取得しなくなる。
            problems.Add(new(SettingsField.ExcludePattern, "取得しないファイル名の条件に * だけのものがあるので、どのファイルも取得しません。外すファイルだけを *.tmp のように書いてください。"));
        }

        if (s.ExpectedFileSize is <= 0)
        {
            problems.Add(new(SettingsField.ExpectedSize, ExpectedSizeProblem));
        }

        var viewer = s.ViewerPath.Trim();
        if (viewer.Length > 0 && !File.Exists(viewer))
        {
            problems.Add(new(SettingsField.Viewer, "画像を開くアプリのファイルが見つかりません。空欄にすると、Windows で関連付けられたアプリで開きます。"));
        }

        return problems;
    }

    /// <summary>
    /// 接続する (参照・接続テスト・監視開始) のに足りないもの。
    /// </summary>
    /// <remarks>
    /// パスワードも秘密鍵も空でも、足りないとはしない。サーバーが、ログインのときに質問 (パスワード・ワンタイムコードなど) で
    /// 尋ねてくる場合があり、そのときは質問に答える画面で入力する (<see cref="NoCredentialsNote"/> で、そのことを知らせる)。
    /// </remarks>
    public static IReadOnlyList<SettingsProblem> ValidateForConnection(AppSettings s)
    {
        var problems = new List<SettingsProblem>();
        if (s.Host.Trim().Length == 0)
        {
            problems.Add(new(SettingsField.Host, "サーバー名を入力してください。"));
        }

        if (s.UserName.Trim().Length == 0)
        {
            problems.Add(new(SettingsField.UserName, "ユーザー名を入力してください。"));
        }

        return problems;
    }

    /// <summary>
    /// パスワードも秘密鍵も指定していないときの一言 (指定していれば null)。空のままでも始められるが、何が起きるかを先に知らせる。
    /// </summary>
    public static string? NoCredentialsNote(string password, string privateKeyPath) =>
        password.Length == 0 && string.IsNullOrWhiteSpace(privateKeyPath)
            ? "パスワードも秘密鍵も空のままです。開始すると、サーバーの質問に答える画面が出ます (そこで、パスワードやコードを入力します)。"
            : null;

    /// <summary>監視を始めるのに足りないもの (接続の分は含まない)。</summary>
    public static IReadOnlyList<SettingsProblem> ValidateForWatch(AppSettings s)
    {
        var problems = new List<SettingsProblem>();
        if (s.RemotePath.Trim().Length == 0)
        {
            problems.Add(new(SettingsField.RemotePath, "サーバー側のフォルダ (通常は実験のフォルダ) を指定してください。"));
        }

        if (s.LocalDirectory.Trim().Length == 0)
        {
            problems.Add(new(SettingsField.LocalDirectory, "この PC の保存先のフォルダを指定してください。"));
        }

        return problems;
    }

    /// <summary>
    /// 設定から接続の指定を組み立てる (接続テスト・リモートのフォルダの参照・監視開始で共通)。設定は保存しない。
    /// </summary>
    /// <param name="settings">確定済みの設定、または編集中の写し。</param>
    /// <param name="password">この接続先のパスワード (無ければ空)。</param>
    /// <param name="passphrase">秘密鍵のパスフレーズ (無ければ空)。</param>
    /// <param name="prompt">ワンタイムコードなどをサーバーが求めたときに尋ねる先。</param>
    /// <param name="notice">サーバーが、ログインの途中で出した案内 (答えの要らないもの) を受け取る先。</param>
    /// <param name="memory">利用者が質問に答えた内容を覚えておく入れ物 (接続先ごとに 1 つを、接続テストと監視で共有する)。</param>
    public static ConnectionSettings BuildConnection(
        AppSettings settings,
        string password,
        string passphrase,
        Func<InteractivePrompt, string?>? prompt,
        Action<AuthenticationNotice>? notice = null,
        Core.Sftp.AuthenticationMemory? memory = null)
    {
        // 詳しいログとログの写しで、万一紛れても伏せる (書かないのが第一の守り。これは網)。
        DiagnosticSecrets.Register(password);
        DiagnosticSecrets.Register(passphrase);

        // 鍵を指定していなければ、パスフレーズは使わない (画面で無効にした欄に残っている値を、接続に渡さない)。
        var key = string.IsNullOrWhiteSpace(settings.PrivateKeyPath) ? null : settings.PrivateKeyPath.Trim();
        return new()
        {
            Host = settings.Host.Trim(),
            Port = settings.Port,
            UserName = settings.UserName.Trim(),
            Password = password,
            PrivateKeyPath = key,
            PrivateKeyPassphrase = key is null ? string.Empty : passphrase,
            TrustedHostKeyFingerprints = [.. settings.TrustedFingerprintsForCurrentHost()],
            InteractivePromptHandler = prompt,
            AuthenticationNoticeHandler = notice,
            AuthenticationMemory = memory,
        };
    }

    /// <summary>設定から監視の指定を組み立てる。設定は保存しない。</summary>
    public static WatchOptions BuildOptions(AppSettings settings, ConnectionSettings connection) =>
        new()
        {
            Connection = connection,
            ConnectionSharing = settings.ConnectionSharing,
            RemoteDirectory = settings.RemotePath.Trim(),
            LocalDirectory = ResolveLocalDirectory(settings),
            FilePattern = NormalizePattern(settings.FilePattern),
            ExcludePattern = NormalizeExclude(settings.ExcludePattern),
            ModifiedSinceUtc = ModifiedSince.ToUtc(settings.ModifiedSinceUtc),
            ScanInterval = TimeSpan.FromSeconds(Math.Clamp(settings.ScanIntervalSeconds, 1, 3600)),
            StabilityInterval = TimeSpan.FromSeconds(Math.Clamp(settings.StabilitySeconds, 0, 600)),
            ExpectedFileSize = settings.ExpectedFileSize,
            TreatEmptyAsIncomplete = settings.TreatEmptyAsIncomplete,
            TransferConcurrency = Math.Clamp(settings.TransferConcurrency, 1, 64),
            TransferConnections = Math.Clamp(settings.TransferConnections, 1, 8),
            TransferOrder = settings.TransferOrder,
            ListPipelineDepth = settings.FastListing ? 16 : 1,
            FollowSymlinks = settings.FollowSymlinks,
            FollowFolderSymlinks = settings.FollowFolderLinks,
            AutoRefetchChanged = settings.AutoRefetchChanged,
            PredictNamesWhenListingSlow = settings.PredictNamesWhenListingSlow,
            NameOnlyListingWhenSlow = settings.NameOnlyListingWhenSlow,

            // 「いつもの大きさより小さいファイルは長く待つ」備えは、検出器の画像のように大きさがそろう場合のもの。
            // 大きさのまちまちなファイルを扱うときは、設定で外せる (正常な小さいファイルまで待たせてしまうため)。
            UnusualSizeStabilityFactor = settings.UniformFileSize ? 5 : 1,
        };

    /// <summary>
    /// 未保存の変更があるかを調べるための、設定の中身の比較。暗号化したパスワードは、同じ内容でも暗号化のたびに
    /// 別の文字列になるので比べない (パスワードの変更は、呼び出し側が入力欄の内容で別に比べる)。
    /// </summary>
    public static bool SameContent(AppSettings a, AppSettings b)
    {
        return Comparable(a) == Comparable(b);

        static string Comparable(AppSettings settings)
        {
            var copy = settings.Clone();
            copy.ProtectedPassword = null;
            copy.PasswordTarget = null;
            return copy.ToJson();
        }
    }

    private static bool IsFullyQualified(string path)
    {
        try
        {
            return Path.IsPathFullyQualified(path) && path.IndexOfAny(Path.GetInvalidPathChars()) < 0;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }
}

/// <summary>
/// パスワードの入力と、それが「どの接続先 (user@host:port) のためのものか」の組。
/// 接続先やユーザー名を変えたら、変える前の接続先のためのパスワードを捨てる
/// (別のサーバーへ、前のサーバー用のパスワードを送らないため)。
/// </summary>
public sealed class PasswordBinding
{
    public string Password { get; private set; } = string.Empty;

    /// <summary>このパスワードが入力・復元されたときの接続先。パスワードが空なら null。</summary>
    public string? BoundTo { get; private set; }

    /// <summary>保存してあったもの・前の画面から引き継いだものを入れる。</summary>
    public void Restore(string password, string? target)
    {
        Password = password;
        BoundTo = password.Length > 0 ? target : null;
    }

    /// <summary>利用者が入力した。いまの接続先のためのパスワードとして覚える。</summary>
    public void UserTyped(string password, string currentTarget)
    {
        Password = password;
        BoundTo = password.Length > 0 ? currentTarget : null;
    }

    /// <summary>接続先・ユーザー名が変わった。別の接続先のためのパスワードが残っていたら消す。</summary>
    /// <returns>消したら true。</returns>
    public bool TargetChanged(string currentTarget)
    {
        if (Password.Length == 0 || string.Equals(BoundTo, currentTarget, StringComparison.Ordinal))
        {
            return false;
        }

        Password = string.Empty;
        BoundTo = null;
        return true;
    }

    /// <summary>指定した接続先へ送ってよいパスワード (別の接続先のためのものなら空)。</summary>
    public string For(string target) =>
        string.Equals(BoundTo, target, StringComparison.Ordinal) ? Password : string.Empty;
}
