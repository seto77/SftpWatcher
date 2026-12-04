namespace SftpWatcher.Core;

/// <summary>リモートのディレクトリ項目の種類。</summary>
public enum RemoteEntryKind
{
    File,
    Directory,
    Symlink,
    Other,

    /// <summary>サーバーが属性を返さなかったので、種類もサイズも分からない。</summary>
    Unknown,
}

/// <summary>リモートの 1 項目について、一覧取得または属性取得で観測した内容。</summary>
public readonly record struct RemoteEntry(string Name, long Size, DateTime LastWriteTimeUtc, RemoteEntryKind Kind);

/// <summary>転送待ちの中からどれを先に取るか (既定は <see cref="OldestFirst"/>。作者の決定、2026-11-26)。</summary>
public enum TransferOrder
{
    /// <summary>更新日時の新しいものを優先する。古いものが永久に待たされないよう、一定の割合で古い側からも取る。</summary>
    NewestFirst,

    /// <summary>
    /// 更新日時の古いものから順に取る (既定)。条件を変えながら進める実験で、届く順が実験の順と入れ替わると解析する人が混乱するため。
    /// ただし並べるのは「いま転送待ちのもの」の中だけで、同時の転送・安定待ち・再試行により、届く順は前後しうる。
    /// </summary>
    OldestFirst,
}

/// <summary>接続に必要な設定。パスワード等はメモリ上にだけ持ち、ログには出さない。</summary>
public sealed record ConnectionSettings
{
    public required string Host { get; init; }
    public int Port { get; init; } = 22;
    public required string UserName { get; init; }
    public string? Password { get; init; }
    public string? PrivateKeyPath { get; init; }
    public string? PrivateKeyPassphrase { get; init; }

    /// <summary>
    /// 信頼するホスト鍵のフィンガープリント。<c>SHA256:xxxx</c> (OpenSSH の表記) または MD5 の 16 進 (<c>aa:bb:...</c>)。
    /// 空のときは <see cref="UnknownHostKeyHandler"/> に確認を求め、それも無ければ接続を拒否する。
    /// </summary>
    public IReadOnlyList<string> TrustedHostKeyFingerprints { get; init; } = [];

    /// <summary>
    /// 信頼済みの登録が 1 つも無いときに、提示されたホスト鍵を受け入れるかどうかを利用者に尋ねる。
    /// 登録があるのに一致しない場合は呼ばれず、必ず拒否する。
    /// </summary>
    public Func<HostKeyInfo, bool>? UnknownHostKeyHandler { get; init; }

    /// <summary>
    /// keyboard-interactive 認証で、アプリが自動では答えられない質問 (ワンタイムコード等) を利用者に尋ねる。通信のスレッドから呼ばれる。
    /// 答えの文字列を返す。取り消されたら null を返す (空の回答は送らず、「認証の入力が必要」として接続をやめる)。
    /// <see cref="InteractivePrompt.CancellationToken"/> が取り消されたら、開いている質問画面を閉じて null を返すこと。
    /// </summary>
    public Func<InteractivePrompt, string?>? InteractivePromptHandler { get; init; }

    /// <summary>
    /// 認証の途中でサーバーが出した、答えの要らない案内 (バナー、質問 0 件の説明「スマートフォンで承認してください」など) を受け取る。
    /// 通信のスレッドから呼ばれる。待たずにすぐ戻ること (閉じる操作を待つと、認証が時間切れになる)。
    /// </summary>
    public Action<AuthenticationNotice>? AuthenticationNoticeHandler { get; init; }

    /// <summary>
    /// 質問が届いてから、利用者が答え終えるまで待つ時間 (1 回の質問のまとまりごと)。
    /// keyboard-interactive の途中でサーバーの応答を待つ時間にも使う (質問を出さずに、スマートフォンでの承認を待つサーバーがあるため)。
    /// </summary>
    /// <remarks>
    /// 既定は 90 秒。OpenSSH は、接続から 120 秒 (LoginGraceTime の既定) で認証が終わらないと接続を閉じる。
    /// それより先にこちらから諦めるようにしてある (サーバーに閉じられると、OpenSSH 9.8 以降では「制限時間切れ」として
    /// 重い罰点が付く。こちらから閉じる方が軽い)。サーバーの制限がもっと短くて先に閉じられた場合は、
    /// 「入力を待っている間にサーバーが接続を閉じた」として、入力待ちの扱いになる。
    /// </remarks>
    public TimeSpan InteractiveAnswerTimeout { get; init; } = TimeSpan.FromSeconds(90);

    /// <summary>
    /// 利用者がその場にいて、質問に答えられるか。false のときは <see cref="InteractivePromptHandler"/> を呼ばず、
    /// 人の入力が要る質問が来たら <see cref="Sftp.SftpInteractionRequiredException"/> で接続をやめる (無人の再接続で使う)。
    /// </summary>
    public bool Attended { get; init; } = true;

