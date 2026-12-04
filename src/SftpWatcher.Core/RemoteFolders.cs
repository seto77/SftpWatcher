namespace SftpWatcher.Core;

/// <summary>
/// 取得元のサブフォルダの扱い (2026-12-03)。取得元のフォルダの下を、サブフォルダも含めて監視し、フォルダ構造ごと保存先へ写す。
/// サブフォルダの中のファイルの名前は、取得元からの相対パス (区切りは '/'、例 <c>123456/data_000001.img</c>)。
/// </summary>
public static class RemoteFolders
{
    /// <summary>サブフォルダの階層の上限。これより深いフォルダの中は見ない (輪になった構造などで、走査が終わらなくならないように)。</summary>
    public const int MaxDepth = 32;

    /// <summary>
    /// 1 回の走査で入るサブフォルダの数の上限 (読まずに省いたフォルダも数える。取得元を誤って大きな場所にしたときに、走査が終わらなくならないように)。
    /// 超えたら、更新日時の古いフォルダから中へ入らない (RemoteMonitor.cs の Enqueue)。0.3.5 までは 20,000 個で、超えた分は名前順の最後を
    /// 外していた (2026-12-05 作者の決定「2 万を超える可能性もある」「超えたら、古いものから見張りを外す」で、100,000 個にした)。
    /// </summary>
    public const int MaxFolders = 100000;

    /// <summary>
    /// 一覧に出た名前が、中へ入ってよいフォルダの名前か ("." と ".."、区切りや NUL を含む名前は入らない)。
    /// </summary>
    public static bool IsFolderName(string name) =>
        name.Length > 0 && name is not ("." or "..") && name.IndexOfAny(['/', '\\', '\0']) < 0;

    /// <summary>フォルダを指すリンクの先が、取得元のフォルダに対してどこにあるか (どちらも、サーバーが答えた正規のパスで比べる)。</summary>
    public enum LinkTarget
    {
        /// <summary>取得元の外 (取得元の中でも、取得元そのものでも、その上の階層でもない)。中へ入ってよい。</summary>
        Outside,

        /// <summary>取得元の中、取得元そのもの、または取得元の上の階層。入らない (同じファイルを二重に取得しない)。</summary>
        Overlapping,

        /// <summary>確かめられない (サーバーが、リンクをたどった先を答えていない・答えが絶対パスでない)。入らない。</summary>
        Unknown,
    }

    /// <summary>
    /// フォルダを指すリンクの先が、取得元の外かを決める。
    /// </summary>
    /// <param name="rootReal">取得元のフォルダの正規のパス (サーバーの答え)。</param>
    /// <param name="relative">リンクの、取得元からの相対パス。</param>
    /// <param name="targetReal">リンクのパスの正規の形 (サーバーの答え。リンクをたどった先)。</param>
    public static LinkTarget ClassifyLinkTarget(string rootReal, string relative, string targetReal)
    {
        var root = TrimSlash(rootReal);
        var target = TrimSlash(targetReal);
        if (!IsCanonical(root) || !IsCanonical(target))
        {
            return LinkTarget.Unknown;
        }

        // リンクそのもののパスが返ってきた。リンクのパスは、その正規の形にはならないので、サーバーはリンクをたどった先を答えていない。
        if (target == (root == "/" ? "/" + relative : root + "/" + relative))
        {
            return LinkTarget.Unknown;
        }

        if (IsWithin(target, root, StringComparison.Ordinal) || IsWithin(root, target, StringComparison.Ordinal))
        {
            return LinkTarget.Overlapping;
        }

        // 綴りの大文字小文字だけが違えば重なる。大文字小文字を区別しないサーバーでは、同じ場所かもしれない。見分けられないので、入らない
        // (codex2 k2 B)。
        return IsWithin(target, root, StringComparison.OrdinalIgnoreCase) || IsWithin(root, target, StringComparison.OrdinalIgnoreCase)
            ? LinkTarget.Unknown
            : LinkTarget.Outside;
    }

    private static string TrimSlash(string path) => path.Length > 1 ? path.TrimEnd('/') is { Length: > 0 } trimmed ? trimmed : "/" : path;

    /// <summary>絶対パスで、"." や ".." の部分や、空の部分 ("//")、別の区切り ("\") を含まないか。</summary>
    private static bool IsCanonical(string path)
    {
        if (path.Length == 0 || path[0] != '/' || path.Contains((char)92))
        {
            return false;
        }

        if (path.Length == 1)
        {
            return true;
        }

        foreach (var part in path.AsSpan(1).Split('/'))
        {
            var name = path.AsSpan(1)[part];
            if (name.Length == 0 || name is "." or "..")
            {
                return false;
            }
        }

        return true;
    }

    /// <summary><paramref name="path"/> が、<paramref name="ancestor"/> そのものか、その下か。</summary>
    private static bool IsWithin(string path, string ancestor, StringComparison comparison) =>
        ancestor == "/" || string.Equals(path, ancestor, comparison)
        || (path.Length > ancestor.Length && path[ancestor.Length] == '/' && path.StartsWith(ancestor, comparison));

    /// <summary>相対パスの階層の数 (取得元の直下は 0)。</summary>
    public static int DepthOf(string relative)
    {
        var depth = 0;
        foreach (var c in relative)
        {
            if (c == '/')
            {
                depth++;
            }
        }

        return depth;
    }
}
