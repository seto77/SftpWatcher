using System.Security.Cryptography;
using System.Text;

namespace SftpWatcher.Core.Sftp;

/// <summary>
/// 利用者が質問画面で答えた「パスワードの質問」を、監視が続く間だけ覚えておく入れ物。
/// </summary>
/// <remarks>
/// <para>
/// 目的は、無人の再接続を保つこと。サーバーがパスワードを、このアプリの知らない文面で尋ねてくる場合
/// (例: <c>Cluster password:</c>) や、パスワード欄を空にしたまま質問画面でパスワードを打った場合でも、
/// 最初の接続で人が答えた内容を覚えておけば、回線が切れた後の再接続で同じ質問に答えられる。
/// </para>
/// <para>
/// 覚えるのは、質問文が完全に一致する質問への答えだけ。ワンタイムコードらしい質問、入力が画面に見える質問、
/// パスワードの変更の質問は覚えない。認証が成功 (または部分成功) した答えだけを覚え、覚えた答えで認証に失敗したら忘れる
/// (同じ答えを送り続けてアカウントをロックさせないため)。
/// </para>
/// <para>
/// 1 つの入れ物は、1 つの接続先 (ユーザー名・サーバー・ポート) にだけ使う。別の接続先の接続に渡されたら、
/// 中身をすべて忘れてから使う (覚えた答えを、別のサーバーの同じ文面の質問へ送らないため)。
/// </para>
/// <para>
/// 設定のパスワードがサーバーに拒否されたことも覚える (値そのものではなく、この入れ物だけで通じる照合用の値で)。
/// 拒否された値は、利用者が同じ値を打ち直して通るまで、どの接続でも自動では送らない (再開のたびに失敗を 1 回ずつ増やして
/// アカウントをロックさせないため)。設定のパスワードが別の値に変わったら、この印は消える。
/// </para>
/// <para>
/// このクラスは何もファイルに保存しない。中身は、文字列表現にもログにも出さない。
/// 「設定のパスワードで答える」と覚えた質問文の一覧だけは、次の起動でも使えるように、呼び出し側 (画面) が設定として
/// 保存できる (<see cref="ExportPasswordPrompts"/> と <see cref="ImportPasswordPrompts"/>)。一覧に入るのは質問文だけで、
/// 答えは入らない。一覧は、覚えたときと同じ接続先・同じホスト鍵の相手にしか使わない。
/// </para>
/// </remarks>
public sealed class AuthenticationMemory
{
    private readonly object _gate = new();

    // 値が null なら「設定のパスワードで答える」。null でなければ、利用者が質問画面で打った値。
    private readonly Dictionary<string, string?> _answers = new(StringComparer.Ordinal);
    private readonly byte[] _salt = RandomNumberGenerator.GetBytes(16);

    // 利用者が入力した答えで、ログインできなかった質問 (鍵だけ。答えは持たない)。次に同じ質問を尋ねるとき、画面でそのことを添える。
    private readonly Dictionary<string, PreviousAnswer> _rejectedAnswers = new(StringComparer.Ordinal);
    private bool _skipPasswordMethod;
    private string? _rejectedPassword;
    private bool _rejectedByPasswordMethod;

    // 拒否されたとき、設定のパスワードだけを送っていた (原因はパスワードだと言える)。false なら、覚えた答えと一緒に送っていて、
    // どちらが違っていたのかは分からない (送り直さない判断は同じ。画面と終了の理由で、パスワードが違うとは言わない。r4-out.md A4)。
    private bool _rejectedAlone;
    private string? _identity;
    private string? _hostKey;

    /// <summary>
    /// 「設定のパスワードで答える」と覚えた質問文の一覧が変わった (増えた・減った・消えた)。画面は、ここで
    /// <see cref="ExportPasswordPrompts"/> の結果を設定に保存する。通信のスレッドから呼ばれる。
    /// </summary>
    public event Action<AuthenticationMemory>? PasswordPromptsChanged;

