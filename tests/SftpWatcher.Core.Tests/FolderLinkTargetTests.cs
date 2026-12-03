using SftpWatcher.Core;

namespace SftpWatcher.Core.Tests;

/// <summary>
/// フォルダを指すシンボリックリンクの先が、取得元の外かの判断 (2026-12-03)。どちらのパスも、サーバーが答えた正規のパスで比べる。
/// 入ってよいのは「外」と確かめられたときだけ。取得元と重なる場所、確かめられない答えでは、入らない。
/// </summary>
public sealed class FolderLinkTargetTests
{
    [Theory]
    [InlineData("/data/exp", "latest", "/elsewhere/run7", RemoteFolders.LinkTarget.Outside)]
    [InlineData("/data/exp", "latest", "/data/exp2", RemoteFolders.LinkTarget.Outside)]            // 名前の先頭が同じだけ
    [InlineData("/data/exp2", "latest", "/data/exp", RemoteFolders.LinkTarget.Outside)]
    [InlineData("/data/exp/", "latest", "/elsewhere/run7/", RemoteFolders.LinkTarget.Outside)]     // 末尾の区切りは無視する
    [InlineData("/data/exp", "latest", "/data/exp/123456", RemoteFolders.LinkTarget.Overlapping)]  // 取得元の中
    [InlineData("/data/exp", "latest", "/data/exp", RemoteFolders.LinkTarget.Overlapping)]         // 取得元そのもの
    [InlineData("/data/exp", "latest", "/data", RemoteFolders.LinkTarget.Overlapping)]             // 取得元の上の階層
    [InlineData("/data/exp", "latest", "/", RemoteFolders.LinkTarget.Overlapping)]
    [InlineData("/", "latest", "/elsewhere", RemoteFolders.LinkTarget.Overlapping)]                // 取得元がいちばん上: どこも中
    [InlineData("/data/exp", "latest", "/data/exp/latest", RemoteFolders.LinkTarget.Unknown)]      // リンクそのもののパス (たどっていない)
    [InlineData("/data/exp", "a/latest", "/data/exp/a/latest", RemoteFolders.LinkTarget.Unknown)]
    [InlineData("/", "latest", "/latest", RemoteFolders.LinkTarget.Unknown)]
    [InlineData("data/exp", "latest", "/elsewhere", RemoteFolders.LinkTarget.Unknown)]             // 絶対パスでない
    [InlineData("/data/exp", "latest", "elsewhere", RemoteFolders.LinkTarget.Unknown)]
    [InlineData("/data/exp", "latest", "", RemoteFolders.LinkTarget.Unknown)]
    [InlineData("/data/exp", "latest", "/elsewhere/../data/exp", RemoteFolders.LinkTarget.Unknown)] // 整っていないパス
    [InlineData("/data/exp", "latest", "/elsewhere/./x", RemoteFolders.LinkTarget.Unknown)]
    [InlineData("/data/exp", "latest", "/elsewhere//x", RemoteFolders.LinkTarget.Unknown)]
    [InlineData("/data/exp", "latest", "/Data/Exp/123456", RemoteFolders.LinkTarget.Unknown)]       // 綴りの大文字小文字だけが違えば、取得元の中
    [InlineData("/data/exp", "latest", "/DATA", RemoteFolders.LinkTarget.Unknown)]                  // 同じく、取得元の上の階層
    [InlineData("/data/exp", "latest", "/DATA/EXP", RemoteFolders.LinkTarget.Unknown)]
    [InlineData("/data/exp", "latest", "/Data/Exp2", RemoteFolders.LinkTarget.Outside)]             // 大文字小文字を無視しても、重ならない
    [InlineData("/data/exp", "latest", "/elsewhere\\run7", RemoteFolders.LinkTarget.Unknown)]     // 別の区切りが混ざっている
    [InlineData("/data\\exp", "latest", "/elsewhere/run7", RemoteFolders.LinkTarget.Unknown)]
    public void リンクの先が取得元の外かを_正規のパスで決める(string root, string relative, string target, RemoteFolders.LinkTarget expected) =>
        Assert.Equal(expected, RemoteFolders.ClassifyLinkTarget(root, relative, target));
}
