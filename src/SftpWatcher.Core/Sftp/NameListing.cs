using System.Globalization;
using System.Text;

namespace SftpWatcher.Core.Sftp;

/// <summary>サーバーで名前だけの一覧を取るのに使うコマンドの種類 (中身はこのアプリが決まった形で作る。任意のコマンドは送れない)。</summary>
public enum NameListingCommand
{
    /// <summary>GNU find の <c>-printf '%f\0'</c> (NUL 区切り。名前に改行や空白があっても壊れない)。</summary>
    Find,

    /// <summary><c>ls -f</c> (改行区切り。find が使えないとき。名前に改行があると、その名前は正しく読めない)。</summary>
    LsF,
}

/// <summary>名前だけの一覧の結果の種類。</summary>
public enum NameListingStatus
{
    /// <summary>読めた。</summary>
    Ok,

    /// <summary>この接続では、コマンドを実行する手段が無い (試験用の接続、SSH ライブラリの内部が想定と違う、など)。</summary>
    Unsupported,

    /// <summary>サーバーがコマンドの実行を断った (チャンネルを開けない、実行の要求が拒まれた)。</summary>
    Refused,

    /// <summary>
    /// 期限までに返ってこなかった。SFTP だけを許すサーバー (sshd の <c>ForceCommand internal-sftp</c>) では、コマンドの代わりに
    /// SFTP のサーバーが動き、入力を待ったまま返ってこない。
    /// </summary>
    TimedOut,

    /// <summary>コマンドが失敗した (印が揃わない = 途中で失敗した、見つからない、など)。</summary>
    Failed,

    /// <summary>出力が期待の形でない。</summary>
    Malformed,

    /// <summary>出力が大きすぎる (上限を超えたので打ち切った)。</summary>
    TooLarge,

    /// <summary>接続そのものが切れた (名前だけの一覧のせいではない)。</summary>
    ConnectionLost,
}

/// <summary>名前だけの一覧の期限と上限。</summary>
/// <param name="FirstResponse">コマンドを送ってから、出力の最初のバイトか終わりが届くまでの期限 (SFTP だけを許すサーバーで固まらないため)。</param>
/// <param name="Total">出力が流れ始めた後も含めた、全体の期限。</param>
/// <param name="MaxBytes">出力の上限 (超えたら打ち切る)。</param>
public sealed record NameListingLimits(TimeSpan FirstResponse, TimeSpan Total, long MaxBytes)
{
    /// <summary>既定: 最初の応答まで 10 秒、全体で 60 秒、出力 64 MiB まで。</summary>
    public static NameListingLimits Default { get; } = new(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(60), 64L * 1024 * 1024);
}

/// <summary>名前だけの一覧 1 回の結果。</summary>
public sealed record NameListingResult
{
    public required NameListingStatus Status { get; init; }

    /// <summary>読めた名前 ("." と ".." は除く)。読めなかったときは空。</summary>
    public IReadOnlyList<string> Names { get; init; } = [];

    /// <summary>送ったコマンドの文字列 (送っていなければ null)。</summary>
    public string? Command { get; init; }

    /// <summary>送ってから結果が分かるまでの時間。</summary>
    public TimeSpan Elapsed { get; init; }

    /// <summary>うまくいかなかったときの理由 (ログ用。標準エラーの一部などを含む)。</summary>
    public string? Detail { get; init; }

    public static NameListingResult NotSupported(string detail) => new() { Status = NameListingStatus.Unsupported, Detail = detail };
}

/// <summary>名前だけの一覧のコマンドを作り、出力を読む (読み取り専用のコマンドだけを、決まった形で作る)。</summary>
/// <remarks>
/// <para>
/// コマンドは、サーバーに何も書かない形だけにする (リダイレクト・一時ファイル・印のファイルは使わない)。
/// 出力の前後に、毎回変わる印を付け、その間だけを読む (ログイン用のシェルの準備が出力する案内文が混ざっても、取り違えない)。
/// 終わりの印は、一覧のコマンドが成功したとき (<c>&amp;&amp;</c>) だけ出る。印が揃わなければ、使えないものとして扱う。
/// </para>
/// <para>
/// <c>env LC_ALL=C</c> を付ける (名前を、ロケールの変換をせずにそのままのバイトで出させる。<c>env</c> を使うのは、
/// ログイン用のシェルが csh 系でも同じ書き方で通るため)。フォルダのパスは単一引用符で囲み、中の <c>'</c> は <c>'\''</c> にする。
/// find の <c>-H</c> は、監視するフォルダそのものがシンボリックリンクのときに、その先を一覧するため (中のリンクはたどらない)。
/// </para>
/// </remarks>
public static class NameListingScript
{
    private const string BeginMark = "SFTPW-BEGIN-";
    private const string EndMark = "SFTPW-END-";

