using System.Security.Cryptography;

namespace SftpWatcher.Core;

/// <summary>ファイルの一部分の位置と大きさ、その内容の SHA-256 (16 進の小文字)。</summary>
public readonly record struct ContentSample(long Offset, int Length, string Hash);

/// <summary>
/// 転送で流れてくる内容から、あとで「リモートの内容が変わっていないか」を確かめるための見本 (先頭・中央・末尾の各 4 KiB のハッシュ) を取る。
/// </summary>
/// <remarks>
/// <para>
/// 見比べの相手を「手元の完成ファイル」ではなく「転送したときの内容」にするためのもの。手元のファイルは、解析ソフトや利用者が
/// 同じ大きさのまま書き換えることがあり、それをリモートの変化と取り違えたくない。転送のときに流れてきたバイト列から取るので、
/// 追加の読み出しは要らず、手元のファイルのロックや書き換えの影響も受けない。
/// </para>
/// <para>
/// 3 か所にするのは、末尾だけだと、末尾を先に書く書き手や、途中にだけ穴が残る場合を拾えないため。
/// 小さいファイルでは 3 か所が重なるので、重なる範囲は 1 つにまとめる (12 KiB 以下なら実質ファイル全体になる)。
/// 画像の形式は見ない。
/// </para>
/// </remarks>
internal sealed class ContentSampler : IDisposable
{
    /// <summary>1 か所あたりの大きさ。</summary>
    public const int BlockBytes = 4096;

    private readonly (long Offset, int Length)[] _ranges;
    private readonly IncrementalHash[] _hashes;
    private readonly int[] _taken;

    public ContentSampler(long size)
    {
        _ranges = RangesFor(size);
        _hashes = [.. _ranges.Select(_ => IncrementalHash.CreateHash(HashAlgorithmName.SHA256))];
        _taken = new int[_ranges.Length];
    }

    /// <summary>
    /// 大きさ <paramref name="size"/> のファイルで見本にする範囲 (先頭・中央・末尾の各 4 KiB。重なるものはまとめ、位置の順に並べる)。
    /// </summary>
    public static (long Offset, int Length)[] RangesFor(long size)
    {
        if (size <= 0)
        {
            return [];
        }

        var block = Math.Min(BlockBytes, size);
        var middle = Math.Max(0, Math.Min(size - block, (size / 2) - (block / 2)));
        (long Start, long End)[] wanted = [(0, block), (middle, middle + block), (size - block, size)];
        var merged = new List<(long Start, long End)>();
        foreach (var range in wanted)
        {
            if (merged.Count > 0 && range.Start <= merged[^1].End)
            {
                merged[^1] = (merged[^1].Start, Math.Max(merged[^1].End, range.End));
            }
            else
            {
                merged.Add(range);
            }
        }

        return [.. merged.Select(range => (range.Start, (int)(range.End - range.Start)))];
    }

    /// <summary>位置 <paramref name="offset"/> から書かれた内容を渡す (転送の順に、重複なく)。</summary>
    public void Append(long offset, ReadOnlySpan<byte> data)
    {
        for (var i = 0; i < _ranges.Length; i++)
        {
            var (start, length) = _ranges[i];
            var from = Math.Max(start, offset);
            var to = Math.Min(start + length, offset + data.Length);
            if (from < to)
            {
                _hashes[i].AppendData(data.Slice((int)(from - offset), (int)(to - from)));
                _taken[i] += (int)(to - from);
            }
        }
    }

    /// <summary>
    /// 取り終えた見本。どれかの範囲を最後まで受け取れていなければ (転送が予定の大きさに届かなかった) null。
    /// </summary>
    public ContentSample[]? Finish()
    {
        if (_ranges.Length == 0)
        {
            return null;
        }

        var samples = new ContentSample[_ranges.Length];
        for (var i = 0; i < _ranges.Length; i++)
        {
            if (_taken[i] != _ranges[i].Length)
            {
                return null;
            }

            samples[i] = new ContentSample(_ranges[i].Offset, _ranges[i].Length, Convert.ToHexStringLower(_hashes[i].GetCurrentHash()));
        }

        return samples;
    }

    /// <summary>リモートから読んだ範囲のハッシュ (見本と比べる側)。</summary>
    public static string HashOf(ReadOnlySpan<byte> data) => Convert.ToHexStringLower(SHA256.HashData(data));

    public void Dispose()
    {
        foreach (var hash in _hashes)
        {
            hash.Dispose();
        }
    }
}
