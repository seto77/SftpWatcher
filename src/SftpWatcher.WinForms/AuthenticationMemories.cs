using SftpWatcher.Core;
using SftpWatcher.Core.Sftp;

namespace SftpWatcher.WinForms;

/// <summary>
/// 接続先 (ユーザー名・サーバー・ポート) ごとに 1 つの <see cref="AuthenticationMemory"/> を持ち、接続テスト・フォルダの参照・監視
/// (再開の前後も) で同じものを使わせる。
/// </summary>
/// <remarks>
/// <para>
/// 同じものを使う理由: 接続テストで質問に答えた直後に監視を始めたとき、同じ質問をもう一度尋ねないため。
/// また、サーバーに断られたパスワードを、テストと監視で 1 回ずつ送り直してアカウントをロックさせないため。
/// </para>
/// <para>
/// 設定ファイルに保存するのは、「設定のパスワードで答える」と覚えた質問文の一覧だけ (<see cref="SavedPasswordPrompts"/>)。
/// 答え・パスワード・コードは保存しない。保存は、Core が「一覧が変わった」と知らせてきたときに行う
/// (通信のスレッドから知らせが来るので、画面のスレッドへ回してから書く)。
/// </para>
/// </remarks>
public sealed class AuthenticationMemories
{
    private readonly SettingsStore _store;
    private readonly SynchronizationContext? _ui;
    private readonly IWatcherLog _log;
    private readonly object _gate = new();
    private readonly Dictionary<string, AuthenticationMemory> _memories = new(StringComparer.Ordinal);
    private string? _lastIdentity;

    /// <param name="store">設定の読み書き (覚えた質問文の保存先)。</param>
    /// <param name="ui">画面のスレッドへ処理を回す先。null なら、その場で書く (試験)。</param>
    /// <param name="log">ログ。</param>
    public AuthenticationMemories(SettingsStore store, SynchronizationContext? ui, IWatcherLog? log = null)
    {
        _store = store;
        _ui = ui;
        _log = log ?? NullLog.Instance;
    }

    /// <summary>設定から決まる接続先の名前 (Core の <see cref="ConnectionSettings.Identity"/> と同じ形)。</summary>
    public static string IdentityOf(AppSettings settings) => $"{settings.UserName.Trim()}@{settings.Host.Trim()}:{settings.Port}";

    /// <summary>この接続先の入れ物 (無ければ作り、設定に保存してある質問文の一覧を戻す)。</summary>
    public AuthenticationMemory For(string identity)
    {
        lock (_gate)
        {
            if (!string.Equals(_lastIdentity, identity, StringComparison.Ordinal))
            {
                // 接続先を切り替えた。ほかの接続先の入れ物に残っている、利用者が打った値と「前の答えは通らなかった」の印は、
                // ここで忘れる (使う見込みが無いものを持ち続けない。A → B → A と戻ったときに、A の古い印を見せない)。
                // 「設定のパスワードで答える」と覚えた質問文は残す (設定に保存してあるものと同じ)。
                foreach (var (name, other) in _memories)
                {
                    if (!string.Equals(name, identity, StringComparison.Ordinal))
                    {
                        other.ForgetAnswers();
                        other.ForgetRejections();
                    }
                }

                _lastIdentity = identity;
            }

            if (_memories.TryGetValue(identity, out var existing))
            {
                return existing;
            }

            var memory = new AuthenticationMemory();
            if (_store.Current.LearnedPrompts.FirstOrDefault(p => string.Equals(p.Identity, identity, StringComparison.Ordinal)) is { } saved
                && saved.HostKey.Length > 0 && saved.Prompts.Count > 0)
            {
                // 使うのは、覚えたときと同じ接続先・同じホスト鍵の相手にだけ (違えば、Core が接続のときに捨てる)。
                memory.ImportPasswordPrompts(new SavedPasswordPrompts(saved.Identity, saved.HostKey, [.. saved.Prompts]));
            }

            memory.PasswordPromptsChanged += changed => OnChanged(identity, changed);
            _memories[identity] = memory;
            return memory;
        }
    }

    /// <summary>設定に保存してある、この接続先の「覚えた質問」の数。</summary>
    public int SavedCount(string identity) =>
        _store.Current.LearnedPrompts.FirstOrDefault(p => string.Equals(p.Identity, identity, StringComparison.Ordinal))?.Prompts.Count ?? 0;

    /// <summary>
    /// この接続先について覚えたことを、すべて消す (設定に保存した質問文の一覧も、この起動の間だけ覚えている答えも)。
    /// 次の接続では、サーバーの質問を、もう一度利用者に尋ねる。
    /// </summary>
    /// <returns>設定ファイルへ書けたか。</returns>
    public bool Forget(string identity)
    {
        AuthenticationMemory? memory;
        lock (_gate)
        {
            _memories.TryGetValue(identity, out memory);
        }

        // 入れ物を空にする (これで「一覧が変わった」の知らせも出るが、下で直接書くので、どちらが先でも結果は同じ)。
        memory?.Clear();
        return _store.SetLearnedPrompts(identity, null).Ok;
    }

    private void OnChanged(string identity, AuthenticationMemory memory)
    {
        // 通信のスレッドから呼ばれる。設定の読み書きは画面のスレッドで行う。
        if (_ui is not null)
        {
            _ui.Post(_ => Save(identity, memory), null);
        }
        else
        {
            Save(identity, memory);
        }
    }

    private void Save(string identity, AuthenticationMemory memory)
    {
        // 知らせが届いた時点の一覧ではなく、いまの一覧を書く (続けて何回か変わっても、最後の状態が残る)。
        // まだ一度も接続していない (ホスト鍵を確かめていない) なら、書くものが無い。
        if (memory.ExportPasswordPrompts() is not { } current)
        {
            return;
        }

        var result = _store.SetLearnedPrompts(identity, current);
        if (!result.Ok)
        {
            _log.Warn($"覚えた質問を、設定ファイルに保存できませんでした ({result.Problem})。アプリを起動し直すと、サーバーの質問を、もう一度尋ねます。");
        }
        else if (current.Prompts.Count > 0)
        {
            _log.Info($"「設定のパスワードで答える質問」の一覧を保存しました ({current.Prompts.Count} 件。質問文だけを保存しています。パスワードは保存していません)。");
        }
    }
}
