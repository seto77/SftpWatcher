using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using SftpWatcher.Core;

namespace SftpWatcher.WinForms;

/// <summary>
/// 1 つの接続先について、「設定のパスワードで答える」と覚えたサーバーの質問文の一覧 (設定ファイルに保存する形)。
/// 入るのは質問文だけで、答えは入らない。覚えたときと同じ接続先・同じホスト鍵の相手にしか使わない。
/// </summary>
public sealed class LearnedPromptSet
{
    /// <summary>覚えたときの接続先 (ユーザー名@サーバー:ポート)。</summary>
    public string Identity { get; set; } = string.Empty;

    /// <summary>覚えたときのホスト鍵 (<c>SHA256:...</c>)。</summary>
    public string HostKey { get; set; } = string.Empty;

    /// <summary>質問文 (完全一致で照合するので、加工せずにそのまま持つ)。</summary>
    public List<string> Prompts { get; set; } = [];
}

/// <summary>
/// 設定の内容。<c>%APPDATA%\SftpWatcher\settings.json</c> に保存し、次回の起動時に復元する。
/// パスワードは既定では保存しない。保存を選んだときだけ、Windows の DPAPI (現在のユーザー専用) で暗号化して保存する。
/// 秘密鍵のパスフレーズは保存しない。
/// </summary>
/// <remarks>
/// ファイルの読み書きは <see cref="SettingsStore"/> がまとめて行う。画面は、確定済みの設定の写し (<see cref="Clone"/>) を編集し、
/// 利用者が [保存] を押したときだけ <see cref="SettingsStore.Commit"/> で確定する。
/// </remarks>
public sealed class AppSettings
{
    /// <summary>このアプリが読み書きできる設定の形式の版。これより新しい版のファイルは、壊さないよう読み込まずに知らせる。</summary>
    public const int CurrentFormatVersion = 1;

    /// <summary>設定の形式の版 (古いファイルには無いので、無ければ 1 とみなす)。</summary>
    public int FormatVersion { get; set; } = CurrentFormatVersion;

    // ---- 接続先 ----
    public string Host { get; set; } = SaclaDefaults.Host;
    public int Port { get; set; } = SaclaDefaults.Port;
    public string UserName { get; set; } = string.Empty;

    /// <summary>監視するリモートのフォルダ (画面で選ぶか、直接入力する)。</summary>
    public string RemotePath { get; set; } = string.Empty;

    /// <summary>
    /// 保存先の下に、リモートのフォルダと同じ名前のフォルダを作って保存する
    /// (監視するフォルダを変えたときに、保存先の変え忘れで別のフォルダの画像と混ざるのを防ぐ)。
    /// </summary>
    public bool LocalSubfolder { get; set; } = true;

    // ---- 保存と監視 ----
    public string LocalDirectory { get; set; } = string.Empty;
    public string FilePattern { get; set; } = SettingsRules.DefaultPattern;

    /// <summary>
    /// 取得しないファイルの名前の条件 (<see cref="FilePattern"/> と同じ書き方)。空なら外すものは無い (既定)。
    /// この項目が無い古い設定ファイルは、外すものは無いとして読む (2026-12-04 作者の依頼)。
    /// </summary>
    public string ExcludePattern { get; set; } = string.Empty;

    /// <summary>
    /// 「指定した日時以降のファイルだけ取得する」の日時 (協定世界時)。null なら指定なし (全部を取得する。既定)。
    /// 画面では PC の時刻で入力し、ここには協定世界時にして入れる。この項目が無い古い設定ファイルは、指定なしとして読む。
    /// </summary>
    public DateTime? ModifiedSinceUtc { get; set; }

    /// <summary>
    /// サーバー側のフォルダを調べ直す間隔 (秒)。既定は 5 秒 (2026-11-26 の作者の決定。それまでは 10 秒)。
    /// 既に保存してある設定の値は、そのまま使う (ここは、新しい設定のときの値)。
    /// </summary>
    public int ScanIntervalSeconds { get; set; } = 5;

    // ---- 認証・監視と転送・表示 ----
    public string PrivateKeyPath { get; set; } = string.Empty;
    public double StabilitySeconds { get; set; } = 2;
    public long? ExpectedFileSize { get; set; }
    public bool TreatEmptyAsIncomplete { get; set; } = true;
    public int TransferConcurrency { get; set; } = 2;
    public int TransferConnections { get; set; } = 1;
    /// <summary>
    /// 転送の順序。既定は古いものから (2026-11-26 の作者の決定。実験の順に届くように)。
    /// 既に保存してある設定の値は、そのまま使う (ここは、新しい設定と、この項目が無い設定ファイルのときの値)。
    /// </summary>
    public TransferOrder TransferOrder { get; set; } = TransferOrder.OldestFirst;
    public bool FastListing { get; set; } = true;

