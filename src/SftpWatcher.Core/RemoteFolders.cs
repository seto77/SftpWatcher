namespace SftpWatcher.Core;

/// <summary>
/// 取得元のサブフォルダの扱い (2026-12-03)。取得元のフォルダの下を、サブフォルダも含めて監視し、フォルダ構造ごと保存先へ写す。
/// サブフォルダの中のファイルの名前は、取得元からの相対パス (区切りは '/'、例 <c>123456/data_000001.img</c>)。
/// </summary>
public static class RemoteFolders
{
    /// <summary>サブフォルダの階層の上限。これより深いフォルダの中は見ない (輪になった構造などで、走査が終わらなくならないように)。</summary>
    public const int MaxDepth = 32;

    /// <summary>1 回の走査で入るサブフォルダの数の上限 (取得元を誤って大きな場所にしたときに、走査が終わらなくならないように)。</summary>
    public const int MaxFolders = 20000;

    /// <summary>
    /// 一覧に出た名前が、中へ入ってよいフォルダの名前か ("." と ".."、区切りや NUL を含む名前は入らない)。
    /// </summary>
    public static bool IsFolderName(string name) =>
        name.Length > 0 && name is not ("." or "..") && name.IndexOfAny(['/', '\\', '\0']) < 0;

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
