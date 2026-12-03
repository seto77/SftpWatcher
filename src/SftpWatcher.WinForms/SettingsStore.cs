using System.Text;
using System.Text.Json;

namespace SftpWatcher.WinForms;

/// <summary>設定ファイルを読んだ結果の種類。</summary>
public enum SettingsLoadKind
{
    /// <summary>設定ファイルがまだ無い (初めての起動)。</summary>
    FirstRun,

    /// <summary>読めた。</summary>
    Loaded,

    /// <summary>ファイルはあるのに読めない (壊れている・開けない・新しい版のもの)。元のファイルは残してある。</summary>
    Broken,
}

/// <summary>設定ファイルを読んだ結果。</summary>
/// <param name="Kind">読めたか、無かったか、壊れていたか。</param>
/// <param name="Settings">使う設定 (読めなかったときは既定値)。</param>
/// <param name="Path">設定ファイルの場所。</param>
/// <param name="Problem">読めなかった理由 (利用者に見せる文)。読めたとき・無かったときは null。</param>
public sealed record SettingsLoadResult(SettingsLoadKind Kind, AppSettings Settings, string Path, string? Problem);

/// <summary>設定を保存した結果。</summary>
/// <param name="Ok">保存できたか。</param>
/// <param name="Problem">保存できなかった理由 (利用者に見せる文)。</param>
/// <param name="BackupPath">読めなかった元のファイルを退避した先 (退避したときだけ)。</param>
public sealed record SettingsSaveResult(bool Ok, string? Problem, string? BackupPath = null);

/// <summary>
/// 設定ファイルの読み書きを 1 か所にまとめたもの。「確定済みの設定」(<see cref="Current"/>) を持ち、
/// 書き込むのは <see cref="Commit"/>・<see cref="TrustHostKey"/>・<see cref="SetLearnedPrompts"/> だけ。
/// </summary>
/// <remarks>
/// 画面は <see cref="Current"/> の写しを編集する。参照・接続テスト・キャンセルはこのクラスを呼ばないので、
/// それらの操作で設定ファイルが書き換わることはない。
/// ファイルへ書けてから <see cref="Current"/> を差し替えるので、保存に失敗したときに「画面では変わったのに、
/// 次の起動で元に戻る」という食い違いが起きない。
/// </remarks>
public sealed class SettingsStore
{
    // 読めなかった元のファイルを、最初の保存の前に別名で残すための印。
    private bool _preserveUnreadable;

    // 設定ファイルに入っている内容 (最後に読めた・書けたもの)。「今回だけ使う」設定は、ここには入らない。
    private AppSettings _persisted = new();

    public SettingsStore(string? path = null)
    {
        Path = path is { Length: > 0 } ? System.IO.Path.GetFullPath(path) : AppSettings.SettingsPath;
    }

    /// <summary>設定ファイルの場所。</summary>
    public string Path { get; }

    /// <summary>確定済みの設定。書き換えずに読むだけにする (編集するときは <see cref="AppSettings.Clone"/> の写しを使う)。</summary>
    public AppSettings Current { get; private set; } = new();

    /// <summary>直近の <see cref="Load"/> の結果。</summary>
    public SettingsLoadResult? LastLoad { get; private set; }

    /// <summary>
    /// 確定済みの設定がファイルに保存されているか。保存に失敗して「今回だけ使う」を選んだあとは false
    /// (次回の起動には引き継がれないことを、画面で知らせるため)。
    /// </summary>
    public bool CurrentIsSaved { get; private set; } = true;

