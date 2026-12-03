# パスワードで入るテスト用サーバーに対して、監視の途中でサーバーを落として立て直し、無人で再接続できるかを確かめる。
param([Parameter(Mandatory)] [ValidateSet('password', 'kbdint')] [string] $Mode, [string] $Prompt = 'Password:', [string] $Work = 'C:\tmp\sftpw-authtest')
$ErrorActionPreference = 'Stop'
$work = $Work
$py = "$work\venv\Scripts\python.exe"
$server = Join-Path $PSScriptRoot 'password-sftp-server.py'
$bench = Join-Path $PSScriptRoot '..\..\tools\SftpWatcher.Benchmark\bin\Release\net10.0\SftpWatcher.Benchmark.exe'
$pw = Get-Content "$work\pw.txt" -Raw
$env:SFTPW_TEST_PASSWORD = $pw; $env:SFTPW_PASSWORD = $pw; $env:PYTHONUTF8 = '1'
$serverLog = "$work\server-$Mode.log"; $benchLog = "$work\bench-$Mode.log"
Remove-Item $serverLog, "$serverLog.2", $benchLog, "$benchLog.err" -ErrorAction SilentlyContinue
$local = "$work\local-$Mode"; if (Test-Path $local) { Remove-Item $local -Recurse -Force -Confirm:$false }

function Start-TestServer([string] $log) {
    Start-Process -FilePath $py -ArgumentList @('-u', $server, '--root', "$work\root", '--port', '2224', '--mode', $Mode, '--prompt', "`"$Prompt`"", '--hostkey-file', "$work\hostkey") `
        -RedirectStandardOutput $log -RedirectStandardError "$log.err" -PassThru -WindowStyle Hidden
}
$sjis = [Text.Encoding]::GetEncoding(932)
function Wait-ForText([string] $path, [string] $pattern, [int] $seconds, $encoding = [Text.Encoding]::UTF8) {
    $deadline = (Get-Date).AddSeconds($seconds)
    while ((Get-Date) -lt $deadline) {
        if ((Test-Path $path) -and (Select-String -Path $path -Pattern $pattern -Quiet -Encoding $encoding)) { return $true }
        Start-Sleep -Milliseconds 300
    }
    return $false
}

$s1 = Start-TestServer $serverLog
if (-not (Wait-ForText $serverLog '待ち受け' 20)) { throw 'サーバーが起動しない' }
$fp = (Select-String -Path $serverLog -Pattern 'SHA256:\S+' -Encoding utf8 | Select-Object -First 1).Matches.Value

$b = Start-Process -FilePath $bench -ArgumentList @('sync', '--host', '127.0.0.1', '--port', '2224', '--user', 'tester', '--hostkey', $fp, '--dir', '/run1', '--local', $local, '--interval', '3', '--scans', '22', '--concurrency', '4', '--verbose') `
    -RedirectStandardOutput $benchLog -RedirectStandardError "$benchLog.err" -PassThru -WindowStyle Hidden
if (-not (Wait-ForText $benchLog '全件取得' 120 $sjis)) { Stop-Process -Id $b.Id -Force -ErrorAction SilentlyContinue; Stop-Process -Id $s1.Id -Force -ErrorAction SilentlyContinue; throw '全件取得まで進まない' }
Start-Sleep -Seconds 4

"--- サーバーを落とします ($(Get-Date -Format HH:mm:ss)) ---"
Stop-Process -Id $s1.Id -Force
Start-Sleep -Seconds 9
# 落ちている間に、新しいファイルを 5 件足す (再接続の後に取得されるはず)
$rng = [Random]::new(7); 1..5 | ForEach-Object { $x = New-Object byte[] 4096; $rng.NextBytes($x); [IO.File]::WriteAllBytes("$work\root\run1\new_${Mode}_$_.img", $x) }
"--- サーバーを立て直します ($(Get-Date -Format HH:mm:ss)) ---"
$s2 = Start-TestServer "$serverLog.2"
[void] $b.WaitForExit(150000)
if (-not $b.HasExited) { Stop-Process -Id $b.Id -Force; '(ベンチマークが時間内に終わらなかったので止めました)' }
Stop-Process -Id $s2.Id -Force -ErrorAction SilentlyContinue

"=== 結果: 方式 $Mode (質問文 '$Prompt') ==="
"アプリ側の記録 (要点):"
Select-String -Path $benchLog -Pattern '全件取得|再接続|接続が|切れ|認証|エラー|走査時間|監視を停止|取得済み' -Encoding $sjis | Select-Object -First 16 | ForEach-Object { "  $($_.Line)" }
"サーバー側の記録: 1 回目 = 認証成功 $((Select-String -Path $serverLog -Pattern '成功' -Encoding utf8 | Measure-Object).Count) / 失敗 $((Select-String -Path $serverLog -Pattern '失敗' -Encoding utf8 | Measure-Object).Count)、立て直し後 = 認証成功 $((Select-String -Path "$serverLog.2" -Pattern '成功' -Encoding utf8 | Measure-Object).Count) / 失敗 $((Select-String -Path "$serverLog.2" -Pattern '失敗' -Encoding utf8 | Measure-Object).Count)"
"手元に保存された件数: $((Get-ChildItem $local -File -Filter *.img | Measure-Object).Count) (元 300 + 落ちている間に足した 5 = 305 なら合格)"
"パスワードがログに出ていないこと: アプリ $(-not (Select-String -Path $benchLog -SimpleMatch $pw -Quiet)) / サーバー $(-not (Select-String -Path $serverLog -SimpleMatch $pw -Quiet))"
Remove-Item "$work\root\run1\new_${Mode}_*.img" -ErrorAction SilentlyContinue
