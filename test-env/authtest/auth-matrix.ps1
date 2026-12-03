# いろいろな認証の方式のテスト用サーバー (password-sftp-server.py) に対して、方式ごとに
#   接続 → 全件取得 → サーバーを落とす → (落ちている間にファイルを足す) → 立て直す
# を通し、結果を表にする。確かめること:
#   - 最初の接続ができたか / できないはずの方式で、正しい理由で止まったか
#   - 再接続が無人でできたか、または「認証の入力が必要」で待ちに入り、再開の後に続きを取得できたか
#   - サーバーから見た認証の失敗の回数 (落とす前 / 立て直した後)
#   - 人に入力を求めた回数、入力待ちに入った回数、接続の本数
#   - パスワードやコードが、アプリとサーバーの記録に出ていないこと
#   - 質問に答えないまま切った接続 (サーバーには「認証を終えずに切れた接続」として残る) の数
# OpenSSH + PAM の動き (質問文の前に付く案内、最後の空の要求、制限時間、接続直後の締め出し) を模擬した場面も含む。
#
# 使い方:  pwsh auth-matrix.ps1 [-Work <作業フォルダ>] [-Port 2241] [-Only <名前の一部>,...]
#   作業フォルダには、python の仮想環境 (venv、asyncssh 入り) とパスワードのファイル (pw.txt) が要る
#   (無ければ -Python と -PasswordFile で場所を指定する)。公開するフォルダ (root\run1) と試験用の鍵は、無ければ作る。
#   ベンチマークツールは、先に Release でビルドしておく (dotnet build SftpWatcher.slnx -c Release)。
param(
    [string] $Work = 'C:\tmp\sftpw-authtest',
    [string] $Python = '',
    [string] $PasswordFile = '',
    [int] $Port = 2241,
    [string[]] $Only = @(),
    [int] $Files = 60
)
$ErrorActionPreference = 'Stop'
if (-not $Python) { $Python = Join-Path $Work 'venv\Scripts\python.exe' }
if (-not $PasswordFile) { $PasswordFile = Join-Path $Work 'pw.txt' }
$server = Join-Path $PSScriptRoot 'password-sftp-server.py'
$bench = Join-Path $PSScriptRoot '..\..\tools\SftpWatcher.Benchmark\bin\Release\net10.0\SftpWatcher.Benchmark.exe'
if (-not (Test-Path $bench)) { throw "ベンチマークツールがありません。先にビルドしてください: $bench" }
$pw = (Get-Content $PasswordFile -Raw).Trim()
$codes = @('OTP-7319-A', 'OTP-0462-B', 'OTP-5527-C', 'OTP-8840-D')   # 試験用のワンタイムコード (この順に 1 回ずつ使う)
$env:PYTHONUTF8 = '1'
$env:SFTPW_TEST_PASSWORD = $pw
$env:SFTPW_TEST_OTP = $codes -join ','
$sjis = [Text.Encoding]::GetEncoding(932)
$utf8 = [Text.Encoding]::UTF8

# 公開するフォルダと、試験用の鍵 (この試験のためだけの鍵。ほかの用途には使わない)
$root = Join-Path $Work 'root'; $run = Join-Path $root 'run1'
New-Item -ItemType Directory -Force $run | Out-Null
$rng = [Random]::new(1)
1..$Files | ForEach-Object {
    $path = Join-Path $run ('img_{0:D4}.img' -f $_)
    if (-not (Test-Path $path)) { $x = New-Object byte[] 65536; $rng.NextBytes($x); [IO.File]::WriteAllBytes($path, $x) }
}
Get-ChildItem $run -Filter 'new_*.img' | Remove-Item -Force
$baseCount = (Get-ChildItem $run -File -Filter *.img | Measure-Object).Count
$key = Join-Path $Work 'client_ed25519'
if (-not (Test-Path $key)) {
    & $Python -c "import asyncssh,sys; k=asyncssh.generate_private_key('ssh-ed25519'); k.write_private_key(sys.argv[1]); k.write_public_key(sys.argv[1]+'.pub')" $key
}
$hostkey = Join-Path $Work 'hostkey'

