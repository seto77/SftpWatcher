namespace SftpWatcher.Core;

/// <summary>
/// 保存先の全体に届かない (ドライブが準備できていない、共有が切れた、作業フォルダに届かない)。
/// 画像 1 枚の失敗ではないので、画像ごとの失敗の回数には数えない。保存先の単位で転送・採用・差し替え・掃除を止め、
/// 戻るのを待つ (<see cref="WatcherState.DestinationUnavailable"/>)。
/// </summary>
public sealed class LocalDestinationUnavailableException : Exception
{
    public LocalDestinationUnavailableException(string message, Exception? inner = null) : base(message, inner) { }
}

/// <summary>保存先を確かめる手段 (試験で差し替えられるように切り出してある)。</summary>
internal interface IDestinationProbe
{
    /// <summary>保存先のフォルダと作業フォルダに届くか (軽い確認。何も作らない)。</summary>
    bool IsReachable(string directory, string stateDirectory);

    /// <summary>
    /// 保存先が戻ったかを確かめる: 届くか、監視を始めたときと同じ保存先か (持ち主の記録 <c>owner.json</c> の保存先 ID と取得元)、
    /// 作業フォルダへ実際に書けるか。新しいフォルダは作らない。
    /// </summary>
    /// <param name="store">監視を始めたときの保存先 (外れる前のもの)。</param>
    /// <param name="expectedId">監視を始めたときに読んだ保存先 ID。読めていなければ null — そのときは、同じとはみなさない。</param>
    DestinationCheck Check(LocalFileStore store, string? expectedId);
}

/// <summary>実物の保存先を確かめる。</summary>
internal sealed class DestinationProbe : IDestinationProbe
{
    public static readonly DestinationProbe Instance = new();

    public bool IsReachable(string directory, string stateDirectory)
    {
        try
        {
            // ドライブが準備できていないとき・共有が切れているとき、Directory.Exists は例外にせず false を返す。
            return Directory.Exists(directory) && Directory.Exists(stateDirectory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    public DestinationCheck Check(LocalFileStore store, string? expectedId)
    {
        if (!IsReachable(store.Directory, store.StateDirectory))
        {
            return DestinationCheck.NotReachable;
        }

        // 保存先 ID の照合と、試し書き。作成日時は使わない (NAS では、つなぎ直しで変わることがある)。
        return store.VerifySameDestination(expectedId);
    }

    /// <summary>
    /// 手元の入出力の失敗が、保存先の全体に届かないことを表すエラーか (画像 1 枚の問題ではなく)。
    /// </summary>
    public static bool IsDeviceLevelFailure(Exception ex)
    {
        // Windows のエラー番号 (HRESULT の下位 16 ビット)。共有違反 (32)・容量不足 (39, 112)・アクセス拒否 (5) は含めない。
        const int facilityWin32 = unchecked((int)0x80070000);
        if ((ex.HResult & unchecked((int)0xFFFF0000)) != facilityWin32)
        {
            return false;
        }

        return (ex.HResult & 0xFFFF) is
            21      // ERROR_NOT_READY: デバイスの準備ができていない
            or 53   // ERROR_BAD_NETPATH: ネットワーク パスが見つからない
            or 55   // ERROR_DEV_NOT_EXIST: ネットワーク上のデバイスが無い
            or 59   // ERROR_UNEXP_NET_ERR
            or 64   // ERROR_NETNAME_DELETED: ネットワーク名が使えなくなった
            or 67   // ERROR_BAD_NET_NAME
            or 433  // ERROR_NO_SUCH_DEVICE
            or 1006 // ERROR_FILE_INVALID: ボリュームが外部で変更され、開いているファイルが無効になった
            or 1117 // ERROR_IO_DEVICE: 入出力デバイス エラー
            or 1167 // ERROR_DEVICE_NOT_CONNECTED
            or 1231 // ERROR_NETWORK_UNREACHABLE
            or 1617; // ERROR_DEVICE_REMOVED
    }
}
