namespace SftpWatcher.Core;

/// <summary>
/// [最新画像を開く] で開くファイルの選び方 (<see cref="FileStateTracker.Latest"/>)。
/// </summary>
/// <remarks>
/// 開ける取得済みのうち、サーバーの更新日時がいちばん新しいものを選ぶのが基本。ただし、画像と実験情報のテキストを一緒に取得していると
/// (<c>*.img;*.txt</c> など)、画像の後に書かれたテキストが「最新」になり、画像を開くソフトにテキストを渡していた
/// (ソフトを決めていなければ、エクスプローラーでテキストを選んでいた。codex2 の点検、2026-11-27)。
/// そこで拡張子で 3 つの順位に分け、上の順位に候補があれば、下の順位のものは選ばない。同じ順位の中では、更新日時の新しいもの。
/// <list type="number">
/// <item>画像・数値データとして知っている拡張子 (<see cref="ImageExtensions"/>)。</item>
/// <item>それ以外 (独自の形式。<c>*.foo</c> のような独自の形式だけを取得する使い方は、これまでどおり、いちばん新しいものを開く)。</item>
/// <item>テキストの拡張子 (<see cref="TextExtensions"/>)。ほかに候補が無いときだけ選ぶ (<c>*.txt</c> だけを取得する使い方も、これまでどおり)。</item>
/// </list>
/// 取得対象のパターンの並び順は見ない (<c>*.txt;*.img</c> と書いても、画像を開く)。
/// </remarks>
public static class LatestImageChoice
{
    /// <summary>
    /// 画像・数値データとして知っている拡張子。画面の [最新画像を開く] は、画像を開くソフトを決めていないとき、
    /// これらだけを Windows の関連付けで開く (それ以外は、エクスプローラーで選んで見せる。実行ファイルを開かないため)。
    /// </summary>
    public static readonly IReadOnlySet<string> ImageExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".img", ".tif", ".tiff", ".cbf", ".h5", ".hdf5", ".nxs", ".edf", ".mccd", ".raw", ".png", ".jpg", ".jpeg", ".bmp", ".gif",
    };

    /// <summary>実験情報などのテキストの拡張子。ほかに候補が無いときだけ、最新画像に選ぶ。</summary>
    public static readonly IReadOnlySet<string> TextExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".log", ".csv", ".json", ".xml", ".ini",
    };

    /// <summary>最新画像に選ぶ順位 (小さいほど先。0 = 画像・数値データ、1 = それ以外、2 = テキスト)。</summary>
    public static int Rank(string name)
    {
        var extension = Path.GetExtension(name);
        return ImageExtensions.Contains(extension) ? 0 : TextExtensions.Contains(extension) ? 2 : 1;
    }
}