    /// <summary>シェルの単一引用符で囲む (中の <c>'</c> は <c>'\''</c> にする)。</summary>
    public static string Quote(string value) => "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    /// <summary>実行するコマンドの文字列。</summary>
    /// <param name="directory">一覧するフォルダ (絶対パス)。</param>
    /// <param name="command">コマンドの種類。</param>
    /// <param name="nonce">印に付ける、毎回変わる英数字。</param>
    public static string Build(string directory, NameListingCommand command, string nonce)
    {
        ArgumentException.ThrowIfNullOrEmpty(directory);
        if (nonce.Length == 0 || !nonce.All(char.IsAsciiLetterOrDigit))
        {
            throw new ArgumentException("印には英数字だけを使います。", nameof(nonce));
        }

        var dir = Quote(directory);
        return command switch
        {
            NameListingCommand.Find =>
                $"printf '{BeginMark}{nonce}\\0' && env LC_ALL=C find -H {dir} -mindepth 1 -maxdepth 1 -printf '%f\\0' && printf '{EndMark}{nonce}\\0'",
            NameListingCommand.LsF =>
                $"printf '{BeginMark}{nonce}\\n' && env LC_ALL=C ls -f {dir} && printf '{EndMark}{nonce}\\n'",
            _ => throw new ArgumentOutOfRangeException(nameof(command)),
        };
    }

    /// <summary>新しい印 (8 文字の英数字)。</summary>
    public static string NewNonce() => Convert.ToHexString(Guid.NewGuid().ToByteArray().AsSpan(0, 4));

    /// <summary>
    /// 出力を読む。印の間の名前を返す ("." と ".." は除く)。期待の形でなければ null と理由。
    /// </summary>
    /// <param name="output">標準出力のバイト列。</param>
    /// <param name="command">コマンドの種類 (区切りの文字が違う)。</param>
    /// <param name="nonce">印に付けた英数字。</param>
    public static (IReadOnlyList<string>? Names, string? Problem) Parse(ReadOnlySpan<byte> output, NameListingCommand command, string nonce)
    {
        var separator = command == NameListingCommand.Find ? (byte)0 : (byte)'\n';
        var begin = Encoding.ASCII.GetBytes(BeginMark + nonce);
        var end = Encoding.ASCII.GetBytes(EndMark + nonce);

        // 始まりの印: 出力の先頭か、区切りの直後にあり、直後に区切りが続くもの (前にあるのは、ログイン用のシェルの案内文など)。
        var start = FindRecord(output, begin, separator, fromEnd: false);
        if (start < 0)
        {
            return (null, "出力に始まりの印がありません (コマンドが動かなかったか、別のものが動きました)");
        }

        var bodyStart = start + begin.Length + 1;

        // 終わりの印: 最後のもの (後ろに、ログアウトの案内文などが続いてもよい)。
        var stop = FindRecord(output, end, separator, fromEnd: true);
        if (stop < bodyStart)
        {
            return (null, "出力に終わりの印がありません (一覧のコマンドが失敗したか、途中で切れました)");
        }

        var body = output[bodyStart..stop];
        var names = new List<string>();
        var decoder = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);
        while (!body.IsEmpty)
        {
            var at = body.IndexOf(separator);
            if (at < 0)
            {
                // 終わりの印の直前は必ず区切り (FindRecord が確かめている)。ここへは来ない。
                return (null, "出力の終わりが区切られていません");
            }

            var piece = body[..at];
            body = body[(at + 1)..];
            if (piece.IsEmpty)
            {
                if (command == NameListingCommand.Find)
                {
                    return (null, "空の名前が出力されました");
                }

                continue;
            }

            if (piece.IndexOf((byte)'/') >= 0 || (command == NameListingCommand.Find && piece.IndexOf((byte)0) >= 0))
            {
                return (null, "名前に「/」が含まれています");
            }

            var name = decoder.GetString(piece);
            if (name is "." or "..")
            {
                continue;
            }

            names.Add(name);
        }

        return (names, null);
    }

    /// <summary>
    /// 区切りで囲まれた (先頭か区切りの直後に始まり、直後に区切りが来る) 記録 <paramref name="record"/> の位置。無ければ -1。
    /// </summary>
    private static int FindRecord(ReadOnlySpan<byte> output, ReadOnlySpan<byte> record, byte separator, bool fromEnd)
    {
        var limit = output.Length - record.Length - 1;
        if (limit < 0)
        {
            return -1;
        }

        for (var i = fromEnd ? limit : 0; fromEnd ? i >= 0 : i <= limit; i += fromEnd ? -1 : 1)
        {
            if ((i == 0 || output[i - 1] == separator || output[i - 1] == (byte)'\n')
                && output[i + record.Length] == separator
                && output.Slice(i, record.Length).SequenceEqual(record))
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>ログに残すための、コマンドの種類の短い呼び名。</summary>
    public static string Label(NameListingCommand command) => command == NameListingCommand.Find ? "find" : "ls -f";

    /// <summary>秒を、ログと画面用の文字列にする。</summary>
    internal static string Seconds(TimeSpan span) =>
        span.TotalSeconds >= 10 ? span.TotalSeconds.ToString("0", CultureInfo.InvariantCulture) : span.TotalSeconds.ToString("0.0#", CultureInfo.InvariantCulture);
}