    /// <summary>設定ファイルを読む。無い・読めないときも例外にはせず、既定値と理由を返す。</summary>
    /// <remarks>
    /// 初めての起動と決めるのは、実際に開いて、ファイルか親のフォルダが無いと分かったときだけ。<see cref="File.Exists"/> は、
    /// 権限が無くて属性も読めないときにも false を返すので、それで決めると、ある設定を初めて扱いして、後で既定値で上書きしてしまう。
    /// </remarks>
    public SettingsLoadResult Load()
    {
        SettingsLoadResult result;
        try
        {
            var loaded = AppSettings.Parse(File.ReadAllText(Path));
            result = loaded.FormatVersion > AppSettings.CurrentFormatVersion
                ? Broken($"この設定ファイルは、より新しい版の SftpWatcher で作られています (形式 {loaded.FormatVersion})。この版では読み込めません。")
                : new SettingsLoadResult(SettingsLoadKind.Loaded, loaded, Path, null);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            result = new SettingsLoadResult(SettingsLoadKind.FirstRun, new AppSettings(), Path, null);
        }
        catch (JsonException ex)
        {
            result = Broken($"設定ファイルの内容が壊れていて読めません ({FirstLine(ex.Message)})。");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            result = Broken($"設定ファイルを開けません ({ex.Message})。");
        }

        _preserveUnreadable = result.Kind == SettingsLoadKind.Broken;
        Current = result.Settings;
        _persisted = result.Settings.Clone();
        CurrentIsSaved = true;
        LastLoad = result;
        return result;

        SettingsLoadResult Broken(string problem) => new(SettingsLoadKind.Broken, new AppSettings(), Path, problem);
    }

    /// <summary>
    /// 編集した設定をファイルへ書き、書けたら確定済みの設定として採用する。書けなかったら、確定済みの設定は変えない。
    /// </summary>
    /// <remarks>
    /// 一時ファイルへ書いてから置き換えるので、書いている途中で電源が落ちても、前の設定ファイルが読める形で残る。
    /// 起動時に読めなかったファイルがある場合は、上書きする前に別名で残す (中身を人が見て復旧できるように)。
    /// </remarks>
    public SettingsSaveResult Commit(AppSettings draft)
    {
        draft = WithCurrentLearnedPrompts(draft);
        var result = Write(draft);
        if (result.Ok)
        {
            Current = draft.Clone();
            CurrentIsSaved = true;
        }

        return result;
    }

    /// <summary>
    /// 覚えた質問文の一覧は、編集した設定のものではなく、確定済みの設定のものを使う。
    /// 設定画面を開いている間に (接続テストで) 覚えたものを、[保存] が古い内容で上書きしないようにするため。
    /// </summary>
    private AppSettings WithCurrentLearnedPrompts(AppSettings draft)
    {
        var copy = draft.Clone();
        copy.LearnedPrompts = Current.Clone().LearnedPrompts;
        return copy;
    }