    /// <summary>
    /// サーバーのフォルダの一覧に時間がかかるとき、届いた画像の名前の規則から次の名前を予測して、新しい画像を先に探す
    /// (<see cref="WatchOptions.PredictNamesWhenListingSlow"/>)。既定で有効 (この項目が無い古い設定ファイルでも有効)。
    /// </summary>
    public bool PredictNamesWhenListingSlow { get; set; } = true;

    /// <summary>
    /// サーバーのフォルダの一覧に時間がかかるとき、サーバーで名前だけの一覧を取り出す読み取り専用のコマンド (find・ls) を使う
    /// (<see cref="WatchOptions.NameOnlyListingWhenSlow"/>)。既定で有効 (この項目が無い古い設定ファイルでも有効)。
    /// </summary>
    public bool NameOnlyListingWhenSlow { get; set; } = true;

    /// <summary>対象の名前に合うシンボリックリンクも取得する (リンクの先のファイルを、リンクの名前で保存する)。</summary>
    public bool FollowSymlinks { get; set; } = true;

    /// <summary>
    /// フォルダを指すシンボリックリンクの中のファイルも取得する (<see cref="WatchOptions.FollowFolderSymlinks"/>)。
    /// 既定では取得しない (この項目が無い古い設定ファイルでも、取得しない)。
    /// </summary>
    public bool FollowFolderLinks { get; set; }

    /// <summary>
    /// 取得するファイルの大きさがそろっていると想定する (検出器の画像など)。
    /// 有効なら、いつもの大きさより小さいファイルは書き込みの途中かもしれないとみて、長く待ってから取得する。
    /// </summary>
    public bool UniformFileSize { get; set; } = true;

    /// <summary>
    /// 取得した後でサーバー側の内容が変わった画像を、自動で取り直す (古い方は消さずに退避する)。既定で有効。
    /// 無効にすると、知らせるだけになり、取り直しは利用者の指示を待つ。
    /// </summary>
    public bool AutoRefetchChanged { get; set; } = true;
    public string ViewerPath { get; set; } = string.Empty;

    /// <summary>
    /// 小窓を、ほかのウィンドウより常に手前に出す。既定は無効
    /// (測定ソフトの上にかぶさって操作の邪魔になるのを、利用者が選んだときだけにするため)。
    /// </summary>
    public bool AlwaysOnTop { get; set; }

    /// <summary>
    /// 監視している間、Windows が自動でスリープしないようにする。既定で有効
    /// (放置の間に PC がスリープすると、取得が黙って止まる。1 人で一晩置く使い方で、いちばん起きやすい取りこぼし)。
    /// </summary>
    public bool PreventSleep { get; set; } = true;

    /// <summary>信頼するホスト鍵のフィンガープリント。キーは <c>host:port</c>。</summary>
    public Dictionary<string, List<string>> TrustedHostKeys { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 監視用と転送用の接続を分けるか。既定の「自動」は、利用者が質問 (ワンタイムコードなど) に答えて入ったときだけ 1 本にまとめる
    /// (2 本目を張ると、もう一度入力を求められるため)。ふだんは変えない。
    /// </summary>
    public ConnectionSharing ConnectionSharing { get; set; } = ConnectionSharing.Auto;

    /// <summary>
    /// 接続先ごとの、「設定のパスワードで答える」と覚えたサーバーの質問文の一覧。質問文だけで、答え・パスワード・コードは入れない。
    /// </summary>
    /// <remarks>
    /// この項目は、設定画面の [保存] ではなく、<see cref="SettingsStore.SetLearnedPrompts"/> が書く
    /// (監視や接続テストの途中で覚えたものを、設定画面の [保存] や [キャンセル] が消したり戻したりしないように)。
    /// </remarks>
    public List<LearnedPromptSet> LearnedPrompts { get; set; } = [];

    public bool SavePassword { get; set; }

    /// <summary>DPAPI で暗号化したパスワード (Base64)。<see cref="SavePassword"/> が true のときだけ入る。</summary>
    public string? ProtectedPassword { get; set; }

    /// <summary>
    /// 保存したパスワードが、どの接続先 (<c>user@host:port</c>) のものか。
    /// 接続先を切り替えたときに、別のサーバー用のパスワードを送ってしまわないために覚えておく。
    /// </summary>
    public string? PasswordTarget { get; set; }

    [JsonIgnore]
    public string CurrentTarget => $"{UserName.Trim()}@{HostKeyId.ToLowerInvariant()}";

    [JsonIgnore]
    public string HostKeyId => $"{Host.Trim()}:{Port}";

    public IReadOnlyList<string> TrustedFingerprintsForCurrentHost() =>
        TrustedHostKeys.TryGetValue(HostKeyId, out var list) ? list : [];

    public void TrustFingerprint(string fingerprint)
    {
        if (!TrustedHostKeys.TryGetValue(HostKeyId, out var list))
        {
            TrustedHostKeys[HostKeyId] = list = [];
        }

        if (!list.Contains(fingerprint, StringComparer.Ordinal))
        {
            list.Add(fingerprint);
        }
    }

    // ---- 保存と読み込み ----
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string DataDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SftpWatcher");

    /// <summary>
    /// この PC・このユーザーだけのもの (ログと、前回の Run の記録) を置く場所。
    /// 環境変数 <c>SFTPWATCHER_STATE_DIR</c> で別のフォルダを指せる (開発時の試験で、利用者の本物の記録に触れないため)。
    /// </summary>
    public static string StateDirectory =>
        Environment.GetEnvironmentVariable("SFTPWATCHER_STATE_DIR") is { Length: > 0 } custom
            ? Path.GetFullPath(custom)
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SftpWatcher");

    public static string LogDirectory => Path.Combine(StateDirectory, "logs");

    /// <summary>
    /// 設定ファイルの場所。環境変数 <c>SFTPWATCHER_SETTINGS</c> で別のファイルを指せる
    /// (実験ごとに設定を分けたいときや、開発時の試験用)。
    /// </summary>
    public static string SettingsPath =>
        Environment.GetEnvironmentVariable("SFTPWATCHER_SETTINGS") is { Length: > 0 } custom
            ? Path.GetFullPath(custom)
            : Path.Combine(DataDirectory, "settings.json");

    /// <summary>
    /// 設定ファイルを読む。無い・壊れているときは既定値を返す (どちらだったかを知りたいときは <see cref="SettingsStore.Load"/> を使う)。
    /// </summary>
    public static AppSettings Load() => new SettingsStore().Load().Settings;

    /// <summary>JSON の文字列から読む。読めなければ例外 (<see cref="JsonException"/>) を投げる。</summary>
    internal static AppSettings Parse(string json)
    {
        var loaded = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions)
            ?? throw new JsonException("設定ファイルの中身が空です。");
        loaded.Normalize();
        return loaded;
    }