function Wait-ForText([string] $path, [string] $pattern, [int] $seconds, $encoding, $process = $null) {
    $deadline = (Get-Date).AddSeconds($seconds)
    while ((Get-Date) -lt $deadline) {
        if ((Test-Path $path) -and (Select-String -Path $path -Pattern $pattern -Quiet -Encoding $encoding)) { return $true }
        if ($process -and $process.HasExited) { return [bool]((Test-Path $path) -and (Select-String -Path $path -Pattern $pattern -Quiet -Encoding $encoding)) }
        Start-Sleep -Milliseconds 250
    }
    return $false
}
function Count-Lines([string] $path, [string] $pattern, $encoding) {
    if (-not (Test-Path $path)) { return 0 }
    return (Select-String -Path $path -Pattern $pattern -Encoding $encoding | Measure-Object).Count
}

# 方式ごとの条件。Server = サーバーの引数、Password/Key = アプリに渡す資格情報、Answers = 質問への答え (人の代わり)、
# Resume = 入力待ちに入ってから再開するまでの秒数 ($null なら再開しない)、Expect* = 期待する結果。
$pwA = "Password=>$pw"
function OneTime([int] $n) { return (($codes | Select-Object -First $n | ForEach-Object { "code=1>$_" }) -join ';;') }
$cases = @(
    @{ Name = 'password';            Note = 'password 方式';                         Server = @('--mode', 'password');   Password = $true;  Expect = 'unattended' }
    @{ Name = 'kbdint';              Note = '対話で Password: の 1 問';              Server = @('--mode', 'kbdint');     Password = $true;  Expect = 'unattended' }
    @{ Name = 'pubkey';              Note = '公開鍵だけ';                            Server = @('--mode', 'pubkey');     Key = $true;       Expect = 'unattended' }
    @{ Name = 'pubkey+password';     Note = '公開鍵 + password 方式';                Server = @('--mode', 'pubkey+password'); Key = $true; Password = $true; Expect = 'unattended' }
    @{ Name = 'pubkey+kbdint';       Note = '公開鍵 + 対話で Password:';             Server = @('--plan', 'publickey,kbd:pw'); Key = $true; Password = $true; Expect = 'unattended' }
    @{ Name = 'kbdint-for-user';     Note = '文面: Password for tester:';            Server = @('--mode', 'kbdint', '--prompt', '"Password for tester:"'); Password = $true; Expect = 'unattended' }
    @{ Name = 'kbdint-unknown-text'; Note = '知らない文面 (人が 1 回答え、覚える)';  Server = @('--mode', 'kbdint', '--prompt', '"Cluster secret phrase:"'); Password = $true; Answers = "Cluster=1>$pw"; Expect = 'unattended'; Asked = 1 }
    @{ Name = 'kbdint-empty-box';    Note = 'パスワード欄が空 (質問画面で打つ)';     Server = @('--mode', 'kbdint');     Answers = "Password=1>$pw"; Expect = 'unattended'; Asked = 1 }
    @{ Name = 'kbdint-notice';       Note = 'パスワードの後に質問 0 件の説明';       Server = @('--mode', 'kbdint-notice'); Password = $true; Expect = 'unattended'; Notice = 'スマートフォン' }
    @{ Name = 'password-banner';     Note = 'password 方式 + バナー';                Server = @('--mode', 'password', '--banner', '"Authorized-users-only"'); Password = $true; Expect = 'unattended'; Notice = 'Authorized-users-only' }
    @{ Name = 'kbdint-otp';          Note = 'パスワードとコードを 1 回で';           Server = @('--mode', 'kbdint-otp', '--reject-code-reuse'); Password = $true; Answers = (OneTime 2); Resume = 3; Expect = 'resume'; Asked = 2 }
    @{ Name = 'kbdint-otp-2rounds';  Note = 'パスワードの回 → コードの回';           Server = @('--mode', 'kbdint-otp-2rounds', '--reject-code-reuse'); Password = $true; Answers = (OneTime 2); Resume = 3; Expect = 'resume'; Asked = 2 }
    @{ Name = 'otp-only';            Note = 'コードだけ (パスワードも鍵も無し)';     Server = @('--mode', 'otp-only', '--reject-code-reuse'); Answers = (OneTime 2); Resume = 3; Expect = 'resume'; Asked = 2 }
    @{ Name = 'pubkey+otp';          Note = '公開鍵 + 対話でコード';                 Server = @('--mode', 'pubkey+otp', '--reject-code-reuse'); Key = $true; Answers = (OneTime 2); Resume = 3; Expect = 'resume'; Asked = 2 }
    @{ Name = 'password+otp';        Note = 'password 方式 + 対話でコード';          Server = @('--mode', 'password+otp', '--reject-code-reuse'); Password = $true; Answers = (OneTime 2); Resume = 3; Expect = 'resume'; Asked = 2 }
    @{ Name = 'kbdint-otp-nobody';   Note = 'コードが要るが、再接続時に人がいない';  Server = @('--mode', 'kbdint-otp', '--reject-code-reuse'); Password = $true; Answers = (OneTime 1); Expect = 'wait'; Asked = 1 }
    @{ Name = 'otp-separate';        Note = 'コード + 接続を分ける設定 (2 回入力)';  Server = @('--mode', 'kbdint-otp', '--reject-code-reuse'); Password = $true; Answers = (OneTime 4); Resume = 3; Expect = 'resume'; Asked = 4; Client = @('--sharing', 'separate') }
    @{ Name = 'pwmethod-fails+otp';  Note = 'password 方式は常に失敗 + 対話';        Server = @('--mode', 'kbdint-otp', '--reject-code-reuse', '--password-method-fails'); Password = $true; Answers = "$pwA;;" + (OneTime 2); Resume = 3; Expect = 'resume'; Asked = 3; FailBefore = 1 }
    @{ Name = 'slow-answer';         Note = '25 秒考えてからコードを入力';           Server = @('--mode', 'otp-only'); Answers = "code=slow>25:$($codes[0])"; Expect = 'wait'; Asked = 1 }
    @{ Name = 'answer-timeout';      Note = '質問に答えない (4 秒で時間切れ)';       Server = @('--mode', 'otp-only'); Answers = 'code=wait>30'; Expect = 'initial-wait'; Asked = 1; Abandoned = 1; Client = @('--answer-timeout', '4') }
    @{ Name = 'kbdint-newpw';        Note = '新しいパスワードを求める質問';          Server = @('--mode', 'kbdint-newpw'); Password = $true; Answers = 'password=>SHOULD-NOT-BE-SENT'; Expect = 'error'; ErrorText = 'パスワードの変更'; Abandoned = 1 }
    @{ Name = 'password-expired';    Note = 'password 方式で期限切れ';               Server = @('--mode', 'password-expired'); Password = $true; Expect = 'error'; ErrorText = 'パスワードの変更' }
    @{ Name = 'wrong-password';      Note = '誤ったパスワード (3 回で切断の設定)';   Server = @('--mode', 'kbdint', '--max-failures', '3'); WrongPassword = $true; Expect = 'error'; ErrorText = '認証に失敗'; FailBefore = 1 }
    @{ Name = 'silent-drop';         Note = '失敗を黙って切るサーバー';              Server = @('--mode', 'password', '--max-failures', '1', '--on-max', 'silent'); WrongPassword = $true; Expect = 'error'; ErrorText = '続けて途絶えました'; FailBefore = 3 }
    @{ Name = 'stall-before-question'; Note = '質問を送らずに黙るサーバー';          Server = @('--mode', 'kbdint', '--stall', 'challenge'); Password = $true; Expect = 'retry'; Client = @('--answer-timeout', '4') }
    @{ Name = 'stall-after-answer';  Note = '回答の後、結果を返さずに黙るサーバー';  Server = @('--mode', 'kbdint', '--stall', 'result'); Password = $true; Expect = 'retry'; Client = @('--answer-timeout', '4') }
    @{ Name = 'stall-3-times';       Note = '黙るサーバー (承認待ち) が 3 回続く';   Server = @('--mode', 'kbdint', '--stall', 'result'); Password = $true; Expect = 'error'; ErrorText = '続けて途絶えました'; Client = @('--answer-timeout', '3') }
    @{ Name = 'stop-while-asking';   Note = '質問画面を開いている間に停止';          Server = @('--mode', 'otp-only'); Answers = 'code=wait>60'; Expect = 'cancel'; Asked = 1; Abandoned = 1 }
    @{ Name = 'stop-while-waiting';  Note = 'サーバーの応答を待つ間に停止';          Server = @('--mode', 'kbdint', '--stall', 'challenge'); Password = $true; Expect = 'cancel' }

    # ---- OpenSSH + PAM の形 (auth-pam.c の動きの模擬)
    @{ Name = 'either';              Note = 'password でも対話でも入れる (OpenSSH の既定)'; Server = @('--mode', 'either'); Password = $true; Expect = 'unattended' }
    @{ Name = 'pam-password';        Note = 'PAM: Password の後に空の要求';          Server = @('--mode', 'pam-password'); Password = $true; Expect = 'unattended' }
    @{ Name = 'pam-prefix';          Note = 'PAM: 質問文の前に案内文 (10.0 まで)';   Server = @('--mode', 'pam-password', '--prompt-prefix', '"Please read the code of conduct before typing."'); Password = $true; Expect = 'unattended' }
    @{ Name = 'pam-info-round';      Note = 'PAM: 案内文が質問 0 件の要求 (新しい版)'; Server = @('--plan', 'kbd:info/pw/end'); Password = $true; Expect = 'unattended'; Notice = 'code of conduct' }
    @{ Name = 'pam-instruction';     Note = '説明文に code・typing の語';            Server = @('--mode', 'pam-password', '--prompt-instruction', '"Please read the code of conduct before typing."'); Password = $true; Expect = 'unattended' }
    @{ Name = 'pam-otp';             Note = 'PAM: パスワード → コード → 空の要求';   Server = @('--mode', 'pam-otp', '--reject-code-reuse'); Password = $true; Answers = (OneTime 2); Resume = 3; Expect = 'resume'; Asked = 2 }
    @{ Name = 'grace-cut';           Note = '入力待ちの間にサーバーが制限時間で切る'; Server = @('--mode', 'otp-only', '--login-timeout', '5'); Answers = 'code=wait>30'; Expect = 'initial-wait'; Asked = 1; Abandoned = 1; LogText = 'サーバーが接続を閉じました' }
    @{ Name = 'grace-default';       Note = '既定の待ち (90 秒) はサーバーの 120 秒より先に切れる'; Server = @('--mode', 'otp-only', '--login-timeout', '120'); Answers = 'code=wait>300'; Expect = 'initial-wait'; Asked = 1; Abandoned = 1; LogText = '入力を 90 秒待ちました' }
    @{ Name = 'refused-at-accept';   Note = '接続直後に断られる (締め出し) → 待てば入れる'; Server = @('--mode', 'password', '--refuse-first-seconds', '8'); Password = $true; Expect = 'unattended'; LogText = '受け付けた直後に閉じました' }

    # ---- 人が承認するまで成功しないサーバー (質問 0 件の案内の後、スマートフォンでの承認を待つ)
    @{ Name = 'approval-auto';       Note = '承認が要る: 自動で 1 本、承認は 1 回ずつ';   Server = @('--mode', 'kbdint-approve', '--approve-after', '5'); Password = $true; Expect = 'unattended'; Notice = 'スマートフォン'; LogText = '接続数 1、監視と転送を同じ接続'; ApprovalsBefore = 1; ApprovalsAfter = 1 }
    @{ Name = 'approval-separate';   Note = '承認が要る: 接続を分けると 2 回ずつ';        Server = @('--mode', 'kbdint-approve', '--approve-after', '5'); Password = $true; Expect = 'unattended'; Notice = 'スマートフォン'; Client = @('--sharing', 'separate'); ApprovalsBefore = 2; ApprovalsAfter = 2 }
    @{ Name = 'approval-nobody';     Note = '承認が要るが、再接続時に誰も承認しない';     Server = @('--mode', 'kbdint-approve', '--approve-after', '5'); Server2 = @('--mode', 'kbdint-approve', '--approve-after', '3600'); Password = $true; Expect = 'wait'; LogText = '承認などの操作が要る'; Client = @('--answer-timeout', '8'); ApprovalsBefore = 1; ApprovalsAfter = 1 }

    # ---- レビューで直した場面
    @{ Name = 'auth-drops-after-ok'; Note = '認証の途中の切断が 3 回続く (実績あり)'; Server = @('--mode', 'password'); Server2 = @('--mode', 'password', '--abort-first-auths', '3'); Password = $true; Expect = 'unattended'; LogText = '分後にもう一度試します'; AfterSeconds = 170 }
    @{ Name = 'learned-as-password'; Note = 'コードらしい説明つきの Password (人が保存値で答える)'; Server = @('--mode', 'pam-password', '--prompt-instruction', '"Enter your verification code or password"'); Password = $true; Answers = "Password=1>$pw"; Expect = 'unattended'; Asked = 1 }
    @{ Name = 'rejected-not-resent'; Note = '拒否された保存値を、再開で送り直さない'; Server = @('--mode', 'pam-password', '--password-method-fails'); Password = $true; Answers = "Password=wait>1;;Password=1>$pw"; Resume = 3; Expect = 'unattended'; Asked = 2; Waits = 1; FailBefore = 1; Abandoned = 1 }
    @{ Name = 'password-changed';    Note = '運転中にパスワードが変わった (無人)';   Server = @('--mode', 'either'); Server2Password = 'changed-on-server'; Password = $true; Expect = 'error-after'; ErrorText = '保存してあるパスワードが通りませんでした'; FailAfter = 1; Abandoned = 1 }
    @{ Name = 'saved-prompts-1';     Note = '知らない文面: 人が答え、質問文を保存';  Server = @('--mode', 'kbdint', '--prompt', '"Cluster secret phrase:"'); Password = $true; Answers = "Cluster=1>$pw"; Expect = 'unattended'; Asked = 1; PromptsFile = 'matrix-prompts.txt'; ResetPrompts = $true }
    @{ Name = 'saved-prompts-2';     Note = '次の起動: 保存した質問文で、最初から自動'; Server = @('--mode', 'kbdint', '--prompt', '"Cluster secret phrase:"'); Password = $true; Expect = 'unattended'; Asked = 0; PromptsFile = 'matrix-prompts.txt' }
)