    /// <summary>設定ファイルへ書く。確定済みの設定 (<see cref="Current"/>) は変えない。</summary>
    private SettingsSaveResult Write(AppSettings draft)
    {
        string? backup = null;
        try
        {
            var json = draft.ToJson();
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);

            if (_preserveUnreadable)
            {
                // 読めなかった元のファイルを残す。写せなければ (まだ読めない)、上書きしない (下の catch で失敗として返す)。
                // 有るかどうかは File.Exists で決めない (読めない間は、有っても false になる)。
                try
                {
                    var kept = $"{Path}.unreadable-{DateTime.Now:yyyyMMdd-HHmmss}";
                    File.Copy(Path, kept, overwrite: false);
                    backup = kept;
                }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                {
                    // 元のファイルが無くなっている。残すものは無い。
                }
            }

            var temp = Path + ".tmp";
            File.WriteAllText(temp, json, new UTF8Encoding(false));
            File.Move(temp, Path, overwrite: true);

            _preserveUnreadable = false;
            _persisted = AppSettings.Parse(json);
            return new SettingsSaveResult(true, null, backup);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or System.Security.SecurityException)
        {
            return new SettingsSaveResult(false, $"設定ファイル {Path} に保存できませんでした: {ex.Message}", backup);
        }
    }

    /// <summary>
    /// ファイルへは書かずに、この起動の間だけ使う設定として採用する
    /// (保存に失敗したときに、利用者が「今回だけこの設定を使う」と明示して選んだ場合のため)。
    /// </summary>
    public void UseWithoutSaving(AppSettings draft)
    {
        Current = WithCurrentLearnedPrompts(draft);
        CurrentIsSaved = false;
    }

    // 1 つの接続先について覚える質問文の数と、覚える接続先の数の上限 (設定ファイルが、際限なく大きくならないように)。
    private const int MaxLearnedPromptsPerTarget = 32;
    private const int MaxLearnedTargets = 8;

    /// <summary>
    /// 「設定のパスワードで答える」と覚えたサーバーの質問文の一覧を、接続先ごとに保存する (質問文だけ。答えは含まない)。
    /// 確定済みの設定に、その一覧だけを足して (または除いて) 書く。
    /// </summary>
    /// <param name="identity">接続先 (ユーザー名@サーバー:ポート)。</param>
    /// <param name="prompts">保存する一覧。null または空なら、この接続先の一覧を消す。</param>
    /// <remarks>
    /// <see cref="TrustHostKey"/> と同じ考え方: ファイルへ書くのは「設定ファイルに入っている内容 + この一覧」。
    /// 確定済みの設定が「今回だけ使う」もののときに、ついでにその設定全体を保存してしまわない。
    /// 書けなくても、この起動の間は覚えたものとして扱う。中身が変わらないときは、ファイルを書き直さない。
    /// </remarks>
    public SettingsSaveResult SetLearnedPrompts(string identity, SftpWatcher.Core.Sftp.SavedPasswordPrompts? prompts)
    {
        var current = Current.Clone();
        Apply(current);
        Current = current;

        var persisted = _persisted.Clone();
        Apply(persisted);
        return persisted.ToJson() == _persisted.ToJson() ? new SettingsSaveResult(true, null) : Write(persisted);

        void Apply(AppSettings settings)
        {
            settings.LearnedPrompts.RemoveAll(p => string.Equals(p.Identity, identity, StringComparison.Ordinal));
            if (prompts is not { Prompts.Count: > 0 } || prompts.HostKey.Length == 0)
            {
                return;
            }

            settings.LearnedPrompts.Add(new LearnedPromptSet
            {
                Identity = identity,
                HostKey = prompts.HostKey,
                Prompts = [.. prompts.Prompts.Where(q => !string.IsNullOrEmpty(q)).Take(MaxLearnedPromptsPerTarget)],
            });

            // 古い接続先のものから捨てる (新しく覚えたものが、最後に入っている)。
            if (settings.LearnedPrompts.Count > MaxLearnedTargets)
            {
                settings.LearnedPrompts.RemoveRange(0, settings.LearnedPrompts.Count - MaxLearnedTargets);
            }
        }
    }

    /// <summary>
    /// 設定画面の外 (監視開始の直前) で利用者が照合したホスト鍵を登録する。確定済みの設定にその鍵だけを足して保存する。
    /// <paramref name="hostKeyId"/> は <c>サーバー名:ポート</c> (前回の Run を再開するときは、設定とは別の接続先のこともある)。
    /// 保存できなくても、この起動の間は登録済みとして扱う (監視は始められる)。
    /// </summary>
    public SettingsSaveResult TrustHostKey(string hostKeyId, string fingerprint)
    {
        // ファイルへ書くのは「設定ファイルに入っている内容 + この鍵」。確定済みの設定が「今回だけ使う」もの (保存に失敗して、
        // 利用者が保存しないことを選んだもの) のときに、鍵の登録のついでに、その設定全体を保存してしまわないようにする。
        var persisted = _persisted.Clone();
        Add(persisted);
        var result = Write(persisted);

        // この起動の間は、保存できたかどうかにかかわらず、登録済みとして扱う (監視は始められる)。
        // 確定済みの設定が保存済みかどうかは、鍵の登録では変わらない。
        var current = Current.Clone();
        Add(current);
        Current = current;
        return result;

        void Add(AppSettings settings)
        {
            if (!settings.TrustedHostKeys.TryGetValue(hostKeyId, out var list))
            {
                settings.TrustedHostKeys[hostKeyId] = list = [];
            }

            if (!list.Contains(fingerprint, StringComparer.Ordinal))
            {
                list.Add(fingerprint);
            }
        }
    }

    private static string FirstLine(string text)
    {
        var index = text.IndexOfAny(['\r', '\n']);
        return index < 0 ? text : text[..index];
    }
}