    /// <summary>
    /// 利用者が質問画面で答えた「パスワードの質問」を、監視が続く間だけ覚えておく入れ物 (無人の再接続で同じ質問に答えるため)。
    /// null なら覚えない。<see cref="WatcherController"/> は、指定が無ければ監視ごとに 1 つ作る。
    /// </summary>
    public Sftp.AuthenticationMemory? AuthenticationMemory { get; init; }

    /// <summary>
    /// 接続の中の出来事 (認証の方式と結果・質問の種類・ホスト鍵・段階ごとの時間) を書く先。詳しいログにだけ書く
    /// (<see cref="IWatcherLog.WriteDetail"/>・Debug)。null なら、このプロセスの詳しいログ (<see cref="Core.DiagnosticLog.Shared"/>) へ書く。
    /// パスワード・質問への答え・パスフレーズ・鍵の中身は、どちらにも書かない。
    /// </summary>
    public IWatcherLog? Log { get; init; }

    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(20);
    public TimeSpan OperationTimeout { get; init; } = TimeSpan.FromSeconds(60);
    public TimeSpan KeepAliveInterval { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>履歴を結び付けるための接続先の識別子 (秘密情報を含まない)。</summary>
    public string Identity => $"{UserName}@{Host}:{Port}";

    /// <summary>
    /// record が自動で作る文字列表現には全プロパティが出てしまうので、パスワードとパスフレーズが
    /// ログや例外メッセージに紛れ込まないよう、秘密でない項目だけにする。
    /// </summary>
    public override string ToString() =>
        $"ConnectionSettings {{ {Identity}, 鍵ファイル={(string.IsNullOrEmpty(PrivateKeyPath) ? "なし" : "あり")}, パスワード={(string.IsNullOrEmpty(Password) ? "なし" : "(非表示)")} }}";
}

/// <summary>サーバーが提示したホスト鍵の情報。</summary>
public sealed record HostKeyInfo(string Host, int Port, string Algorithm, int KeyLength, string FingerprintSha256, string FingerprintMd5)
{
    /// <summary>OpenSSH と同じ表記 (<c>SHA256:xxxx</c>)。</summary>
    public string DisplaySha256 => "SHA256:" + FingerprintSha256;
}

/// <summary>keyboard-interactive 認証でサーバーが求めた入力 (1 問ぶん)。</summary>
/// <param name="Instruction">サーバーが質問に添えた説明 (直前に届いた、質問 0 件の説明を含む)。無ければ空。</param>
/// <param name="Request">質問文そのもの (例: <c>Verification code:</c>)。画面では、入力欄のそばに必ず見えるように出す。</param>
/// <param name="IsEchoed">入力を画面に見せてよいか。false なら伏せ字にする。</param>
public sealed record InteractivePrompt(string Instruction, string Request, bool IsEchoed)
{
    /// <summary>認証の途中でサーバーが出したバナー (利用の注意など)。無ければ null。長いことがあるので、質問文とは別の場所に出す。</summary>
    public string? Banner { get; init; }

    /// <summary>この質問を取り下げる合図 (時間切れ・停止・サーバー側の切断)。取り消されたら、質問画面を閉じて null を返す。</summary>
    public CancellationToken CancellationToken { get; init; }

    /// <summary>同じまとまりの中での、この質問の番号 (1 始まり) と、まとまりの質問数。</summary>
    public int Index { get; init; } = 1;

    public int Count { get; init; } = 1;

    /// <summary>質問の種類の見立て (画面の説明用。確実ではない)。</summary>
    public InteractivePromptKind Kind { get; init; }

    /// <summary>
    /// 設定のパスワードを、この接続で既に送って受け付けられなかった (その後で、同じ値を自動では送り直していない)。
    /// 画面では「パスワード欄の値では通りませんでした」と添える。
    /// </summary>
    public bool SavedPasswordWasRejected { get; init; }

    /// <summary>
    /// 設定のパスワードを、ほかの質問への答え (前に覚えた答えなど) と一緒に送ってログインできなかったので、自動では送り直していない。
    /// どれが違っていたのかは分からない (<see cref="SavedPasswordWasRejected"/> とは違い、パスワードが通らなかったとは言わない)。
    /// 画面では、送り直していないことと、どれが違っていたのかは分からないことを添える。
    /// </summary>
    public bool SavedPasswordNotResentAfterCombinedFailure { get; init; }

    /// <summary>
    /// この質問 (同じ文面) に、前にも答えたことがあるか、その答えでログインできなかったか (なぜもう一度尋ねられるのかを、画面に添える)。
    /// 同じまとまりの中に同じ文面の質問が 2 つあるだけでは、付けない。
    /// </summary>
    public PreviousAnswer PreviousAnswer { get; init; }

