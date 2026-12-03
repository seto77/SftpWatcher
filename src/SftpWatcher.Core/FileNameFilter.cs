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
    }

    /// <summary>正規化したパターン文字列。</summary>
    public string Pattern { get; }

    public bool IsMatch(string name)
    {
        foreach (var regex in _patterns)
        {
            if (regex.IsMatch(name))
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