    internal string ToJson() => JsonSerializer.Serialize(this, JsonOptions);

    /// <summary>
    /// 中身が同じ、別の入れ物を作る。画面の編集は、確定済みの設定そのものではなく、この写しに対して行う
    /// ([キャンセル] で捨てられるように。また、参照や接続テストが確定済みの設定を書き換えないように)。
    /// </summary>
    public AppSettings Clone() => Parse(ToJson());

    /// <summary>手で書き換えられたファイルなどで、文字列の項目が null になっていても落ちないよう、既定値に直す。</summary>
    private void Normalize()
    {
        var defaults = new AppSettings();
        Host ??= defaults.Host;
        UserName ??= string.Empty;
        RemotePath ??= string.Empty;
        LocalDirectory ??= string.Empty;
        FilePattern ??= defaults.FilePattern;
        ExcludePattern ??= string.Empty;
        PrivateKeyPath ??= string.Empty;
        ViewerPath ??= string.Empty;

        // 手で書き換えた設定ファイルなどで、時差の印 (Z や +09:00) の無い日時は、協定世界時とみなす (保存するときは、いつも Z を付けて書く)。
        ModifiedSinceUtc = ModifiedSince.ToUtc(ModifiedSinceUtc);
        if (FormatVersion <= 0)
        {
            FormatVersion = CurrentFormatVersion;
        }

        // 大文字小文字を区別しない辞書に作り直す (JSON から読むと既定の比較になるため)。
        var keys = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, list) in TrustedHostKeys ?? [])
        {
            keys[id] = [.. (list ?? []).Where(f => !string.IsNullOrWhiteSpace(f))];
        }

        TrustedHostKeys = keys;

        // 覚えた質問文は、完全一致で照合するので、中身には手を加えない。形の崩れたものだけを落とす。
        LearnedPrompts = [.. (LearnedPrompts ?? [])
            .Where(p => p is { Identity.Length: > 0, HostKey.Length: > 0, Prompts: not null })
            .Select(p => new LearnedPromptSet { Identity = p.Identity, HostKey = p.HostKey, Prompts = [.. p.Prompts.Where(q => !string.IsNullOrEmpty(q))] })
            .Where(p => p.Prompts.Count > 0)];
    }

    /// <summary>パスワードを、いまの接続先のものとして保存用に暗号化する (保存を選んでいなければ消す)。</summary>
    public void SetPassword(string password)
    {
        var keep = SavePassword && password.Length > 0;
        ProtectedPassword = keep
            ? Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(password), null, DataProtectionScope.CurrentUser))
            : null;
        PasswordTarget = keep ? CurrentTarget : null;
    }

    /// <summary>保存してあるパスワードを返す。いまの接続先のものでなければ空を返す。</summary>
    public string GetPassword()
    {
        if (!SavePassword || string.IsNullOrEmpty(ProtectedPassword) || !string.Equals(PasswordTarget, CurrentTarget, StringComparison.Ordinal))
        {
            return string.Empty;
        }

        try
        {
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(ProtectedPassword), null, DataProtectionScope.CurrentUser));
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            // 別のユーザーや別の PC で作られた設定ファイルなど。保存されていないものとして扱う。
            return string.Empty;
        }
    }
}