    /// <summary>前に入力した答えで、ログインできなかったと分かっている (<see cref="PreviousAnswer"/> が拒否のどれか)。</summary>
    public bool PreviousAnswerRejected => PreviousAnswer is PreviousAnswer.Rejected or PreviousAnswer.RejectedWithSavedPassword or PreviousAnswer.RejectedWithAutomatic;

    /// <summary>
    /// 同じ回 (サーバーが 1 度に送ってきた質問のまとまり) の中で、この質問より前の質問と、それにどう答えたか。
    /// 回が変われば (次の回・次の接続) 空から数え直す。答えそのものは含まない。
    /// </summary>
    public IReadOnlyList<EarlierPrompt> Earlier { get; init; } = [];

    /// <summary>
    /// 答えを待つ残りの時間 (この質問を渡した時点で。これを過ぎると取り下げる)。期限は、質問のまとまりごとに 1 つで、
    /// まとまりの最初の質問を渡したときから数える。同じまとまりの 2 問目以降では、前の質問で使った分だけ短くなっている。
    /// </summary>
    public TimeSpan Timeout { get; init; }

    /// <summary>
    /// 答えの期限 (協定世界時)。質問のまとまりごとに 1 つ。画面の残り時間は、ここから計算すると、表示が遅れてもずれない。
    /// 期限の無い呼び出し (試験など) では null。
    /// </summary>
    public DateTimeOffset? DeadlineUtc { get; init; }
}

/// <summary>質問に、前にも答えたことがあるか (<see cref="InteractivePrompt.PreviousAnswer"/>)。</summary>
public enum PreviousAnswer
{
    /// <summary>初めて尋ねる (または、前の答えで通った)。</summary>
    None,

    /// <summary>
    /// 同じ接続の、前の回で答えた質問を、サーバーがもう一度尋ねている。前の答えが通らなかったのかどうかは、まだ分からない
    /// (PAM などは、コードが違うと失敗を返さずに同じ質問を送り直すが、続けて別の確認を求めるサーバーもある)。
    /// </summary>
    AskedAgain,

    /// <summary>前の接続 (または同じ接続の前の方式) で、利用者が入力した答えだけを返した方式が、ログインに失敗した。</summary>
    Rejected,

    /// <summary>
    /// 前の接続で、設定のパスワード (自動で答えたもの) と利用者が入力した答えを一緒に返した方式が、ログインに失敗した。
    /// どちらが違っていたのかは分からない (入力したコードだけが誤りと決めつけない)。
    /// </summary>
    RejectedWithSavedPassword,

    /// <summary>前の接続で、前に覚えた答え (自動で答えたもの) と利用者が入力した答えを一緒に返した方式が、ログインに失敗した。</summary>
    RejectedWithAutomatic,
}

/// <summary>同じ回の中で先に済んだ質問 1 問 (画面で「1 問目は … 答えました」と示すため)。答えそのものは持たない。</summary>
/// <param name="Question">質問文 (無害な 1 行にしたもの)。</param>
/// <param name="Answer">誰が・何で答えたか。</param>
public sealed record EarlierPrompt(string Question, EarlierAnswer Answer);

/// <summary>先に済んだ質問に、どう答えたか。</summary>
public enum EarlierAnswer
{
    /// <summary>利用者が質問の画面で入力した。</summary>
    Typed,

    /// <summary>アプリが、設定のパスワードで自動で答えた。</summary>
    SavedPassword,

    /// <summary>アプリが、この監視の間に利用者が前に入力した答えで自動で答えた。</summary>
    Remembered,
}

/// <summary>質問の種類の見立て。</summary>
public enum InteractivePromptKind
{
    /// <summary>分からない。</summary>
    Other,

    /// <summary>ログインのパスワードを尋ねているらしい。</summary>
    Password,

    /// <summary>ワンタイムコード・確認コードを尋ねているらしい。</summary>
    OneTimeCode,
}

/// <summary>認証の途中でサーバーが出した、答えの要らない案内。</summary>
/// <param name="Text">案内の文面。</param>
/// <param name="IsBanner">true ならログイン前のバナー、false なら質問 0 件の説明 (「スマートフォンで承認してください」など)。</param>
public sealed record AuthenticationNotice(string Text, bool IsBanner);

/// <summary>監視用と転送用の接続を分けるか。</summary>
public enum ConnectionSharing
{
    /// <summary>
    /// 自動: 利用者が質問 (ワンタイムコード等) に答えて入った接続では 1 本にまとめ、そうでなければ分ける。
    /// 接続のたびにコードが要るサーバーで、入力が 1 回で済むようにするため。
    /// </summary>
    Auto,

    /// <summary>常に分ける (監視用 1 本 + 転送用 <see cref="WatchOptions.TransferConnections"/> 本)。</summary>
    Separate,

