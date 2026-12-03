namespace SftpWatcher.Core.Sftp;

/// <summary>提示されたホスト鍵を、登録済みのフィンガープリントと照合する。</summary>
public static class HostKeyVerifier
{
    public enum Verdict
    {
        /// <summary>登録済みのものと一致した。</summary>
        Trusted,

        /// <summary>登録が 1 つも無い。利用者に確認する余地がある。</summary>
        Unknown,

        /// <summary>登録があるのに一致しない。必ず拒否する。</summary>
        Mismatch,
    }

    public static Verdict Verify(IReadOnlyList<string> trusted, HostKeyInfo presented)
    {
        var any = false;
        foreach (var raw in trusted)
        {
            var entry = raw?.Trim();
            if (string.IsNullOrEmpty(entry))
            {
                continue;
            }

            any = true;
            if (Matches(entry, presented))
            {
                return Verdict.Trusted;
            }
        }

        return any ? Verdict.Mismatch : Verdict.Unknown;
    }

    /// <summary>1 つの登録文字列が、提示された鍵と一致するか。</summary>
    public static bool Matches(string trustedEntry, HostKeyInfo presented)
    {
        var entry = trustedEntry.Trim();

        if (LooksLikeMd5(entry))
        {
            var md5 = entry.StartsWith("MD5:", StringComparison.OrdinalIgnoreCase) ? entry[4..] : entry;
            return string.Equals(md5.Replace(":", ""), presented.FingerprintMd5.Replace(":", ""), StringComparison.OrdinalIgnoreCase);
        }

        // SHA256 の Base64 は大文字小文字を区別する。接頭辞と末尾の '=' だけ取り除いて比べる。
        return string.Equals(NormalizeSha256(entry), NormalizeSha256(presented.FingerprintSha256), StringComparison.Ordinal);
    }

    public static string NormalizeSha256(string value)
    {
        var v = value.Trim();
        if (v.StartsWith("SHA256:", StringComparison.OrdinalIgnoreCase))
        {
            v = v[7..];
        }

        return v.TrimEnd('=');
    }

    private static bool LooksLikeMd5(string entry)
    {
        if (entry.StartsWith("MD5:", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // aa:bb:... の 16 バイト表記
        var parts = entry.Split(':');
        return parts.Length == 16 && parts.All(p => p.Length == 2 && p.All(Uri.IsHexDigit));
    }
}
