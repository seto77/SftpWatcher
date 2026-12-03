using System.Security.Cryptography;
using System.Text;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace SftpWatcher.Core.Sftp;

/// <summary>秘密鍵のファイルを読み込む。</summary>
internal static class PrivateKeyLoader
{
    /// <summary>
    /// 秘密鍵を読み込む。パスフレーズが要るのに渡されていなければ <see cref="SshPassPhraseNullOrEmptyException"/>。
    /// </summary>
    /// <remarks>
    /// SSH.NET (2026.0.1) は、PEM 形式の鍵の中身が ASN.1 の標準形 (DER) で書かれていないと読み込めない。
    /// 実際には、長さの書き方が標準形から少し外れた RSA 鍵を出力するツールがあり (サーバー会社の管理画面が発行した鍵で確認)、
    /// OpenSSH はそれをそのまま読める。そこで、SSH.NET が読めなかったときは .NET 標準の読み込みで受け、
    /// 標準形に書き直してから SSH.NET へ渡す。鍵そのもの (数値) は変わらない。
    /// </remarks>
    public static PrivateKeyFile Load(string path, string? passphrase)
    {
        try
        {
            return string.IsNullOrEmpty(passphrase) ? new PrivateKeyFile(path) : new PrivateKeyFile(path, passphrase);
        }
        catch (SshPassPhraseNullOrEmptyException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not (IOException or UnauthorizedAccessException or OutOfMemoryException))
        {
            if (TryNormalize(path, passphrase) is { } normalizedPem)
            {
                return new PrivateKeyFile(new MemoryStream(Encoding.ASCII.GetBytes(normalizedPem)));
            }

            throw;
        }
    }

    /// <summary>PEM 形式の RSA / 楕円曲線の鍵を、.NET で読み直して標準形の PEM に書き直す。できなければ null。</summary>
    private static string? TryNormalize(string path, string? passphrase)
    {
        string pem;
        try
        {
            pem = File.ReadAllText(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        if (!pem.Contains("-----BEGIN", StringComparison.Ordinal) || pem.Contains("OPENSSH PRIVATE KEY", StringComparison.Ordinal))
        {
            // OpenSSH 独自の形式は ASN.1 ではないので、この書き直しの対象外。
            return null;
        }

        try
        {
            using var rsa = RSA.Create();
            Import(rsa, pem, passphrase);
            return rsa.ExportRSAPrivateKeyPem();
        }
        catch (Exception ex) when (ex is CryptographicException or ArgumentException)
        {
        }

        try
        {
            using var ecdsa = ECDsa.Create();
            Import(ecdsa, pem, passphrase);
            return ecdsa.ExportECPrivateKeyPem();
        }
        catch (Exception ex) when (ex is CryptographicException or ArgumentException)
        {
            return null;
        }
    }

    private static void Import(AsymmetricAlgorithm key, string pem, string? passphrase)
    {
        if (pem.Contains("ENCRYPTED PRIVATE KEY", StringComparison.Ordinal) && !string.IsNullOrEmpty(passphrase))
        {
            key.ImportFromEncryptedPem(pem, passphrase);
        }
        else
        {
            key.ImportFromPem(pem);
        }
    }
}

/// <summary>接続を試す前に、秘密鍵のファイルを読めるか (パスフレーズが要るか) を確かめる。</summary>
public static class PrivateKeyCheck
{
    public enum Result
    {
        Ok,

        /// <summary>パスフレーズが要る、または渡したパスフレーズが違う。</summary>
        NeedsPassphrase,

        /// <summary>ファイルが無い、または秘密鍵として読めない。</summary>
        Unreadable,
    }

    public static Result Check(string path, string? passphrase, out string? problem)
    {
        problem = null;
        try
        {
            using var key = PrivateKeyLoader.Load(path, passphrase);
            return Result.Ok;
        }
        catch (SshPassPhraseNullOrEmptyException)
        {
            return Result.NeedsPassphrase;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            problem = $"秘密鍵のファイルを開けません: {ex.Message}";
            return Result.Unreadable;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // パスフレーズを渡しているのに読めないときは、パスフレーズ違いの可能性が高い。
            if (!string.IsNullOrEmpty(passphrase))
            {
                return Result.NeedsPassphrase;
            }

            problem = $"秘密鍵として読み込めません ({ex.Message})。OpenSSH、PEM または PuTTY (.ppk バージョン 2・3) の秘密鍵ファイルを選んでください。公開鍵 (.pub) は使用できません。";
            return Result.Unreadable;
        }
    }
}