    /// <summary>常に 1 本にまとめる (監視と転送を同じ接続で行う)。</summary>
    Single,
}

/// <summary>監視 1 回分 (1 つのリモートディレクトリ → 1 つのローカルフォルダ) の設定。</summary>
public sealed record WatchOptions
{
    public required ConnectionSettings Connection { get; init; }

    /// <summary>監視用と転送用の接続を分けるか (既定は自動)。</summary>
    public ConnectionSharing ConnectionSharing { get; init; } = ConnectionSharing.Auto;

    /// <summary>監視するリモートディレクトリ (絶対パス)。</summary>
    public required string RemoteDirectory { get; init; }

    /// <summary>
    /// 取得元の内訳を、接続の設定とは別に指定する (指定しなければ、<see cref="Connection"/> のユーザー・ホスト・ポートと、
    /// <see cref="RemoteDirectory"/> から決める)。中継やトンネルを挟んで接続するときに、本当の接続先を渡す —
    /// 保存先の持ち主と取得の履歴は、この内訳で見分ける (中継の待ち受けポートは、実行のたびに変わる)。
    /// </summary>
    public DestinationSource? Source { get; init; }

    /// <summary>保存先のローカルフォルダ。</summary>
    public required string LocalDirectory { get; init; }

    /// <summary>
    /// Run を再開するときの、前に確かめた保存先 ID (<c>owner.json</c> の ID)。指定すると、保存先の ID がこれと違う・記録が無いときは、
    /// 保存先に何も書かずに開始を止める (<see cref="DestinationNotSameException"/>)。新しい Run なら null。
    /// </summary>
    public string? ExpectedDestinationId { get; init; }

    /// <summary>対象ファイルのワイルドカード。<c>;</c> 区切りで複数指定できる。既定はすべてのファイル (0.3.0 から。それまでは <c>*.img</c>)。</summary>
    public string FilePattern { get; init; } = FileNameFilter.AllFiles;

    /// <summary>
    /// 取得しないファイルのワイルドカード (<see cref="FilePattern"/> と同じ書き方。<c>;</c> 区切りで複数)。空なら外すものは無い (既定)。
    /// ファイルの名前だけを照合し、フォルダは外さない。外したファイルは、監視もしない (一覧に無いものとして扱う)。2026-12-04 作者の依頼。
    /// </summary>
    public string ExcludePattern { get; init; } = string.Empty;

    /// <summary>
    /// 指定すると、サーバー側の更新日時がこの日時 (協定世界時) と同じか後のファイルだけを取得する。null なら全部を取得する (既定)。
    /// 2026-11-27 の作者の依頼 (「指定した日付時刻以降のファイルのみをコピーする」)。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 比べるのは、一覧や属性の問い合わせで見えるサーバー側の更新日時 (リンクはリンクの先の日時)。名前の予測・名前だけの一覧で
    /// 見つけた名前、個別の確認、転送の直前と直後の属性の取り直しにも、同じ選び方を当てる (<see cref="FileStateTracker"/> で選ぶ)。
    /// 指定より前のファイルは追跡に入れない: 取得せず、未取得・要確認・照合待ちのどれにも数えない
    /// (件数は <see cref="TrackerCounts.OlderThanSince"/>)。後から更新されて指定の日時以降になれば、そのとき取得する。
    /// </para>
    /// <para>
    /// 取得済みの画像 (この保存先の履歴にあるもの) には当てない — サーバー側の日時が後から古くなっても、ふだんどおり
    /// 「取得した後で変わった」として扱う。取り直しの途中のものにも当てない。
    /// </para>
    /// </remarks>
    public DateTime? ModifiedSinceUtc { get; init; }