$results = @()
foreach ($case in $cases) {
    if ($Only.Count -gt 0 -and -not ($Only | Where-Object { $case.Name -like "*$_*" })) { continue }
    $name = $case.Name
    $serverLog = Join-Path $Work "matrix-server-$name.log"; $benchLog = Join-Path $Work "matrix-bench-$name.log"
    Remove-Item $serverLog, "$serverLog.err", "$serverLog.2", "$serverLog.2.err", $benchLog, "$benchLog.err" -ErrorAction SilentlyContinue
    $local = Join-Path $Work "matrix-local-$name"; if (Test-Path $local) { Remove-Item $local -Recurse -Force -Confirm:$false }
    Get-ChildItem $run -Filter 'new_*.img' | Remove-Item -Force

    $commonArgs = @('-u', "`"$server`"", '--root', "`"$root`"", '--port', "$Port", '--hostkey-file', "`"$hostkey`"", '--authorized-key', "`"$key.pub`"")
    function Start-TestServer([string] $log, $extra) {
        Start-Process -FilePath $Python -ArgumentList ($commonArgs + $extra) -RedirectStandardOutput $log -RedirectStandardError "$log.err" -PassThru -WindowStyle Hidden
    }
    $promptsFile = if ($case.PromptsFile) { Join-Path $Work $case.PromptsFile } else { $null }
    if ($promptsFile -and $case.ResetPrompts) { Remove-Item $promptsFile -ErrorAction SilentlyContinue }

    $s1 = Start-TestServer $serverLog $case.Server
    if (-not (Wait-ForText $serverLog '待ち受け|断り中' 20 $utf8 $s1)) { Stop-Process -Id $s1.Id -Force -ErrorAction SilentlyContinue; throw "サーバーが起動しない ($name): $(Get-Content "$serverLog.err" -Raw)" }
    $fp = (Select-String -Path $serverLog -Pattern 'SHA256:\S+' -Encoding utf8 | Select-Object -First 1).Matches.Value

    $env:SFTPW_PASSWORD = if ($case.WrongPassword) { 'wrong-' + $pw.Substring(0, 4) } elseif ($case.Password) { $pw } else { $null }
    $env:SFTPW_ANSWERS = $case.Answers
    $benchArgs = if ($case.Expect -eq 'cancel') {
        # 接続を始めて 3 秒後に取り消し、取り消しが効くまでの時間を見る。
        @('connect-cancel', '--host', '127.0.0.1', '--port', "$Port", '--user', 'tester', '--hostkey', $fp, '--cancel-after', '3')
    }
    else {
        @('sync', '--host', '127.0.0.1', '--port', "$Port", '--user', 'tester', '--hostkey', $fp, '--dir', '/run1', '--local', "`"$local`"",
            '--interval', '2', '--stability', '1', '--scans', '9', '--concurrency', '4', '--verbose')
    }
    if ($case.Key) { $benchArgs += @('--key', "`"$key`"") }
    if ($null -ne $case.Resume) { $benchArgs += @('--resume-after', "$($case.Resume)") }
    if ($case.Client) { $benchArgs += $case.Client }
    if ($promptsFile) { $benchArgs += @('--prompts-file', "`"$promptsFile`"") }
    $b = Start-Process -FilePath $bench -ArgumentList $benchArgs -RedirectStandardOutput $benchLog -RedirectStandardError "$benchLog.err" -PassThru -WindowStyle Hidden
    $initial = if ($case.Expect -in 'retry', 'cancel') { $false } else { Wait-ForText $benchLog '全件取得' 90 $sjis $b }

    $restarted = $false
    $retries = 0
    if ($case.Expect -eq 'retry') {
        # 再接続を 2 回試みるところまで見て、止める (認証のエラーや入力待ちになっていないことを確かめる)。
        $deadline = (Get-Date).AddSeconds(45)
        while ((Get-Date) -lt $deadline -and -not $b.HasExited -and (Count-Lines $benchLog '秒後に再接続します' $sjis) -lt 2) { Start-Sleep -Milliseconds 300 }
        $retries = Count-Lines $benchLog '秒後に再接続します' $sjis
        $alive = -not $b.HasExited
        if ($alive) { Stop-Process -Id $b.Id -Force }
        [void] $b.WaitForExit(5000)
    }
    elseif ($initial) {
        Start-Sleep -Seconds 3
        Stop-Process -Id $s1.Id -Force
        Start-Sleep -Seconds 5
        # 落ちている間に、新しいファイルを 3 件足す (再接続の後に取得されるはず)
        1..3 | ForEach-Object { $x = New-Object byte[] 4096; $rng.NextBytes($x); [IO.File]::WriteAllBytes((Join-Path $run "new_$_.img"), $x) }
        # 立て直すサーバーは、場面によって設定を変える (認証の途中で切る、パスワードが変わっている、など)。
        if ($case.Server2Password) { $env:SFTPW_TEST_PASSWORD = $case.Server2Password }
        $s2 = Start-TestServer "$serverLog.2" $(if ($case.Server2) { $case.Server2 } else { $case.Server })
        $env:SFTPW_TEST_PASSWORD = $pw
        $restarted = $true
        [void] $b.WaitForExit($(if ($case.AfterSeconds) { $case.AfterSeconds } else { 120 }) * 1000)
    }
    else {
        [void] $b.WaitForExit(60000)
    }
    $timedOut = -not $b.HasExited
    if ($timedOut) { Stop-Process -Id $b.Id -Force }
    $exit = if ($timedOut) { 'timeout' } else { $b.ExitCode }
    if ($case.Expect -eq 'retry') { $timedOut = $false }
    Stop-Process -Id $s1.Id -Force -ErrorAction SilentlyContinue
    if ($restarted) { Stop-Process -Id $s2.Id -Force -ErrorAction SilentlyContinue }
    $env:SFTPW_ANSWERS = $null; $env:SFTPW_PASSWORD = $null

    $got = if (Test-Path $local) { (Get-ChildItem $local -File -Filter *.img | Measure-Object).Count } else { 0 }
    $failBefore = Count-Lines $serverLog '失敗 \(' $utf8
    $failAfter = Count-Lines "$serverLog.2" '失敗 \(' $utf8
    $okBefore = Count-Lines $serverLog '認証成功' $utf8
    $okAfter = Count-Lines "$serverLog.2" '認証成功' $utf8
    $abandoned = (Count-Lines $serverLog '未回答のまま切断' $utf8) + (Count-Lines "$serverLog.2" '未回答のまま切断' $utf8)
    $approvalsBefore = Count-Lines $serverLog '承認の要求' $utf8
    $approvalsAfter = Count-Lines "$serverLog.2" '承認の要求' $utf8
    $asked = Count-Lines $benchLog '^\[質問 \d+\] 「' $sjis
    $waits = Count-Lines $benchLog '^認証の入力待ち \(' $sjis
    $reconnected = (Count-Lines $benchLog '接続しました' $sjis) -ge 2
    $notice = if ($case.Notice) { Select-String -Path $benchLog -Pattern ('お知らせ.*' + [regex]::Escape($case.Notice)) -Quiet -Encoding $sjis } else { $null }
    $stopLine = (Select-String -Path $benchLog -Pattern '^停止: ' -Encoding $sjis | Select-Object -First 1).Line
    $secrets = @($pw) + $codes + @('SHOULD-NOT-BE-SENT')
    $leak = $false
    foreach ($log in @($benchLog, "$benchLog.err", $serverLog, "$serverLog.2", "$serverLog.err", "$serverLog.2.err")) {
        if (-not (Test-Path $log)) { continue }
        $text = [IO.File]::ReadAllText($log, $(if ($log -like '*bench*') { $sjis } else { $utf8 }))
        foreach ($secret in $secrets) { if ($text.Contains($secret)) { $leak = $true } }
    }

    # 期待との照合
    $expectAsked = if ($null -ne $case.Asked) { $case.Asked } else { 0 }
    $expectFailBefore = if ($null -ne $case.FailBefore) { $case.FailBefore } else { 0 }
    $expectFailAfter = if ($null -ne $case.FailAfter) { $case.FailAfter } else { 0 }
    $expectWaits = if ($null -ne $case.Waits) { $case.Waits } else { 0 }
    $expectAbandoned = if ($null -ne $case.Abandoned) { $case.Abandoned } else { 0 }
    $logText = if ($case.LogText) { Select-String -Path $benchLog -Pattern ([regex]::Escape($case.LogText)) -Quiet -Encoding $sjis } else { $true }
    $problems = @()
    switch ($case.Expect) {
        'unattended'   { if (-not $initial) { $problems += '最初の接続' }; if (-not $reconnected -or $waits -ne $expectWaits) { $problems += "無人の再接続 (入力待ち $waits 回)" }; if ($got -ne $baseCount + 3) { $problems += "件数 $got" } }
        'error-after'  { if (-not $initial) { $problems += '最初の接続' }; if (-not $stopLine -or $stopLine -notmatch [regex]::Escape($case.ErrorText)) { $problems += "エラーの文面: $stopLine" }; if ($waits -ne 0) { $problems += "入力待ち $waits 回" } }
        'resume'       { if (-not $initial) { $problems += '最初の接続' }; if ($waits -ne 1) { $problems += "入力待ち $waits 回" }; if (-not $reconnected) { $problems += '再開後の接続' }; if ($got -ne $baseCount + 3) { $problems += "件数 $got" } }
        'wait'         { if (-not $initial) { $problems += '最初の接続' }; if ($waits -ne 1 -or $exit -ne 3) { $problems += "入力待ちで止まらない (終了 $exit)" }; if ($got -ne $baseCount) { $problems += "件数 $got" } }
        'initial-wait' { if ($initial) { $problems += '接続できてしまった' }; if ($waits -ne 1 -or $exit -ne 3) { $problems += "入力待ちで止まらない (終了 $exit)" } }
        'error'        { if ($initial) { $problems += '接続できてしまった' }; if (-not $stopLine -or $stopLine -notmatch [regex]::Escape($case.ErrorText)) { $problems += "エラーの文面: $stopLine" } }
        'retry'        { if ($retries -lt 2 -or -not $alive) { $problems += "再接続を続けない (再試行 $retries 回)" }; if ($stopLine -or $waits -ne 0) { $problems += "止まった: $stopLine" } }
        'cancel'       { if ($exit -ne 0) { $problems += "取り消しが効かない (終了 $exit): $(Get-Content $benchLog -Encoding 932 -Raw)" } }
    }
    if ($failBefore -ne $expectFailBefore) { $problems += "失敗 (前) $failBefore" }
    if ($failAfter -ne $expectFailAfter) { $problems += "失敗 (後) $failAfter" }
    if ($abandoned -ne $expectAbandoned) { $problems += "未回答のまま切った接続 $abandoned 本" }
    if (-not $logText) { $problems += "記録に「$($case.LogText)」が無い" }
    if ($null -ne $case.ApprovalsBefore -and $approvalsBefore -ne $case.ApprovalsBefore) { $problems += "承認の要求 (前) $approvalsBefore 回" }
    if ($null -ne $case.ApprovalsAfter -and $approvalsAfter -ne $case.ApprovalsAfter) { $problems += "承認の要求 (後) $approvalsAfter 回" }
    if ($asked -ne $expectAsked) { $problems += "質問 $asked 回" }
    if ($case.Notice -and -not $notice) { $problems += 'お知らせが届かない' }
    if ($leak) { $problems += '秘密が記録に出た' }
    if ($timedOut) { $problems += '時間内に終わらない' }

    $behaviour = switch ($case.Expect) {
        'unattended'   { if ($reconnected -and $waits -eq $expectWaits) { '無人で再接続' } else { '再接続できず' } }
        'error-after'  { if ($stopLine) { '立て直した後、エラーで停止' } else { '期待と違う' } }
        'resume'       { if ($waits -ge 1 -and $reconnected) { '入力待ち → 再開して継続' } else { '期待と違う' } }
        'wait'         { if ($waits -ge 1) { '入力待ちで停止 (再試行なし)' } else { '期待と違う' } }
        'initial-wait' { if ($waits -ge 1) { '時間切れ → 入力待ち' } else { '期待と違う' } }
        'error'        { if ($stopLine) { 'エラーで停止' } else { '期待と違う' } }
        'retry'        { if ($retries -ge 2) { '通信の問題として再接続を続ける' } else { '期待と違う' } }
        'cancel'       { if ($exit -eq 0) { (Select-String -Path $benchLog -Pattern '取り消しが効いた.*秒後' -Encoding $sjis | Select-Object -First 1).Matches.Value } else { '取り消しが効かない' } }
    }
    $results += [pscustomobject]@{
        方式 = $name; 内容 = $case.Note; 最初の接続 = $(if ($initial) { '○' } elseif ($case.Expect -in 'retry', 'cancel') { '-' } else { '×' }); 'その後の振る舞い' = $behaviour
        '失敗 前/後' = "$failBefore/$failAfter"; 'ログイン 前/後' = "$okBefore/$okAfter"; 質問 = $asked; 入力待ち = $waits; 未回答切断 = $abandoned
        件数 = "$got/$($baseCount + 3)"; 秘密 = $(if ($leak) { '漏れ' } else { 'なし' }); 判定 = $(if ($problems.Count -eq 0) { '合格' } else { '不合格: ' + ($problems -join '、') })
    }
    $results[-1] | Format-List | Out-String | Write-Host
}

Get-ChildItem $run -Filter 'new_*.img' | Remove-Item -Force
'=== 認証の方式ごとの結果 ==='
'方式 | 内容 | 最初の接続 | その後の振る舞い | 認証の失敗 前/後 | ログイン 前/後 | 質問 | 入力待ち | 未回答切断 | 件数 | 秘密 | 判定'
$results | ForEach-Object { ($_.PSObject.Properties | ForEach-Object { $_.Value }) -join ' | ' }
$failed = @($results | Where-Object { $_.判定 -ne '合格' })
"合格 $($results.Count - $failed.Count) / $($results.Count)"
if ($failed.Count -gt 0) { exit 1 }
