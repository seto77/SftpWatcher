using System.Text.RegularExpressions;

namespace SftpWatcher.Core;

/// <summary>
/// 対象ファイルを選ぶワイルドカード (<c>*</c> と <c>?</c>)。<c>;</c> 区切りで複数指定できる。
/// 利用者が <c>*.IMG</c> と書いても <c>*.img</c> と書いても同じ結果になるよう、照合は大文字小文字を区別しない
/// (ファイルの同一性の判定は別で、そちらは区別する)。
/// </summary>
public sealed class FileNameFilter
{
    private readonly Regex[] _patterns;

    public FileNameFilter(string? pattern)
    {
        var parts = (pattern ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
        {
            parts = ["*"];
        }

        _patterns = [.. parts.Select(ToRegex)];
        Pattern = string.Join(";", parts);
        MatchesAll = parts.Contains(AllFiles);
    }

    /// <summary>すべてのファイルを表すパターン (既定。0.3.0 から。それまでの既定は <c>*.img</c>)。</summary>
    public const string AllFiles = "*";

    /// <summary>正規化したパターン文字列。</summary>
    public string Pattern { get; }

    /// <summary>すべての名前に合うか (区切ったパターンのどれかが <c>*</c>)。</summary>
    public bool MatchesAll { get; }

    /// <summary>画面とログに出す言い方 (すべてなら「すべてのファイル」、それ以外はパターン)。</summary>
    public string Description => MatchesAll ? "すべてのファイル" : Pattern;

    /// <summary>パターン文字列の、画面とログに出す言い方。</summary>
    public static string Describe(string? pattern) => new FileNameFilter(pattern).Description;

    /// <summary>
    /// 名前が対象か。サブフォルダの中のファイル (<c>123456/data_000001.img</c> のような、取得元からの相対パス) は、
    /// 最後の '/' より後ろ (ファイル名) だけを照合する。フォルダの名前は照合しない。
    /// </summary>
    public bool IsMatch(string name)
    {
        var leaf = name.AsSpan(name.LastIndexOf('/') + 1);
        foreach (var regex in _patterns)
        {
            if (regex.IsMatch(leaf))
            {
                return true;
            }
        }

        return false;
    }

    private static Regex ToRegex(string wildcard)
    {
        var escaped = Regex.Escape(wildcard).Replace("\\*", ".*").Replace("\\?", ".");
        return new Regex("^" + escaped + "$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline | RegexOptions.Compiled);
    }
}