    /// <summary>走査の開始から次の走査の開始までの目標間隔。</summary>
    public TimeSpan ScanInterval { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>サイズと更新日時がこの時間変わらなければ、書き込みが終わったとみなす。</summary>
    public TimeSpan StabilityInterval { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>完成ファイルの既知のサイズ (バイト)。指定すると、このサイズに達するまで完成とみなさない。</summary>
    public long? ExpectedFileSize { get; init; }

    /// <summary>
    /// すべてのファイルを取得するとき (名前の決まりが「*」)、画像でない空のファイル (目印のファイルなど) を、空のまま取得するまでの時間。
    /// 空のまま大きさも日時もこの時間変わらなければ、空のまま取得する (後で中身が書かれたら、取り直す)。画像の空のファイルは、待ち続ける。
    /// </summary>
    public TimeSpan EmptyFileGrace { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>
    /// 直近の完成ファイルに繰り返し現れている大きさより小さいファイルに対して、安定待ちを何倍に延ばすか。
    /// 1 なら延ばさない。
    /// </summary>
    /// <remarks>
    /// 検出器の画像はどれも同じ大きさになる。その中にそれより小さいファイルがあれば、書き込み途中で止まっている可能性が高い。
    /// 期待サイズを設定していなくても、そういうファイルを早まって完成とみなしにくくするための備えである
    /// (既定の 5 倍なら、安定待ち 2 秒に対して 10 秒。途中で数秒止まる書き方に耐える)。
    /// 同じ大きさのファイルが <see cref="UsualSizeStreak"/> 件完成するまでは働かない。
    /// 最終サイズを先に確保してから書く方式には効かない (大きさが最初から同じになるため)。
    /// </remarks>
    public int UnusualSizeStabilityFactor { get; init; } = 5;

    /// <summary>「いつもの大きさ」とみなすのに必要な、同じ拡張子の直近 32 件の中での同じ大きさの件数 (2026-11-27 作者の決定で 5 → 4)。</summary>
    public int UsualSizeStreak { get; init; } = 4;

    /// <summary>
    /// 対象の名前に合うシンボリックリンクも取得する (リンクの先が通常ファイルのとき、その内容をリンクの名前で保存する)。
    /// 既定で有効 (SPEC 4.3 は既定で対象外としていたが、2026-11-25 の指示で変更)。
    /// </summary>
    /// <remarks>
    /// 一覧で分かるのはリンクそのものの属性だけなので、リンクの先の大きさと更新日時は 1 件ずつ問い合わせる必要がある。
    /// まだ取得していないリンクは走査のたびに全件を問い合わせる。取得済みのリンクは全件を毎回問い合わせると
    /// 件数に比例して遅くなるので、下の 3 つの枠で選んで問い合わせ直し、「取得した後でリンクの先が変わった」ことを検出する。
    /// 通常のファイルには影響しない (一覧に属性が含まれるので、これまでどおり毎回全件を見比べる)。
    /// </remarks>
    public bool FollowSymlinks { get; init; } = true;

    /// <summary>
    /// フォルダを指すシンボリックリンクの中へも入り、中のファイルを取得する (2026-12-03 作者の決定: オプションとして付け、既定ではオフ)。
    /// 保存先には、リンクの名前のフォルダを作って、その中に保存する。
    /// </summary>
    /// <remarks>
    /// 入るのは、リンクの先が、取得元のフォルダの外にあるフォルダのときだけ。取得元の中 (取得元そのもの・その上の階層を含む) を指すリンクには入らない
    /// (同じファイルを二重に取得しない、輪になったリンクで走査が終わらなくならないため)。リンクの中で見つけたリンクにも入らない。
    /// リンクの先の正規のパスは、サーバーに問い合わせて確かめる (REALPATH)。確かめられないサーバーでは、入らない。
    /// </remarks>
    public bool FollowFolderSymlinks { get; init; }

    /// <summary>
    /// 取得済みのリンクのうち、走査のたびに必ず先を確かめ直す件数。
    /// 「直近に取得したもの」と「リモートの更新日時が新しいもの」を、それぞれこの件数ずつ選ぶ。0 なら行わない。
    /// </summary>
    public int LinkRecheckRecent { get; init; } = 10;

    /// <summary>
    /// 取得してから日の浅いリンクを、間隔を広げながら確かめ直す予定 (<see cref="LinkRecheckDelays"/>) のうち、
    /// 1 回の走査で実行する上限の件数。少なくとも 1 件、通常は枠の 1/4 を期限順に選び、残りは最後に観測した更新日時順に選ぶ。0 なら行わない。
    /// </summary>
    public int LinkRecheckPerScan { get; init; } = 256;

    /// <summary>
    /// 上の予定を終えたリンクを、順繰りに確かめ直す 1 回の走査あたりの件数 (最後に確かめてから最も時間の経ったものから)。
    /// どのリンクも「件数 ÷ この値」回の走査のうちに 1 度は確かめられる。0 なら行わない。
    /// </summary>
    public int LinkRecheckRotation { get; init; } = 64;

    /// <summary>
    /// 取得したリンクを確かめ直すまでの間隔 (1 つ前の確かめからの時間)。最初の値は取得からの時間。
    /// 既定では、取得の直後の走査・その 10 秒後・30 秒後・1 分後・2 分後・5 分後・10 分後 (取得からの通算) に確かめる。
    /// </summary>
    public IReadOnlyList<TimeSpan> LinkRecheckDelays { get; init; } = DefaultLinkRecheckDelays;

    private static readonly TimeSpan[] DefaultLinkRecheckDelays =
    [
        TimeSpan.Zero,
        TimeSpan.FromSeconds(10),
        TimeSpan.FromSeconds(20),
        TimeSpan.FromSeconds(30),
        TimeSpan.FromSeconds(60),
        TimeSpan.FromSeconds(180),
        TimeSpan.FromSeconds(300),
    ];

    /// <summary>0 バイトのファイルを未完成として扱う (作成直後で中身がまだ無い状態を取り込まないため)。</summary>
    public bool TreatEmptyAsIncomplete { get; init; } = true;

    /// <summary>
    /// 同時に転送するファイル数。1 本の転送用接続の中で多重化する (接続もログインも増えない)。
    /// 既定 2: 8 MB の画像が 1 秒に 10 枚増える場面の実測で、1 では遅れが増え続け、2 で約 11 秒に収まったため (2026-11-26)。
    /// 遅い回線では <see cref="TransferThrottle"/> が自動で 1 に控える。
    /// </summary>
    public int TransferConcurrency { get; init; } = 2;

    /// <summary>転送用の接続の本数。サーバーの接続数の制限に従うこと。</summary>
    public int TransferConnections { get; init; } = 1;

    /// <summary>転送待ちの中から先に取るもの。既定は古いものから (2026-11-26 に新しいもの優先から変更。作者の決定)。</summary>
    public TransferOrder TransferOrder { get; init; } = TransferOrder.OldestFirst;

    /// <summary>1 ファイルが一時的なエラーで失敗したとき、「要確認」にするまでの試行回数。</summary>
    public int MaxAttemptsPerFile { get; init; } = 5;

    /// <summary>安定待ちがこの件数以下のときは、次の走査を待たずに個別の属性取得で確認する。</summary>
    public int IndividualConfirmLimit { get; init; } = 64;

    /// <summary>保存先に最低限残しておく空き容量 (バイト)。</summary>
    public long MinimumFreeSpace { get; init; } = DefaultMinimumFreeSpace;

    /// <summary><see cref="MinimumFreeSpace"/> の既定 (512 MB)。画面の設定には出していない。</summary>
    public const long DefaultMinimumFreeSpace = 512L * 1024 * 1024;

    /// <summary>
    /// 一覧取得で READDIR を先行発行する数の上限。1 なら公開 API による逐次列挙。
    /// 既定の 16 は、実測で 5 万件・往復遅延 20 ms の一覧取得を 10.5 秒から 0.8 秒にする値。
    /// 必要が確かめられたときだけ大きくする (SPEC 7.2「性能を満たす最小値」)。
    /// </summary>
    public int ListPipelineDepth { get; init; } = 16;

    /// <summary>
    /// 中身の変わっていないサブフォルダの中を、毎回は読まない (RemoteMonitor.FolderSkip.cs)。既定で有効。画面の設定には出していない
    /// (設定の「一覧取得を高速化する」を外すと、この仕組みも使わず、走査のたびに全部のフォルダの中を読む)。false は、比較の計測と試験用。
    /// </summary>
    public bool SkipUnchangedFolders { get; init; } = true;

    /// <summary>
    /// 走査と走査の間に、取得元と、いちばん新しいサブフォルダの更新日時を確かめ、変わっていたら、間隔を待たずに次の走査を始める
    /// (RemoteMonitor.EarlyScan.cs)。既定で有効。画面の設定には出していない。false は、比較の計測と試験用。
    /// </summary>
    public bool EarlyScanOnChange { get; init; } = true;

    /// <summary>
    /// サブフォルダの中を、同時にいくつまで読むか (RemoteMonitor.ReadAhead.cs)。1 以下なら、これまでどおり 1 つずつ読む。既定 32
    /// (0.3.2 は 8。本数を倍にするごとに、全部を読む走査の時間がほぼ半分になった。2026-12-04 作者の決定)。
    /// 画面の設定には出していない (設定の「一覧取得を高速化する」を外すと、使わない)。1 は、比較の計測と試験用。
    /// </summary>
    public int FolderReadAhead { get; init; } = 32;

    /// <summary>上の仕組みの、時間と数 (試験で差し替える。null なら既定)。</summary>
    internal RemoteMonitor.FolderSkipTuning? FolderSkip { get; init; }

    /// <summary>
    /// 完成名へ改名する前に、書いた内容をディスクまで書き出させる (電源断のあとに、名前だけ完成で中身が欠けたファイルを残さないため)。
    /// </summary>
    public bool FlushToDisk { get; init; } = true;

    /// <summary>
    /// 最後の観測から「走査間隔 + この時間」以上たって転送を始めるときは、直前にもう一度属性を確かめる
    /// (転送待ちで長く待っている間にリモートが変わっていないかを見る)。
    /// 走査が順調に回っている間は、転送待ちのファイルも走査のたびに観測し直されるので、この確認は働かない。
    /// 走査が失敗している・長引いている、といったときの備えである。
    /// </summary>
    public TimeSpan RecheckBeforeTransferAfter { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// 取得を終えたファイルの内容を読み直す時刻 (取得からの時間)。既定では 10 秒後と 60 秒後の 2 回。空なら行わない。
    /// </summary>
    /// <remarks>
    /// SFTP では書き込み中かどうかが分からない。最終サイズを先に確保してから中身を書く方式だと、大きさも更新日時も変わらないまま
    /// 中身だけが後から埋まることがあり、大きさと日時の見比べでは気付けない。そこで、取得した後にリモートの先頭・中央・末尾
    /// (各 4 KiB) を読み、転送したときに取っておいた同じ範囲のハッシュと比べる (手元の完成ファイルは読まないので、手元を
    /// 書き換えても誤って知らせない)。違えば「取得した後で内容が変わった」として知らせ、<see cref="AutoRefetchChanged"/> が有効なら自動で取り直す。
    /// 対象は、この実行の中で取得したファイル。監視を始めたときに既に溜まっていた分は、更新日時の新しい 10 件だけ。
    /// 画像の形式には依存しない (バイト列を比べるだけ)。
    /// </remarks>
    public IReadOnlyList<TimeSpan> ContentRecheckDelays { get; init; } = DefaultContentRecheckDelays;

    private static readonly TimeSpan[] DefaultContentRecheckDelays = [TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(60)];

    /// <summary>
    /// 上の内容の読み直しを、1 回の走査で行う上限の件数。超えた分は次の走査へ回す
    /// (期限を最も長く過ぎているものに枠の 1/4、残りはリモートの更新日時が新しい順)。0 なら行わない。
    /// </summary>
    public int ContentRecheckPerScan { get; init; } = 32;

    /// <summary>
    /// 取得した後で内容が変わったファイルを見つけたら、以後の安定待ちを自動で延ばす (見つけるたびに 2 倍、上限 30 秒)。
    /// 「大きさが確定して見えても書き込みが続いていることがあるサーバー」と分かったので、待つ方向にだけ調整する。短くはしない。
    /// </summary>
    public bool AutoExtendStability { get; init; } = true;

    /// <summary>
    /// 取得した後でサーバー側が変わったと分かったファイル (大きさ・更新日時の変化、内容の読み直しでの不一致) を、自動で取り直す。
    /// 既定で有効。無効にすると、これまでどおり知らせるだけで、取り直しは利用者の指示を待つ。
    /// </summary>
    /// <remarks>
    /// 放置して使うので、知らせるだけでは誰も気付かず、途中の状態の画像が解析に使われ続ける。そこで自動で取り直す。
    /// 古い方は消さずに <c>.sftpwatcher\replaced</c> へ退避する (自分が取得したままのものと確かめられない・動かせないときは、
    /// 古い方に触れず、新しい方を別名で置く)。新しい画像の取得を遅らせないよう、取り直しの転送は、ふつうの転送待ちが無いときに行う。
    /// 同じファイルの自動の取り直しは 3 回まで (間隔を空ける)。超えたら自動ではやめ、「取得後に変わったもの」として残す。
    /// 一度に多数 (100 件超) が変わったと判定されたときは、サーバー側の日時の付け替えなどを疑い、自動の取り直しを止めて知らせる。
    /// </remarks>
    public bool AutoRefetchChanged { get; init; } = true;

    /// <summary>
    /// 取り直し (自動も、利用者が指示したものも) で、サーバー側のファイルが変わらなくなったことを確かめる時間の下限 (既定 30 秒。実際には、安定待ちの 3 倍と
    /// この値の大きい方を使う)。この時間の始めと終わりに内容の見本 (先頭・中央・末尾) を読み、同じであることも確かめる。
    /// </summary>
    /// <remarks>
    /// 取り直しは「サーバー側が変わった」と分かった直後、つまり書き込みの最中である見込みがいちばん高いときに始まる。
    /// ここで途中の版を完成と見誤ると、手元の完成品を途中の版で置き換えてしまうので、ふつうの取得より厳しく確かめる。
    /// </remarks>
    public TimeSpan AutoRefetchStability { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// 一覧の取得に時間がかかるとき (直近 3 回の中央値が監視の間隔の半分、下限 2 秒を超えたとき)、手元に届いた名前から規則
    /// (頭の文字 + 番号 + 拡張子) を学び、次の名前を個別に問い合わせて、新しい画像を早く見つける (道 1)。既定で有効。
    /// </summary>
    /// <remarks>
    /// 足すだけで、問い合わせて無かった名前を「無い」とは決めない。全体の一覧は、安全網として間隔を空けて続ける。
    /// 一覧が速いサーバーでは、何もしない。
    /// </remarks>
    public bool PredictNamesWhenListingSlow { get; init; } = true;

    /// <summary>
    /// 一覧の取得に時間がかかるとき、サーバーで名前だけを返す読み取り専用のコマンド (<c>find … -printf '%f\0'</c>、だめなら <c>ls -f</c>) を、
    /// SFTP と同じ接続の上で実行し、新しい名前だけを個別に問い合わせる (道 2)。既定で有効。
    /// </summary>
    /// <remarks>
    /// 監視の初めに 1 回だけ試し (全体の一覧の名前と合うことを確かめる)、結果をこの監視の間おぼえる。SFTP だけを許すサーバー
    /// (コマンドが返ってこない・拒まれる) では、黙って名前の予測だけに戻る。無効にすると、試すこともしない。
    /// </remarks>
    public bool NameOnlyListingWhenSlow { get; init; } = true;
}

/// <summary>「指定した日時以降のファイルだけ取得する」の日時を、画面とログに出す形。</summary>
public static class ModifiedSince
{
    /// <summary>日時を協定世界時にそろえる (地方時ならなおす。種類の分からないものは、協定世界時とみなす)。</summary>
    public static DateTime? ToUtc(DateTime? value) => value switch
    {
        null => null,
        { Kind: DateTimeKind.Local } local => local.ToUniversalTime(),
        { } other => DateTime.SpecifyKind(other, DateTimeKind.Utc),
    };

    /// <summary>利用者が PC の時刻で入れた日時 (秒は切り捨てる。画面には分までしか出さないので、見えない秒で境目をずらさない) を、協定世界時にする。</summary>
    public static DateTime FromLocal(DateTime local)
    {
        var minute = new DateTime(local.Year, local.Month, local.Day, local.Hour, local.Minute, 0, DateTimeKind.Local);
        return minute.ToUniversalTime();
    }

    /// <summary>この PC の時刻 (地方時) で「2026/11/27 09:30」の形にする。利用者は PC の時刻で指定するので、同じ形で見せる。</summary>
    public static string Text(DateTime utc) =>
        (utc.Kind == DateTimeKind.Local ? utc : DateTime.SpecifyKind(utc, DateTimeKind.Utc).ToLocalTime())
            .ToString("yyyy/MM/dd HH:mm", System.Globalization.CultureInfo.InvariantCulture);
}

/// <summary>
/// 転送待ちの見立て (<see cref="TransferBacklogJudge"/>) を、ログに書く文。同時転送数を上げる値は、どの見立てでも案内しない
/// (Q・N・P からは、増えた原因も、上げて効くかも決められない。上げることは、説明書の「転送待ちが増え続けるとき」の選択肢として説明する)。
/// </summary>
public static class TransferAdvice
{
    /// <summary>新しい画像がこれ以上の時間、転送待ちで待っていたら、待ちの見立てを始める (<see cref="TransferBacklogJudge.Threshold"/>)。</summary>
    public static readonly TimeSpan BehindThreshold = TransferBacklogJudge.Threshold;

    /// <summary>窓 2 つの両方で増えたときの文 (事実だけ。「見つかった枚数」とは言わない: N は転送待ちに初めて入った数)。末尾の「。」は付けない。</summary>
    public const string RisingText = "この 2 分間、保存した枚数より転送待ちに加わった枚数が多い状態です";

    /// <summary>
    /// 増えている判定を保っている間に、前の窓が増加の条件から外れたときの文 (保つ条件は直近の窓 1 つだけなので、「この 2 分間」とは言えない)。
    /// 末尾の「。」は付けない。
    /// </summary>
    public const string RisingHeldText = "直近 1 分間は、保存した枚数より転送待ちに加わった枚数が多い状態です";

    /// <summary>転送待ちが増えているときの最初の文 (窓 2 つとも増えていれば <see cref="RisingText"/>、直近の窓だけなら <see cref="RisingHeldText"/>)。</summary>
    public static string RisingSentence(TransferBacklog backlog) => backlog.RisingInBothWindows ? RisingText : RisingHeldText;

    /// <summary>古いものを優先する順序のときだけ添える一言 (待機中は転送中とは限らず、取得済みの増加だけで全体の正常は言えないので、「正常」とは言わない)。</summary>
    public const string OldestFirstNote = "更新日時の古い画像を優先して転送しているので、「取得済」の枚数が増えているか見てください。";

    /// <summary>転送待ちが増えているときに、ログへ添える事情と確かめること。</summary>
    public static string Describe(TransferBacklog backlog) => backlog.Advice switch
    {
        TransferAdviceKind.Throttled => "転送の時間切れが続いたため同時転送を 1 件に抑えており、設定を上げても増えません。続く場合は、回線と保存先を確認してください。",
        TransferAdviceKind.SharedConnection => $"監視と転送で 1 本の接続を使っているため、同時に転送できるのは {WatcherController.MaxSingleConnectionTransfers} 件までです (同時転送数を上げても増えません)。続く場合は、回線と保存先を確認してください。",
        TransferAdviceKind.NothingSaved => "直近 2 分間、新しい画像を 1 枚も保存できていません。回線と保存先を確認してください。",
        _ => "回線と保存先を確認し、続く場合は説明書の「転送待ちが増え続けるとき」を見てください。",
    };
}
