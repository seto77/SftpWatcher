#!/bin/bash
# 開発用: コマンドの実行を許すテスト用 sshd で、セッションごとに 1 行、何が要求されたかを記録する (check-readonly.sh が読む)。
# sshd は、実行したコマンドの文をログに書かないため。sshd_config に次のように書いて使う (いまのテスト用 sshd の設定は変えない。
# 別のポートで、設定の写しを使う):
#   ForceCommand /home/<ユーザー>/sftpwatcher-test/bin/audit-command.sh
#   Subsystem sftp internal-sftp -l VERBOSE        (SFTP のセッションも ForceCommand を通るので、下で外部の sftp-server に渡す)
#   SetEnv AUDIT_COMMAND_LOG=<記録> AUDIT_SFTP_SERVER=<外部の sftp-server>   (既定の場所でないとき)
# このとき sshd のログには、どのセッションも「Starting session: forced-command (config) '…/audit-command.sh' …」と出る。
# check-readonly.sh は、その件数を、この記録の行数に対応付ける (行が欠けていれば判定不能)。
# 1 つずつの対応付けは match-sessions.py (sshd を LogLevel DEBUG1 で動かし、下の pid・port で結ぶ)。
#
# 記録の 1 行は「時刻 (UTC)<TAB>pid=<このプロセス> ppid=<親 = sshd の接続ごとのプロセス> port=<クライアントのポート><TAB>文」。
#   pid は、exec したあとの sftp-server・/bin/sh と同じ番号 (sftp-server の journal の [pid]、sshd の DEBUG1 の
#   「session_exit_message: … pid <pid>」と同じ)。port は SSH_CONNECTION の 2 つ目 (sshd のログの「port <port>」と同じ)。
#   SFTP のセッション: 「(SFTP) <要求>」(SFTP の操作は sftp-server が journal に出す。ident は sftp-server)。
#   コマンド: その文 (改行は \n に置き換えて 1 行にする)。
#   シェルの要求: 「(シェルの要求: 拒否)」(シェルは渡さない)。
# 外部の sftp-server が要る (internal-sftp は sshd の中にしかなく、ここからは起動できない)。いまのテスト用の root
# (~/sftpwatcher-test/root) には sftp-server が入っていないので、使うときは AUDIT_SFTP_SERVER で場所を指定する
# (例: openssh-sftp-server の .deb を apt-get download して dpkg -x で展開したもの)。
set -u
LOG="${AUDIT_COMMAND_LOG:-$HOME/sftpwatcher-test/log/commands.log}"
SFTP_SERVER="${AUDIT_SFTP_SERVER:-$HOME/sftpwatcher-test/root/usr/lib/openssh/sftp-server}"
cmd="${SSH_ORIGINAL_COMMAND:-}"
now="$(date -u +%FT%TZ)"
conn=(${SSH_CONNECTION:-})
ids="pid=$$ ppid=$PPID port=${conn[1]:-0}"
case "$cmd" in
  "")
    printf '%s\t%s\t%s\n' "$now" "$ids" "(シェルの要求: 拒否)" >> "$LOG"
    exit 1
    ;;
  internal-sftp*|sftp|*/sftp-server*)
    printf '%s\t%s\t%s\n' "$now" "$ids" "(SFTP) ${cmd//$'\n'/\\n}" >> "$LOG"
    exec "$SFTP_SERVER" -l VERBOSE
    ;;
esac
printf '%s\t%s\t%s\n' "$now" "$ids" "${cmd//$'\n'/\\n}" >> "$LOG"
exec /bin/sh -c "$cmd"
