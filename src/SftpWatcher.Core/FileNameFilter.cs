using System.Text.RegularExpressions;

namespace SftpWatcher.Core;

/// <summary>
/// 対象ファイルを選ぶワイルドカード (<c>*</c> と <c>?</c>)。<c>;</c> 区切りで複数指定できる。
/// 取得しないファイルの条件 (除外) も同じ書き方で持つ。除外に合う名前は、取得の条件に合っても対象にしない (2026-12-04 作者の依頼)。
/// 利用者が <c>*.IMG</c> と書いても <c>*.img</c> と書いても同じ結果になるよう、照合は大文字小文字を区別しない
/// (ファイルの同一性の判定は別で、そちらは区別する)。
/// </summary>
/// <remarks>
/// 照合するのはファイルの名前だけで、フォルダの名前は照合しない (除外も同じ。フォルダは外さない)。
/// 種別を返さないサーバーでは、条件に合わない名前を「フォルダかもしれない」として開いて確かめる (RemoteMonitor)。除外した名前もそちらへ回るので、
/// 除外に合う名前のフォルダの中身も取りこぼさない。
/// </remarks>
public sealed class FileNameFilter
{
    private readonly Regex[] _patterns;
    private readonly Regex[] _excludes;

    /// <param name="pattern">取得するファイルの条件。空なら <c>*</c>。</param>
    /// <param name="exclude">取得しないファイルの条件。空なら外すものは無い。</param>
    public FileNameFilter(string? pattern, string? exclude = null)
    {
        var parts = Split(pattern);
        if (parts.Length == 0)
        {
            parts = ["*"];
        }

        var skip = Split(exclude);
        _patterns = [.. parts.Select(ToRegex)];
        _excludes = [.. skip.Select(ToRegex)];
        Pattern = string.Join(";", parts);
        ExcludePattern = string.Join(";", skip);
        MatchesAll = parts.Contains(AllFiles);
    }

    /// <summary>監視の設定から作る (取得の条件と、除外の条件)。</summary>
    public static FileNameFilter For(WatchOptions options) => new(options.FilePattern, options.ExcludePattern);

    /// <summary>すべてのファイルを表すパターン (既定。0.3.0 から。それまでの既定は <c>*.img</c>)。</summary>
    public const string AllFiles = "*";

    /// <summary>正規化した、取得の条件の文字列。</summary>
    public string Pattern { get; }

    /// <summary>正規化した、除外の条件の文字列 (無ければ空)。</summary>
    public string ExcludePattern { get; }

    /// <summary>除外の条件があるか。</summary>
    public bool Excludes => _excludes.Length > 0;

    /// <summary>
    /// 取得の条件が、すべての名前に合うか (区切ったパターンのどれかが <c>*</c>)。「画像のほかの付属のファイルも取る」という意味で使うので、
    /// 除外の条件があっても変わらない。除外も無く、本当にすべてを取るかは <see cref="TakesEverything"/>。
    /// </summary>
    public bool MatchesAll { get; }

    /// <summary>すべてのファイルを取るか (取得の条件が <c>*</c> で、除外の条件が無い)。</summary>
    public bool TakesEverything => MatchesAll && !Excludes;

    /// <summary>画面とログに出す言い方 (すべてなら「すべてのファイル」、それ以外はパターン。除外があれば「(… を除く)」を添える)。</summary>
    public string Description => (MatchesAll ? "すべてのファイル" : Pattern) + (Excludes ? $" ({ExcludePattern} を除く)" : string.Empty);

    /// <summary>パターン文字列の、画面とログに出す言い方。</summary>
    public static string Describe(string? pattern, string? exclude = null) => new FileNameFilter(pattern, exclude).Description;

    /// <summary>監視の設定の、画面とログに出す言い方。</summary>
    public static string Describe(WatchOptions options) => For(options).Description;

    /// <summary>
    /// 名前が対象か (取得の条件に合い、除外の条件に合わない)。サブフォルダの中のファイル (<c>123456/data_000001.img</c> のような、
    /// 取得元からの相対パス) は、最後の '/' より後ろ (ファイル名) だけを照合する。フォルダの名前は照合しない。
    /// </summary>
    public bool IsMatch(string name)
    {
        var leaf = name.AsSpan(name.LastIndexOf('/') + 1);
        foreach (var regex in _excludes)
        {
            if (regex.IsMatch(leaf))
            {
                return false;
            }
        }

        foreach (var regex in _patterns)
        {
            if (regex.IsMatch(leaf))
            {
                return true;
            }
        }

        return false;
    }

    private static string[] Split(string? pattern) =>
        (pattern ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static Regex ToRegex(string wildcard)
    {
        var escaped = Regex.Escape(wildcard).Replace("\\*", ".*").Replace("\\?", ".");
        return new Regex("^" + escaped + "$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline | RegexOptions.Compiled);
    }
}
