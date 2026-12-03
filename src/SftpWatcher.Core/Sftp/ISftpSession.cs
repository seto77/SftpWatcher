namespace SftpWatcher.Core.Sftp;

/// <summary>
/// SFTP の操作を、このアプリが必要とする読み取り系だけに絞った抽象。
/// 接続・列挙・属性取得・ダウンロード・範囲の読み出し・名前だけの一覧以外 (アップロード、削除、改名、属性変更、任意のシェル実行) は
/// 意図的に持たせていない — サーバー側を変更しないことを型で保証するため。名前だけの一覧も、決まった形の読み取り専用のコマンドしか送れない。
/// </summary>
public interface ISftpSession : IAsyncDisposable
{
    bool IsConnected { get; }

    /// <summary>接続時に検証したホスト鍵 (接続前は null)。</summary>
    HostKeyInfo? HostKey { get; }

    /// <summary>
    /// 接続した直後の作業ディレクトリ (ふつうはホームディレクトリ)。分からなければ null。
    /// リモートのフォルダを選ぶ画面で、最初に開く場所として使う。
    /// </summary>
    string? InitialDirectory { get; }

    /// <summary>直近の一覧取得が READDIR の先行発行で行われたか (指定しても、使えなければ逐次へ戻る)。</summary>
    bool LastListingWasPipelined { get; }

    /// <summary>
    /// 直近に最後まで読み終えた一覧取得の計測 (サーバーの判定に使う)。計測を持たない実装、まだ一覧を取っていない、
    /// 直近の一覧が途中で失敗した、のいずれかなら null。
    /// </summary>
    ListingMeasurement? LastListing => null;

    /// <summary>
    /// この接続の認証で、利用者が質問 (ワンタイムコード等) に答え、その答えを次の接続では使い回せない。
    /// true なら、同じ接続先へもう 1 本張ると、利用者にもう一度入力を求めることになる。
    /// </summary>
    bool UsedInteractiveInput => false;

    /// <summary>
    /// この接続の認証で、サーバーが質問 0 件の案内 (「スマートフォンで承認してください」など) を出した後、しばらく待たされてから
    /// 認証が進んだ。人の操作 (承認) を待っていたと思われる。true なら、同じ接続先へもう 1 本張ると、もう一度承認を求めることになる。
    /// </summary>
    bool HumanActionLikely => false;

    Task ConnectAsync(CancellationToken cancellationToken);

    /// <summary>
    /// ディレクトリを列挙する。項目は届いた順に逐次返すので、呼び出し側は全件の取得完了を待たずに処理を始められる。
    /// </summary>
    /// <param name="pipelineDepth">READDIR を先行発行する数。1 なら逐次。</param>
    IAsyncEnumerable<RemoteEntry> ListDirectoryAsync(string path, int pipelineDepth, CancellationToken cancellationToken);

    /// <summary>1 項目の属性を取得する。存在しなければ null。</summary>
    Task<RemoteEntry?> GetAttributesAsync(string path, CancellationToken cancellationToken);

    /// <summary>
    /// シンボリックリンクをたどった先の属性を取得する。存在しない (リンク切れを含む) なら null。
    /// </summary>
    Task<RemoteEntry?> GetTargetAttributesAsync(string path, CancellationToken cancellationToken);

    /// <summary>
    /// パスの正規の形 (絶対パス。リンクをたどった先) を、サーバーに問い合わせる (REALPATH。読み取りだけの問い合わせ)。
    /// フォルダを指すリンクの先が、取得元の外にあるかを確かめるのに使う (<see cref="WatchOptions.FollowFolderSymlinks"/>)。
    /// </summary>
    /// <returns>
    /// サーバーの答え。パスが無い、またはこの実装が問い合わせを持たないときは null (呼び出し側は「確かめられなかった」として扱う)。
    /// リンクをたどらずに、渡したパスを整えただけの答えを返すサーバーもある (呼び出し側で見分ける)。
    /// </returns>
    Task<string?> GetRealPathAsync(string path, CancellationToken cancellationToken) => Task.FromResult<string?>(null);

    /// <summary>ファイルの内容を <paramref name="output"/> へ書き出す。</summary>
    Task DownloadAsync(string path, Stream output, CancellationToken cancellationToken);

    /// <summary>
    /// ファイルのいくつかの範囲を読む (読み取り専用で 1 回だけ開く。リンクはたどる)。取得した後の内容の読み直しに使う。
    /// </summary>
    /// <returns>
    /// 範囲ごとの、読めたバイト列 (渡した順)。ファイルの終わりに達した範囲は、求めた長さより短い。ファイルが無い、
    /// またはこの実装が範囲の読み出しを持たないときは null (呼び出し側は「比べられなかった」として扱う)。
    /// </returns>
    Task<byte[][]?> ReadRangesAsync(string path, IReadOnlyList<(long Offset, int Length)> ranges, CancellationToken cancellationToken) =>
        Task.FromResult<byte[][]?>(null);

    /// <summary>
    /// サーバーで、名前だけの一覧を返す読み取り専用のコマンドを実行する (一覧の取得に時間がかかるサーバーで、新しい画像を早く見つけるため)。
    /// コマンドは <see cref="NameListingScript"/> が決まった形で作る — 任意のコマンドは渡せない (サーバーを変更しないことを型で保つ)。
    /// 既定の実装は「使えない」を返す。
    /// </summary>
    Task<NameListingResult> ListNamesAsync(string directory, NameListingCommand command, NameListingLimits limits, CancellationToken cancellationToken) =>
        Task.FromResult(NameListingResult.NotSupported("この接続では、サーバーでコマンドを実行できません。"));
}

/// <summary>セッションを作る側。監視用と転送用で別々の接続を張るために使う。</summary>
public interface ISftpSessionFactory
{
    ISftpSession Create(ConnectionSettings settings);
}