    /// <summary>覚えている質問の数。</summary>
    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _answers.Count;
            }
        }
    }

    /// <summary>
    /// password 方式では通らなかったが、同じパスワードが keyboard-interactive の質問では通った。
    /// 以後の接続では、失敗すると分かっている password 方式を試さない (接続のたびに失敗を 1 回増やさないため)。
    /// </summary>
    internal bool SkipPasswordMethod
    {
        get
        {
            lock (_gate)
            {
                return _skipPasswordMethod;
            }
        }
    }

    /// <summary>
    /// この値 (設定のパスワード) は、サーバーに拒否されたと覚えているか。覚えているのが別の値なら、
    /// 設定が直されたとみなして印を消し、false を返す。
    /// </summary>
    internal bool IsSavedPasswordRejected(string? password) => IsSavedPasswordRejected(password, out _);

    /// <summary>
    /// この値 (設定のパスワード) は、サーバーに拒否されたと覚えているか。<paramref name="alone"/> は、拒否されたときに
    /// 設定のパスワードだけを送っていたか (false なら、覚えた答えと一緒に送っていて、どちらが違っていたのかは分からない)。
    /// </summary>
    internal bool IsSavedPasswordRejected(string? password, out bool alone)
    {
        lock (_gate)
        {
            alone = false;
            if (_rejectedPassword is null || string.IsNullOrEmpty(password))
            {
                return false;
            }

            if (string.Equals(_rejectedPassword, Fingerprint(password), StringComparison.Ordinal))
            {
                alone = _rejectedAlone;
                return true;
            }

            _rejectedPassword = null;
            _rejectedByPasswordMethod = false;
            _rejectedAlone = false;
            return false;
        }
    }

    /// <summary>設定のパスワードがサーバーに拒否された、と覚える。</summary>
    /// <param name="password">拒否された値。</param>
    /// <param name="byPasswordMethod">password 方式で拒否されたか (keyboard-interactive の質問なら false)。</param>
    /// <param name="alone">
    /// 設定のパスワードだけを送って拒否されたか。false なら、覚えた答えと一緒に送っていた (どちらが違っていたのかは分からない)。
    /// 同じ値が一度でも単独で拒否されていれば、その印は残す。
    /// </param>
    internal void MarkSavedPasswordRejected(string password, bool byPasswordMethod, bool alone = true)
    {
        lock (_gate)
        {
            var fingerprint = Fingerprint(password);
            var same = string.Equals(_rejectedPassword, fingerprint, StringComparison.Ordinal);
            _rejectedByPasswordMethod = byPasswordMethod || (same && _rejectedByPasswordMethod);
            _rejectedAlone = alone || (same && _rejectedAlone);
            _rejectedPassword = fingerprint;
        }
    }

    /// <summary>
    /// 利用者が同じ値を打ち直して、認証が通った。拒否の印を消す。
    /// </summary>
    /// <returns>印があり、それが password 方式での拒否だったら true。</returns>
    internal bool ClearSavedPasswordRejection()
    {
        lock (_gate)
        {
            var byPasswordMethod = _rejectedPassword is not null && _rejectedByPasswordMethod;
            _rejectedPassword = null;
            _rejectedByPasswordMethod = false;
            _rejectedAlone = false;
            return byPasswordMethod;
        }
    }

    // 値そのものは持たない。この入れ物ごとに違う乱数を混ぜた照合用の値で、同じ値かどうかだけを見分ける。
    private string Fingerprint(string password)
    {
        var bytes = Encoding.UTF8.GetBytes(password);
        var input = new byte[_salt.Length + bytes.Length];
        _salt.CopyTo(input, 0);
        bytes.CopyTo(input, _salt.Length);
        var hash = Convert.ToHexString(SHA256.HashData(input));
        CryptographicOperations.ZeroMemory(bytes);
        CryptographicOperations.ZeroMemory(input);
        return hash;
    }

    /// <summary>
    /// 秘密にあたるもの (利用者が質問画面で打った値、パスワードが拒否されたことの印) を忘れる。
    /// 「設定のパスワードで答える」と覚えた質問文 (答えを含まない) は残す。監視を止めるときに呼ぶ。
    /// </summary>
    public void ForgetAnswers()
    {
        lock (_gate)
        {
            foreach (var key in _answers.Where(a => a.Value is not null).Select(a => a.Key).ToList())
            {
                _answers.Remove(key);
            }

            _rejectedPassword = null;
            _rejectedByPasswordMethod = false;
            _rejectedAlone = false;

            // 「この質問への前の答えは通らなかった」の印 (質問の鍵だけで、秘密ではない) は残す。止めてから再開したときも、
            // なぜもう一度尋ねられるのかを画面で伝えるため。通った答えが来たら消える。
        }
    }

    /// <summary>この質問に利用者が入力した答えで、ログインできなかった、と覚える (次に尋ねるとき、そのことを画面に添える)。</summary>
    /// <param name="key">質問の鍵。</param>
    /// <param name="how">同じ方式で、ほかに何を返していたか (自動で答えた設定のパスワードなど。どの答えが違っていたかを決めつけないため)。</param>
    internal void MarkAnswerRejected(string key, PreviousAnswer how = PreviousAnswer.Rejected)
    {
        lock (_gate)
        {
            _rejectedAnswers[key] = how;
        }
    }

    /// <summary>
    /// 「この質問への前の答えは通らなかった」の印を、すべて消す (別の接続先へ切り替えたとき。戻ってきたときに、古い印を見せない)。
    /// </summary>
    public void ForgetRejections()
    {
        lock (_gate)
        {
            _rejectedAnswers.Clear();
        }
    }

    /// <summary>この質問への答えで、ログインが進んだ。拒否の印を消す。</summary>
    internal void ClearAnswerRejected(string key)
    {
        lock (_gate)
        {
            _rejectedAnswers.Remove(key);
        }
    }

    /// <summary>この質問に利用者が前に入力した答えで、ログインできなかったか (できなかったなら、そのときに一緒に返していたもの)。</summary>
    internal PreviousAnswer RejectionOf(string key)
    {
        lock (_gate)
        {
            return _rejectedAnswers.GetValueOrDefault(key);
        }
    }

    /// <summary>この質問に利用者が前に入力した答えで、ログインできなかったか。</summary>
    internal bool WasAnswerRejected(string key) => RejectionOf(key) != PreviousAnswer.None;

    /// <summary>すべて忘れる (覚えた質問文の一覧も消える)。</summary>
    public void Clear()
    {
        bool changed;
        lock (_gate)
        {
            changed = _answers.ContainsValue(null);
            _answers.Clear();
            _skipPasswordMethod = false;
            _rejectedPassword = null;
            _rejectedByPasswordMethod = false;
            _rejectedAlone = false;
            _rejectedAnswers.Clear();
        }

        if (changed)
        {
            RaisePasswordPromptsChanged();
        }
    }

    /// <summary>
    /// この入れ物を使う接続先 (と、確かめたホスト鍵) を知らせる。前に使った接続先やホスト鍵と違えば、
    /// 覚えていることをすべて忘れる (覚えた質問文や答えを、別のサーバーへ持ち込まない)。
    /// </summary>
    /// <param name="identity">接続先 (<see cref="ConnectionSettings.Identity"/>)。</param>
    /// <param name="hostKey">検証を通ったホスト鍵 (<c>SHA256:...</c>)。まだ分からなければ null。</param>
    internal void BindTo(string identity, string? hostKey = null)
    {
        bool changed;
        lock (_gate)
        {
            var differs = (_identity is not null && !string.Equals(_identity, identity, StringComparison.Ordinal))
                || (_hostKey is not null && hostKey is not null && !string.Equals(_hostKey, hostKey, StringComparison.Ordinal));
            changed = differs && _answers.ContainsValue(null);
            if (differs)
            {
                _answers.Clear();
                _skipPasswordMethod = false;
                _rejectedPassword = null;
                _rejectedByPasswordMethod = false;
                _rejectedAlone = false;
                _rejectedAnswers.Clear();
                _hostKey = null;
            }

            _identity = identity;
            _hostKey = hostKey ?? _hostKey;
        }

        if (changed)
        {
            RaisePasswordPromptsChanged();
        }
    }

    /// <summary>
    /// 「設定のパスワードで答える」と覚えた質問文の一覧を取り出す (設定として保存するため)。質問文だけで、答えは含まない。
    /// 接続先とホスト鍵がまだ決まっていない (一度も接続していない) なら null。
    /// </summary>
    public SavedPasswordPrompts? ExportPasswordPrompts()
    {
        lock (_gate)
        {
            if (_identity is null || _hostKey is null)
            {
                return null;
            }

            return new SavedPasswordPrompts(_identity, _hostKey, [.. _answers.Where(a => a.Value is null).Select(a => a.Key).Order(StringComparer.Ordinal)]);
        }
    }

    /// <summary>
    /// 前に保存した質問文の一覧を戻す。次の接続で、接続先とホスト鍵が一覧のものと一致したときだけ、一覧の質問
    /// (完全一致) に設定のパスワードで自動で答える。一致しなければ、一覧は使わずに捨てる。
    /// </summary>
    public void ImportPasswordPrompts(SavedPasswordPrompts saved)
    {
        ArgumentNullException.ThrowIfNull(saved);
        lock (_gate)
        {
            if ((_identity is not null && !string.Equals(_identity, saved.Identity, StringComparison.Ordinal))
                || (_hostKey is not null && !string.Equals(_hostKey, saved.HostKey, StringComparison.Ordinal)))
            {
                // 既に別の接続先に使っている入れ物には、混ぜない。
                return;
            }

            _identity = saved.Identity;
            _hostKey = saved.HostKey;
            foreach (var prompt in saved.Prompts)
            {
                if (!string.IsNullOrEmpty(prompt))
                {
                    _answers.TryAdd(prompt, null);
                }
            }
        }
    }

    private void RaisePasswordPromptsChanged()
    {
        try
        {
            PasswordPromptsChanged?.Invoke(this);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 保存に失敗しても、認証は続ける。
        }
    }

    /// <summary>覚えている質問か。<paramref name="typed"/> が null なら「設定のパスワードで答える」。</summary>
    internal bool TryGet(string key, out string? typed)
    {
        lock (_gate)
        {
            return _answers.TryGetValue(key, out typed);
        }
    }

    /// <summary>この質問には、設定のパスワードで答えると覚える。</summary>
    internal void RememberUsesSavedPassword(string key)
    {
        bool changed;
        lock (_gate)
        {
            changed = !_answers.TryGetValue(key, out var existing) || existing is not null;
            _answers[key] = null;
        }

        if (changed)
        {
            RaisePasswordPromptsChanged();
        }
    }

    /// <summary>この質問に、利用者が打った値を覚える。</summary>
    internal void RememberTyped(string key, string answer)
    {
        bool changed;
        lock (_gate)
        {
            changed = _answers.TryGetValue(key, out var existing) && existing is null;
            _answers[key] = answer;
        }

        if (changed)
        {
            RaisePasswordPromptsChanged();
        }
    }

    internal void Forget(string key)
    {
        bool changed;
        lock (_gate)
        {
            changed = _answers.Remove(key, out var existing) && existing is null;
        }

        if (changed)
        {
            RaisePasswordPromptsChanged();
        }
    }

    internal void MarkSkipPasswordMethod()
    {
        lock (_gate)
        {
            _skipPasswordMethod = true;
        }
    }

    /// <summary>秘密を出さない。</summary>
    public override string ToString() => $"AuthenticationMemory {{ 覚えている質問 {Count} 件 }}";
}

/// <summary>
/// 「設定のパスワードで答える」と覚えた質問文の一覧 (設定として保存する形)。答えは含まない。
/// </summary>
/// <param name="Identity">覚えたときの接続先 (ユーザー名@サーバー:ポート)。</param>
/// <param name="HostKey">覚えたときのホスト鍵 (<c>SHA256:...</c>)。この鍵の相手にしか使わない。</param>
/// <param name="Prompts">質問文 (完全一致で照合する。中身は加工せずにそのまま保存すること)。</param>
public sealed record SavedPasswordPrompts(string Identity, string HostKey, IReadOnlyList<string> Prompts);
