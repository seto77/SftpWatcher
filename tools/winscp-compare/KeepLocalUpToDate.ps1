# 開発用: WinSCP で「ローカルディレクトリを最新に保つ」を行う (SftpWatcher との比較用)。
#
# WinSCP 公式の例 (https://winscp.net/eng/docs/library_example_keep_local_directory_up_to_date) と同じく、
# WinSCP の .NET アセンブリで「リモート → ローカルの同期」を、間を空けながら繰り返す。
# 1 回の同期ごとに、かかった時間とダウンロードした件数を出力する。
#
# Windows PowerShell 5.1 (powershell.exe) で実行すること。WinSCP に同梱の WinSCPnet.dll は .NET Framework 用のため。
#
#   powershell -File KeepLocalUpToDate.ps1 -HostName 127.0.0.1 -Port 2222 -UserName seto `
#       -KeyPath test-env\keys\client_key.ppk -HostKey "ssh-ed25519 255 xxxx" `
#       -RemotePath /home/<user>/sftpwatcher-test/data/n50000 -LocalPath C:\tmp\winscp-n50000 -Cycles 10
param(
    [Parameter(Mandatory)] [string] $HostName,
    [int] $Port = 22,
    [Parameter(Mandatory)] [string] $UserName,
    [Parameter(Mandatory)] [string] $KeyPath,
    [Parameter(Mandatory)] [string] $HostKey,
    [Parameter(Mandatory)] [string] $RemotePath,
    [Parameter(Mandatory)] [string] $LocalPath,
    [string] $FileMask = "*.img",
    # 同期と同期の間に空ける秒数 (公式の例と同じく、同期が終わってから数える)
    [double] $PauseSeconds = 1,
    # この回数だけ同期したら終わる (0 なら DurationSeconds まで)
    [int] $Cycles = 0,
    [double] $DurationSeconds = 0,
    # Session.Timeout of the WinSCP .NET assembly (default 60 s, same as WinSCP).
    # A listing that takes longer than this (e.g. 10,000 symlinks) fails with "Timeout waiting for WinSCP to respond".
    # (ASCII only here: Windows PowerShell 5.1 reads this file as ANSI, and a mis-decoded multibyte comment can swallow the next line.)
    [int] $TimeoutSeconds = 60,
    [string] $WinScpDirectory = "C:\Program Files (x86)\WinSCP"
)

$ErrorActionPreference = "Stop"
Add-Type -Path (Join-Path $WinScpDirectory "WinSCPnet.dll")

$sessionOptions = New-Object WinSCP.SessionOptions -Property @{
    Protocol              = [WinSCP.Protocol]::Sftp
    HostName              = $HostName
    PortNumber            = $Port
    UserName              = $UserName
    SshPrivateKeyPath     = (Resolve-Path $KeyPath).Path
    SshHostKeyFingerprint = $HostKey
}

$transferOptions = New-Object WinSCP.TransferOptions
$transferOptions.FileMask = $FileMask

New-Item -ItemType Directory -Force $LocalPath | Out-Null
$session = New-Object WinSCP.Session
$session.ExecutablePath = Join-Path $WinScpDirectory "WinSCP.exe"
$session.Timeout = New-TimeSpan -Seconds $TimeoutSeconds
try {
    $session.Open($sessionOptions)
    $started = [Diagnostics.Stopwatch]::StartNew()
    $cycle = 0
    while ($true) {
        $cycle++
        $watch = [Diagnostics.Stopwatch]::StartNew()
        $result = $session.SynchronizeDirectories(
            [WinSCP.SynchronizationMode]::Local, $LocalPath, $RemotePath, $false, $false,
            [WinSCP.SynchronizationCriteria]::Time, $transferOptions)
        $result.Check()
        $seconds = $watch.Elapsed.TotalSeconds
        "{0:HH:mm:ss.fff}  cycle={1}  sync={2:F2}s  downloads={3}" -f (Get-Date), $cycle, $seconds, $result.Downloads.Count

        if ($Cycles -gt 0 -and $cycle -ge $Cycles) { break }
        if ($DurationSeconds -gt 0 -and $started.Elapsed.TotalSeconds -ge $DurationSeconds) { break }
        Start-Sleep -Milliseconds ([int]($PauseSeconds * 1000))
    }
}
finally {
    $session.Dispose()
}
