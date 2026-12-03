namespace SftpWatcher.Core.Sftp;

/// <summary>
/// 一覧の列挙が終わらない (終わりの合図が届かない) ことに気付くための見張り。列挙 1 回につき 1 つ使う。
/// </summary>
/// <remarks>
/// <para>
/// サーバーの不具合で、読み取り位置が進まずに同じ項目を何度も返したり、空の応答を返し続けたりすると、
/// 列挙は「項目は届いているので進んでいる」ように見えたまま、いつまでも終わらない。次の 2 つで打ち切る。
/// </para>
/// <list type="bullet">
/// <item>
/// 同じ項目の繰り返し: 基準にした名前が、その後 <see cref="MaxRepeats"/> 回また現れたら、繰り返しとみなす。
/// 基準は、受け取った件数が 1、2、4、8… 件目になるたびに、その項目へ移す (移すたびに数え直す)。こうすると、
/// 最後の応答だけを繰り返す場合も、一覧の全体を最初から繰り返す場合も、周期の数倍の件数を受け取ったところで気付ける。
/// 覚えるのは名前 1 つだけなので、10 万件の一覧でもメモリを使わない。
/// 正常な一覧に同じ名前が 2 回出る機器があっても、誤って打ち切らない (基準の後に、同じ名前がさらに 3 回必要)。
/// </item>
/// <item>空の応答の連続: 項目が 0 件で、終わりの合図でもない応答が <see cref="MaxEmptyResponses"/> 回続いたら、打ち切る。</item>
/// </list>
/// </remarks>
internal sealed class ListingCycleGuard
{
    /// <summary>基準にした名前が、この回数また現れたら、繰り返しとみなす。</summary>
    internal const int MaxRepeats = 3;

    /// <summary>項目が 0 件の応答が、この回数続いたら、終わりの合図が来ないとみなす。</summary>
    internal const int MaxEmptyResponses = 64;

    private string? _anchor;
    private long _nextAnchorAt = 1;
    private int _repeats;
    private int _emptyResponses;

    /// <summary>受け取った項目の数。</summary>
    public long Count { get; private set; }

    /// <summary>項目を 1 件受け取った。同じ項目の繰り返しと判断したら true (列挙を打ち切る)。</summary>
    public bool Note(string name)
    {
        _emptyResponses = 0;
        Count++;
        if (_anchor is not null && string.Equals(name, _anchor, StringComparison.Ordinal) && ++_repeats >= MaxRepeats)
        {
            return true;
        }

        if (Count == _nextAnchorAt)
        {
            _anchor = name;
            _repeats = 0;
            _nextAnchorAt *= 2;
        }

        return false;
    }

    /// <summary>項目が 0 件の応答を受け取った。続きすぎていたら true (列挙を打ち切る)。</summary>
    public bool NoteEmptyResponse() => ++_emptyResponses >= MaxEmptyResponses;
}
